using System.Linq;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class TelecommandKeyBindingTests
{
    /// <summary>
    /// Releasing a held button cancels its transmission, and the transmission's own task clears the active button
    /// when it ends: wait for that (up to 5 s) rather than a fixed time, which a busy machine can overrun.
    /// </summary>
    private static async Task WaitForNoContinuousButton(TelecommandStudioService service)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (service.ActiveContinuousButtonId != null && clock.ElapsedMilliseconds < 5_000)
            await Task.Delay(10);
    }

    private static bool SpinUntilNoContinuousButton(TelecommandStudioService service)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (service.ActiveContinuousButtonId != null)
        {
            if (clock.ElapsedMilliseconds > 5_000) return false;
            Thread.SpinWait(20);
        }
        return true;
    }

    /// <summary>TX goes to the loopback, never to a HackRF that happens to be plugged in.</summary>
    private static RadioSignal.RadioPipeline LoopbackPipeline()
    {
        var pipeline = new RadioSignal.RadioPipeline(433.92) { TxUseHardware = false };
        pipeline.DisconnectHardware("test uses loopback TX");
        return pipeline;
    }

    /// <summary>Something to send, so a held button stays active until it is released (one without actions ends at once).</summary>
    private static RemoteActionBlock KeepsTransmitting() => new() { ActionType = RemoteActionType.DelayPause, DelayMs = 50 };

    [Theory]
    [InlineData("w", "W")]
    [InlineData("1", "1")]
    [InlineData("Spacebar", "Space")]
    [InlineData("space", "Space")]
    [InlineData("Up", "ArrowUp")]
    [InlineData("↑", "ArrowUp")]
    [InlineData("down", "ArrowDown")]
    [InlineData("↓", "ArrowDown")]
    [InlineData("left", "ArrowLeft")]
    [InlineData("←", "ArrowLeft")]
    [InlineData("right", "ArrowRight")]
    [InlineData("→", "ArrowRight")]
    [InlineData("enter", "Enter")]
    [InlineData("esc", "Escape")]
    public void NormalizeKeyToken_StandardizesTokens(string input, string expected)
    {
        var result = TelecommandStudioService.NormalizeKeyToken(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("W+D", "D+W")]
    [InlineData("D+W", "D+W")]
    [InlineData("w + d", "D+W")]
    [InlineData("ArrowUp+ArrowRight", "ArrowRight+ArrowUp")]
    [InlineData("ArrowRight+ArrowUp", "ArrowRight+ArrowUp")]
    [InlineData("↑+→", "ArrowRight+ArrowUp")]
    [InlineData("Ctrl+W+D", "Ctrl+D+W")]
    [InlineData("D+Ctrl+W", "Ctrl+D+W")]
    [InlineData("Shift+Ctrl+Enter", "Ctrl+Shift+Enter")]
    public void NormalizeKeyChord_ProducesCanonicalRepresentation(string input, string expected)
    {
        var result = TelecommandStudioService.NormalizeKeyChord(input);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("W+D", "D+W", true)]
    [InlineData("w+d", "W+D", true)]
    [InlineData("ArrowUp+ArrowRight", "ArrowRight+ArrowUp", true)]
    [InlineData("↑+→", "ArrowRight+ArrowUp", true)]
    [InlineData("Ctrl+Shift+Enter", "Shift+Ctrl+Enter", true)]
    [InlineData("W", "W+D", false)]
    [InlineData("W", "D", false)]
    [InlineData("W", "w", true)]
    public void AreKeyChordsEquivalent_CorrectlyComparesChords(string chord1, string chord2, bool expectedEquivalent)
    {
        var result = TelecommandStudioService.AreKeyChordsEquivalent(chord1, chord2);
        Assert.Equal(expectedEquivalent, result);
    }

    [Theory]
    [InlineData("W+D", "W + D")]
    [InlineData("ArrowUp+ArrowRight", "↑ + →")]
    [InlineData("Ctrl+Enter", "Ctrl + Enter")]
    [InlineData("Space", "Space")]
    public void FormatKeyChordForDisplay_FormatsVisualsNicely(string chord, string expectedDisplay)
    {
        var result = TelecommandStudioService.FormatKeyChordForDisplay(chord);
        Assert.Equal(expectedDisplay, result);
    }

    [Fact]
    public void MultiKeyBinding_AllowsIndependentForwardAndForwardRightButtons()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));
        
        var forwardBtn = new VirtualRemoteButton
        {
            Id = "btn-fwd",
            Label = "Forward",
            KeyBinding = "W"
        };
        var forwardRightBtn = new VirtualRemoteButton
        {
            Id = "btn-fwd-right",
            Label = "Forward Right",
            KeyBinding = "W+D"
        };

        service.AddButtonToActiveRemote(forwardBtn);
        service.AddButtonToActiveRemote(forwardRightBtn);

        // Verify both bindings are distinct and non-conflicting
        Assert.False(TelecommandStudioService.AreKeyChordsEquivalent(forwardBtn.KeyBinding, forwardRightBtn.KeyBinding));

        // Triggering with "W" selects Forward
        bool triggeredFwd = service.TriggerButtonByKey("W");
        Assert.True(triggeredFwd);
        Assert.Equal("btn-fwd", service.SelectedButton?.Id);

        // Triggering with "W+D" (or reversed "D+W") selects Forward Right
        bool triggeredFwdRight = service.TriggerButtonByKey("D+W");
        Assert.True(triggeredFwdRight);
        Assert.Equal("btn-fwd-right", service.SelectedButton?.Id);
    }

    [Fact]
    public void MultiKeyBinding_DirectionalArrowsWorkEqually()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));

        var upBtn = new VirtualRemoteButton
        {
            Id = "btn-up",
            Label = "Drive Up",
            KeyBinding = "ArrowUp"
        };
        var upRightBtn = new VirtualRemoteButton
        {
            Id = "btn-up-right",
            Label = "Drive Up Right",
            KeyBinding = "ArrowUp+ArrowRight"
        };

        service.AddButtonToActiveRemote(upBtn);
        service.AddButtonToActiveRemote(upRightBtn);

        // Trigger with symbol "↑"
        bool triggeredUp = service.TriggerButtonByKey("↑");
        Assert.True(triggeredUp);
        Assert.Equal("btn-up", service.SelectedButton?.Id);

        // Trigger with combination "→+↑"
        bool triggeredUpRight = service.TriggerButtonByKey("→+↑");
        Assert.True(triggeredUpRight);
        Assert.Equal("btn-up-right", service.SelectedButton?.Id);
    }

    [Fact]
    public void SetButtonKeyBinding_TakesKeyAwayFromPreviousButton()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));

        var buttonA = new VirtualRemoteButton
        {
            Id = "btn-a",
            Label = "Button A",
            KeyBinding = "W"
        };
        var buttonB = new VirtualRemoteButton
        {
            Id = "btn-b",
            Label = "Button B",
            KeyBinding = null
        };

        service.AddButtonToActiveRemote(buttonA);
        service.AddButtonToActiveRemote(buttonB);

        // Assign "W" to Button B
        service.SetButtonKeyBinding(buttonB, "W");

        // Button B should have "W", and Button A should have its binding taken away (null)
        Assert.Equal("W", buttonB.KeyBinding);
        Assert.Null(buttonA.KeyBinding);
    }

    [Fact]
    public void SetButtonKeyBinding_TakesMultiKeyChordAwayFromPreviousButton_RegardlessOfOrder()
    {
        var service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));

        var buttonA = new VirtualRemoteButton
        {
            Id = "btn-a",
            Label = "Button A",
            KeyBinding = "W+D"
        };
        var buttonB = new VirtualRemoteButton
        {
            Id = "btn-b",
            Label = "Button B",
            KeyBinding = null
        };

        service.AddButtonToActiveRemote(buttonA);
        service.AddButtonToActiveRemote(buttonB);

        // Assign "D+W" to Button B (equivalent to "W+D")
        service.SetButtonKeyBinding(buttonB, "D+W");

        // Button B should have the chord, Button A should be unassigned
        Assert.True(TelecommandStudioService.AreKeyChordsEquivalent("W+D", buttonB.KeyBinding));
        Assert.Null(buttonA.KeyBinding);
    }

    [Fact]
    public async Task ClickAndHold_SwitchingFromSingleKeyToChordAndBack_SwitchesActiveContinuousButton()
    {
        var service = new TelecommandStudioService(LoopbackPipeline());

        var buttonW = new VirtualRemoteButton
        {
            Id = "btn-w",
            Label = "Forward",
            KeyBinding = "W",
            Mode = TelecommandButtonMode.ClickAndHold,
            Actions = { KeepsTransmitting() }
        };
        var buttonWA = new VirtualRemoteButton
        {
            Id = "btn-wa",
            Label = "Forward Left",
            KeyBinding = "W+A",
            Mode = TelecommandButtonMode.ClickAndHold,
            Actions = { KeepsTransmitting() }
        };

        service.AddButtonToActiveRemote(buttonW);
        service.AddButtonToActiveRemote(buttonWA);

        // 1. Press W (Click & Hold)
        service.TriggerButtonByKey("W");
        Assert.Equal("btn-w", service.ActiveContinuousButtonId);
        Assert.Equal("btn-w", service.SelectedButton?.Id);

        // 2. Switch to W+A (release W, trigger W+A)
        service.ReleaseButtonByKey("W");
        service.TriggerButtonByKey("W+A");
        Assert.Equal("btn-wa", service.ActiveContinuousButtonId);
        Assert.Equal("btn-wa", service.SelectedButton?.Id);

        // 3. Switch back from W+A to W (release W+A, trigger W)
        service.ReleaseButtonByKey("W+A");
        service.TriggerButtonByKey("W");
        Assert.Equal("btn-w", service.ActiveContinuousButtonId);
        Assert.Equal("btn-w", service.SelectedButton?.Id);

        // 4. Release W
        service.ReleaseButtonByKey("W");
        await WaitForNoContinuousButton(service);
        Assert.Null(service.ActiveContinuousButtonId);
    }

    [Fact]
    public async Task ClickAndHold_DirectSwitchBetweenKeyChordAndSingleKey_ReplacesContinuousTransmission()
    {
        var service = new TelecommandStudioService(LoopbackPipeline());

        var buttonW = new VirtualRemoteButton
        {
            Id = "btn-w",
            Label = "Forward",
            KeyBinding = "W",
            Mode = TelecommandButtonMode.ClickAndHold,
            Actions = { KeepsTransmitting() }
        };
        var buttonWA = new VirtualRemoteButton
        {
            Id = "btn-wa",
            Label = "Forward Left",
            KeyBinding = "W+A",
            Mode = TelecommandButtonMode.ClickAndHold,
            Actions = { KeepsTransmitting() }
        };

        service.AddButtonToActiveRemote(buttonW);
        service.AddButtonToActiveRemote(buttonWA);

        // Start with chord W+A
        service.TriggerButtonByKey("A+W");
        Assert.Equal("btn-wa", service.ActiveContinuousButtonId);

        // Directly trigger single key W without prior release (service preempts previous hold)
        service.TriggerButtonByKey("W");
        Assert.Equal("btn-w", service.ActiveContinuousButtonId);
        Assert.Equal("btn-w", service.SelectedButton?.Id);

        // Release W
        service.ReleaseButtonByKey("W");
        await WaitForNoContinuousButton(service);
        Assert.Null(service.ActiveContinuousButtonId);
    }

    /// <summary>
    /// A hold that ends by itself as the next one starts must not clear the new one's state: with no active button,
    /// releasing the key would no longer stop the transmission.
    /// </summary>
    [Fact]
    public async Task ClickAndHold_EndingAsTheNextStarts_LeavesTheNextOneActive()
    {
        var pipeline = LoopbackPipeline();
        var service = new TelecommandStudioService(pipeline);
        var ends = new VirtualRemoteButton { Id = "ends", Label = "Ends", Mode = TelecommandButtonMode.ClickAndHold };
        var stays = new VirtualRemoteButton
        {
            Id = "stays",
            Label = "Stays",
            Mode = TelecommandButtonMode.ClickAndHold,
            Actions = { KeepsTransmitting() }
        };

        // Keeps the loopback busy, so each hold below waits its turn and can be cancelled at once
        using var busy = new CancellationTokenSource();
        var occupying = pipeline.TransmitSequence(
            new[] { new RadioSignal.TxSequenceStep { StepType = RadioSignal.TxSequenceStepType.Delay, DelayMs = 50 } },
            cancellationToken: busy.Token, loopUntilCancelled: true);
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; clock.ElapsedMilliseconds < 2_000; i++)
            {
                await service.StartHoldTransmissionAsync(ends);
                Thread.SpinWait(i % 1000);
                await service.StartHoldTransmissionAsync(stays);
                Thread.SpinWait(200);
                Assert.True(service.ActiveContinuousButtonId == "stays", $"pass {i}: the new hold lost its state");
                service.StopContinuousTransmission();
                // Spins rather than sleeps, for thousands of passes: the overlap is a few instructions wide
                Assert.True(SpinUntilNoContinuousButton(service), $"pass {i}: the stopped hold never ended");
            }
        }
        finally
        {
            service.StopContinuousTransmission();
            busy.Cancel();
            try { await occupying; } catch (OperationCanceledException) { }
        }
    }
}
