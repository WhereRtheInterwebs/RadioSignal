using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using RadioSignalUI.Services;
using RadioSignalUI.Services.RfMath;

namespace RadioSignalUI.Components.Pages;

// The floor plan section: walls, scale and the plan image live in rfFloorPlan.js; the transmitters, the receiver and
// the wall-loss tables (worked out here from ITU-R P.2040) come from this side.
public partial class RfCalculator
{
    private const string PlanCanvasId = "rcPlanCanvas";
    private const int MaxTransmitters = 7;

    // Categorical colours in their fixed order, those furthest from the heatmap's red, yellow and green first
    private static readonly string[] TxColors = ["#3987e5", "#ee7fac", "#9887ef", "#22b8cf", "#f47230", "#00b894", "#f2a600"];

    private static readonly (string Key, string Name, string Icon, string Help)[] PlanTools =
    [
        ("select", "Select", "bi-cursor", "Drag a transmitter, a wall or a wall's end; click a wall, then pick a material to change it; Delete removes it. Drag empty space to pan (or Shift-drag with any tool); once the plan is clicked into, scroll to zoom."),
        ("scale", "Scale", "bi-rulers", "Drag a line along something whose length you know, then type its length"),
        ("wall", "Wall", "bi-bricks", "Click to start a wall, click at each corner, and click the last point again (or press Esc, or right-click) to stop. Ends snap together; walls snap square unless you hold Alt. A door or window snaps onto the wall it's drawn along and takes the place of that stretch of it."),
        ("tx", "Transmitter", "bi-broadcast-pin", "Click to place a transmitter"),
        ("reading", "Reading", "bi-phone", "Click where you stood and type the signal the receiver showed there; drag one to move it"),
        ("erase", "Erase", "bi-eraser", "Click a wall, a transmitter or a reading to remove it"),
    ];

    private const int MaxReadings = 60;

    // Receiving antennas, by what they usually amount to against the model's bare antenna
    private static readonly (string Name, double GainDbi, string Help)[] RxPresets =
    [
        ("Dipole", 2.15, "A bare half-wave dipole"),
        ("Laptop", -2, "A laptop's built-in Wi-Fi antennas"),
        ("Phone on a table", -5, "A phone's built-in antenna, nothing in the way"),
        ("Phone in hand", -10, "A phone's built-in antenna with a hand round it and a body beside it"),
    ];

    public sealed class FloorReading
    {
        public int Id { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double? Dbm { get; set; }
        /// <summary>The transmitter it was taken from; null for the strongest there.</summary>
        public int? TxId { get; set; }
    }

    public sealed record SavedReading(int Id, double X, double Y, double? Dbm, int? TxId);

    public sealed record TxEvaluation(int TxId, double PredictedDbm, Dictionary<string, int>? Walls);

    public sealed record ReadingEvaluation(int Id, List<TxEvaluation>? Tx);

    public sealed class FloorTransmitter
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double PowerDbm { get; set; } = 20;
        public double GainDbi { get; set; } = 2.15;
        public string Color { get; set; } = TxColors[0];
    }

    /// <summary>A transmitter as the script saves it.</summary>
    public sealed record SavedTransmitter(int Id, string? Name, double X, double Y, double PowerDbm, double GainDbi, double Hz);

    public sealed record SavedReceiver(double? GainDbi, double? SensitivityDbm);

    /// <summary>The working copy the browser kept: <paramref name="File"/> is the saved plan it goes with, if any.</summary>
    public sealed record SavedPlan(List<SavedTransmitter>? Transmitters, List<SavedReading>? Readings, SavedReceiver? Receiver, double? Margin, string? File, bool Dirty);

    public sealed record PlanInfo(bool HasImage, double? MetresPerPixel, double WidthPx, double HeightPx, int WallCount, bool CanUndo, string? File, bool Dirty);

