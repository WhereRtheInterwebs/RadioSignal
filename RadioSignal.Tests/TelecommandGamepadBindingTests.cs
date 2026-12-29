using System.Linq;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class TelecommandGamepadBindingTests
{
    [Theory]
    [InlineData("a", "A")]
    [InlineData("lb", "LB")]
    [InlineData("Menu", "Start")]
    [InlineData("View", "Back")]
    [InlineData("L1", "LB")]
    [InlineData("R2", "RT")]
    [InlineData("Up", "DPadUp")]
    [InlineData("dpadleft", "DPadLeft")]
    [InlineData("lstickup", "LStickUp")]
    [InlineData("btn17", "Btn17")]
    public void NormalizeGamepadToken_StandardizesTokens(string input, string expected)
    {
        Assert.Equal(expected, TelecommandStudioService.NormalizeGamepadToken(input));
    }

    [Theory]
    [InlineData("A+LB", "A+LB")]
    [InlineData("LB+A", "A+LB")]
    [InlineData("rt + b", "B+RT")]
    [InlineData("DPadUp+X", "X+DPadUp")]
    [InlineData("Btn20+A", "A+Btn20")]
    [InlineData("A+A", "A")]
    public void NormalizeGamepadChord_UsesStandardButtonOrder(string input, string expected)
    {
        Assert.Equal(expected, TelecommandStudioService.NormalizeGamepadChord(input));
    }

    [Theory]
    [InlineData("LB+A", "A+LB", true)]
    [InlineData("L1+a", "LB+A", true)]
    [InlineData("A", "A+LB", false)]
    [InlineData("A", "B", false)]
    public void AreGamepadChordsEquivalent_CorrectlyComparesChords(string chord1, string chord2, bool expected)
    {
        Assert.Equal(expected, TelecommandStudioService.AreGamepadChordsEquivalent(chord1, chord2));
    }

    [Theory]
    [InlineData("LB+DPadUp", "LB + D-Pad ↑")]
    [InlineData("LStickLeft", "LS ←")]
    [InlineData("RS", "R3")]
    [InlineData("A", "A")]
    public void FormatGamepadChordForDisplay_FormatsVisualsNicely(string chord, string expected)
    {
        Assert.Equal(expected, TelecommandStudioService.FormatGamepadChordForDisplay(chord));
    }

    [Fact]
    public void SetButtonGamepadBinding_ReassignsFromOtherButton_AndLeavesKeyBindingAlone()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));
        var first = new VirtualRemoteButton { Id = "first", Label = "First", KeyBinding = "1" };
        var second = new VirtualRemoteButton { Id = "second", Label = "Second", KeyBinding = "2" };
        service.ActiveRemote.Buttons.Clear();
        service.ActiveRemote.Groups.Clear();
        service.ActiveRemote.Buttons.Add(first);
        service.ActiveRemote.Buttons.Add(second);

        service.SetButtonGamepadBinding(first, "LB+A");
        Assert.Equal("A+LB", first.GamepadBinding);

        service.SetButtonGamepadBinding(second, "A+LB");
        Assert.Null(first.GamepadBinding);
        Assert.Equal("A+LB", second.GamepadBinding);

        Assert.Equal("1", first.KeyBinding);
        Assert.Equal("2", second.KeyBinding);
        Assert.Equal(new[] { "A+LB" }, service.GetBoundGamepadChords());
    }

    [Fact]
    public void SetButtonGamepadBinding_NullClearsBinding()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));
        var btn = new VirtualRemoteButton { Id = "b", Label = "B", GamepadBinding = "A" };
        service.ActiveRemote.Buttons.Clear();
        service.ActiveRemote.Groups.Clear();
        service.ActiveRemote.Buttons.Add(btn);

        service.SetButtonGamepadBinding(btn, null);

        Assert.Null(btn.GamepadBinding);
        Assert.Empty(service.GetBoundGamepadChords());
    }

    [Fact]
    public void TriggerButtonByGamepad_SelectsMatchingButton_RegardlessOfChordOrder()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));
        var lbA = new VirtualRemoteButton { Id = "lba", Label = "LB+A", GamepadBinding = "A+LB" };
        var a = new VirtualRemoteButton { Id = "a", Label = "A", GamepadBinding = "A" };
        service.AddButtonToActiveRemote(lbA);
        service.AddButtonToActiveRemote(a);

        Assert.True(service.TriggerButtonByGamepad("LB+A"));
        Assert.Equal("lba", service.SelectedButton?.Id);

        Assert.True(service.TriggerButtonByGamepad("A"));
        Assert.Equal("a", service.SelectedButton?.Id);

        Assert.False(service.TriggerButtonByGamepad("B"));
    }

    [Fact]
    public async Task ClickAndHold_GamepadReleaseStopsContinuousTransmission()
    {
        // TX goes to the loopback, never to a HackRF that happens to be plugged in
        var pipeline = new RadioSignal.RadioPipeline(433.92) { TxUseHardware = false };
        pipeline.DisconnectHardware("test uses loopback TX");
        var service = new TelecommandStudioService(pipeline);
        var hold = new VirtualRemoteButton
        {
            Id = "hold",
            Label = "Hold",
            GamepadBinding = "RT",
            Mode = TelecommandButtonMode.ClickAndHold,
            // Something to send, so the hold lasts until it is released (one without actions ends at once)
            Actions = { new RemoteActionBlock { ActionType = RemoteActionType.DelayPause, DelayMs = 50 } }
        };
        service.AddButtonToActiveRemote(hold);

        service.TriggerButtonByGamepad("R2");
        Assert.Equal("hold", service.ActiveContinuousButtonId);

        service.ReleaseButtonByGamepad("RT");

        // The background transmit task clears the id asynchronously; poll with a generous deadline
        // instead of a fixed delay so slow/loaded machines don't cause flakiness.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (service.ActiveContinuousButtonId != null && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.Null(service.ActiveContinuousButtonId);
    }

    [Fact]
    public void GamepadBinding_RoundTripsThroughJson()
    {
        var btn = new VirtualRemoteButton { Label = "Pad", KeyBinding = "W", GamepadBinding = "A+LB" };
        var json = System.Text.Json.JsonSerializer.Serialize(btn);
        var restored = System.Text.Json.JsonSerializer.Deserialize<VirtualRemoteButton>(json)!;

        Assert.Equal("A+LB", restored.GamepadBinding);
        Assert.Equal("W", restored.KeyBinding);
    }
}
