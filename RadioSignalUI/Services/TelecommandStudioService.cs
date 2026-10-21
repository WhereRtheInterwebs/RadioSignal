using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Capture;
using RadioSignalUI.Models;

namespace RadioSignalUI.Services;

public class TelecommandStudioService
{
    private readonly RadioPipeline _radio;
    private readonly List<TxLogEntry> _txLogs = new();
    private DragTransferPayload? _activeDragPayload;

    public event Action? OnLogsChanged;
    public event Action? OnActiveRemoteChanged;

    public VirtualRemote ActiveRemote { get; private set; }
    public VirtualRemoteButton? SelectedButton { get; set; }
    public IReadOnlyList<TxLogEntry> TxLogs => _txLogs;

    public int TotalButtonCount => ActiveRemote.Buttons.Count + ActiveRemote.Groups.Sum(g => g.Buttons.Count);

    public IEnumerable<VirtualRemoteButton> GetAllButtons()
    {
        foreach (var b in ActiveRemote.Buttons)
            yield return b;
        foreach (var g in ActiveRemote.Groups)
        {
            foreach (var b in g.Buttons)
                yield return b;
        }
    }

    public DragTransferPayload? ActiveDragPayload
    {
        get => _activeDragPayload;
        set => _activeDragPayload = value;
    }

    public TelecommandStudioService(RadioPipeline radio)
    {
        _radio = radio;
        ActiveRemote = CreateCeilingFanPreset();
        SelectedButton = GetAllButtons().FirstOrDefault();
    }

    public void SetActiveRemote(VirtualRemote remote)
    {
        ActiveRemote = remote;
        SelectedButton = GetAllButtons().FirstOrDefault();
        OnActiveRemoteChanged?.Invoke();
    }

    public void SelectButton(VirtualRemoteButton? button)
    {
        SelectedButton = button;
    }

    public void AddButtonToActiveRemote(VirtualRemoteButton button)
    {
        ActiveRemote.Buttons.Add(button);
        SelectedButton = button;
        OnActiveRemoteChanged?.Invoke();
    }

    public void AddGroupToActiveRemote(VirtualRemoteGroup group)
    {
        ActiveRemote.Groups.Add(group);
        OnActiveRemoteChanged?.Invoke();
    }

