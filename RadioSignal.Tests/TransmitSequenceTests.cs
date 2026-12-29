using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class TransmitSequenceTests
{
    [Fact]
    public void GenerateTxBuffer_ComputesExpectedLength_ForOokWithGap()
    {
        // 1000 us OFF + 1000 us ON + 2000 us OFF = 4000 us pulse + 10 ms gap = 14,000 us
        int[] timings = new[] { 1000, 1000, 2000 };
        double sampleRate = 8_000_000.0;
        int gapMs = 10;

        byte[] buffer = RadioPipeline.GenerateTxBuffer(
            timings,
            sampleRate,
            isFsk: false,
            fskDeviationKHz: 30.0,
            interBurstGapMs: gapMs,
            out long totalDurationUs);

        Assert.Equal(14_000, totalDurationUs);
        // 14,000 us = 0.014 s * 8,000,000 samples/s * 2 bytes/sample (I/Q) = 224,000 bytes
        Assert.Equal(224_000, buffer.Length);
    }

    [Fact]
    public void AppendSilence_PadsRawIqWithGap_WithoutTouchingInput()
    {
        byte[] iq = { 10, 20, 30, 40 };

        byte[] padded = RadioPipeline.AppendSilence(iq, gapMs: 2, sampleRate: 8_000_000.0);

        // 2 ms * 8,000,000 samples/s * 2 bytes/sample = 32,000 bytes of silence after the 4 input bytes
        Assert.Equal(4 + 32_000, padded.Length);
        Assert.Equal(iq, padded[..4]);
        Assert.All(padded[4..], b => Assert.Equal(0, b));
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, iq);
        Assert.Same(iq, RadioPipeline.AppendSilence(iq, gapMs: 0, sampleRate: 8_000_000.0));
    }

    [Fact]
    public async Task TransmitSequence_Loopback_FiresProgressForEachStep()
    {
        var pipeline = new RadioPipeline(433.92, () => null);
        var steps = new List<TxSequenceStep>
        {
            new TxSequenceStep
            {
                StepType = TxSequenceStepType.Signal,
                TimingsUs = new[] { 500, 500, 1000 },
                Repeats = 2,
                Label = "Command A"
            },
            new TxSequenceStep
            {
                StepType = TxSequenceStepType.Delay,
                DelayMs = 50,
                Label = "Pause 50ms"
            },
            new TxSequenceStep
            {
                StepType = TxSequenceStepType.Signal,
                TimingsUs = new[] { 300, 300, 600 },
                Repeats = 3,
                Label = "Command B"
            }
        };

        var visitedSteps = new List<(int Index, string? Label)>();
        await pipeline.TransmitSequence(
            steps,
            defaultFrequencyMHz: 433.92,
            enableAmp: false,
            onStepStarting: (idx, step) => visitedSteps.Add((idx, step.Label)));

        Assert.Equal(3, visitedSteps.Count);
        Assert.Equal((0, "Command A"), visitedSteps[0]);
        Assert.Equal((1, "Pause 50ms"), visitedSteps[1]);
        Assert.Equal((2, "Command B"), visitedSteps[2]);
    }

    [Fact]
    public async Task ExecuteButtonSequenceAsync_ChainsActionsIntoSingleContinuousTransmission()
    {
        var pipeline = new RadioPipeline(433.92, () => null);
        var service = new TelecommandStudioService(pipeline);

        var remote = new VirtualRemote
        {
            Name = "Chained Remote",
            DefaultFrequencyMHz = 433.92,
            DefaultTxPowerDb = 30.0
        };

        var button = new VirtualRemoteButton
        {
            Label = "Macro Button",
            Actions = new List<RemoteActionBlock>
            {
                new RemoteActionBlock
                {
                    Label = "Pulse 1",
                    TimingsUs = new[] { 250, 250, 500 },
                    RepeatCount = 3,
                    InterBurstGapMs = 10
                },
                new RemoteActionBlock
                {
                    ActionType = RemoteActionType.DelayPause,
                    DelayMs = 25
                },
                new RemoteActionBlock
                {
                    Label = "Pulse 2",
                    TimingsUs = new[] { 400, 400, 800 },
                    RepeatCount = 2,
                    InterBurstGapMs = 15
                }
            }
        };

        var progressMessages = new List<string>();
        await service.ExecuteButtonSequenceAsync(
            remote,
            button,
            onStepProgress: msg =>
            {
                if (!string.IsNullOrEmpty(msg))
                    progressMessages.Add(msg);
            });

        Assert.NotEmpty(progressMessages);
        Assert.Contains(progressMessages, m => m.Contains("Pulse 1") && m.Contains("[1/3]"));
        Assert.Contains(progressMessages, m => m.Contains("Pausing (25 ms)") && m.Contains("[2/3]"));
        Assert.Contains(progressMessages, m => m.Contains("Pulse 2") && m.Contains("[3/3]"));

        Assert.NotEmpty(service.TxLogs);
        var latestLog = service.TxLogs[0];
        Assert.Equal("Macro Button", latestLog.ButtonName);
        Assert.Equal("Success", latestLog.Status);
        Assert.Equal(5, latestLog.TotalBursts); // 3 repeats + 2 repeats = 5 total bursts
    }

    [Fact]
    public async Task TransmitSequence_SupportsCancellation()
    {
        var pipeline = new RadioPipeline(433.92, () => null);
        using var cts = new CancellationTokenSource();

        var steps = new List<TxSequenceStep>
        {
            new TxSequenceStep
            {
                StepType = TxSequenceStepType.Delay,
                DelayMs = 2000
            }
        };

        cts.CancelAfter(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await pipeline.TransmitSequence(steps, cancellationToken: cts.Token);
        });
    }
}
