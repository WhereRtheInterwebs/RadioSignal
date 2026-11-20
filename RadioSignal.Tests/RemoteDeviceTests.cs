using System.Collections.Generic;
using System.Linq;
using RadioSignal.Protocols;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Telecommand devices: buttons synthesized from a protocol's fields (device shared fields + per-button overrides)
/// instead of a saved .sub per button.
/// </summary>
public class RemoteDeviceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "TC_Device_" + Guid.NewGuid().ToString("N")[..8]);

    public RemoteDeviceTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static readonly PacketFieldLayout FanLayout = new()
    {
        Name = "Ceiling fan",
        Fields = new PacketFieldDefinition[]
        {
            new() { Name = "Address", BitOffset = 0, BitLength = 5, FieldType = PacketFieldType.UnsignedInt },
            new() { Name = "Toggle", BitOffset = 5, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "1", FalseLabel = "0" },
            new()
            {
                Name = "Button", BitOffset = 6, BitLength = 6, FieldType = PacketFieldType.Enum,
                EnumMap = new Dictionary<string, string> { ["1"] = "Light", ["2"] = "Speed 1", ["53"] = "Off" }
            }
        }
    };

    // Same 12 bits, fields moved: what a protocol fix in Protocol Studio looks like
    private static readonly PacketFieldLayout FanLayoutMoved = FanLayout with
    {
        Fields = new PacketFieldDefinition[]
        {
            FanLayout.Fields[2] with { BitOffset = 0 },
            FanLayout.Fields[1] with { BitOffset = 6 },
            FanLayout.Fields[0] with { BitOffset = 7 }
        }
    };

    private static ProtocolSignature MakeSignature(params PacketFieldLayout[] layouts) => new()
    {
        Name = "DeviceTest12",
        Category = "Test",
        FramingStyle = PhysicalFramingStyle.Pwm,
        TeShortUs = 320,
        TeLongUs = 960,
        SyncMinUs = 9000,
        SyncMaxUs = 12000,
        ValidBitLengths = new[] { 12 },
        Fields = new PacketFieldDefinition[] { new() { Name = "Code", BitOffset = 0, BitLength = 12, FieldType = PacketFieldType.Hex } },
        FieldLayouts = layouts
    };

    private static RemoteDevice MakeDevice() => new()
    {
        Name = "Bedroom fan",
        PresetId = "DeviceTest12",
        FieldLayout = "Ceiling fan",
        BaseCodeHex = "0x000",
        BitLength = 12,
        ButtonField = "Button",
        SharedFields = new(StringComparer.OrdinalIgnoreCase) { ["Address"] = "22", ["Toggle"] = "0", ["Button"] = "Off" }
    };

    [Fact]
    public void ResolveBits_SharedFieldsThenOverrides()
    {
        var sig = MakeSignature(FanLayout);

        var shared = DeviceSignalResolver.ResolveBits(MakeDevice(), null, sig);
        Assert.True(shared.Success, shared.Error);
        Assert.Equal("10110" + "0" + "110101", shared.Bits); // address 22, toggle 0, button Off (53)

        var light = DeviceSignalResolver.ResolveBits(MakeDevice(), new Dictionary<string, string> { ["button"] = "Light" }, sig);
        Assert.True(light.Success, light.Error);
        Assert.Equal("10110" + "0" + "000001", light.Bits); // only the button bits change
    }

    [Fact]
    public void ResolveBits_ProtocolLayoutChange_MovesFieldValues()
    {
        // The device stores field values, so a layout fix re-packs them in their new places
        var moved = DeviceSignalResolver.ResolveBits(MakeDevice(), new Dictionary<string, string> { ["Button"] = "Speed 1" }, MakeSignature(FanLayoutMoved));
        Assert.True(moved.Success, moved.Error);
        Assert.Equal("000010" + "0" + "10110", moved.Bits);
    }

    [Fact]
    public void ResolveBits_MissingLayout_IsAnError()
    {
        var result = DeviceSignalResolver.ResolveBits(MakeDevice(), null, MakeSignature());
        Assert.False(result.Success);
        Assert.Contains("Ceiling fan", result.Error);
    }

    [Fact]
    public void ResolveBits_UnknownField_IsAnError()
    {
        var result = DeviceSignalResolver.ResolveBits(MakeDevice(), new Dictionary<string, string> { ["Speed"] = "3" }, MakeSignature(FanLayout));
        Assert.False(result.Success);
        Assert.Contains("Speed", result.Error);
    }

    [Fact]
    public void ResolveBits_UnknownEnumLabel_IsAnError_NumberIsAllowed()
    {
        var sig = MakeSignature(FanLayout);

        var bad = DeviceSignalResolver.ResolveBits(MakeDevice(), new Dictionary<string, string> { ["Button"] = "Turbo" }, sig);
        Assert.False(bad.Success);
        Assert.Contains("Turbo", bad.Error);

        var raw = DeviceSignalResolver.ResolveBits(MakeDevice(), new Dictionary<string, string> { ["Button"] = "7" }, sig);
        Assert.True(raw.Success, raw.Error);
        Assert.EndsWith("000111", raw.Bits);
    }

    [Fact]
    public void ResolveBits_NullSignature_IsAnError()
    {
        var result = DeviceSignalResolver.ResolveBits(MakeDevice(), null, null);
        Assert.False(result.Success);
    }

    [Fact]
    public void ResolveBits_KeepsBaseBitsNoFieldCovers()
    {
        var partial = FanLayout with { Fields = FanLayout.Fields.Where(f => f.Name != "Toggle").ToArray() };
        var device = MakeDevice();
        device.SharedFields.Remove("Toggle");
        device.BaseCodeHex = "0x040"; // bit 5 (toggle, MSB-first) set: 0000 0100 0000

        var result = DeviceSignalResolver.ResolveBits(device, null, MakeSignature(partial));
        Assert.True(result.Success, result.Error);
        Assert.Equal("10110" + "1" + "110101", result.Bits);
    }

    [Fact]
    public void GuessButtonField_PrefersButtonNamedField_ElseLastDataField()
    {
        Assert.Equal("Button", DeviceSignalResolver.GuessButtonField(FanLayout.Fields));
        var noHint = new PacketFieldDefinition[]
        {
            new() { Name = "Address", BitOffset = 0, BitLength = 8 },
            new() { Name = "Data", BitOffset = 8, BitLength = 8 },
            new() { Name = "CRC", BitOffset = 16, BitLength = 8, FieldType = PacketFieldType.Checksum }
        };
        Assert.Equal("Data", DeviceSignalResolver.GuessButtonField(noHint));
    }

    [Fact]
    public void DeviceFile_SaveLoadRoundTrip_FieldNamesCaseInsensitive()
    {
        var device = MakeDevice();
        string path = DeviceFileManager.Save(device, _tempDir);

        Assert.EndsWith("Bedroom fan.device", path);
        Assert.Equal(path, DeviceFileManager.ResolvePath("Bedroom fan.device", _tempDir));

        var loaded = DeviceFileManager.Load(path)!;
        Assert.Equal("Ceiling fan", loaded.FieldLayout);
        Assert.Equal("Button", loaded.ButtonField);
        Assert.Equal("22", loaded.SharedFields["address"]);
        Assert.Single(DeviceFileManager.ListDevices(_tempDir));
    }

    [Fact]
    public void TryRename_MovesFileAndRenamesDevice_RefusesTakenName()
    {
        string path = DeviceFileManager.Save(MakeDevice(), _tempDir);
        DeviceFileManager.Save(new RemoteDevice { Name = "Taken", PresetId = "DeviceTest12" }, _tempDir);

        Assert.False(DeviceFileManager.TryRename(path, "Taken", out _, out string takenError));
        Assert.Contains("already exists", takenError);
        Assert.False(DeviceFileManager.TryRename(path, "  ", out _, out _));

        Assert.True(DeviceFileManager.TryRename(path, "Upstairs fan.device", out string newPath, out string error), error);
        Assert.False(File.Exists(path));
        Assert.EndsWith("Upstairs fan.device", newPath);
        var renamed = DeviceFileManager.Load(newPath)!;
        Assert.Equal("Upstairs fan", renamed.Name);
        Assert.Equal("22", renamed.SharedFields["Address"]); // contents kept
    }

    [Fact]
    public void Rename_RetargetsDeviceStepsInSavedRemotes_AndTheirLabels()
    {
        string remoteDir = Path.Combine(_tempDir, "Remotes");
        Directory.CreateDirectory(remoteDir);
        var remote = new VirtualRemote
        {
            Name = "Upstairs",
            Buttons =
            {
                new VirtualRemoteButton
                {
                    Label = "Light",
                    Actions =
                    {
                        new RemoteActionBlock { Label = "Bedroom fan: Light", DeviceFile = "Bedroom fan.device" },
                        new RemoteActionBlock { Label = "Bedroom fan.device", SourceFilePath = "Bedroom fan.device.sub" }
                    }
                }
            }
        };
        string remotePath = RemoteFileManager.SaveRemote(remote, directory: remoteDir);

        string devicePath = Path.Combine(_tempDir, "Bedroom fan.device");
        Assert.Single(CaptureReferenceService.FindRemotesReferencing(devicePath, remoteDir));
        Assert.Equal(1, CaptureReferenceService.UpdateReferencesOnRename(devicePath, Path.Combine(_tempDir, "Upstairs fan.device"), remoteDir));

        var actions = RemoteFileManager.LoadRemote(remotePath)!.Buttons[0].Actions;
        Assert.Equal("Upstairs fan.device", actions[0].DeviceFile);
        Assert.Equal("Upstairs fan: Light", actions[0].Label);
        Assert.Equal("Bedroom fan.device.sub", actions[1].SourceFilePath); // a capture with a similar name is left alone
    }

    [Fact]
    public void GetButtonValues_OnePerButtonEnumValue_InEnumOrder()
    {
        var (buttons, error) = DeviceSignalResolver.GetButtonValues(MakeDevice(), MakeSignature(FanLayout));
        Assert.Null(error);
        Assert.Equal(new[] { "Light", "Speed 1", "Off" }, buttons.Select(b => b.Label));
        Assert.Equal(new[] { "1", "2", "53" }, buttons.Select(b => b.Key));
        Assert.Equal(new[] { "Light", "Speed 1", "Off" }, buttons.Select(b => b.OverrideValue)); // labels, as the inspector edits them
    }

    [Fact]
    public void GetButtonValues_OnlyTheTaggedButtonEnum_NotOtherEnums()
    {
        // Two enums in the layout: only the one tagged as the button field makes buttons
        var twoEnums = FanLayout with
        {
            Fields = FanLayout.Fields
                .Select(f => f.Name == "Address"
                    ? f with { FieldType = PacketFieldType.Enum, EnumMap = new Dictionary<string, string> { ["22"] = "Bedroom", ["5"] = "Hall" } }
                    : f)
                .ToArray()
        };
        var (buttons, error) = DeviceSignalResolver.GetButtonValues(MakeDevice(), MakeSignature(twoEnums));
        Assert.Null(error);
        Assert.Equal(new[] { "Light", "Speed 1", "Off" }, buttons.Select(b => b.Label));
    }

    [Fact]
    public void GetButtonValues_ButtonFieldNotANamedEnum_IsAnError()
    {
        var device = MakeDevice();
        device.ButtonField = "Address"; // unsigned int: no values to list
        var (buttons, error) = DeviceSignalResolver.GetButtonValues(device, MakeSignature(FanLayout));
        Assert.Empty(buttons);
        Assert.Contains("Address", error);

        device.ButtonField = null;
        Assert.NotNull(DeviceSignalResolver.GetButtonValues(device, MakeSignature(FanLayout)).Error);

        Assert.NotNull(DeviceSignalResolver.GetButtonValues(MakeDevice(), MakeSignature()).Error); // layout missing
    }

    [Fact]
    public void GetButtonValues_SharedLabel_UsesRawKeys()
    {
        var dup = FanLayout with
        {
            Fields = FanLayout.Fields
                .Select(f => f.Name == "Button" ? f with { EnumMap = new Dictionary<string, string> { ["1"] = "Light", ["9"] = "Light", ["2"] = "Off" } } : f)
                .ToArray()
        };
        var (buttons, _) = DeviceSignalResolver.GetButtonValues(MakeDevice(), MakeSignature(dup));
        Assert.Equal(new[] { "1", "9", "Off" }, buttons.Select(b => b.OverrideValue));
    }

    [Fact]
    public void BuildDeviceButtons_OneDeviceStepEach_LaidOutInColumns()
    {
        var (values, _) = DeviceSignalResolver.GetButtonValues(MakeDevice(), MakeSignature(FanLayout));
        var buttons = TelecommandStudioService.BuildDeviceButtons(MakeDevice(), "Bedroom fan.device", values, columns: 2);

        Assert.Equal(3, buttons.Count);
        Assert.Equal(new[] { (1, 1), (2, 1), (1, 2) }, buttons.Select(b => (b.GridX, b.GridY)));
        Assert.All(buttons, b =>
        {
            var step = Assert.Single(b.Actions);
            Assert.Equal("Bedroom fan.device", step.DeviceFile);
            Assert.Equal(b.Label, step.FieldOverrides!["button"]);
            Assert.Single(step.FieldOverrides);
        });
    }

    [Fact]
    public void ResolveDeviceAction_MissingDeviceFile_MarksStepMissing()
    {
        var action = new RemoteActionBlock { DeviceFile = "no such device " + Guid.NewGuid().ToString("N") + ".device" };
        Assert.False(TelecommandStudioService.ResolveDeviceAction(action));
        Assert.True(action.IsMissingFile);
        Assert.NotNull(action.SynthesisError);
        Assert.Empty(action.TimingsUs);
    }
}