    private readonly List<FloorTransmitter> _fpTx = [];
    private string _fpTool = "select";
    private string _fpWallType = "stud";
    private double _fpRxGain = 2.15;
    private double _fpSensitivity = -90;
    private double _fpOpacity = 0.65;
    /// <summary>How far the heatmap reaches past each edge of the plan, as a share of the plan's longer side.</summary>
    private double _fpMargin;
    private PlanInfo? _fpInfo;
    private double? _fpScalePx;
    private double? _fpScaleLength;
    private string? _fpError;

    private readonly List<FloorReading> _fpReadings = [];
    private Dictionary<int, ReadingEvaluation> _fpEvals = [];
    private CalibrationFit? _fpFit;
    private bool _fpUseCal = true;

    private DotNetObjectReference<RfCalculator>? _fpRef;
    private bool _fpReady;
    private string? _fpLastOptions;
    private readonly Dictionary<double, Dictionary<string, double[]>> _lossCache = [];

    private bool PlanScaled => _fpInfo?.MetresPerPixel is > 0;

    /// <summary>The page's frequency, which every transmitter is on; null where the wall model doesn't reach.</summary>
    private double? PlanHz => _hz is >= 1e5 and <= 100e9 ? _hz : null;

    private Dictionary<string, double[]> LossTables(double hz)
    {
        if (!_lossCache.TryGetValue(hz, out var tables))
        {
            if (_lossCache.Count > 32)
                _lossCache.Clear();
            tables = WallMaterials.WallTypes.ToDictionary(w => w.Key,
                w => WallMaterials.LossTableDb(w, hz).Select(v => Math.Round(v, 2)).ToArray());
            _lossCache[hz] = tables;
        }
        return tables;
    }

