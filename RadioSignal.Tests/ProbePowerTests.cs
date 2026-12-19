using System;
using System.IO;
using System.Threading.Tasks;
using RadioSignal.Remote;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Under-voltage on a probe board: the supply monitor, the DeviceStatus flags on the link, and what the desktop shows.</summary>
public class ProbePowerTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private static byte[] Encode(ProbeDeviceStatus status, DateTime now)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
            ProbeProtocol.WriteDeviceStatus(w, status, now);
        return ms.ToArray();
    }

    [Fact]
    public void DeviceStatusRoundTripsWithPowerFlags()
    {
        var sent = new ProbeDeviceStatus(-1, false, ProbePowerFlags.UnderVoltageNow | ProbePowerFlags.UnderVoltageSinceStart, 3, T0);
        var body = Encode(sent, T0.AddSeconds(95));

        // Read on a desktop whose clock is 10 s ahead: the first event is placed by its age, not the probe's clock
        var read = ProbeProtocol.ReadDeviceStatus(body, T0.AddSeconds(105));

        Assert.NotNull(read);
        Assert.Equal(-1, read!.Value.BatteryPercent);
        Assert.True(read.Value.UnderVoltageNow);
        Assert.True(read.Value.UnderVoltageSinceStart);
        Assert.Equal(3, read.Value.UnderVoltageEvents);
        Assert.Equal(T0.AddSeconds(10), read.Value.FirstUnderVoltage);
    }

    [Fact]
    public void RadioPoweredDownFlag_RoundTrips_AndIsNotUnderVoltage()
    {
        var read = ProbeProtocol.ReadDeviceStatus(Encode(new ProbeDeviceStatus(-1, false, ProbePowerFlags.RadioPoweredDown), T0), T0);
        Assert.True(read!.Value.RadioPoweredDown);
        Assert.False(read.Value.UnderVoltageNow);
        Assert.False(read.Value.UnderVoltageSinceStart);
        Assert.Null(read.Value.FirstUnderVoltage);
    }

    [Fact]
    public void DeviceStatusWithoutEventsHasNoFirstTime()
    {
        var read = ProbeProtocol.ReadDeviceStatus(Encode(new ProbeDeviceStatus(80, true), T0), T0);
        Assert.Equal(new ProbeDeviceStatus(80, true), read);
    }

    [Fact]
    public void OlderProbesTwoByteStatusStillReads()
    {
        var read = ProbeProtocol.ReadDeviceStatus(new byte[] { 42, 1 }, T0);
        Assert.Equal(new ProbeDeviceStatus(42, true), read);
        Assert.False(read!.Value.UnderVoltageSinceStart);
        Assert.Null(ProbeProtocol.ReadDeviceStatus(new byte[] { 42 }, T0));
    }

    [Fact]
    public void NewStatusStartsWithWhatOlderDesktopsRead()
    {
        // An older desktop reads body[0] as the battery and body[1] as charging, and ignores the rest
        var body = Encode(new ProbeDeviceStatus(55, true, ProbePowerFlags.UnderVoltageNow, 1, T0), T0);
        Assert.Equal(55, (sbyte)body[0]);
        Assert.Equal(1, body[1]);
    }

    private sealed class FakeHwmon : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "rs-hwmon-" + Guid.NewGuid().ToString("N"));
        private readonly string _alarm;

        public FakeHwmon(bool withPiSensor = true)
        {
            var other = Directory.CreateDirectory(Path.Combine(Root, "hwmon0")).FullName;
            File.WriteAllText(Path.Combine(other, "name"), "cpu_thermal\n");
            var pi = Directory.CreateDirectory(Path.Combine(Root, "hwmon1")).FullName;
            File.WriteAllText(Path.Combine(pi, "name"), withPiSensor ? "rpi_volt\n" : "something_else\n");
            _alarm = Path.Combine(pi, "in0_lcrit_alarm");
            Alarm = false;
        }

        public bool Alarm { set => File.WriteAllText(_alarm, value ? "1\n" : "0\n"); }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SupplyMonitorCountsUnderVoltageEvents()
    {
        using var hwmon = new FakeHwmon();
        var now = T0;
        int changes = 0;
        using var monitor = new ProbeSupplyMonitor(hwmon.Root, clock: () => now);
        monitor.Changed += () => changes++;
        Assert.True(monitor.HasSensor);

        monitor.Poll();
        Assert.Equal(new ProbeDeviceStatus(-1, false), monitor.Status);

        hwmon.Alarm = true;
        monitor.Poll();
        Assert.Equal(new ProbeDeviceStatus(-1, false, ProbePowerFlags.UnderVoltageNow | ProbePowerFlags.UnderVoltageSinceStart, 1, T0), monitor.Status);

        monitor.Poll(); // still on: the same event
        now = T0.AddMinutes(1);
        hwmon.Alarm = false;
        monitor.Poll();
        Assert.Equal(new ProbeDeviceStatus(-1, false, ProbePowerFlags.UnderVoltageSinceStart, 1, T0), monitor.Status);

        hwmon.Alarm = true;
        monitor.Poll();
        Assert.Equal(2, monitor.Status!.Value.UnderVoltageEvents);
        Assert.Equal(T0, monitor.Status!.Value.FirstUnderVoltage);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void BoardWithoutTheSensorReportsNothing()
    {
        using var hwmon = new FakeHwmon(withPiSensor: false);
        using var monitor = new ProbeSupplyMonitor(hwmon.Root);
        monitor.Start();
        Assert.False(monitor.HasSensor);
        Assert.Null(monitor.Status);

        using var missing = new ProbeSupplyMonitor(Path.Combine(hwmon.Root, "nope"));
        Assert.Null(missing.Status);
    }

    private static ProbeDeviceStatus Uv(bool now, int events) => new(-1, false,
        (now ? ProbePowerFlags.UnderVoltageNow : 0) | (events > 0 ? ProbePowerFlags.UnderVoltageSinceStart : 0), events, events > 0 ? T0 : null);

    [Fact]
    public void WarningSettlesIntoANoteAfterTenQuietSeconds()
    {
        var tracker = new ProbePowerTracker();
        Assert.False(tracker.Update("pi", Uv(false, 0), T0));
        Assert.Equal(ProbePowerWarning.None, tracker.StateOf("pi", T0).Warning);

        Assert.True(tracker.Update("pi", Uv(true, 1), T0.AddSeconds(1))); // starts: one notice
        Assert.False(tracker.Update("pi", Uv(true, 1), T0.AddSeconds(3)));
        Assert.Equal(ProbePowerWarning.Now, tracker.StateOf("pi", T0.AddSeconds(3)).Warning);

        tracker.Update("pi", Uv(false, 1), T0.AddSeconds(5));
        Assert.Equal(ProbePowerWarning.Now, tracker.StateOf("pi", T0.AddSeconds(14)).Warning);
        var note = tracker.StateOf("pi", T0.AddSeconds(15));
        Assert.Equal(new ProbePowerState(ProbePowerWarning.Earlier, T0, 1), note);
    }

    [Fact]
    public void FlappingSupplyDoesNotRaiseAnotherNotice()
    {
        var tracker = new ProbePowerTracker();
        Assert.True(tracker.Update("pi", Uv(true, 1), T0));
        tracker.Update("pi", Uv(false, 1), T0.AddSeconds(2));
        Assert.False(tracker.Update("pi", Uv(true, 2), T0.AddSeconds(6))); // within 10 s: the same warning
        tracker.Update("pi", Uv(false, 2), T0.AddSeconds(8));
        Assert.Equal(ProbePowerWarning.Now, tracker.StateOf("pi", T0.AddSeconds(17)).Warning);
        Assert.Equal(new ProbePowerState(ProbePowerWarning.Earlier, T0, 2), tracker.StateOf("pi", T0.AddSeconds(18)));

        // Quiet for longer than the settle time: a new event is a new notice
        Assert.True(tracker.Update("pi", Uv(true, 3), T0.AddSeconds(40)));
    }

    [Fact]
    public void DismissHidesTheNoteUntilTheNextEvent()
    {
        var tracker = new ProbePowerTracker();
        tracker.Update("pi", Uv(true, 1), T0);
        tracker.Update("pi", Uv(false, 1), T0.AddSeconds(2));
        Assert.Equal(ProbePowerWarning.Earlier, tracker.StateOf("pi", T0.AddSeconds(20)).Warning);

        tracker.Dismiss("pi");
        tracker.Update("pi", Uv(false, 1), T0.AddSeconds(30));
        Assert.Equal(ProbePowerWarning.None, tracker.StateOf("pi", T0.AddSeconds(30)).Warning);

        Assert.True(tracker.Update("pi", Uv(true, 2), T0.AddSeconds(60))); // a new event: the full warning again
        Assert.Equal(ProbePowerWarning.Now, tracker.StateOf("pi", T0.AddSeconds(60)).Warning);
        tracker.Update("pi", Uv(false, 2), T0.AddSeconds(61));
        Assert.Equal(ProbePowerWarning.Earlier, tracker.StateOf("pi", T0.AddSeconds(80)).Warning);
    }

    [Fact]
    public void ProbeRestartClearsTheNoteAndTheDismissal()
    {
        var tracker = new ProbePowerTracker();
        tracker.Update("pi", Uv(true, 2), T0);
        tracker.Update("pi", Uv(false, 2), T0.AddSeconds(1));
        tracker.Dismiss("pi");

        tracker.Update("pi", Uv(false, 0), T0.AddSeconds(30)); // restarted, healthy
        Assert.Equal(ProbePowerWarning.None, tracker.StateOf("pi", T0.AddSeconds(30)).Warning);

        // After the restart its first event counts from 1 again, and the old dismissal doesn't hide it
        Assert.True(tracker.Update("pi", Uv(true, 1), T0.AddSeconds(40)));
        tracker.Update("pi", Uv(false, 1), T0.AddSeconds(41));
        Assert.Equal(ProbePowerWarning.Earlier, tracker.StateOf("pi", T0.AddSeconds(60)).Warning);
    }

    [Fact]
    public void ProbesAreTrackedApart()
    {
        var tracker = new ProbePowerTracker();
        tracker.Update("a", Uv(true, 1), T0);
        tracker.Update("b", Uv(false, 0), T0);
        Assert.Equal(ProbePowerWarning.Now, tracker.StateOf("a", T0).Warning);
        Assert.Equal(ProbePowerWarning.None, tracker.StateOf("b", T0).Warning);
        Assert.Equal(ProbePowerWarning.None, tracker.StateOf("unknown", T0).Warning);
    }

    [Fact]
    public async Task UnderVoltageReachesTheDesktopWithoutWaitingThirtySeconds()
    {
        using var hwmon = new FakeHwmon();
        using var monitor = new ProbeSupplyMonitor(hwmon.Root);
        monitor.Poll();
        var saved = ProbeSession.DeviceStatusPoll;
        ProbeSession.DeviceStatusPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            using var server = new ProbeServer(new RemoteProbeTests.ToneRadio(), port: 0, log: _ => { })
            {
                DeviceStatus = () => monitor.Status,
            };
            server.Start();
            using var probe = RemoteProbeRadio.Connect("127.0.0.1", server.Port);

            await WaitFor(() => probe.DeviceStatus is { } s && !s.UnderVoltageSinceStart);
            Assert.Equal(-1, probe.DeviceStatus!.Value.BatteryPercent);

            hwmon.Alarm = true;
            monitor.Poll();
            await WaitFor(() => probe.DeviceStatus is { UnderVoltageNow: true });
            Assert.Equal(1, probe.DeviceStatus!.Value.UnderVoltageEvents);
            Assert.NotNull(probe.DeviceStatus!.Value.FirstUnderVoltage);

            hwmon.Alarm = false;
            monitor.Poll();
            await WaitFor(() => probe.DeviceStatus is { UnderVoltageNow: false, UnderVoltageSinceStart: true });
        }
        finally
        {
            ProbeSession.DeviceStatusPoll = saved;
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException("The probe's status didn't arrive");
            await Task.Delay(20);
        }
    }
}
