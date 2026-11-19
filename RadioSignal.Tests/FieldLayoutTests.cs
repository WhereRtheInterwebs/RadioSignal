using System.Collections.Generic;
using System.Linq;
using RadioSignal.Capture;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>
/// Named field layouts: devices sharing one protocol's framing (same decoder match) with different fields in the bits,
/// e.g. a ceiling fan remote's 5-bit address + toggle + 6-bit button inside a generic 12-bit protocol.
/// </summary>
public class FieldLayoutTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PA_FieldLayout_" + Guid.NewGuid().ToString("N")[..8]);

    public FieldLayoutTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static readonly PacketFieldDefinition[] GenericFields =
    {
        new() { Name = "Code", BitOffset = 0, BitLength = 12, FieldType = PacketFieldType.Hex }
    };

    private static readonly PacketFieldLayout FanLayout = new()
    {
        Name = "Ceiling fan",
        Fields = new PacketFieldDefinition[]
        {
            new() { Name = "Address", BitOffset = 0, BitLength = 5, FieldType = PacketFieldType.UnsignedInt },
            new() { Name = "Toggle", BitOffset = 5, BitLength = 1, FieldType = PacketFieldType.Boolean, TrueLabel = "1", FalseLabel = "0" },
            new() { Name = "Button", BitOffset = 6, BitLength = 6, FieldType = PacketFieldType.UnsignedInt }
        }
    };

    private static ProtocolSignature MakeSignature(string name) => new()
    {
        Name = name,
        Category = "Test",
        FramingStyle = PhysicalFramingStyle.Pwm,
        TeShortUs = 320,
        TeLongUs = 960,
        SyncMinUs = 9000,
        SyncMaxUs = 12000,
        ValidBitLengths = new[] { 12 },
        Fields = GenericFields,
        FieldLayouts = new[] { FanLayout }
    };

    private static DecodedPacket MakePacket(string name, string binary) => new()
    {
        ProtocolName = name,
        Binary = binary,
        BitCount = binary.Length,
        Hex = "0x" + Convert.ToUInt64(binary, 2).ToString("X3")
    };

    [Fact]
    public void WithFieldLayout_SwapsFields_UnknownOrBlankKeepsDefault()
    {
        var sig = MakeSignature("Layout12");

        Assert.Same(sig, sig.WithFieldLayout(null));
        Assert.Same(sig, sig.WithFieldLayout("no such layout"));

        var fan = sig.WithFieldLayout("ceiling FAN"); // case-insensitive
        Assert.Equal(new[] { "Address", "Toggle", "Button" }, fan.Fields.Select(f => f.Name));
        Assert.Equal(sig.TeShortUs, fan.TeShortUs); // framing untouched
    }

    [Fact]
    public void Dissect_WithLayout_SplitsAddressToggleButton()
    {
        var sig = MakeSignature("Layout12");
        // 10110 | 0 | 110101 -> address 22, toggle 0, button 53
        var packet = MakePacket(sig.Name, "101100110101");

        var generic = PacketDissectorEngine.Dissect(packet, sig);
        var fan = PacketDissectorEngine.Dissect(packet, sig.WithFieldLayout("Ceiling fan"));

        Assert.Single(generic.Fields);
        Assert.Equal(22UL, fan.Fields.Single(f => f.Name == "Address").RawUnsignedValue);
        Assert.Equal(0UL, fan.Fields.Single(f => f.Name == "Toggle").RawUnsignedValue);
        Assert.Equal(53UL, fan.Fields.Single(f => f.Name == "Button").RawUnsignedValue);
    }

    [Fact]
    public void PackAndSynthesize_WithLayout_EditsOnlyThatField()
    {
        var sig = MakeSignature("Layout12").WithFieldLayout("Ceiling fan");
        var packet = MakePacket(sig.Name, "101100110101");
        var dissected = PacketDissectorEngine.Dissect(packet, sig);
        var values = dissected.Fields.ToDictionary(f => f.Name, f => f.EditableValue);

        values["Button"] = "7"; // 000111

        var (bin, _, _, _) = PacketDissectorEngine.PackAndSynthesize(sig, values, packet.Binary);
        Assert.Equal("10110" + "0" + "000111", bin);
    }

    [Fact]
    public void Studio_CreateLayout_KeepsProtocolDefaultFieldsSeparate()
    {
        var repo = new ProtocolRepository(_tempDir);
        string name = "LayoutTest " + Guid.NewGuid().ToString("N")[..6];
        repo.SaveProtocolVersion(MakeSignature(name) with { FieldLayouts = Array.Empty<PacketFieldLayout>() });

        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm(name, repo, force: true);
        Assert.Null(state.EditingLayout);
        Assert.Empty(state.FieldLayouts);

        Assert.Null(state.CreateFieldLayout("Ceiling fan"));
        Assert.Equal("Ceiling fan", state.EditingLayout);
        Assert.NotNull(state.CreateFieldLayout("ceiling fan")); // duplicate name rejected

        // Re-map the layout's fields in the form
        state.Fields.Clear();
        state.Fields.Add(new ProtocolStudioState.EditableFieldModel { Name = "Address", BitOffset = 0, BitLength = 5, FieldType = PacketFieldType.UnsignedInt });
        state.Fields.Add(new ProtocolStudioState.EditableFieldModel { Name = "Button", BitOffset = 6, BitLength = 6, FieldType = PacketFieldType.UnsignedInt });

        var candidate = state.BuildCandidateSignature();
        Assert.Equal(new[] { "Code" }, candidate.Fields.Select(f => f.Name)); // protocol default untouched
        Assert.Equal(new[] { "Address", "Button" }, candidate.FindFieldLayout("Ceiling fan")!.Fields.Select(f => f.Name));
        Assert.Equal(new[] { "Address", "Button" }, state.BuildPreviewSignature().Fields.Select(f => f.Name));

        // Back to the default and into the layout again: each keeps its own fields
        state.SwitchEditingLayout(null);
        Assert.Equal(new[] { "Code" }, state.Fields.Select(f => f.Name));
        state.SwitchEditingLayout("Ceiling fan");
        Assert.Equal(new[] { "Address", "Button" }, state.Fields.Select(f => f.Name));

        // Saving persists the layout with the protocol
        Assert.NotNull(state.SaveProtocol(repo, forceIgnoreFailures: true));
        var saved = repo.GetLatestSignature(name)!;
        Assert.Equal(new[] { "Code" }, saved.Fields.Select(f => f.Name));
        Assert.Equal(new[] { "Address", "Button" }, saved.FindFieldLayout("Ceiling fan")!.Fields.Select(f => f.Name));

        // and survives a reload from disk
        var reloaded = new ProtocolRepository(_tempDir).GetLatestSignature(name)!;
        Assert.NotNull(reloaded.FindFieldLayout("Ceiling fan"));
    }

    [Fact]
    public void Studio_NewLayoutStartsEmpty_DuplicateCopiesFields()
    {
        var repo = new ProtocolRepository(_tempDir);
        string name = "LayoutDup " + Guid.NewGuid().ToString("N")[..6];
        repo.SaveProtocolVersion(MakeSignature(name) with { FieldLayouts = Array.Empty<PacketFieldLayout>() });

        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm(name, repo, force: true);

        Assert.Null(state.CreateFieldLayout("Blank", copyCurrentFields: false));
        Assert.Empty(state.Fields);
        Assert.Empty(state.BuildCandidateSignature().FindFieldLayout("Blank")!.Fields);
        Assert.Equal(new[] { "Code" }, state.BuildCandidateSignature().Fields.Select(f => f.Name)); // default untouched

        state.SwitchEditingLayout(null);
        string copyName = state.SuggestDuplicateLayoutName();
        Assert.Equal(name + " copy", copyName);
        Assert.Null(state.CreateFieldLayout(copyName));
        Assert.Equal(new[] { "Code" }, state.Fields.Select(f => f.Name));
        Assert.Equal(copyName + " copy", state.SuggestDuplicateLayoutName()); // copying the copy
        state.SwitchEditingLayout(null);
        Assert.Equal(name + " copy 2", state.SuggestDuplicateLayoutName()); // first name taken
    }

    [Fact]
    public void Studio_UndoCreateLayout_RestoresDefault()
    {
        var repo = new ProtocolRepository(_tempDir);
        string name = "LayoutUndo " + Guid.NewGuid().ToString("N")[..6];
        repo.SaveProtocolVersion(MakeSignature(name) with { FieldLayouts = Array.Empty<PacketFieldLayout>() });

        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm(name, repo, force: true);
        state.CreateFieldLayout("Fan");
        state.Undo();

        Assert.Null(state.EditingLayout);
        Assert.Empty(state.FieldLayouts);
        Assert.Equal(new[] { "Code" }, state.Fields.Select(f => f.Name));
    }

    [Fact]
    public void Studio_SyncWithDissector_OpensCapturesLayout()
    {
        var repo = new ProtocolRepository(_tempDir);
        string name = "LayoutSync " + Guid.NewGuid().ToString("N")[..6];
        repo.SaveProtocolVersion(MakeSignature(name));

        var state = new ProtocolStudioState();
        state.SyncWithDissector(MakePacket(name, "101100110101"), repo, force: true, fieldLayout: "Ceiling fan");

        Assert.Equal("Ceiling fan", state.EditingLayout);
        Assert.Equal(new[] { "Address", "Toggle", "Button" }, state.Fields.Select(f => f.Name));
        Assert.False(state.IsDirty);
        Assert.Equal(new[] { "Code" }, state.BuildCandidateSignature().Fields.Select(f => f.Name));
    }

    [Fact]
    public void CaptureSidecar_FieldLayout_SetClearAndSurvivesSubResave()
    {
        string sub = CaptureManager.ExportFlipperSubFileFromAlternating(
            new[] { 9000, 320, 960, 320 }, 433.92, repeats: 1, customName: "fan_light.sub", directory: _tempDir);

        Assert.True(CaptureManager.SetFieldLayout(sub, "Ceiling fan"));
        var meta = CaptureManager.TryLoadMetadata(sub)!;
        Assert.Equal("Ceiling fan", meta.FieldLayout);
        Assert.Equal(0, meta.SampleRateMHz); // a minimal .sub sidecar, not a raw-capture one

        // Overwriting the .sub's generator sidecar keeps the tag
        CaptureManager.SaveSubMetadata(sub, 433.92, new TcGeneratorMetadata());
        Assert.Equal("Ceiling fan", CaptureManager.TryLoadMetadata(sub)!.FieldLayout);

        Assert.True(CaptureManager.SetFieldLayout(sub, null));
        Assert.Null(CaptureManager.TryLoadMetadata(sub)!.FieldLayout);

        Assert.False(CaptureManager.SetFieldLayout(Path.Combine(_tempDir, "missing.sub"), "x"));
    }
}