    private object PlanOptions() => new
    {
        tool = _fpTool,
        wallType = _fpWallType,
        imperial = _imperial,
        rxGainDbi = _fpRxGain,
        sensitivityDbm = _fpSensitivity,
        opacity = _fpOpacity,
        margin = _fpMargin,
        scalePending = _fpScalePx is not null,
        imageInputId = "rcPlanImage",
        projectInputId = "rcPlanProject",
        wallTypeSelectId = "rcPlanMaterial",
        toolsId = "rcPlanTools",
        wallTypes = WallMaterials.WallTypes.Select(w => new { key = w.Key, name = w.Name, color = w.Color, thicknessM = w.ThicknessMeters, opening = w.IsOpening }),
        readings = _fpReadings.Select(r => new { id = r.Id, x = r.X, y = r.Y, dbm = r.Dbm, txId = ReadingTx(r)?.TxId, choice = r.TxId }),
        calibration = _fpUseCal && _fpFit is { } fit
            ? new { offsetDb = Math.Round(fit.OffsetDb, 2), extraDb = fit.ExtraLossDb.ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 2)) }
            : null,
        transmitters = _fpTx.Select(t => new
        {
            id = t.Id,
            name = t.Name,
            color = t.Color,
            x = t.X,
            y = t.Y,
            powerDbm = t.PowerDbm,
            gainDbi = t.GainDbi,
            hz = PlanHz ?? 0,
            loss = PlanHz is double hz ? LossTables(hz) : null,
        }),
    };

    private async Task FloorPlanAfterRender()
    {
        var options = PlanOptions();
        var json = JsonSerializer.Serialize(options);
        if (_fpReady && json == _fpLastOptions)
            return;
        try
        {
            if (!_fpReady)
            {
                _fpRef ??= DotNetObjectReference.Create(this);
                _fpReady = true;
                var saved = await JS.InvokeAsync<SavedPlan?>("rfFloorPlan.init", PlanCanvasId, _fpRef, options);
                _fpLastOptions = json;
                _fpFiles = FloorPlanLibrary.ListNames();
                if (saved is not null)
                    Adopt(saved.Transmitters, saved.Readings, saved.Receiver, saved.Margin, keepFrequency: QueryMHz is not null); // a link to a frequency wins
                await OpenLinkedPlan(saved);
                StateHasChanged();
                return;
            }
            await JS.InvokeVoidAsync("rfFloorPlan.update", PlanCanvasId, options);
            _fpLastOptions = json;
            // A reading just placed: straight on to typing what the receiver showed
            if (_fpFocusReading is int id)
            {
                _fpFocusReading = null;
                await JS.InvokeVoidAsync("rfFloorPlan.focusInput", $"rcReading{id}");
            }
        }
        catch (JSDisconnectedException) { }
        catch (InvalidOperationException) { _fpReady = false; } // prerendering
    }

    private void Adopt(List<SavedTransmitter>? transmitters, List<SavedReading>? readings, SavedReceiver? receiver, double? margin, bool keepFrequency = false)
    {
        // The plan brings its frequency to the page. Plans from when each transmitter had its own go by the first.
        if (!keepFrequency && transmitters?.FirstOrDefault(t => t.Hz is >= 1e5 and <= 100e9) is { } first && first.Hz != _hz)
            SetFrequency(first.Hz);
        // Plans kept before the receiver was part of them leave it as it is
        if (receiver?.GainDbi is double gain && double.IsFinite(gain))
            _fpRxGain = gain;
        if (receiver?.SensitivityDbm is double sensitivity && double.IsFinite(sensitivity))
            _fpSensitivity = sensitivity;
        if (margin is double share && double.IsFinite(share))
            _fpMargin = Math.Clamp(share, 0, 1);
        _fpTx.Clear();
        foreach (var t in (transmitters ?? []).Take(MaxTransmitters))
            _fpTx.Add(FromSaved(t));
        _fpReadings.Clear();
        foreach (var r in (readings ?? []).Where(r => double.IsFinite(r.X) && double.IsFinite(r.Y)).Take(MaxReadings))
            _fpReadings.Add(new FloorReading { Id = r.Id, X = r.X, Y = r.Y, Dbm = r.Dbm is double d && double.IsFinite(d) ? d : null, TxId = r.TxId });
        _fpEvals = [];
        _fpFit = null;
    }

    private FloorTransmitter FromSaved(SavedTransmitter t) => new()
    {
        Id = t.Id,
        Name = string.IsNullOrWhiteSpace(t.Name) ? $"TX {t.Id}" : t.Name,
        X = t.X,
        Y = t.Y,
        PowerDbm = double.IsFinite(t.PowerDbm) ? t.PowerDbm : 20,
        GainDbi = double.IsFinite(t.GainDbi) ? t.GainDbi : 0,
        Color = ColorFor(t.Id),
    };

    // A transmitter keeps its colour for as long as it lives: colour follows the transmitter, not its place in the list
    private string ColorFor(int id) => TxColors[(id - 1) % TxColors.Length];

    private int NextTransmitterId()
    {
        // The lowest id not in use, so colours stay distinct among the ones on the plan
        for (int id = 1; ; id++)
            if (_fpTx.All(t => t.Id != id))
                return id;
    }

    // ---- From the script ----

    [JSInvokable]
    public void OnPlanChanged(PlanInfo info)
    {
        _fpInfo = info;
        _fpError = null;
        // A new image has no scale yet: that is the first thing to do with it
        if (info.HasImage && info.MetresPerPixel is null && _fpTool != "scale")
            _fpTool = "scale";
        StateHasChanged();
    }

    [JSInvokable]
    public void OnPlanDirty(bool dirty)
    {
        if (_fpInfo is not null)
            _fpInfo = _fpInfo with { Dirty = dirty };
        StateHasChanged();
    }

    [JSInvokable]
    public void OnScaleLine(double pixels)
    {
        _fpScalePx = pixels;
        _fpScaleLength = PlanScaled ? Math.Round(pixels * _fpInfo!.MetresPerPixel!.Value / HeightUnit, 2) : null;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnTransmitterPlaced(double x, double y)
    {
        if (_fpTx.Count >= MaxTransmitters)
        {
            _fpError = $"Up to {MaxTransmitters} transmitters fit on one plan.";
            StateHasChanged();
            return;
        }
        var id = NextTransmitterId();
        _fpTx.Add(new FloorTransmitter
        {
            Id = id,
            Name = $"TX {id}",
            X = x,
            Y = y,
            PowerDbm = _fpTx.LastOrDefault()?.PowerDbm ?? 20,
            GainDbi = _fpTx.LastOrDefault()?.GainDbi ?? 2.15,
            Color = ColorFor(id),
        });
        // One placed is usually enough; go back to moving things
        _fpTool = "select";
        StateHasChanged();
    }

    [JSInvokable]
    public void OnTransmitterMoved(int id, double x, double y)
    {
        if (_fpTx.FirstOrDefault(t => t.Id == id) is { } t)
        {
            t.X = x;
            t.Y = y;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public void OnTransmitterRemoved(int id)
    {
        _fpTx.RemoveAll(t => t.Id == id);
        StateHasChanged();
    }

    [JSInvokable]
    public void OnProjectImported(List<SavedTransmitter> transmitters, List<SavedReading>? readings, SavedReceiver? receiver, double? margin)
    {
        Adopt(transmitters, readings, receiver, margin);
        _fpScalePx = null;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnReadingPlaced(double x, double y)
    {
        if (_fpReadings.Count >= MaxReadings)
        {
            _fpError = $"Up to {MaxReadings} readings fit on one plan.";
            StateHasChanged();
            return;
        }
        int id = 1;
        while (_fpReadings.Any(r => r.Id == id))
            id++;
        _fpReadings.Add(new FloorReading { Id = id, X = x, Y = y });
        _fpFocusReading = id;
        StateHasChanged();
    }

    [JSInvokable]
    public void OnReadingMoved(int id, double x, double y)
    {
        if (_fpReadings.FirstOrDefault(r => r.Id == id) is { } r)
        {
            r.X = x;
            r.Y = y;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public void OnReadingRemoved(int id)
    {
        _fpReadings.RemoveAll(r => r.Id == id);
        Refit();
        StateHasChanged();
    }

    /// <summary>What the model says at each reading, before calibration: the fit is redone from these.</summary>
    [JSInvokable]
    public void OnReadingsEvaluated(List<ReadingEvaluation> evaluations)
    {
        _fpEvals = evaluations.ToDictionary(e => e.Id);
        Refit();
        StateHasChanged();
    }

    // ---- Readings and the calibration ----

    private int? _fpFocusReading;

    /// <summary>The transmitter a reading is compared with: the one picked for it, else the strongest there.</summary>
    private TxEvaluation? ReadingTx(FloorReading r)
    {
        if (!_fpEvals.TryGetValue(r.Id, out var e) || e.Tx is not { Count: > 0 } list)
            return null;
        return r.TxId is int id ? list.FirstOrDefault(t => t.TxId == id) : list.MaxBy(t => t.PredictedDbm);
    }

    private CalibrationSample? Sample(FloorReading r) =>
        r.Dbm is double m && ReadingTx(r) is { } t ? new CalibrationSample(m, t.PredictedDbm, t.Walls ?? []) : null;

    private void Refit()
    {
        var samples = _fpReadings.Select(Sample).OfType<CalibrationSample>().ToList();
        _fpFit = WallCalibration.Fit(samples);
    }

    /// <summary>The model's level at a reading, calibrated when the calibration is on.</summary>
    private double? ReadingModel(FloorReading r)
    {
        if (ReadingTx(r) is not { } t)
            return null;
        if (_fpUseCal && _fpFit is { } fit)
            return fit.Predict(new CalibrationSample(0, t.PredictedDbm, t.Walls ?? []));
        return t.PredictedDbm;
    }

    private void SetReadingDbm(FloorReading r, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return; // a lone "-" reads as empty while it's being typed
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v))
        {
            r.Dbm = v;
            Refit();
        }
    }

    private void SetReadingTx(FloorReading r, string? value)
    {
        r.TxId = int.TryParse(value, out var id) ? id : null;
        Refit();
    }

    private void RemoveReading(FloorReading r)
    {
        _fpReadings.Remove(r);
        Refit();
    }

    private void ClearReadings()
    {
        _fpReadings.Clear();
        Refit();
    }

    private string? RxPresetName() =>
        RxPresets.FirstOrDefault(p => Math.Abs(p.GainDbi - _fpRxGain) < 1e-9).Name;

    private void SetRxPreset(string? name)
    {
        if (RxPresets.FirstOrDefault(p => p.Name == name) is { Name: not null } p)
            _fpRxGain = p.GainDbi;
    }

    private string WallTypeName(string key) => WallMaterials.WallTypeByKey(key)?.Name ?? key;

    [JSInvokable]
    public void OnPlanError(string message)
    {
        _fpError = message;
        StateHasChanged();
    }

    // ---- From the page ----

    private void SetPlanTool(string tool)
    {
        _fpTool = tool;
        if (tool != "scale")
            _fpScalePx = null;
    }

    private async Task SetWallType(string? key)
    {
        if (WallMaterials.WallTypeByKey(key) is null)
            return;
        _fpWallType = key!;
        await PlanCall("rfFloorPlan.setSelectedWallType", key);
    }

    private async Task ApplyScale()
    {
        if (_fpScaleLength is not double length || !(length > 0))
            return;
        await PlanCall("rfFloorPlan.setScale", length * HeightUnit);
        _fpScalePx = null;
        _fpTool = "wall";
    }

    private async Task CancelScale()
    {
        _fpScalePx = null;
        await PlanCall("rfFloorPlan.cancelScale");
    }

    private async Task ClearToBlank()
    {
        _fpTx.Clear();
        _fpReadings.Clear();
        _fpEvals = [];
        _fpFit = null;
        _fpScalePx = null;
        await PlanCall("rfFloorPlan.clearPlan");
    }

    private void RemoveTransmitter(FloorTransmitter t) => _fpTx.Remove(t);

    // A number for an input box, as typed: rounding it would rewrite the box under the cursor while typing
    private static string Inp(double v) => double.IsFinite(v) ? v.ToString("R", CultureInfo.InvariantCulture) : "";

    // Typing into a number box: a lone "-" or "1." reads as empty until it's a number, and is left alone
    private static void SetNumber(string? text, Action<double> set)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v))
            set(v);
    }

    private async Task PlanCall(string fn, params object?[] args)
    {
        if (!_fpReady)
            return;
        try { await JS.InvokeVoidAsync(fn, [PlanCanvasId, .. args]); }
        catch (JSDisconnectedException) { }
    }

    private string PlanSize()
    {
        if (_fpInfo is not { MetresPerPixel: double mpp } info)
            return "not set";
        return $"{L(info.WidthPx * mpp)} × {L(info.HeightPx * mpp)}";
    }

    private string MarginText() => _fpMargin <= 0 ? "none"
        : _fpInfo is { MetresPerPixel: double mpp } info ? $"{L(_fpMargin * Math.Max(info.WidthPx, info.HeightPx) * mpp)} each way"
        : $"{_fpMargin * 100:0}% each way";

    /// <summary>Materials the page's frequency is outside the ITU measurements for.</summary>
    private IEnumerable<string> ExtrapolatedMaterials() => PlanHz is double hz
        ? WallMaterials.WallTypes.SelectMany(w => w.Extrapolated(hz)).Distinct().Select(m => m.Name.ToLowerInvariant())
        : [];

    private async ValueTask DisposeFloorPlan()
    {
        if (_fpReady)
        {
            try { await JS.InvokeVoidAsync("rfFloorPlan.dispose", PlanCanvasId); }
            catch (Exception ex) when (ex is JSDisconnectedException or TaskCanceledException) { }
        }
        _fpRef?.Dispose();
    }
}
