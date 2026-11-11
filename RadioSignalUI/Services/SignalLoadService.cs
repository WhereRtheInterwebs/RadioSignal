using Microsoft.JSInterop;
using RadioSignal.Dsp;
using RadioSignal.Models;
using RadioSignal.Protocols;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

/// <summary>
/// Shared "load this signal into Dissector / Slicer A / Slicer B" toggle logic used by both the
/// Signal Library buttons and the Bit Hunter signal column, so they always behave identically.
/// Each method returns true when pane state changed.
/// </summary>
public class SignalLoadService
{
    private readonly PacketAnalyzerService _analyzer;
    private readonly ProtocolStudioState _studio;
    private readonly ToastService _toast;
    private readonly IJSRuntime _js;

    public SignalLoadService(PacketAnalyzerService analyzer, ProtocolStudioState studio, ToastService toast, IJSRuntime js)
    {
        _analyzer = analyzer;
        _studio = studio;
        _toast = toast;
        _js = js;
    }

    /// <summary>Finds the library entry a Bit Hunter packet was built from.</summary>
    public DragTransferPayload? FindSignal(DecodedPacket pkt)
    {
        if (string.IsNullOrEmpty(pkt.SourceIdentifier)) return null;
        return _analyzer.LiveSignals.Concat(_analyzer.AvailableSignals)
            .FirstOrDefault(s => string.Equals(s.GetSignalId(), pkt.SourceIdentifier, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> ToggleDissectAsync(DragTransferPayload sig)
    {
        if (_analyzer.IsSignalActiveInDissector(sig))
        {
            if (_studio.IsDirty)
            {
                bool proceed = await _js.InvokeAsync<bool>("confirm", $"You have unsaved changes in Protocol Studio for '{_studio.Name}'. Are you sure you want to close and discard changes?");
                if (!proceed) return false;
                _studio.IsDirty = false;
            }
            _analyzer.CloseDissector();
            _studio.CreateNewProtocol();
            _toast.Show("Closed Packet Dissector.");
            return true;
        }

        var (proceedLoad, prebuilt) = await ConfirmDiscardIfNeededAsync(sig, "Dissecting");
        if (!proceedLoad) return false;
        string msg = await _analyzer.DissectSignalAsync(sig, prebuilt);
        _toast.Show(msg);
        return true;
    }

    public async Task<bool> ToggleSlicerAAsync(DragTransferPayload sig)
    {
        if (_analyzer.IsSignalActiveInSlicerA(sig))
        {
            _analyzer.CloseSlicerA();
            _toast.Show("Closed Slicer A.");
            return true;
        }

        var (proceedLoad, prebuilt) = await ConfirmDiscardIfNeededAsync(sig, "Loading");
        if (!proceedLoad) return false;
        string msg = await _analyzer.InspectSignalInSlicerAAsync(sig, prebuilt);
        _toast.Show(msg);
        return true;
    }

    public async Task<bool> ToggleSlicerBAsync(DragTransferPayload sig)
    {
        if (_analyzer.IsSignalActiveInSlicerB(sig))
        {
            _analyzer.CloseSlicerB();
            _toast.Show("Closed Slicer B.");
            return true;
        }

        if (!_analyzer.ShowSlicerA && !_analyzer.ShowSlicerB)
            return false;
        string msg = await _analyzer.InspectSignalInSlicerBAsync(sig);
        _toast.Show(msg);
        return true;
    }

    private async Task<(bool Proceed, (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? Prebuilt)> ConfirmDiscardIfNeededAsync(DragTransferPayload sig, string verb)
    {
        (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? prebuilt = null;
        if (!_studio.IsDirty) return (true, prebuilt);

        var check = await CheckSameProtocolAsync(sig);
        prebuilt = check.Prebuilt;
        if (check.IsSame) return (true, prebuilt);

        string incomingProto = !string.IsNullOrWhiteSpace(prebuilt?.Packet.ProtocolName)
            ? prebuilt!.Value.Packet.ProtocolName
            : (!string.IsNullOrWhiteSpace(sig.ProtocolName) ? sig.ProtocolName : "another");

        bool proceed = await _js.InvokeAsync<bool>("confirm", $"You have unsaved changes in Protocol Studio for '{_studio.Name}'. {verb} a different protocol ('{incomingProto}') will discard these unsaved edits. Discard and proceed?");
        if (!proceed) return (false, prebuilt);
        _studio.IsDirty = false;
        return (true, prebuilt);
    }

    private async Task<(bool IsSame, (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? Prebuilt)> CheckSameProtocolAsync(DragTransferPayload sig)
    {
        var knownProtos = new List<string?>();
        if (!string.IsNullOrWhiteSpace(_studio.Name)) knownProtos.Add(_studio.Name);
        if (!string.IsNullOrWhiteSpace(_studio.SelectedProtocolKey) && _studio.SelectedProtocolKey != "__new__")
            knownProtos.Add(_studio.SelectedProtocolKey);
        if (!string.IsNullOrWhiteSpace(_studio.LastLoadedProtocol) && _studio.LastLoadedProtocol != "__new__")
            knownProtos.Add(_studio.LastLoadedProtocol);
        if (!string.IsNullOrWhiteSpace(_analyzer.ActiveTopPacket?.ProtocolName))
            knownProtos.Add(_analyzer.ActiveTopPacket.ProtocolName);
        if (!string.IsNullOrWhiteSpace(_analyzer.ActiveDissection?.ProtocolName))
            knownProtos.Add(_analyzer.ActiveDissection.ProtocolName);

        bool isCustomOrNew = _studio.SelectedProtocolKey == "__new__" ||
                             _studio.Name.StartsWith("Custom", StringComparison.OrdinalIgnoreCase);

        var candidateNames = new List<string?>
        {
            sig.ProtocolName,
            sig.GeneratorOptions?.PresetId,
            sig.SourceFileName,
            sig.Title
        };

        foreach (var cand in candidateNames)
        {
            if (string.IsNullOrWhiteSpace(cand)) continue;

            if (isCustomOrNew && (cand.StartsWith("Unmatched", StringComparison.OrdinalIgnoreCase) ||
                                  cand.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                                  cand.StartsWith("Raw", StringComparison.OrdinalIgnoreCase) ||
                                  cand.StartsWith("Custom", StringComparison.OrdinalIgnoreCase)))
            {
                return (true, null);
            }

            foreach (var known in knownProtos)
            {
                if (ProtocolStudioState.AreProtocolsMatching(cand, known))
                    return (true, null);
            }
        }

        (DsoFrameResult Frame, byte[] RawBytes, DecodedPacket Packet)? prebuilt = null;
        try
        {
            prebuilt = await _analyzer.ProbeSignalPacketAsync(sig);
        }
        catch { }

        if (prebuilt.HasValue && prebuilt.Value.Packet != null)
        {
            string probedProto = prebuilt.Value.Packet.ProtocolName;

            if (isCustomOrNew && (string.IsNullOrWhiteSpace(probedProto) ||
                                  probedProto.StartsWith("Unmatched", StringComparison.OrdinalIgnoreCase) ||
                                  probedProto.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                                  probedProto.StartsWith("Raw", StringComparison.OrdinalIgnoreCase)))
            {
                return (true, prebuilt);
            }

            foreach (var known in knownProtos)
            {
                if (ProtocolStudioState.AreProtocolsMatching(probedProto, known))
                    return (true, prebuilt);
            }
        }

        return (false, prebuilt);
    }
}
