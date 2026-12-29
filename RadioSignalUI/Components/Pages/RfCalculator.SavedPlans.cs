using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using RadioSignalUI.Services;

namespace RadioSignalUI.Components.Pages;

// Floor plans saved by name: .plan files on this machine (FloorPlanLibrary), also listed in the Capture Vault. The
// plan on screen is a working copy that the browser keeps; it only reaches its file when it is saved.
public partial class RfCalculator
{
    /// <summary>A saved plan to open, as the Capture Vault links to it.</summary>
    [SupplyParameterFromQuery(Name = "plan")]
    public string? QueryPlan { get; set; }

    /// <summary>What takes the place of the plan on screen: a saved plan, or the blank sheet when null.</summary>
    private sealed record PlanSwitch(string? File);

    private List<string> _fpFiles = [];
    private int _fpFilesKey;
    /// <summary>Waiting on what to do with the unsaved changes on screen.</summary>
    private PlanSwitch? _fpSwitch;
    /// <summary>The name being typed for the plan; null when it isn't being asked for.</summary>
    private string? _fpSaveName;
    private bool _fpSaving;

    private string? PlanFile => _fpInfo?.File;

    private static string PlanName(string file) => Path.GetFileNameWithoutExtension(file);

    private void RefreshPlanFiles() => _fpFiles = FloorPlanLibrary.ListNames();

    private bool PlanFileExists(string file) => _fpFiles.Contains(file, StringComparer.OrdinalIgnoreCase);

    private async Task OpenLinkedPlan(SavedPlan? kept)
    {
        if (string.IsNullOrWhiteSpace(QueryPlan))
            return;
        await PlanCall("rfFloorPlan.showSection");
        bool dirty = kept?.Dirty == true;
        // Already the one on screen, with changes: those are what to carry on with
        if (dirty && string.Equals(kept!.File, QueryPlan, StringComparison.OrdinalIgnoreCase))
            return;
        if (dirty)
            _fpSwitch = new PlanSwitch(QueryPlan);
        else
            await SwitchPlan(new PlanSwitch(QueryPlan));
    }

    private async Task PickPlan(string? file)
    {
        // Drawn afresh, so the box shows the plan on screen again if this one isn't opened after all
        _fpFilesKey++;
        if (!string.IsNullOrEmpty(file))
            await AskThenSwitch(new PlanSwitch(file));
    }

    private Task NewBlankPlan() => AskThenSwitch(new PlanSwitch(null));

    private async Task AskThenSwitch(PlanSwitch to)
    {
        _fpSaveName = null;
        _fpSwitch = null;
        bool dirty;
        try { dirty = _fpReady && await JS.InvokeAsync<bool>("rfFloorPlan.hasUnsavedChanges", PlanCanvasId); }
        catch (JSDisconnectedException) { return; }
        if (dirty)
            _fpSwitch = to;
        else
            await SwitchPlan(to);
    }

    private async Task SwitchPlan(PlanSwitch to)
    {
        _fpSwitch = null;
        _fpScalePx = null;
        if (to.File is not { } file)
        {
            await ClearToBlank();
            return;
        }
        try
        {
            if (!await JS.InvokeAsync<bool>("rfFloorPlan.openSaved", PlanCanvasId, file))
            {
                _fpError = $"{PlanName(file)} could not be opened: it is gone, or it is not a floor plan.";
                RefreshPlanFiles();
            }
            else if (_fpTool is "scale" && PlanScaled)
            {
                _fpTool = "select";
            }
        }
        catch (JSDisconnectedException) { }
    }

    private async Task SavePlan()
    {
        if (PlanFile is { } file)
            await SavePlanAs(file);
        else
            AskPlanName();
    }

    private void AskPlanName() => _fpSaveName = PlanFile is { } file ? PlanName(file) : "";

    private void CancelPlanName()
    {
        _fpSaveName = null;
        _fpSwitch = null;
    }

    /// <summary>The file the typed name saves to; null while it can't be one.</summary>
    private string? NamedPlanFile() => FloorPlanLibrary.FileNameFor(_fpSaveName, out _);

    private async Task SaveNamedPlan()
    {
        if (NamedPlanFile() is { } file)
            await SavePlanAs(file);
    }

    private async Task SavePlanAs(string file)
    {
        if (_fpSaving || !_fpReady)
            return;
        _fpSaving = true;
        _fpError = null;
        try
        {
            await using (var plan = await JS.InvokeAsync<IJSStreamReference>("rfFloorPlan.planFile", PlanCanvasId))
            await using (var stream = await plan.OpenReadStreamAsync(FloorPlanLibrary.MaxFileBytes))
                await FloorPlanLibrary.SaveAsync(file, stream);
            RefreshPlanFiles();
            await PlanCall("rfFloorPlan.markSaved", file);
            _fpSaveName = null;
            if (_fpSwitch is { } to)
                await SwitchPlan(to);
        }
        catch (JSDisconnectedException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentOutOfRangeException or TimeoutException or JSException)
        {
            _fpError = $"The plan was not saved: {ex.Message}";
        }
        finally
        {
            _fpSaving = false;
        }
    }

    private async Task OnPlanNameKey(KeyboardEventArgs e)
    {
        if (e.Key == "Enter")
            await SaveNamedPlan();
        else if (e.Key == "Escape")
            CancelPlanName();
    }
}