    public void AddButtonToGroup(VirtualRemoteGroup group, VirtualRemoteButton button)
    {
        group.Buttons.Add(button);
        SelectedButton = button;
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveGroupFromActiveRemote(VirtualRemoteGroup group, bool keepButtons = false)
    {
        var target = ActiveRemote.Groups.FirstOrDefault(g => g == group || g.Id == group.Id);
        if (target == null) return;

        if (keepButtons)
        {
            ActiveRemote.Buttons.AddRange(target.Buttons);
        }
        else if (SelectedButton != null && target.Buttons.Any(b => b.Id == SelectedButton.Id))
        {
            SelectedButton = GetAllButtons().FirstOrDefault(b => !target.Buttons.Any(tb => tb.Id == b.Id));
        }

        ActiveRemote.Groups.Remove(target);
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveButtonFromActiveRemote(VirtualRemoteButton button)
    {
        var targetBtn = ActiveRemote.Buttons.FirstOrDefault(b => b == button || b.Id == button.Id);
        if (targetBtn != null)
        {
            ActiveRemote.Buttons.Remove(targetBtn);
        }
        else
        {
            foreach (var group in ActiveRemote.Groups)
            {
                var grpBtn = group.Buttons.FirstOrDefault(b => b == button || b.Id == button.Id);
                if (grpBtn != null)
                {
                    group.Buttons.Remove(grpBtn);
                    break;
                }
            }
        }

        if (SelectedButton?.Id == button.Id)
            SelectedButton = GetAllButtons().FirstOrDefault();
        OnActiveRemoteChanged?.Invoke();
    }

    public void AddActionToButton(VirtualRemoteButton button, RemoteActionBlock action)
    {
        button.Actions.Add(action);
        OnActiveRemoteChanged?.Invoke();
    }

    public void RemoveActionFromButton(VirtualRemoteButton button, RemoteActionBlock action)
    {
        button.Actions.Remove(action);
        OnActiveRemoteChanged?.Invoke();
    }

    public void ClearLogs()
    {
        _txLogs.Clear();
        OnLogsChanged?.Invoke();
    }

    public void AddLogEntry(TxLogEntry entry)
    {
        _txLogs.Insert(0, entry);
        if (_txLogs.Count > 150)
            _txLogs.RemoveAt(_txLogs.Count - 1);
        OnLogsChanged?.Invoke();
    }

    public async Task ExecuteButtonSequenceAsync(
        VirtualRemote remote,
        VirtualRemoteButton button,
        Action<string>? onStepProgress = null,
        CancellationToken ct = default)
    {
        if (button.Actions.Count == 0)
        {
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = "No actions bound to button",
                FrequencyMHz = remote.DefaultFrequencyMHz,
                Status = "Warning",
                IsSimulated = _radio.IsHardwareConnected == false
            });
            return;
        }

        var sw = Stopwatch.StartNew();
        int totalBurstsFired = 0;
        int stepIdx = 1;
        int totalSteps = button.Actions.Count;
        var freqsUsed = new List<double>();

        try
        {
            foreach (var action in button.Actions)
            {
                ct.ThrowIfCancellationRequested();

                if (action.ActionType == RemoteActionType.DelayPause)
                {
                    onStepProgress?.Invoke($"Pausing ({action.DelayMs} ms) [{stepIdx}/{totalSteps}]");
                    await Task.Delay(action.DelayMs, ct);
                }
                else if (action.ActionType == RemoteActionType.TransmitSignal)
                {
                    if (action.TimingsUs == null || action.TimingsUs.Length == 0)
                        continue;

                    double txGain = remote.DefaultTxPowerDb;
                    double freq = remote.OverrideFrequency
                        ? remote.DefaultFrequencyMHz
                        : (action.FrequencyMHz ?? remote.DefaultFrequencyMHz);

                    if (!freqsUsed.Contains(freq))
                    {
                        freqsUsed.Add(freq);
                    }

                    string overrideTag = remote.OverrideFrequency ? " [OVERRIDE]" : "";
                    onStepProgress?.Invoke($"Transmitting {action.Label} @ {freq:F2} MHz{overrideTag} ({action.RepeatCount}x) [{stepIdx}/{totalSteps}]");

                    await _radio.SetTXVGAGainDb(txGain)
                        .TransmitCode(
                            action.TimingsUs,
                            FrequencyMHz: freq,
                            isFsk: action.IsFsk,
                            fskDeviationKHz: action.FskDeviationKHz,
                            repeats: action.RepeatCount,
                            interBurstGapMs: action.InterBurstGapMs);

                    totalBurstsFired += action.RepeatCount;
                }

                stepIdx++;
            }

            sw.Stop();
            onStepProgress?.Invoke(string.Empty);

            double primaryFreq = freqsUsed.Count > 0 ? freqsUsed[0] : remote.DefaultFrequencyMHz;
            string overrideLog = remote.OverrideFrequency ? " [Override]" : "";
            string freqDetail = freqsUsed.Count > 1
                ? $" [{string.Join(", ", freqsUsed.Select(f => $"{f:F2} MHz"))}]"
                : "";

            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = $"{button.Actions.Count} action(s) executed ({totalBurstsFired} total bursts){overrideLog}{freqDetail}",
                FrequencyMHz = primaryFreq,
                TotalBursts = totalBurstsFired,
                DurationMs = sw.ElapsedMilliseconds,
                IsSimulated = _radio.IsHardwareConnected == false,
                Status = "Success"
            });
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            onStepProgress?.Invoke(string.Empty);
            double primaryFreq = freqsUsed.Count > 0 ? freqsUsed[0] : remote.DefaultFrequencyMHz;
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = "Transmission sequence cancelled by user",
                FrequencyMHz = primaryFreq,
                DurationMs = sw.ElapsedMilliseconds,
                Status = "Cancelled",
                IsSimulated = _radio.IsHardwareConnected == false
            });
        }
        catch (Exception ex)
        {
            sw.Stop();
            onStepProgress?.Invoke(string.Empty);
            double primaryFreq = freqsUsed.Count > 0 ? freqsUsed[0] : remote.DefaultFrequencyMHz;
            AddLogEntry(new TxLogEntry
            {
                ButtonName = button.Label,
                ActionSummary = $"Error: {ex.Message}",
                FrequencyMHz = primaryFreq,
                DurationMs = sw.ElapsedMilliseconds,
                Status = "Error",
                IsSimulated = _radio.IsHardwareConnected == false
            });
        }
    }

    public string ExportRemoteToJson(VirtualRemote remote)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        return JsonSerializer.Serialize(remote, options);
    }

    public VirtualRemote? ImportRemoteFromJson(string json)
    {
        try
        {
            var remote = JsonSerializer.Deserialize<VirtualRemote>(json);
            if (remote != null)
            {
                SetActiveRemote(remote);
                return remote;
            }
        }
        catch { }
        return null;
    }

    public VirtualRemote CreateCeilingFanPreset()
    {
        var remote = new VirtualRemote
        {
            Name = "Living Room Ceiling Fan",
            DefaultFrequencyMHz = 433.92,
            DefaultTxPowerDb = 35.0
        };

        var powerSig = SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C1");
        var speed1Sig = SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C2");
        var speed2Sig = SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C4");
        var speed3Sig = SignalGeneratorHelper.PrepareSignal("Princeton", "0xCC24C8");
        var lightSig = SignalGeneratorHelper.PrepareSignal("EV1527", "0xA5F01D");

        // Button 1: Fan Off / Power
        var btnOff = new VirtualRemoteButton
        {
            Label = "Fan Off",
            Icon = "bi-power",
            ColorAccent = "#ef4444", // Red
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Princeton 0xCC24C1 (Power)",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    PayloadCode = powerSig.Code,
                    TimingsUs = powerSig.Timings,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 2: Fan Low + Light Macro
        var btnMacro = new VirtualRemoteButton
        {
            Label = "Fan Low & Light",
            Icon = "bi-lightning-charge",
            ColorAccent = "#38bdf8", // Sky Blue
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Fan Speed 1 Burst",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    PayloadCode = speed1Sig.Code,
                    TimingsUs = speed1Sig.Timings,
                    RepeatCount = 8,
                    InterBurstGapMs = 20
                },
                new RemoteActionBlock
                {
                    ActionType = RemoteActionType.DelayPause,
                    Label = "Pause between commands",
                    DelayMs = 400
                },
                new RemoteActionBlock
                {
                    Label = "EV1527 Light Toggle",
                    ProtocolName = "EV1527",
                    FrequencyMHz = 433.92,
                    PayloadCode = lightSig.Code,
                    TimingsUs = lightSig.Timings,
                    RepeatCount = 8,
                    InterBurstGapMs = 20
                }
            }
        };

        // Button 3: Light Toggle
        var btnLight = new VirtualRemoteButton
        {
            Label = "Light Toggle",
            Icon = "bi-lightbulb",
            ColorAccent = "#facc15", // Amber Yellow
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "EV1527 Light Toggle",
                    ProtocolName = "EV1527",
                    FrequencyMHz = 433.92,
                    PayloadCode = lightSig.Code,
                    TimingsUs = lightSig.Timings,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 4: Speed 1
        var btnSpd1 = new VirtualRemoteButton
        {
            Label = "Speed 1 (Low)",
            Icon = "bi-fan",
            ColorAccent = "#10b981", // Emerald
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 1",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    PayloadCode = speed1Sig.Code,
                    TimingsUs = speed1Sig.Timings,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 5: Speed 2
        var btnSpd2 = new VirtualRemoteButton
        {
            Label = "Speed 2 (Med)",
            Icon = "bi-fan",
            ColorAccent = "#06b6d4", // Cyan
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 2",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    PayloadCode = speed2Sig.Code,
                    TimingsUs = speed2Sig.Timings,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        // Button 6: Speed 3
        var btnSpd3 = new VirtualRemoteButton
        {
            Label = "Speed 3 (High)",
            Icon = "bi-fan",
            ColorAccent = "#8b5cf6", // Purple
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Speed 3",
                    ProtocolName = "Princeton",
                    FrequencyMHz = 433.92,
                    PayloadCode = speed3Sig.Code,
                    TimingsUs = speed3Sig.Timings,
                    RepeatCount = 10,
                    InterBurstGapMs = 25
                }
            }
        };

        var fanGroup = new VirtualRemoteGroup
        {
            Name = "Fan Speeds & Power",
            ColorAccent = "#38bdf8",
            Buttons = new List<VirtualRemoteButton> { btnOff, btnSpd1, btnSpd2, btnSpd3 }
        };

        var lightGroup = new VirtualRemoteGroup
        {
            Name = "Light & Automation",
            ColorAccent = "#facc15",
            Buttons = new List<VirtualRemoteButton> { btnLight, btnMacro }
        };

        remote.Groups.Add(fanGroup);
        remote.Groups.Add(lightGroup);
        return remote;
    }

    public VirtualRemote CreateKeyfobPreset()
    {
        var remote = new VirtualRemote
        {
            Name = "4-Button Vehicle Keyfob",
            DefaultFrequencyMHz = 315.0,
            DefaultTxPowerDb = 40.0
        };

        var lockSig = SignalGeneratorHelper.PrepareSignal("NiceFlo", "0xABC");
        var unlockSig = SignalGeneratorHelper.PrepareSignal("NiceFlo", "0xABD");
        var trunkSig = SignalGeneratorHelper.PrepareSignal("NiceFlo", "0xABE");
        var panicSig = SignalGeneratorHelper.PrepareSignal("NiceFlo", "0xABF");

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Lock",
            Icon = "bi-lock-fill",
            ColorAccent = "#38bdf8",
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Lock", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, PayloadCode = lockSig.Code, TimingsUs = lockSig.Timings, RepeatCount = 12, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Unlock",
            Icon = "bi-unlock-fill",
            ColorAccent = "#10b981",
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Unlock", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, PayloadCode = unlockSig.Code, TimingsUs = unlockSig.Timings, RepeatCount = 12, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Trunk",
            Icon = "bi-box-arrow-up",
            ColorAccent = "#f59e0b",
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Trunk", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, PayloadCode = trunkSig.Code, TimingsUs = trunkSig.Timings, RepeatCount = 15, InterBurstGapMs = 30 }
            }
        });

        remote.Buttons.Add(new VirtualRemoteButton
        {
            Label = "Panic",
            Icon = "bi-bell-fill",
            ColorAccent = "#ef4444",
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock { Label = "NiceFlo Panic", ProtocolName = "NiceFlo", FrequencyMHz = 315.0, PayloadCode = panicSig.Code, TimingsUs = panicSig.Timings, RepeatCount = 20, InterBurstGapMs = 25 }
            }
        });

        return remote;
    }

    public VirtualRemote CreateBlankRemote()
    {
        return new VirtualRemote
        {
            Name = "New Virtual Remote",
            DefaultFrequencyMHz = 433.92,
            DefaultTxPowerDb = 35.0,
            Buttons = new List<VirtualRemoteButton>(),
            Groups = new List<VirtualRemoteGroup>()
        };
    }
}
