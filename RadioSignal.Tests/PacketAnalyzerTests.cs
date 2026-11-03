using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadioSignal.Dsp;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests
{
    public class PacketAnalyzerTests
    {
        [Fact]
        public void AcuRite606TX_DissectsTemperatureBatteryChannelAndValidLfsrChecksum()
        {
            var timings = Timings.GenerateAcurite606RawTimings(0x3E80771DUL).ToArray();
            var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);

            var engine = new ProtocolDecoderEngine();
            var analysis = engine.Analyze(pulses);

            var packet = analysis.DecodedPackets.FirstOrDefault(p =>
                p.ProtocolName.Contains("AcuRite 606TX", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(packet);
            Assert.Equal("0x3E80771D", packet!.Hex);
            Assert.Equal(32, packet.BitCount);

            var dissection = PacketDissectorEngine.Dissect(packet);
            Assert.True(dissection.HasCustomSchema);
            Assert.True(dissection.HasChecksum);
            Assert.True(dissection.ChecksumValid);
            Assert.Equal("0x1D", dissection.ExpectedChecksumHex);
            Assert.Equal("0x1D", dissection.ActualChecksumHex);

            var sensorId = dissection.Fields.First(f => f.Name == "Sensor ID");
            var battery = dissection.Fields.First(f => f.Name == "Battery");
            var channel = dissection.Fields.First(f => f.Name == "Channel");
            var temp = dissection.Fields.First(f => f.Name == "Temperature");

            Assert.Equal("0x3E (62)", sensorId.FormattedValue);
            Assert.Equal("OK", battery.FormattedValue);
            Assert.StartsWith("A", channel.FormattedValue);
            Assert.Equal(-38.1, temp.NumericValue, 1);
            Assert.Contains("-38.1 °C", temp.FormattedValue);
            Assert.Contains("-36.6 °F", temp.FormattedValue);
        }

        [Fact]
        public void AcuRite606TX_ReversibleFieldSynthesis_UpdatesTempBatteryChannelAndRecomputesChecksum()
        {
            var sig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX");
            Assert.NotNull(sig);

            string baseBinary = "00111110100000000111011100011101"; // 0x3E80771D
            var edits = new Dictionary<string, string>
            {
                ["Sensor ID"] = "0x3E",
                ["Battery"] = "LOW",
                ["Channel"] = "B",
                ["Temperature"] = "23.5"
            };

            var (newBinary, newHex, _, timings) = PacketDissectorEngine.PackAndSynthesize(sig!, edits, baseBinary, repeats: 3);
            Assert.Equal(32, newBinary.Length);
            Assert.NotEqual("0x3E80771D", newHex);
            Assert.NotEmpty(timings);

            var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);
            var engine = new ProtocolDecoderEngine();
            var decoded = engine.Analyze(pulses).DecodedPackets
                .FirstOrDefault(p => p.ProtocolName.Contains("AcuRite 606TX", StringComparison.OrdinalIgnoreCase));

            Assert.NotNull(decoded);
            Assert.Equal(newHex, decoded!.Hex);

            var dissection = PacketDissectorEngine.Dissect(decoded, sig);
            Assert.True(dissection.ChecksumValid);
            Assert.Equal("0x3E", dissection.Fields.First(f => f.Name == "Sensor ID").RawHex);
            Assert.Equal("LOW", dissection.Fields.First(f => f.Name == "Battery").FormattedValue);
            Assert.StartsWith("B", dissection.Fields.First(f => f.Name == "Channel").FormattedValue);
            Assert.Equal(23.5, dissection.Fields.First(f => f.Name == "Temperature").NumericValue, 1);
        }

        [Fact]
        public void ProtocolRepository_HotColdVersioning_RetentionPruningPinningRollbackAndGoldenValidation()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RadioSignal_RepoTest_" + Guid.NewGuid().ToString("N")[..8]);
            // The engine registry is process-global and other tests reload the build output's protocols.json into it,
            // so use a per-run protocol name: a leftover signature would otherwise be archived as a baseline by
            // SaveProtocolVersion and shift the version numbers.
            string protocolName = "TestSensor_" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                var repo = new ProtocolRepository(tempDir)
                {
                    MaxUnpinnedVersions = 4
                };

                var baseSig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX")! with
                {
                    Name = protocolName,
                    Version = 1,
                    ToleranceRatio = 0.35
                };

                // Save v1 (Pinned) and v2..v8 (Unpinned)
                var v1 = repo.SaveProtocolVersion(baseSig, "Initial v1", pinVersion: true);
                Assert.Equal(1, v1.Version);

                for (int i = 2; i <= 8; i++)
                {
                    repo.SaveProtocolVersion(baseSig with { ToleranceRatio = 0.20 + i * 0.01 }, $"Iter v{i}", pinVersion: false);
                }

                var history = repo.GetVersionHistory(protocolName);
                // Should keep v1 (pinned) + last 4 unpinned (v5, v6, v7, v8) = 5 total snapshots
                Assert.Equal(5, history.Count);
                Assert.Contains(history, h => h.Version == 1 && h.IsPinned);
                Assert.Contains(history, h => h.Version == 8);
                Assert.DoesNotContain(history, h => h.Version == 2);

                // Rollback to v1
                var rolled = repo.RollbackToVersion(protocolName, 1);
                Assert.NotNull(rolled);
                Assert.Equal(9, rolled!.Version);
                Assert.Equal(0.35, rolled.Signature.ToleranceRatio, 2);

                // Golden Test Vector validation
                var golden = new List<GoldenTestVector>
                {
                    new()
                    {
                        Name = "Golden Frame 0x3E80771D",
                        ExpectedHex = "0x3E80771D",
                        ExpectedBinary = "00111110100000000111011100011101",
                        AlternatingTimingsUs = Timings.GenerateAcurite606RawTimings(0x3E80771DUL).ToArray(),
                        ExpectedFields = new Dictionary<string, string>
                        {
                            ["Temperature"] = "-38.1",
                            ["Battery"] = "OK"
                        }
                    }
                };

                var validCheck = repo.ValidateCandidate(rolled.Signature, golden);
                Assert.Single(validCheck);
                Assert.True(validCheck[0].Passed);

                // Break TeShortUs and verify Golden Vector catches the regression
                var brokenCandidate = rolled.Signature with { TeShortUs = 600 };
                var brokenCheck = repo.ValidateCandidate(brokenCandidate, golden);
                Assert.Single(brokenCheck);
                Assert.False(brokenCheck[0].Passed);
            }
            finally
            {
                ProtocolDecoderEngine.RemoveSignature(protocolName);
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void WaveformComparison_And_BitHunter_IdentifyTimingDriftAndFieldRegions()
        {
            var sig = ProtocolDecoderEngine.FindSignature("AcuRite 606TX")!;
            var engine = new ProtocolDecoderEngine();

            var packets = new List<DecodedPacket>();
            string[] temps = { "20.0", "21.5", "24.2", "-5.4" };

            foreach (string t in temps)
            {
                var (_, _, _, timings) = PacketDissectorEngine.PackAndSynthesize(
                    sig,
                    new Dictionary<string, string> { ["Temperature"] = t },
                    "00111110100000000111011100011101",
                    repeats: 2);
                var pulses = ProtocolRepository.ConvertTimingsToPulseSymbols(timings);
                var pkt = engine.Analyze(pulses).DecodedPackets.First();
                packets.Add(pkt);
            }

            // Bit Hunter across the 4 packets should see constant Sensor ID bits (0..7) and changing Temperature/CRC bits
            var bh = PacketDissectorEngine.AnalyzeBitHunter(packets);
            Assert.Equal(4, bh.PacketCount);
            Assert.Equal(32, bh.MaxBitLength);
            Assert.All(bh.Columns.Take(8), c =>
                Assert.True(c.Behavior == BitColumnBehavior.ConstantZero || c.Behavior == BitColumnBehavior.ConstantOne));
            Assert.Contains(bh.Columns.Skip(12), c =>
                c.Behavior == BitColumnBehavior.Changing || c.Behavior == BitColumnBehavior.HighEntropyChecksum);

            // CompareWaveforms between packet[0] and packet[0] (identical) should be 100% match
            var selfCompare = PacketDissectorEngine.CompareWaveforms(null, null, packets[0], packets[0]);
            Assert.Equal(100.0, selfCompare.BitMatchPercentage);
            Assert.Equal(0.0, selfCompare.MeanAbsTimingDeltaUs, 2);

            // CompareWaveforms between packet[0] and packet[3] should detect mismatched bits
            var diffCompare = PacketDissectorEngine.CompareWaveforms(null, null, packets[0], packets[3]);
            Assert.True(diffCompare.BitMatchPercentage < 100.0);
            Assert.NotEmpty(diffCompare.MismatchedBitIndices);
        }

        [Fact]
        public void PacketHistoryManager_GetPacketById_SupportsCrossTabLookup()
        {
            var mgr = new PacketHistoryManager();
            var pkt = new DecodedPacket
            {
                Id = Guid.NewGuid(),
                ProtocolName = "AcuRite 606TX",
                BitCount = 32,
                Binary = "00111110100000000111011100011101",
                Hex = "0x3E80771D",
                BurstStartTimeMs = 5.0,
                BurstEndTimeMs = 95.0,
                RepeatCount = 1
            };

            mgr.AddOrUpdatePackets(new[] { pkt });

            var found = mgr.GetPacketById(pkt.Id);
            Assert.NotNull(found);
            Assert.Equal(pkt.Id, found!.Id);
            Assert.Equal("0x3E80771D", found.Hex);
        }

        [Fact]
        public void PacketAnalyzerService_DefaultInitialization_HidesAllOptionalPanes_AndHasNoPreselectedSignal()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);

            // Fresh state before EnsureInitialized
            Assert.False(svc.ShowSlicerA);
            Assert.False(svc.ShowSlicerB);
            Assert.False(svc.ShowDissector);
            Assert.False(svc.ShowBitHunter);
            Assert.Null(svc.ActiveTopPacket);
            Assert.Null(svc.TopFrame);
            Assert.Null(svc.ActiveDissection);

            // Calling EnsureInitialized() with no parameters must preserve hidden state
            svc.EnsureInitialized();

            Assert.False(svc.ShowSlicerA);
            Assert.False(svc.ShowSlicerB);
            Assert.False(svc.ShowDissector);
            Assert.False(svc.ShowBitHunter);
            Assert.Null(svc.ActiveTopPacket);
            Assert.Null(svc.TopFrame);
            Assert.Null(svc.ActiveDissection);
        }

        [Fact]
        public void PacketAnalyzerService_ResolveSafeCapturePath_PreventsDirectoryTraversal()
        {
            // Null / Empty
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath(null));
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath(""));
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath("   "));

            // Malicious traversal attempts
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath("../../Windows/System32/calc.exe"));
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath("..\\..\\Windows\\win.ini"));
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath("../secret.txt"));
            Assert.Null(PacketAnalyzerService.ResolveSafeCapturePath("/etc/passwd"));

            // Real file inside Captures should resolve strictly to inside Captures directory
            TelecommandStudioService.EnsureBuiltInPresetCaptures();
            string? resolved = PacketAnalyzerService.ResolveSafeCapturePath("CeilingFan_Off.sub");
            if (resolved != null)
            {
                Assert.True(File.Exists(resolved));
                Assert.Equal("CeilingFan_Off.sub", Path.GetFileName(resolved), ignoreCase: true);
                string capturesDir = Path.GetFullPath(RadioSignal.Capture.CaptureManager.DefaultCaptureDirectory);
                Assert.StartsWith(capturesDir, Path.GetFullPath(resolved), StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public async Task PacketAnalyzerService_EnsureInitializedAsync_WithFileName_PreOpensSlicerA()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);

            TelecommandStudioService.EnsureBuiltInPresetCaptures();

            // When passing file name parameter, Slicer A is pre-emptively marked open to prevent demo flash
            await svc.EnsureInitializedAsync(requestedFilePath: "CeilingFan_Off.sub");
            Assert.True(svc.ShowSlicerA);
            Assert.False(svc.IsSlicerACollapsed);
            Assert.NotNull(svc.TopFrame);
        }

        [Fact]
        public async Task PacketAnalyzerService_DemoLaunchers_OpenRespectivePanes()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();

            // 1. Launch Dissector Demo
            string dissectMsg = await svc.LaunchDissectorDemoAsync();
            Assert.Contains("Loaded", dissectMsg);
            Assert.True(svc.ShowDissector);
            Assert.NotNull(svc.ActiveDissection);

            svc.CloseDissector();
            Assert.False(svc.ShowDissector);

            // 2. Launch Slicer A Demo
            string slicerMsg = await svc.LaunchSlicerDemoAsync();
            Assert.Contains("Loaded", slicerMsg);
            Assert.True(svc.ShowSlicerA);
            Assert.NotNull(svc.TopFrame);

            svc.CloseSlicerA();
            Assert.False(svc.ShowSlicerA);

            // 3. Launch Bit Hunter Demo
            string bhMsg = await svc.LaunchBitHunterDemoAsync();
            Assert.Contains("Loaded", bhMsg);
            Assert.True(svc.ShowBitHunter);
            Assert.True(svc.BitHunterPackets.Count >= 2);
        }

        [Fact]
        public async Task PacketAnalyzerService_DissectorDemo_DecodesAcurite606Packet()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();

            await svc.LaunchDissectorDemoAsync();

            var pkt = svc.ActiveTopPacket;
            Assert.NotNull(pkt);
            Assert.Equal("AcuRite 606TX", pkt!.ProtocolName);
            Assert.Equal(32, pkt.BitCount);
            Assert.Equal(0x3E80771DUL, pkt.RawValue);
            Assert.NotNull(svc.ActiveDissection);
            Assert.True(svc.ActiveDissection!.HasChecksum);
            Assert.True(svc.ActiveDissection.ChecksumValid);
        }

        [Fact]
        public async Task PacketAnalyzerService_AcuriteLibraryEntries_DecodeToTheirPayloadCodes()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();

            var acurites = svc.AvailableSignals.Where(s => s.ProtocolName == "AcuRite 606TX").ToList();
            Assert.Equal(3, acurites.Count);
            foreach (var sig in acurites)
            {
                await svc.DissectSignalAsync(sig);
                var pkt = svc.ActiveTopPacket!;
                Assert.Equal("AcuRite 606TX", pkt.ProtocolName);
                Assert.Equal(32, pkt.BitCount);
                Assert.Equal(sig.PayloadCode, pkt.RawValue);
                Assert.True(svc.ActiveDissection!.ChecksumValid);
            }

            // Slicer A and Bit Hunter demos run the same signals
            svc.CloseDissector();
            await svc.LaunchSlicerDemoAsync();
            Assert.Equal(0x3E80771DUL, svc.ActiveTopPacket!.RawValue);
            await svc.LaunchBitHunterDemoAsync();
            Assert.Equal(3, svc.BitHunterPackets.Count);
            Assert.All(svc.BitHunterPackets, p => Assert.Equal(32, p.BitCount));
        }

        [Fact]
        public async Task SignalLibrary_ButtonsReflectActiveSectionsAndSyncOnPaneCloseOrBitHunterRemoval()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();
            svc.EnsureInitialized();

            var acuriteCold = svc.AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL);
            Assert.NotNull(acuriteCold);

            var acuriteWarm = svc.AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E82D443UL);
            Assert.NotNull(acuriteWarm);

            // Default state: all panes hidden and no signals active
            Assert.False(svc.IsSignalActiveInSlicerA(acuriteCold!));
            Assert.False(svc.IsSignalActiveInDissector(acuriteCold!));
            Assert.False(svc.IsSignalActiveInSlicerB(acuriteCold!));
            Assert.False(svc.IsSignalActiveInBitHunter(acuriteCold!));

            // Load AcuRite cold into Slicer A and Dissector
            await svc.InspectSignalInSlicerAAsync(acuriteCold!);
            await svc.DissectSignalAsync(acuriteCold!);

            Assert.True(svc.IsSignalActiveInSlicerA(acuriteCold!));
            Assert.True(svc.IsSignalActiveInDissector(acuriteCold!));
            Assert.False(svc.IsSignalActiveInSlicerB(acuriteCold!));
            Assert.False(svc.IsSignalActiveInBitHunter(acuriteCold!));

            Assert.False(svc.IsSignalActiveInSlicerA(acuriteWarm!));
            Assert.False(svc.IsSignalActiveInDissector(acuriteWarm!));

            // Load AcuRite warm into Slicer B
            await svc.InspectSignalInSlicerBAsync(acuriteWarm!);
            Assert.True(svc.ShowSlicerB);
            Assert.True(svc.IsSignalActiveInSlicerB(acuriteWarm!));
            Assert.False(svc.IsSignalActiveInSlicerB(acuriteCold!));

            // Add AcuRite cold to Bit Hunter
            await svc.AddSignalToBitHunterAsync(acuriteCold!);
            Assert.True(svc.ShowBitHunter);
            Assert.True(svc.IsSignalActiveInBitHunter(acuriteCold!));
            Assert.False(svc.IsSignalActiveInBitHunter(acuriteWarm!));

            // Closing Slicer B unselects Slicer B button
            svc.CloseSlicerB();
            Assert.False(svc.ShowSlicerB);
            Assert.False(svc.IsSignalActiveInSlicerB(acuriteWarm!));

            // Closing Dissector unselects Dissector button
            svc.CloseDissector();
            Assert.False(svc.ShowDissector);
            Assert.False(svc.IsSignalActiveInDissector(acuriteCold!));

            // Removing AcuRite cold from Bit Hunter unselects Bit Hunter button
            Assert.True(svc.IsSignalActiveInBitHunter(acuriteCold!));
            svc.RemoveSignalFromBitHunter(acuriteCold!.GetSignalId(), acuriteCold.FilePath, acuriteCold.SourceFileName ?? acuriteCold.Title);
            Assert.False(svc.IsSignalActiveInBitHunter(acuriteCold!));
            Assert.False(svc.ShowBitHunter);

            // Closing Slicer A unselects Slicer A button
            svc.CloseSlicerA();
            Assert.False(svc.ShowSlicerA);
            Assert.False(svc.IsSignalActiveInSlicerA(acuriteCold!));
        }

        [Fact]
        public async Task PacketAnalyzerService_SelectionSync_BiDirectionalFieldAndBitRangeHighlights()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();
            svc.EnsureInitialized();
            var acurite = svc.AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL);
            Assert.NotNull(acurite);

            await svc.DissectSignalAsync(acurite!);
            Assert.NotNull(svc.ActiveDissection);
            Assert.NotEmpty(svc.ActiveDissection!.Fields);

            var firstField = svc.ActiveDissection.Fields.First();
            int start = firstField.StartBit;
            int end = firstField.EndBit;

            bool stateChangedFired = false;
            svc.OnStateChanged += () => stateChangedFired = true;

            // 1. Select Field from Bit & Hex Matrix / Dissector Tree
            svc.SelectField(firstField);
            Assert.True(stateChangedFired);
            Assert.Same(firstField, svc.SelectedField);
            Assert.Equal(start, svc.HighlightStartBit);
            Assert.Equal(end, svc.HighlightEndBit);
            Assert.Equal(start, svc.SelectedBitIndex);
            Assert.Equal(firstField.Definition.ColorHex, svc.SelectedSectionColor);

            // 2. Toggle Field off
            stateChangedFired = false;
            svc.SelectField(firstField);
            Assert.True(stateChangedFired);
            Assert.Null(svc.SelectedField);
            Assert.Equal(-1, svc.HighlightStartBit);
            Assert.Equal(-1, svc.HighlightEndBit);

            // 3. Select Bit with owner field
            stateChangedFired = false;
            svc.SelectBit(start, firstField);
            Assert.True(stateChangedFired);
            Assert.Same(firstField, svc.SelectedField);
            Assert.Equal(start, svc.SelectedBitIndex);
            Assert.Equal(start, svc.HighlightStartBit);
            Assert.Equal(end, svc.HighlightEndBit);

            // 4. Select Bit without owner field (unmapped bit)
            stateChangedFired = false;
            svc.SelectBit(100, null);
            Assert.True(stateChangedFired);
            Assert.Null(svc.SelectedField);
            Assert.Equal(100, svc.SelectedBitIndex);
            Assert.Equal(100, svc.HighlightStartBit);
            Assert.Equal(100, svc.HighlightEndBit);

            // 5. Select Bit Range from Bit Hunter (matching firstField)
            stateChangedFired = false;
            svc.SelectBitRange(start, end);
            Assert.True(stateChangedFired);
            Assert.Equal(start, svc.HighlightStartBit);
            Assert.Equal(end, svc.HighlightEndBit);
            Assert.NotNull(svc.SelectedField);
            Assert.Equal(firstField.Name, svc.SelectedField!.Name);

            // 5b. Clicking an individual bit inside firstField expands to cover the whole field
            stateChangedFired = false;
            svc.SelectBitRange(start, start);
            Assert.True(stateChangedFired);
            Assert.Equal(start, svc.HighlightStartBit);
            Assert.Equal(end, svc.HighlightEndBit);
            Assert.NotNull(svc.SelectedField);
            Assert.Equal(firstField.Name, svc.SelectedField!.Name);

            // 6. Clear Selection
            stateChangedFired = false;
            svc.ClearSelection();
            Assert.True(stateChangedFired);
            Assert.Null(svc.SelectedField);
            Assert.Null(svc.SelectedBitIndex);
            Assert.Equal(-1, svc.HighlightStartBit);
            Assert.Equal(-1, svc.HighlightEndBit);
        }

        [Fact]
        public async Task PacketAnalyzerService_BuildSynthesizedPacket_ProducesAccurateTimingsAndMatchesSynthesis()
        {
            var history = new PacketHistoryManager();
            var repo = new ProtocolRepository(Path.Combine(Path.GetTempPath(), "PA_TestRepo_" + Guid.NewGuid().ToString("N")[..8]));
            var svc = new PacketAnalyzerService(history, repo);
            await svc.LoadAvailableSignalsAsync();
            svc.EnsureInitialized();

            var acurite = svc.AvailableSignals.FirstOrDefault(s => s.PayloadCode == 0x3E80771DUL);
            Assert.NotNull(acurite);
            await svc.InspectSignalInSlicerAAsync(acurite!);

            // ActiveTopPacket is loaded with AcuRite 606TX (32 bits, 0x3E80771D)
            Assert.NotNull(svc.ActiveTopPacket);
            Assert.Contains("AcuRite 606TX", svc.ActiveTopPacket!.ProtocolName);

            // 1. Build synthesized packet without edits
            var (sig, bin, hex, timings, isFsk, fskDev) = svc.BuildSynthesizedPacket(repeats: 1);
            Assert.NotNull(sig);
            Assert.Equal("AcuRite 606TX", sig.Name);
            Assert.Equal(32, bin.Length);
            Assert.NotEmpty(hex);
            Assert.NotEmpty(timings);
            Assert.False(isFsk);

            // 2. Modify field values in FieldEditValues
            svc.FieldEditValues["Temperature"] = "28.5";
            svc.FieldEditValues["Battery"] = "LOW";

            var (newSig, newBin, newHex, newTimings, _, _) = svc.BuildSynthesizedPacket(repeats: 1);
            Assert.Equal("AcuRite 606TX", newSig.Name);
            Assert.Equal(32, newBin.Length);
            Assert.NotEqual(hex, newHex);
            Assert.NotEmpty(newTimings);

            // 3. Verify SynthesizeEditsToBottomSlicer matches BuildSynthesizedPacket
            var (bottomHex, bottomBin, summaryMsg) = svc.SynthesizeEditsToBottomSlicer(repeats: 1);
            Assert.Equal(newHex, bottomHex);
            Assert.Equal(newBin, bottomBin);
            Assert.Contains(newHex, summaryMsg);
            Assert.NotNull(svc.ActiveBottomPacket);
            Assert.NotEmpty(svc.ActiveBottomPacket!.ReplayTimingsUs!);
        }
    }
}
