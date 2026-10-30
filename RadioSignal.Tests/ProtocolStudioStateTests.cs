using System.Linq;
using RadioSignal.Models;
using RadioSignal.Protocols;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class ProtocolStudioStateTests : IDisposable
{
    // Isolated repository directory so these tests never write into the build output's protocols.json.
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "PA_StudioState_" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void LoadProtocol_PopulatesFieldsAndTimings()
    {
        var repo = new ProtocolRepository(_tempDir);
        var state = new ProtocolStudioState();

        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        Assert.Equal("AcuRite 606TX", state.Name);
        Assert.Equal(PhysicalFramingStyle.Ppm, state.FramingStyle);
        Assert.True(state.Fields.Count > 0);
        Assert.False(state.IsDirty);
    }

    [Fact]
    public void GetGroupedProtocols_SortsAndGroupsByCategory()
    {
        var repo = new ProtocolRepository(_tempDir);
        var state = new ProtocolStudioState();

        var groups = state.GetGroupedProtocols(repo).ToList();

        Assert.NotEmpty(groups);
        // Categories should be sorted
        var categoryKeys = groups.Select(g => g.Key).ToList();
        var sortedKeys = categoryKeys.OrderBy(c => c).ToList();
        Assert.Equal(sortedKeys, categoryKeys);

        // Within each group, protocols should be sorted alphabetically
        foreach (var group in groups)
        {
            var names = group.Select(s => s.Name).ToList();
            var sortedNames = names.OrderBy(n => n).ToList();
            Assert.Equal(sortedNames, names);
        }
    }

    [Fact]
    public void AddCandidateRegion_AddsFieldAndSetsDirty()
    {
        var repo = new ProtocolRepository(_tempDir);
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        int initialCount = state.Fields.Count;
        var region = new BitHunterCandidateRegion(
            16,
            23,
            8,
            "TestTelemetry",
            PacketFieldType.Hex,
            BitColumnBehavior.HighEntropyChecksum,
            "High entropy checksum"
        );

        state.AddCandidateRegion("AcuRite 606TX", region, repo);

        Assert.Equal(initialCount + 1, state.Fields.Count);
        Assert.Equal("TestTelemetry", state.Fields.Last().Name);
        Assert.Equal(16, state.Fields.Last().BitOffset);
        Assert.Equal(8, state.Fields.Last().BitLength);
        Assert.Equal("#f43f5e", state.Fields.Last().ColorHex); // High entropy checksum color
        Assert.Equal(1, state.ActiveSubTab); // Switched to Dissector Fields tab
        Assert.True(state.IsDirty);
    }

    [Fact]
    public void SwitchingTabs_DoesNotLoseDraftEdits()
    {
        var repo = new ProtocolRepository(_tempDir);
        var state = new ProtocolStudioState();
        state.LoadProtocolIntoForm("AcuRite 606TX", repo);

        // Edit a timing without saving
        state.TeShortUs = 2500;
        state.IsDirty = true;

        // Switch to Golden Vectors subtab (subtab 2)
        state.ActiveSubTab = 2;

        // Verify draft edits retained
        Assert.Equal(2500, state.TeShortUs);
        Assert.True(state.IsDirty);

        // Switch back to Physical Signature subtab (subtab 0)
        state.ActiveSubTab = 0;
        Assert.Equal(2500, state.TeShortUs);
        Assert.True(state.IsDirty);
    }

    [Fact]
    public void CreateNewProtocol_ResetsToCleanDraft()
    {
        var state = new ProtocolStudioState();
        state.CreateNewProtocol();

        Assert.Equal("Custom Sensor", state.Name);
        Assert.Equal("__new__", state.SelectedProtocolKey);
        Assert.Empty(state.Fields);
        Assert.False(state.IsDirty);
    }
}
