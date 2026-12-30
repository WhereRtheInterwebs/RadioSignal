using RadioSignal;
using RadioSignal.Radios;
using RadioSignal.Remote;
using RadioSignalUI.Services.TelemetryHub;

namespace RadioSignalUI.Services;

/// <summary>
/// Changes which radio is the main one (the Oscilloscope, sweeps and transmissions use it), or puts the main pipeline in
/// simulator mode and back. Every page that does either goes through here, so each one asks Telemetry Hub for the radio
/// first and leaves a radio that another tool is using alone.
/// </summary>
public sealed class MainRadioSwitch(RadioPipelines pipelines, TelemetryHubService telemetryHub)
{
    private static readonly TimeSpan LeaseWait = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Result(bool Ok, string Message);

    private RadioPipeline Main => pipelines.Primary;

    /// <summary>Makes <paramref name="host"/> the main radio, going back to the previous one when that fails.</summary>
    public Task<Result> MakeMainAsync(RadioHost host) => OneAtATime(() => MakeMainCoreAsync(host));

    /// <summary>Simulator mode: the main radio stays open for the other tools. Refused while a tool is using it.</summary>
    public Task<Result> SimulateAsync() => OneAtATime(async () =>
    {
        if (Main.RadioIdInUse is not { } id || pipelines.Registry.Find(id) is not { } host)
            return new Result(true, "Already in simulator mode.");
        await AskTelemetryHubAsync(host);
        // A stream just stopped gives its lease back a moment later
        var until = DateTime.UtcNow + LeaseWait;
        while (pipelines.Scheduler.LeaseOn(id) != null && DateTime.UtcNow < until)
            await Task.Delay(50);
        if (pipelines.Scheduler.LeaseOn(id) is { } lease)
            return new Result(false, Busy(host, lease.Request.Owner));
        Main.EnterSimulator();
        return new Result(true, $"Simulator mode. {host.DisplayName} is free for other tools.");
    });

    /// <summary>Out of simulator mode: back to the radio it left, else any free radio on this computer.</summary>
    public Task<Result> UseRadioAsync() => OneAtATime(async () =>
    {
        if (Main.IsHardwareConnected)
            return new Result(true, Main.HardwareStatusMessage);
        Result? refused = null;
        if (Main.SimulatorChosen && Main.RadioIdBeforeSimulator is { } id
            && pipelines.Registry.Find(id) is { Profile.Enabled: true } host)
        {
            refused = await MakeMainCoreAsync(host);
            if (refused.Ok)
                return refused;
        }
        bool ok = await Task.Run(Main.TryConnectHardware);
        return new Result(ok, ok ? Main.HardwareStatusMessage : refused?.Message ?? Main.HardwareStatusMessage);
    });

    private async Task<Result> MakeMainCoreAsync(RadioHost host)
    {
        await AskTelemetryHubAsync(host);
        if (!pipelines.Release(host))
            return new Result(false, Busy(host, pipelines.Scheduler.LeaseOn(host.Id)?.Request.Owner));
        return await Task.Run(() =>
        {
            string? previous = Main.RadioIdInUse;
            if (previous != null)
                Main.DetachRadio($"switching to {host.DisplayName}");
            bool ok = host.Device is RemoteProbeRadio { DeviceId: { } deviceId }
                ? Main.UseProbe(deviceId)
                : Main.ConnectRadio(host.Device);
            if (ok)
                return new Result(true, $"{host.DisplayName} is now the main radio.");
            var failed = new Result(false, $"Could not make {host.DisplayName} the main radio: {Main.HardwareStatusMessage}");
            if (previous != null && pipelines.Registry.Find(previous) is { } back)
                Main.ConnectRadio(back.Device);
            return failed;
        });
    }

    /// <summary>Telemetry Hub keeps a radio for as long as nothing asks for it through the scheduler, which this doesn't.</summary>
    private Task AskTelemetryHubAsync(RadioHost host) =>
        pipelines.Scheduler.LeaseOn(host.Id)?.Request.Owner == TelemetryHubService.Owner ? telemetryHub.GiveBackAsync(host) : Task.CompletedTask;

    private static string Busy(RadioHost host, string? owner) =>
        $"{host.DisplayName} is busy with {owner ?? "a tool"}. Try again when it's done.";

    private async Task<Result> OneAtATime(Func<Task<Result>> change)
    {
        await _gate.WaitAsync();
        try { return await change(); }
        finally { _gate.Release(); }
    }
}