using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RadioSignal.Models;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class ProtocolStudioPreviewTests
{
    [Fact]
    public void UndoRedo_PushesAndRestoresStateSnapshots()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_UndoTest_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        Assert.False(state.CanUndo);
        Assert.False(state.CanRedo);

        double originalTeShort = state.TeShortUs;

        // Step 1: Record snapshot and mutate TeShortUs
        state.RecordSnapshot();
        state.TeShortUs = 3333;

        Assert.True(state.CanUndo);
        Assert.False(state.CanRedo);
        Assert.Equal(3333, state.TeShortUs);

        // Undo should restore original TeShortUs
        state.Undo();
        Assert.Equal(originalTeShort, state.TeShortUs);
        Assert.True(state.CanRedo);

        // Redo should re-apply 3333
        state.Redo();
        Assert.Equal(3333, state.TeShortUs);
        Assert.True(state.CanUndo);
        Assert.False(state.CanRedo);

        // Step 2: AddNewField records its own snapshot
        int countBeforeAdd = state.Fields.Count;
        state.AddNewField();
        Assert.Equal(countBeforeAdd + 1, state.Fields.Count);

        // Undo restores count
        state.Undo();
        Assert.Equal(countBeforeAdd, state.Fields.Count);
        Assert.True(state.CanRedo);

        // Redo restores added field
        state.Redo();
        Assert.Equal(countBeforeAdd + 1, state.Fields.Count);
    }

    [Fact]
    public void UndoRedo_FieldEdit_RestoresPreviousValues()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_FieldUndo_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);
        Assert.NotEmpty(state.Fields);

        var firstField = state.Fields[0];
        string? originalFormula = firstField.CustomFormula;

        // Before edit, record debounced snapshot
        state.RecordSnapshot(debounce: true);
        firstField.CustomFormula = "x+29.5";

        Assert.True(state.CanUndo);
        Assert.False(state.CanRedo);
        Assert.Equal("x+29.5", state.Fields[0].CustomFormula);

        // Undo
        state.Undo();
        Assert.Equal(originalFormula, state.Fields[0].CustomFormula);
        Assert.True(state.CanRedo);

        // Redo
        state.Redo();
        Assert.Equal("x+29.5", state.Fields[0].CustomFormula);
    }

    [Fact]
    public void UndoAllTheWay_RemovesUnsavedStatus()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_UndoDirty_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        Assert.False(state.IsDirty);
        Assert.False(state.CanUndo);

        string originalCategory = state.Category;
        double originalTeShort = state.TeShortUs;

        // First edit
        state.RecordSnapshot();
        state.TeShortUs = 999;
        state.IsDirty = true;

        // Second edit
        state.RecordSnapshot();
        state.Category = "Custom Category";
        state.IsDirty = true;

        Assert.True(state.IsDirty);
        Assert.True(state.CanUndo);

        // Undo 1 step (still dirty because first edit remains)
        state.Undo();
        Assert.True(state.IsDirty);
        Assert.True(state.CanUndo);
        Assert.Equal(originalCategory, state.Category);
        Assert.Equal(999, state.TeShortUs);

        // Undo all the way back to initial clean state
        state.Undo();
        Assert.False(state.CanUndo);
        Assert.False(state.IsDirty);
        Assert.Equal(originalTeShort, state.TeShortUs);

        // Redo re-introduces unsaved edit
        state.Redo();
        Assert.True(state.IsDirty);
        Assert.Equal(999, state.TeShortUs);

        // Undo all the way again clears dirty
        state.Undo();
        Assert.False(state.IsDirty);
    }

    [Fact]
    public async Task ApplyDraftPreview_DissectsPacketWithoutForcingSlicerBOpen()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_PreviewTest_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();

        // Load slicer demo packet into Slicer A
        string msg = await svc.LaunchSlicerDemoAsync();
        Assert.Contains("Loaded", msg);
        Assert.NotNull(svc.ActiveTopPacket);
        Assert.NotNull(svc.TopFrame);
        var originalTopFrame = svc.TopFrame;

        // Build candidate draft signature
        var draftSig = new ProtocolSignature
        {
            Name = "Candidate 606TX",
            TeShortUs = 500,
            TeLongUs = 2000,
            SyncMinUs = 8000,
            SyncMaxUs = 10000,
            ValidBitLengths = new[] { 32 },
            HasPilotPulseAfterSync = false,
            LongHighIsOne = true,
            FramingStyle = PhysicalFramingStyle.Ppm,
            Fields = new[]
            {
                new PacketFieldDefinition
                {
                    Name = "DraftSensorId",
                    BitOffset = 0,
                    BitLength = 8,
                    FieldType = PacketFieldType.Hex,
                    ColorHex = "#38bdf8"
                },
                new PacketFieldDefinition
                {
                    Name = "DraftTemperature",
                    BitOffset = 8,
                    BitLength = 16,
                    FieldType = PacketFieldType.UnsignedInt,
                    Scale = 0.1,
                    Unit = "°C",
                    ColorHex = "#4ade80"
                }
            }
        };

        // Apply draft preview
        svc.ApplyDraftPreview(draftSig);

        // Verify draft preview is active without forcing Slicer B open
        Assert.True(svc.IsDraftPreviewActive);
        Assert.False(svc.ShowSlicerB);
        Assert.NotNull(svc.ActiveDraftDissection);

        // Slicer A keeps its capture, decoded with the draft only (which doesn't match it)
        Assert.Equal(originalTopFrame.SourceLabel, svc.TopFrame!.SourceLabel);
        Assert.Equal(originalTopFrame.Slicer.Pulses, svc.TopFrame.Slicer.Pulses);
        Assert.Empty(svc.TopFrame.Analysis.DecodedPackets);

        // Dissector reads candidate draft schema
        var effective = svc.GetEffectiveDissection();
        Assert.NotNull(effective);
        Assert.Equal("Candidate 606TX", effective.ProtocolName);
        Assert.Contains(effective.Fields, f => f.Name == "DraftSensorId");
        Assert.Contains(effective.Fields, f => f.Name == "DraftTemperature");
    }

    [Fact]
    public async Task ClearDraftPreview_RestoresPreviousState()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_ClearPreviewTest_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();
        await svc.LaunchDissectorDemoAsync();

        var baselineDissection = svc.ActiveDissection;
        Assert.NotNull(baselineDissection);

        var draftSig = new ProtocolSignature(
            Name: "Draft Testing",
            TeShortUs: 400,
            TeLongUs: 1200,
            SyncMinUs: 8000,
            SyncMaxUs: 10000,
            ValidBitLengths: new[] { 32 },
            HasPilotPulseAfterSync: false,
            LongHighIsOne: true);

        svc.ApplyDraftPreview(draftSig);
        Assert.True(svc.IsDraftPreviewActive);

        // Clear draft preview
        svc.ClearDraftPreview();

        Assert.False(svc.IsDraftPreviewActive);
        Assert.False(svc.IsBottomSlicerDraftPreview);
        Assert.Null(svc.ActiveDraftDissection);
        Assert.Same(baselineDissection, svc.GetEffectiveDissection());
    }

    [Fact]
    public void DraftDissection_EvaluatesFormulasAndChecksum()
    {
        var state = new ProtocolStudioState();
        state.Name = "Custom Weather Sensor";
        state.Fields.Clear();
        state.Fields.Add(new ProtocolStudioState.EditableFieldModel
        {
            Name = "RawTemp",
            BitOffset = 0,
            BitLength = 12,
            FieldType = PacketFieldType.UnsignedInt,
            CustomFormula = "(x - 500) * 0.1",
            Unit = "°C",
            ColorHex = "#38bdf8"
        });

        var candidate = state.BuildCandidateSignature();
        Assert.Equal("Custom Weather Sensor", candidate.Name);
        Assert.Single(candidate.Fields);
        Assert.Equal("(x - 500) * 0.1", candidate.Fields[0].CustomFormula);

        // Test Dissector engine on synthetic packet
        // Raw bits 0010 0101 1000 = 600 decimal. Formula (600 - 500) * 0.1 = 10.0
        var pkt = new DecodedPacket
        {
            ProtocolName = "Custom Weather Sensor",
            Binary = "0010010110000000",
            Hex = "0x2580",
            BitCount = 16
        };

        var dissection = PacketDissectorEngine.Dissect(pkt, candidate);
        Assert.NotNull(dissection);
        Assert.Single(dissection.Fields);
        var fld = dissection.Fields[0];
        Assert.Equal("RawTemp", fld.Name);
        Assert.Contains("10.0", fld.FormattedValue);
        Assert.Contains("°C", fld.FormattedValue);
    }

    [Fact]
    public void DraftDissection_EvaluatesCustomFormula_WithDecimalAddition()
    {
        var state = new ProtocolStudioState();
        state.Name = "Custom Formula Sensor";
        state.Fields.Clear();
        state.Fields.Add(new ProtocolStudioState.EditableFieldModel
        {
            Name = "Pressure",
            BitOffset = 0,
            BitLength = 8,
            FieldType = PacketFieldType.UnsignedInt,
            CustomFormula = "x+29.5",
            Unit = "kPa",
            ColorHex = "#38bdf8"
        });

        var candidate = state.BuildCandidateSignature();
        // Raw byte 0x14 = 20 decimal. Formula 20 + 29.5 = 49.5
        var pkt = new DecodedPacket
        {
            ProtocolName = "Custom Formula Sensor",
            Binary = "00010100",
            Hex = "0x14",
            BitCount = 8
        };

        var dissection = PacketDissectorEngine.Dissect(pkt, candidate);
        Assert.NotNull(dissection);
        Assert.Single(dissection.Fields);
        var fld = dissection.Fields[0];
        Assert.Equal("Pressure", fld.Name);
        Assert.Contains("49.5", fld.FormattedValue);
        Assert.Contains("kPa", fld.FormattedValue);
    }

    [Fact]
    public void EnsureInitialized_WithoutPacket_DefaultsToCreateNewProtocol()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_InitTest_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();

        // Launch studio without a packet
        state.EnsureInitialized(repo, preferredProtocol: null, activePacket: null);

        Assert.Equal("__new__", state.SelectedProtocolKey);
        Assert.Equal("Custom Sensor", state.Name);
        Assert.Empty(state.Fields);
    }

    [Fact]
    public void SyncWithDissector_WithKnownPacket_SelectsMatchingProtocol()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_SyncKnown_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();

        var pkt = new DecodedPacket
        {
            ProtocolName = "AcuRite 606TX",
            Binary = "001001011000",
            Hex = "0x258"
        };

        state.SyncWithDissector(pkt, repo);

        Assert.Equal("AcuRite 606TX", state.SelectedProtocolKey);
        Assert.Equal("AcuRite 606TX", state.Name);
        Assert.NotEmpty(state.Fields);
        Assert.False(state.IsDirty);
    }

    [Fact]
    public void SyncWithDissector_WithUnknownPacket_SelectsCreateNewProtocol_AndSeedsTimings()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_SyncUnknown_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();

        var pkt = new DecodedPacket
        {
            ProtocolName = "Unmatched (Blind Pulse)",
            Binary = "101010101010",
            Hex = "0xAAA",
            BitCount = 12,
            MeasuredTeShortUs = 280,
            MeasuredTeLongUs = 840,
            MeasuredSyncUs = 6000
        };

        state.SyncWithDissector(pkt, repo);

        Assert.Equal("__new__", state.SelectedProtocolKey);
        Assert.Equal(280, state.TeShortUs);
        Assert.Equal(840, state.TeLongUs);
        Assert.Equal("12", state.ValidBitLengthsText);
    }

    [Fact]
    public void SyncWithDissector_WhenDirty_PreservesUnsavedEdits()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_SyncDirty_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        // User makes edits in Protocol Studio
        state.Name = "My Draft In Progress";
        state.IsDirty = true;

        var pkt = new DecodedPacket
        {
            ProtocolName = "AcuRite 606TX",
            Binary = "11001100",
            Hex = "0xCC"
        };

        // Without force, dirty edits should be preserved
        state.SyncWithDissector(pkt, repo, force: false);
        Assert.Equal("My Draft In Progress", state.Name);
        Assert.True(state.IsDirty);

        // With force, sync overwrites
        state.SyncWithDissector(pkt, repo, force: true);
        Assert.Equal("AcuRite 606TX", state.Name);
        Assert.False(state.IsDirty);
    }

    [Fact]
    public async Task ApplyDraftPreview_WhenSlicerBHasCapture_PreservesSlicerBCaptureAndOperatesOnIt()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_SlicerBPreserve_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();

        // Launch Slicer demo into A
        await svc.LaunchSlicerDemoAsync();
        Assert.NotNull(svc.TopFrame);

        // Turn on Slicer B with a distinct capture
        var sigB = svc.AvailableSignals.FirstOrDefault() ?? new RadioSignalUI.Models.DragTransferPayload
        {
            ItemType = RadioSignalUI.Models.DragItemType.LibrarySignal,
            Title = "Capture B",
            SourceFileName = "capture_b.sub",
            FilePath = "C:\\test\\capture_b.sub",
            TimingsUs = new[] { 400, 400, 1200, 400 }
        };
        await svc.InspectSignalInSlicerBAsync(sigB);

        var originalBottomFrame = svc.BottomFrame;
        var originalSlicerBSigId = svc.ActiveSlicerBSignalId;
        Assert.NotNull(originalBottomFrame);
        Assert.NotNull(originalSlicerBSigId);

        // Apply draft preview
        var draftSig = new ProtocolSignature
        {
            Name = "Draft Preview Protocol",
            TeShortUs = 400,
            TeLongUs = 1200,
            SyncMinUs = 5000,
            SyncMaxUs = 8000,
            ValidBitLengths = new[] { 16 },
            Fields = new[]
            {
                new PacketFieldDefinition
                {
                    Name = "SampleField",
                    BitOffset = 0,
                    BitLength = 8,
                    FieldType = PacketFieldType.Hex,
                    ColorHex = "#f59e0b"
                }
            }
        };

        svc.ApplyDraftPreview(draftSig);

        // Verify draft preview operates on Slicer B capture and does NOT overwrite BottomFrame
        Assert.True(svc.IsDraftPreviewActive);
        Assert.Equal(originalBottomFrame.SourceLabel, svc.BottomFrame!.SourceLabel);
        Assert.Equal(originalBottomFrame.Slicer.Pulses, svc.BottomFrame.Slicer.Pulses);
        Assert.Equal(originalSlicerBSigId, svc.ActiveSlicerBSignalId);
        Assert.NotNull(svc.ActiveDraftDissection);
        Assert.Equal("Draft Preview Protocol", svc.ActiveDraftDissection.ProtocolName);
    }

    [Fact]
    public async Task EnsureSlicerBActiveForCurrentCaptureAsync_WhenSlicerBInactive_ActivatesSlicerBForCurrentCapture()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_EnsureSlicerB_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();

        // Launch dissector demo
        await svc.LaunchDissectorDemoAsync();
        Assert.True(svc.ShowDissector);
        Assert.NotNull(svc.ActiveDissectorSignalId);

        // Initially Slicer B is closed
        svc.CloseSlicerB();
        Assert.False(svc.ShowSlicerB);
        Assert.Null(svc.ActiveSlicerBSignalId);

        // Act
        await svc.EnsureSlicerBActiveForCurrentCaptureAsync();

        // Assert: Slicer B is now turned on with the current capture
        Assert.True(svc.ShowSlicerB);
        Assert.NotNull(svc.ActiveSlicerBSignalId);
        Assert.Equal(svc.ActiveDissectorSignalId, svc.ActiveSlicerBSignalId);
    }

    [Fact]
    public async Task CloseDissector_ClearsTopPacketAndResetsDissectorState()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_CloseDissector_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();

        await svc.LaunchDissectorDemoAsync();
        Assert.True(svc.ShowDissector);
        Assert.NotNull(svc.ActiveTopPacket);
        Assert.NotNull(svc.ActiveDissection);
        Assert.NotNull(svc.ActiveDissectorSignalId);

        // Toggle draft preview on
        var draftSig = new ProtocolSignature
        {
            Name = "Draft Protocol",
            TeShortUs = 500,
            TeLongUs = 1500,
            ValidBitLengths = new[] { 32 }
        };
        svc.ApplyDraftPreview(draftSig);
        Assert.True(svc.IsDraftPreviewActive);
        Assert.NotNull(svc.ActiveDraftDissection);

        // Act: Close Dissector
        svc.CloseDissector();

        // Assert: All dissector and draft preview state is reset
        Assert.False(svc.ShowDissector);
        Assert.Null(svc.ActiveTopPacket);
        Assert.Null(svc.ActiveDissection);
        Assert.Null(svc.ActiveDraftDissection);
        Assert.Null(svc.ActiveDissectorSignalId);
        Assert.False(svc.IsDraftPreviewActive);
        Assert.Empty(svc.FieldEditValues);
    }

    [Theory]
    [InlineData("Princeton", "Princeton (PT2262)", true)]
    [InlineData("Princeton (PT2262)", "Princeton", true)]
    [InlineData("NiceFlo", "Nice FLO (12b/24b)", true)]
    [InlineData("CAME", "CAME (12b) [OOK]", true)]
    [InlineData("EV1527", "EV1527 (24b) [OOK]", true)]
    [InlineData("Acurite606", "AcuRite 606TX", true)]
    [InlineData("AcuRite 606TX", "Acurite606", true)]
    [InlineData("FSK_Manchester", "2-FSK Manchester", true)]
    [InlineData("FSK_NRZ", "2-FSK NRZ", true)]
    [InlineData("FSK_CAME", "2-FSK CAME", true)]
    [InlineData("AcuRite 606TX", "AcuRite 606TX (22.4°C)", true)]
    [InlineData("AcuRite 606TX", "Unmatched (AcuRite 606TX)", true)]
    [InlineData("AcuRite 606TX", "Unmatched (AcuRite 606TX (11.9°C))", true)]
    [InlineData("AcuRite 606TX", "Nice FLO (12b/24b)", false)]
    [InlineData("Princeton", "CAME (12b) [OOK]", false)]
    [InlineData("EV1527", "AcuRite 606TX", false)]
    public void AreProtocolsMatching_MatchesVariationsCorrectly(string protoA, string protoB, bool expectedMatch)
    {
        bool actual = ProtocolStudioState.AreProtocolsMatching(protoA, protoB);
        Assert.Equal(expectedMatch, actual);
    }

    [Fact]
    public void SyncWithDissector_PreservesDraftEditsWhenIsDirtyIsTrue()
    {
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_SyncTest_" + Guid.NewGuid().ToString("N")[..8]));
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo, force: true);

        // Edit a field formula
        state.RecordSnapshot();
        state.Fields[0].CustomFormula = "x + 29.5";
        state.IsDirty = true;

        // Create a different packet of AcuRite
        var nextPacket = new DecodedPacket
        {
            Id = Guid.NewGuid(),
            ProtocolName = "AcuRite 606TX",
            Binary = "001111101000001011010100",
            Hex = "0x3E82D4",
            BitCount = 24
        };

        // Act: Sync with next packet when dirty
        state.SyncWithDissector(nextPacket, repo, force: false);

        // Assert: Unsaved edits were NOT wiped out
        Assert.True(state.IsDirty);
        Assert.Equal("x + 29.5", state.Fields[0].CustomFormula);
    }

    [Fact]
    public async Task ProbeSignalPacketAsync_ResolvesPacketWithoutAlteringAnalyzerState()
    {
        var history = new PacketHistoryManager();
        var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_ProbeTest_" + Guid.NewGuid().ToString("N")[..8]));
        var svc = new PacketAnalyzerService(history, repo);
        await svc.LoadAvailableSignalsAsync();

        var acuriteWarm = svc.AvailableSignals.FirstOrDefault(s => s.Title.Contains("22.4°C"));
        Assert.NotNull(acuriteWarm);

        // Act: Probe packet
        var (frame, rawBytes, pkt) = await svc.ProbeSignalPacketAsync(acuriteWarm);

        // Assert: Correct packet resolved, matches AcuRite protocol, but analyzer state remains clean
        Assert.NotNull(pkt);
        Assert.True(ProtocolStudioState.AreProtocolsMatching("AcuRite 606TX", pkt.ProtocolName));
        Assert.Null(svc.ActiveTopPacket);
        Assert.False(svc.ShowDissector);
    }

    [Fact]
    public void Repository_LoadsLatestVersionFromHistoryOnStartup()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "PA_LatestVerTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string historyDir = Path.Combine(tempDir, "History", "acurite_version_test");
        Directory.CreateDirectory(historyDir);

        // Seed v1 and v4 snapshots in history
        var v1Sig = new ProtocolSignature
        {
            Name = "AcuRite Version Test",
            Version = 1,
            Category = "Weather",
            TeShortUs = 2000,
            TeLongUs = 4000,
            ValidBitLengths = new[] { 32 }
        };
        var v4Sig = new ProtocolSignature
        {
            Name = "AcuRite Version Test",
            Version = 4,
            Category = "Weather",
            TeShortUs = 1770,
            TeLongUs = 3850,
            ValidBitLengths = new[] { 32 }
        };

        var snap1 = new ProtocolVersionSnapshot
        {
            ProtocolSlug = "acurite_version_test",
            Version = 1,
            SavedAtUtc = DateTime.UtcNow.AddMinutes(-10),
            AuthorNote = "Initial v1",
            Signature = v1Sig
        };
        var snap4 = new ProtocolVersionSnapshot
        {
            ProtocolSlug = "acurite_version_test",
            Version = 4,
            SavedAtUtc = DateTime.UtcNow,
            AuthorNote = "Updated v4",
            Signature = v4Sig
        };

        File.WriteAllText(Path.Combine(historyDir, "v1.json"), System.Text.Json.JsonSerializer.Serialize(snap1));
        File.WriteAllText(Path.Combine(historyDir, "v4.json"), System.Text.Json.JsonSerializer.Serialize(snap4));

        try
        {
            // Act: Construct repository (simulating app startup)
            var repo = new ProtocolRepository(tempDir);

            // Assert: Latest version (v4) is retrieved and active in engine
            var latest = repo.GetLatestSignature("AcuRite Version Test");
            Assert.NotNull(latest);
            Assert.Equal(4, latest.Version);
            Assert.Equal(1770, latest.TeShortUs);

            // Act: Load into ProtocolStudioState
            var state = new ProtocolStudioState();
            state.LoadProtocolIntoForm("AcuRite Version Test", repo);

            // Assert: Protocol Studio displays version 4
            Assert.Equal(4, state.Version);
            Assert.Equal(1770, state.TeShortUs);
        }
        finally
        {
            RadioSignal.Protocols.ProtocolDecoderEngine.RemoveSignature("AcuRite Version Test");
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
