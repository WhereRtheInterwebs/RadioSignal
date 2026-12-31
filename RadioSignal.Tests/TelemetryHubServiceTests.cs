using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RadioSignal;
using RadioSignal.Hardware;
using RadioSignal.TelemetryHub;
using RadioSignal.Protocols;
using RadioSignal.Radios;
using RadioSignal.Transmit;
using RadioSignalUI.Models;
using RadioSignalUI.Services.TelemetryHub;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Telemetry Hub from events on: devices, inbox, log, intervals, webhooks, MQTT, and the service with a radio.</summary>
public class TelemetryHubServiceTests
{
    private const string AcuRite = "AcuRite 606TX";
    private const string AcuRiteBits = "00111110100000000111011100011101";
    private const string Fan = "TelemetryHub Test 12";
    private static readonly DateTime T0 = new(2026, 12, 29, 14, 0, 0, DateTimeKind.Utc);

    static TelemetryHubServiceTests()
    {
        // Two devices share its 12 bits, laid out differently. Its timings are far from every real protocol's
        PacketFieldDefinition F(string name, int at, int bits, PacketFieldType type = PacketFieldType.UnsignedInt, Dictionary<string, string>? map = null) =>
            new() { Name = name, BitOffset = at, BitLength = bits, FieldType = type, EnumMap = map };
        ProtocolDecoderEngine.RegisterSignature(new ProtocolSignature
        {
            Name = Fan,
            TeShortUs = 4000,
            TeLongUs = 8000,
            SyncMinUs = 1,
            SyncMaxUs = 2,
            ValidBitLengths = new[] { 12 },
            Fields = new[] { F("Data", 0, 12, PacketFieldType.Hex) },
            FieldLayouts = new[]
            {
                new PacketFieldLayout
                {
                    Name = "Fan remote",
                    Fields = new[] { F("Address", 0, 5), F("Toggle", 5, 1, PacketFieldType.Boolean),
                        F("Button", 6, 6, PacketFieldType.Enum, new() { ["1"] = "Light", ["2"] = "Fan \"high\"" }) },
                },
                new PacketFieldLayout { Name = "Lamp remote", Fields = new[] { F("Channel", 0, 8), F("Key", 8, 4) } },
            },
        });
    }

    private static string FanBits(int address, int toggle, int button) =>
        Convert.ToString(address, 2).PadLeft(5, '0') + toggle + Convert.ToString(button, 2).PadLeft(6, '0');

    private static WatchDevice FanDevice(int address = 19) => new()
    {
        Id = "fan" + address,
        Name = "Fan " + address,
        Protocol = Fan,
        Layout = "Fan remote",
        Identity = new Dictionary<string, string> { ["Address"] = address.ToString() },
        Keep = new[] { "Button" },
        Kind = WatchDeviceKind.Remote,
    };

    private static WatchDevice Station(string id = "station") => new()
    {
        Id = id,
        Name = "Outdoor sensor",
        Protocol = AcuRite,
        Identity = PacketMatcher.Guess(AcuRite, AcuRiteBits).Identity,
        Keep = new[] { "Temperature" },
    };

    private static DeviceEvent Event(WatchDevice device, string bits, DateTime? utc = null) =>
        new(Guid.NewGuid(), utc ?? T0, device, PacketMatcher.Read(device.Protocol, device.Layout, bits)!.Fields);

    /// <summary>The AcuRite packet with another temperature or ID, its checksum right again.</summary>
    private static string Weather(string temperature, string? id = null)
    {
        var signature = ProtocolDecoderEngine.FindSignature(AcuRite)!;
        var values = PacketMatcher.Read(AcuRite, null, AcuRiteBits)!.Fields.ToDictionary(f => f.Name, f => f.Value);
        values.Remove("Battery");
        values["Temperature"] = temperature;
        if (id != null)
            values[values.Keys.First(k => k.Contains("ID"))] = id;
        return PacketDissectorEngine.PackAndSynthesize(signature, values, AcuRiteBits).Binary;
    }

    private static PacketEvent Heard(string protocol, string bits, DateTime utc, string watch = "w", int copies = 2)
    {
        PacketEvent? result = null;
        var grouper = new PacketEventGrouper { CopiesNeeded = _ => copies, Trusted = e => result = e };
        for (int i = 0; i < copies; i++)
            grouper.Add(new PacketCopy
            {
                WatchId = watch,
                Protocol = protocol,
                Bits = bits,
                StartUtc = utc.AddMilliseconds(i * 60),
                EndUtc = utc.AddMilliseconds(i * 60 + 50),
                FrequencyMHz = 433.92,
                Packet = new DecodedPacket { ProtocolName = protocol, Binary = bits },
                Burst = new SignalBurst { Channel = 0, FirstSample = 0, Samples = new Dsp.ComplexF[3000], SampleRateHz = 300_000, PeakPower = 100, NoisePower = 1, IsLast = true },
            });
        return result!;
    }

    // ---- Matching ----

    [Fact]
    public void TwoRemotesWithOneProtocolAndDifferentLayouts_AreToldApart()
    {
        var lamp = new WatchDevice { Id = "lamp", Name = "Lamp", Protocol = Fan, Layout = "Lamp remote", Identity = new Dictionary<string, string> { ["Channel"] = "200" } };
        var devices = new[] { FanDevice(), lamp };
        Assert.Equal("fan19", PacketMatcher.Match(devices, Fan, FanBits(19, 1, 1)).Device!.Id);
        Assert.Equal("Light", PacketMatcher.Match(devices, Fan, FanBits(19, 0, 1)).Reading!.Field("Button")!.Value);
        Assert.Equal("lamp", PacketMatcher.Match(devices, Fan, "110010000001").Device!.Id);
        Assert.Null(PacketMatcher.Match(devices, Fan, FanBits(3, 0, 1)).Device);
    }

    [Fact]
    public void TheDeviceWithMoreIdentityBitsWins_AndATieIsAConflict()
    {
        string bits = FanBits(19, 1, 1); // the first 8 bits are 156
        var lamp = new WatchDevice { Id = "lamp", Name = "Lamp", Protocol = Fan, Layout = "Lamp remote", Identity = new Dictionary<string, string> { ["Channel"] = Convert.ToInt32(bits[..8], 2).ToString() } };
        Assert.Equal("lamp", PacketMatcher.Match(new[] { FanDevice(), lamp }, Fan, bits).Device!.Id);

        var twin = FanDevice() with { Id = "twin" };
        var match = PacketMatcher.Match(new[] { FanDevice(), twin }, Fan, bits);
        Assert.Null(match.Device);
        Assert.Equal(2, match.Conflict.Count);
    }

    [Fact]
    public void ADeviceWhoseLayoutIsGone_MatchesNothing()
    {
        var gone = FanDevice() with { Layout = "Renamed" };
        Assert.True(PacketMatcher.IsLayoutMissing(gone));
        Assert.False(PacketMatcher.IsLayoutMissing(FanDevice()));
        Assert.Null(PacketMatcher.Match(new[] { gone }, Fan, FanBits(19, 0, 1)).Device);
    }

    [Theory]
    [InlineData("Hormann HSM", "101001011100001100001111")] // 24 bits: bytes
    [InlineData("Linear", "101001011100")]                  // 12 bits: nibbles
    public async Task AProtocolWithoutFields_CanBeADevice_ToldByItsSlices(string protocol, string bits)
    {
        Assert.Empty(ProtocolDecoderEngine.FindSignature(protocol)!.Fields);
        var first = PacketMatcher.Read(protocol, null, bits)!.Fields[0];
        var device = new WatchDevice { Id = "d", Name = "Gate", Protocol = protocol, Identity = new Dictionary<string, string> { [first.Name] = PacketMatcher.IdentityValue(first) } };
        Assert.False(PacketMatcher.IsLayoutMissing(device));
        await using (var bench = new Bench())
            Assert.Null(bench.Service.Validate(device));

        Assert.Equal("d", PacketMatcher.Match(new[] { device }, protocol, bits).Device?.Id);
        Assert.Null(PacketMatcher.Match(new[] { device }, protocol, "0000" + bits[4..]).Device);
        Assert.True(PacketMatcher.IsLayoutMissing(device with { Identity = new Dictionary<string, string> { ["Button"] = "1" } }));
    }

    [Fact]
    public void AnUnknownStation_StaysOneSender_WhenItsTemperatureChanges()
    {
        string a = PacketMatcher.Guess(AcuRite, Weather("4.2")).Key, b = PacketMatcher.Guess(AcuRite, Weather("5.0")).Key;
        Assert.NotEqual(Weather("4.2"), Weather("5.0"));
        Assert.Equal(a, b);
        Assert.NotEqual(a, PacketMatcher.Guess(AcuRite, Weather("4.2", "99")).Key);
        Assert.True(PacketMatcher.LooksLikeIdentity("DeviceId") && PacketMatcher.LooksLikeIdentity("House code") && PacketMatcher.LooksLikeIdentity("sensor_id"));
        Assert.False(PacketMatcher.LooksLikeIdentity("Humidity") || PacketMatcher.LooksLikeIdentity("Button"));
    }

    // ---- Intervals ----

    [Fact]
    public void ASensorIsOverdue_OnlyAfterTimeItWasListenedFor()
    {
        var learner = new IntervalLearner();
        for (int i = 0; i < 10; i++)
            learner.Heard(T0.AddSeconds(i * 30));
        var last = T0.AddSeconds(270);
        Assert.Equal(30, learner.Interval!.Value.TotalSeconds, 3);
        Assert.False(learner.IsOverdue(last.AddSeconds(100)));
        Assert.True(learner.IsOverdue(last.AddSeconds(130)));

        // The Oscilloscope had the radio for an hour
        learner.Gap(last.AddSeconds(10), null);
        Assert.False(learner.IsOverdue(last.AddSeconds(3600)));
        learner.GapEnded(last.AddSeconds(3610));
        Assert.False(learner.IsOverdue(last.AddSeconds(3700)));
        Assert.True(learner.IsOverdue(last.AddSeconds(3735)));

        // And the hour is not taken for an interval
        learner.Heard(last.AddSeconds(3740));
        Assert.Equal(30, learner.Interval!.Value.TotalSeconds, 3);
        Assert.False(learner.IsOverdue(last.AddSeconds(3800)));
    }

    [Fact]
    public void AnIrregularSender_IsNeverOverdue()
    {
        var learner = new IntervalLearner();
        double at = 0;
        foreach (double gap in new[] { 5.0, 400, 31, 90, 7, 1200, 60, 3, 250, 800 })
            learner.Heard(T0.AddSeconds(at += gap));
        Assert.Null(learner.Interval);
        Assert.False(learner.IsOverdue(T0.AddDays(3)));
    }

    // ---- Templates and triggers ----

    [Fact]
    public void Placeholders_AreEscapedForWhereTheyLand()
    {
        var press = Event(FanDevice() with { Name = "Tom & Ann" }, FanBits(19, 0, 2));
        Assert.Equal("http://x/?b=Fan%20%22high%22&n=Tom%20%26%20Ann", PacketTemplate.Fill("http://x/?b={{Button}}&n={{ device }}", press, TemplateContext.Url));
        using var json = JsonDocument.Parse(PacketTemplate.Fill("{\"b\":\"{{Button}}\",\"raw\":{{button.raw}},\"t\":\"{{time}}\"}", press, TemplateContext.Json));
        Assert.Equal("Fan \"high\"", json.RootElement.GetProperty("b").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("raw").GetInt32());
        Assert.Equal("2026-12-29T14:00:00Z", json.RootElement.GetProperty("t").GetString());

        var reading = Event(Station(), Weather("4.2"));
        Assert.Equal("4.2", PacketTemplate.Fill("{{Temperature}}", reading, TemplateContext.Text));
        Assert.Contains("°C", PacketTemplate.Fill("{{Temperature.text}}", reading, TemplateContext.Text));
        Assert.Equal("{{Temprature}}", PacketTemplate.UnknownPlaceholder("{{device}} {{Temprature}}", new[] { "Temperature" }));
    }

    [Fact]
    public void AThreshold_FiresOnCrossing_AndAgainOnlyAfterComingBackPastTheMargin()
    {
        var hook = new Webhook { Trigger = WebhookTrigger.CrossesBelow, Field = "Temperature", Threshold = 2, Margin = 1 };
        var station = Station() with { Webhooks = new[] { hook } };
        var triggers = new WebhookTriggers();
        DeviceEvent? before = null;
        var fired = new List<string>();
        foreach (string t in new[] { "1.0", "4.0", "1.9", "2.1", "1.5", "3.1", "1.0" })
        {
            var e = Event(station, Weather(t));
            if (triggers.OnEvent(e, before).Count > 0)
                fired.Add(t);
            before = e;
        }
        Assert.Equal(new[] { "1.9", "1.0" }, fired);
    }

    [Fact]
    public void Triggers_LookAtTheField_AndKeepTheirDistance()
    {
        Webhook Hook(WebhookTrigger t, string value = "", int every = 0) => new() { Id = t + value, Trigger = t, Field = "Button", Value = value, MinIntervalSeconds = every };
        var fan = FanDevice() with { Webhooks = new[] { Hook(WebhookTrigger.EveryEvent, every: 60), Hook(WebhookTrigger.FieldChanged), Hook(WebhookTrigger.FieldEquals, "light") } };
        var triggers = new WebhookTriggers();
        var light = Event(fan, FanBits(19, 0, 1));
        Assert.Equal(new[] { "EveryEvent", "FieldEqualslight" }, triggers.OnEvent(light, null).Select(h => h.Id));
        var high = Event(fan, FanBits(19, 0, 2), T0.AddSeconds(10));
        Assert.Equal(new[] { "FieldChanged" }, triggers.OnEvent(high, light).Select(h => h.Id));
        Assert.Equal(new[] { "EveryEvent" }, triggers.OnEvent(Event(fan, FanBits(19, 1, 2), T0.AddSeconds(61)), high).Select(h => h.Id));
    }

    // ---- Webhook delivery ----

    private sealed class FakeHttp : HttpMessageHandler
    {
        public ConcurrentQueue<(string Method, string Url, string Body, string? Auth, string? Type)> Calls { get; } = new();
        public Func<int, HttpStatusCode> Answer { get; set; } = _ => HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancel);
            Calls.Enqueue((request.Method.Method, request.RequestUri!.AbsoluteUri, body,
                request.Headers.TryGetValues("Authorization", out var a) ? a.First() : null, request.Content?.Headers.ContentType?.MediaType));
            return new HttpResponseMessage(Answer(Calls.Count));
        }
    }

    [Fact]
    public async Task AWebhook_IsRetriedOnServerErrors_ButNotOnRefusals()
    {
        var http = new FakeHttp { Answer = n => n < 3 ? HttpStatusCode.BadGateway : HttpStatusCode.NoContent };
        var pauses = new List<TimeSpan>();
        using var sender = new WebhookSender(http, () => T0, (t, _) => { pauses.Add(t); return Task.CompletedTask; });
        var hook = new Webhook
        {
            Url = "https://example.test/{{Button}}",
            Body = "{\"id\":\"{{eventId}}\"}",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret" },
        };
        await sender.Send(hook, Event(FanDevice(), FanBits(19, 0, 1)));
        Assert.Equal(3, http.Calls.Count);
        Assert.Single(http.Calls.Select(c => c.Body).Distinct()); // the same event id each time
        var call = http.Calls.First();
        Assert.Equal(("POST", "https://example.test/Light", "Bearer secret", "application/json"), (call.Method, call.Url, call.Auth, call.Type));
        Assert.True(pauses.SequenceEqual(pauses.Order()) && pauses.Count == 2);
        Assert.True(sender.CallsOf(hook.Id).Single() is { Ok: true, Attempts: 3 });

        http.Calls.Clear();
        http.Answer = _ => HttpStatusCode.NotFound;
        await sender.Send(hook, Event(FanDevice(), FanBits(19, 0, 1)));
        Assert.Single(http.Calls);
        http.Calls.Clear();
        http.Answer = _ => HttpStatusCode.Found;
        await sender.Send(hook, Event(FanDevice(), FanBits(19, 0, 1)));
        Assert.Single(http.Calls);
        Assert.Contains("redirect", sender.CallsOf(hook.Id)[0].Result);
    }

    [Fact]
    public async Task ACallThatWaitedTooLong_IsDropped()
    {
        var now = T0;
        var http = new FakeHttp { Answer = _ => HttpStatusCode.ServiceUnavailable };
        using var sender = new WebhookSender(http, () => now, (_, _) => { now += TimeSpan.FromMinutes(6); return Task.CompletedTask; });
        await sender.Send(new Webhook { Id = "h", Url = "http://example.test/" }, Event(FanDevice(), FanBits(19, 0, 1)));
        Assert.Single(http.Calls);
        Assert.Contains("5 minutes", sender.CallsOf("h").Single().Result);
    }

    [Theory]
    [InlineData("ftp://x/", "", "http")]
    [InlineData("http://{{Button}}.example/", "", "host")]
    [InlineData("http://x/{{Nope}}", "", "Nope")]
    [InlineData("http://x/", "{\"a\": {{device}", "JSON")]
    [InlineData("http://x/{{Button}}", "{\"a\": \"{{device}}\", \"n\": {{Button.raw}}}", null)]
    public void AWebhook_IsCheckedOnSaving(string url, string body, string? problem)
    {
        string? found = WebhookSender.Validate(new Webhook { Url = url, Body = body }, new[] { "Button" });
        if (problem == null) Assert.Null(found);
        else Assert.Contains(problem, found);
    }

    // ---- MQTT ----

    private sealed class FakeBroker
    {
        public ConcurrentDictionary<string, string> Retained { get; } = new();
        public ConcurrentQueue<(string Topic, string Payload, bool Retain)> Log { get; } = new();
        public bool Up { get; set; } = true;

        public sealed class Link(FakeBroker broker) : IMqttLink
        {
            public bool IsConnected { get => field && broker.Up; private set; }
            public Task ConnectAsync(MqttSettings settings, string willTopic, CancellationToken cancel)
            {
                if (!broker.Up) throw new InvalidOperationException("down");
                IsConnected = true;
                return Task.CompletedTask;
            }
            public Task PublishAsync(string topic, string payload, bool retain, CancellationToken cancel)
            {
                if (!IsConnected) throw new InvalidOperationException("not connected");
                broker.Log.Enqueue((topic, payload, retain));
                if (retain && payload.Length == 0) broker.Retained.TryRemove(topic, out _);
                else if (retain) broker.Retained[topic] = payload;
                return Task.CompletedTask;
            }
            public Task DisconnectAsync() { IsConnected = false; return Task.CompletedTask; }
            public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
        }
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Mqtt_KeepsReadings_NotPresses_AndClearsWhatIsRemoved()
    {
        var broker = new FakeBroker();
        IReadOnlyList<string> topics = Array.Empty<string>();
        await using var mqtt = new MqttPublisher(() => topics, t => topics = t, () => new FakeBroker.Link(broker), () => T0);
        var settings = new MqttSettings { Enabled = true, Host = "broker" };
        var station = Station() with { PublishMqtt = true };
        var fan = FanDevice() with { PublishMqtt = true };
        mqtt.Configure(settings, new[] { station, fan }, running: true);
        await Until(() => broker.Retained.GetValueOrDefault(MqttPublisher.StatusTopic) == "online", "connect");

        mqtt.Publish(Event(station, Weather("4.2")));
        mqtt.Publish(Event(fan, FanBits(19, 0, 1)));
        await Until(() => broker.Log.Any(m => m.Topic == MqttPublisher.StateTopic("fan19")), "press");
        await Until(() => broker.Retained.ContainsKey(MqttPublisher.StateTopic("station")), "reading");
        Assert.False(broker.Retained.ContainsKey(MqttPublisher.StateTopic("fan19")));
        using (var state = JsonDocument.Parse(broker.Retained[MqttPublisher.StateTopic("station")]))
            Assert.Equal(4.2, state.RootElement.GetProperty("Temperature").GetDouble());
        using (var press = JsonDocument.Parse(broker.Log.First(m => m.Topic == MqttPublisher.StateTopic("fan19")).Payload))
            Assert.Equal("Light", press.RootElement.GetProperty("event_type").GetString());

        // Home Assistant finds both by itself
        var sensor = broker.Retained.Single(r => r.Key.StartsWith("homeassistant/sensor/"));
        using (var config = JsonDocument.Parse(sensor.Value))
        {
            Assert.Equal("temperature", config.RootElement.GetProperty("device_class").GetString());
            Assert.Equal("{{ value_json['Temperature'] }}", config.RootElement.GetProperty("value_template").GetString());
        }
        using (var config = JsonDocument.Parse(broker.Retained.Single(r => r.Key.StartsWith("homeassistant/event/")).Value))
            Assert.Equal(new[] { "Light", "Fan \"high\"", "other" }, config.RootElement.GetProperty("event_types").EnumerateArray().Select(t => t.GetString()));

        mqtt.SetOverdue("station", true);
        await Until(() => broker.Retained[MqttPublisher.AvailabilityTopic("station")] == "offline", "overdue");

        mqtt.Configure(settings, new[] { fan }, running: false);
        await Until(() => broker.Retained[MqttPublisher.StatusTopic] == "offline" && !broker.Retained.Keys.Any(k => k.Contains("station")), "removal");
        Assert.DoesNotContain(topics, t => t.Contains("station"));
        Assert.Contains(topics, t => t.Contains("fan19"));
    }

    [Fact]
    public async Task Mqtt_ClearsTheTopicsFromPacketWatch()
    {
        var broker = new FakeBroker();
        IReadOnlyList<string> topics = new[] { "radiosignal/packet-watch/station/availability", "radiosignal/packet-watch/station/state" };
        foreach (string topic in topics.Append("radiosignal/packet-watch/status"))
            broker.Retained[topic] = "online";
        await using var mqtt = new MqttPublisher(() => topics, t => topics = t, () => new FakeBroker.Link(broker), () => T0);
        mqtt.Configure(new MqttSettings { Enabled = true, Host = "broker" }, new[] { Station() with { PublishMqtt = true } }, running: true);
        await Until(() => broker.Retained.GetValueOrDefault("radiosignal/telemetry-hub/status") == "online", "connect");
        Assert.DoesNotContain(broker.Retained.Keys, k => k.Contains("packet-watch"));
        Assert.Equal("online", broker.Retained["radiosignal/telemetry-hub/station/availability"]);
        Assert.DoesNotContain(topics, t => t.Contains("packet-watch"));
    }

    [Fact]
    public async Task Mqtt_AfterAnOutage_SendsTheLatestReading_AndNoOldPresses()
    {
        var broker = new FakeBroker { Up = false };
        IReadOnlyList<string> topics = Array.Empty<string>();
        await using var mqtt = new MqttPublisher(() => topics, t => topics = t, () => new FakeBroker.Link(broker), () => T0);
        var station = Station() with { PublishMqtt = true };
        var fan = FanDevice() with { PublishMqtt = true };
        mqtt.Configure(new MqttSettings { Enabled = true, Host = "broker" }, new[] { station, fan }, running: true);
        await Until(() => mqtt.Status.StartsWith("Not connected"), "refusal");
        mqtt.Publish(Event(station, Weather("4.2")));
        mqtt.Publish(Event(station, Weather("7.0")));
        mqtt.Publish(Event(fan, FanBits(19, 0, 1)));
        broker.Up = true;
        await Until(() => broker.Retained.ContainsKey(MqttPublisher.StateTopic("station")), "reading after reconnect", 15);
        Assert.Contains("7", broker.Retained[MqttPublisher.StateTopic("station")]);
        Assert.DoesNotContain(broker.Log, m => m.Topic == MqttPublisher.StateTopic("fan19"));
    }

    // ---- The service ----

    /// <summary>A radio that plays the same second or two of air over and over, in real time.</summary>
    private sealed class PlayingRadio : IRadioDevice
    {
        private readonly Func<double, double, byte[]> _air;
        public PlayingRadio(string serial, Func<double, double, byte[]> air) => (Serial, _air) = (serial, air);
        public RadioKind Kind => RadioKind.RtlSdr;
        public string? Serial { get; }
        public RadioCapabilities Capabilities { get; } = new() { Receive = new FrequencyRange(24, 1766), MinSampleRateMHz = 0.25, MaxSampleRateMHz = 3.2, UsableBandwidthFraction = 0.85 };
        public string Name => "RTL " + Serial;
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => false;
        public double CarrierFrequencyMHz { get; set; }
        double IRadioDevice.CarrierFrequencyMHz { set => CarrierFrequencyMHz = value; }
        public double SampleFrequencyMHz { get; set; } = 2.4;
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { get; set; }
        double IRadioDevice.LNAGainDb { set => LNAGainDb = value; }
        public double VGAGainDb { get; set; }
        double IRadioDevice.VGAGainDb { set => VGAGainDb = value; }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public int Starts;
        public IRadioRxStream StartRx(bool enableAmp)
        {
            Interlocked.Increment(ref Starts);
            return new Stream(_air(CarrierFrequencyMHz, SampleFrequencyMHz), SampleFrequencyMHz);
        }
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }

        private sealed class Stream(byte[] iq, double rateMHz) : IRadioRxStream
        {
            private volatile bool _disposed;
            private int _at;
            public void Read(byte[] buffer)
            {
                Thread.Sleep((int)(buffer.Length / 2 / (rateMHz * 1e6) * 1000));
                ObjectDisposedException.ThrowIf(_disposed, this);
                for (int i = 0; i < buffer.Length; i++)
                    buffer[i] = iq[(_at + i) % iq.Length];
                _at = (_at + buffer.Length) % iq.Length;
            }
            public long DroppedTransfers => 0;
            public double RingFill => 0;
            public RxTransferLog? TransferLog => null;
            public void Dispose() => _disposed = true;
        }
    }

    private static byte[] StationAir(double centerMHz, double rateMHz)
    {
        var signature = ProtocolDecoderEngine.FindSignature(AcuRite)!;
        var tx = TxModulator.GenerateTxBuffer(PacketDissectorEngine.SynthesizeTimingsForSignature(signature, AcuRiteBits, 1), rateMHz * 1e6, false, 0, 0, out _, offsetHz: (433.92 - centerMHz) * 1e6);
        var iq = new byte[(int)(rateMHz * 1e6 * 1.5) * 2];
        var random = new Random(3);
        for (int i = 0; i < iq.Length; i++)
            iq[i] = (byte)(sbyte)(random.Next(-2, 3) + (i >= 600_000 && i - 600_000 < tx.Length ? (sbyte)tx[i - 600_000] / 4 : 0));
        return iq;
    }

    private sealed class Bench : IAsyncDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "telemetry-hub-test-" + Guid.NewGuid().ToString("N"));
        public RadioRegistry Registry { get; } = new();
        public RadioScheduler Scheduler { get; }
        public RadioPipelines Pipelines { get; }
        public FakeHttp Http { get; } = new();
        public TelemetryHubService Service { get; private set; }
        public DateTime? Now { get; set; }

        public Bench(params IRadioDevice[] radios)
        {
            Scheduler = new RadioScheduler(Registry);
            foreach (var radio in radios)
                Registry.Add(radio);
            Pipelines = new RadioPipelines(new RadioPipeline(98.0, Registry, Scheduler, () => null));
            Service = Make();
        }

        private TelemetryHubService Make() => new(Pipelines, Directory, webhooks: new WebhookSender(Http), utcNow: () => Now ?? DateTime.UtcNow);

        public async Task RestartAsync()
        {
            await Service.DisposeAsync();
            Service = Make();
        }

        public void Hear(string protocol, string bits, DateTime? utc = null, int copies = 2) =>
            Service.Handle(Heard(protocol, bits, utc ?? DateTime.UtcNow, copies: copies), "RTL", new WatchSegment(434.3, 2.4, new[] { new WatchChannel("w", 433.92, 200) }));

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Pipelines.Dispose();
            Scheduler.Dispose();
            Registry.Dispose();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }

    [Fact]
    public async Task AWatch_LogsTheStation_PausesForTheListeningPost_AndGoesOnAfterwards()
    {
        await using var bench = new Bench(new PlayingRadio("1", StationAir));
        var service = bench.Service;
        service.Update(s => s with { Watches = new[] { new WatchSpec { Id = "w", Protocols = new[] { AcuRite } } } });
        service.SaveDevice(Station());
        await service.StartAsync();
        await Until(() => service.Devices[0].Logged != null, "the first packet", 15);
        var first = service.Log.Events("station")[0];
        Assert.Equal(AcuRiteBits, first.Bits);
        Assert.Equal("Temperature", Assert.Single(first.Values).Name);
        Assert.Equal(RadioPriority.Monitor, bench.Scheduler.Leases.Single().Request.Priority);

        // Background listening takes the radio at once
        using (await bench.Scheduler.AcquireAsync(new RadioRequest { Owner = "Listening Post", Priority = RadioPriority.Background, Preemptible = true }).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            await Until(() => !service.IsListening && service.Status.Contains("Listening Post"), "the pause");
        }
        await Until(() => service.IsListening, "listening again");
        var gap = service.Log.Coverage(DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow, "w", gapsOnly: true)[0];
        Assert.Contains("Listening Post", gap.Reason);
        Assert.NotNull(gap.ToUtc);

        await service.StopAsync();
        Assert.Empty(bench.Scheduler.Leases);
        Assert.False(service.Settings.Running);
        Assert.Equal("Stopped", service.Log.Coverage(DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1), "w")[0].Reason);
    }

    [Fact]
    public async Task ItResumesAfterARestart_AndGivesARadioBackWhenAsked()
    {
        await using var bench = new Bench(new PlayingRadio("1", StationAir));
        bench.Service.Update(s => s with { Watches = new[] { new WatchSpec { Id = "w", Protocols = new[] { AcuRite } } } });
        await bench.Service.StartAsync();
        await Until(() => bench.Service.IsListening, "listening");
        await bench.RestartAsync();
        Assert.Equal("RadioSignal was closed", bench.Service.Log.Coverage(DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1), "w")[0].Reason);
        await bench.Service.ResumeAsync();
        await Until(() => bench.Service.IsListening, "listening after the restart");

        await bench.Service.GiveBackAsync(bench.Registry.Hosts[0]);
        Assert.Empty(bench.Scheduler.Leases);
        await Task.Delay(1000);
        Assert.Empty(bench.Scheduler.Leases); // left alone long enough to be taken
        Assert.Equal("Waiting for a radio", bench.Service.Segments[0].Status); // free but set aside: it keeps the reason it has
    }

    [Fact]
    public async Task WithOneRadio_TheFirstWatchIsServed_AndTheOtherSaysWhy()
    {
        await using var bench = new Bench(new PlayingRadio("1", StationAir));
        var service = bench.Service;
        service.Update(s => s with { Watches = new[] { new WatchSpec { Id = "a", LowMHz = 868.3, HighMHz = 868.3 }, new WatchSpec { Id = "b" } } });
        await service.StartAsync();
        await Until(() => service.IsListening, "listening");
        await Task.Delay(300);
        Assert.Equal(new[] { true, false }, service.Segments.Select(s => s.Listening));
        Assert.StartsWith("No radio free", service.Segments[1].Status);

        // Moving the second to the front gives it the radio
        service.Update(s => s with { Watches = s.Watches.Reverse().ToArray() });
        await Until(() => service.Segments.Count == 2 && service.Segments[0] is { Listening: true } first && first.Segment.WatchIds[0] == "b", "the new order");
    }

    [Fact]
    public async Task AGain_IsSetLive_ForThatRadioInTheWatchesItServes_AndRemembered()
    {
        var radio = new PlayingRadio("1", StationAir);
        await using var bench = new Bench(radio);
        var service = bench.Service;
        // One gain for all radios, from before each had its own: an RTL-SDR uses the sum
        service.Update(s => s with { Watches = new[] { new WatchSpec { Id = "a", Gain = new WatchGain(24, 14, true) }, new WatchSpec { Id = "b", LowMHz = 434.2, HighMHz = 434.2 }, new WatchSpec { Id = "far", LowMHz = 868.3, HighMHz = 868.3 } } });
        await service.StartAsync();
        await Until(() => service.IsListening, "listening");
        Assert.Equal(38, radio.LNAGainDb + radio.VGAGainDb);
        var state = service.Segments[0].Gain!;
        Assert.Equal(new WatchGain(38, 0, false), state.Gain);

        service.SetGain(state.RadioId, new WatchGain(99, 0, true));
        await Until(() => radio.LNAGainDb == WatchGain.RtlMaxDb, "the new gain, within the radio's range");
        service.SetGain(state.RadioId, new WatchGain(20, 0, false));
        await Until(() => radio.LNAGainDb == 20, "the next gain");
        await Task.Delay(300);
        Assert.Equal(1, radio.Starts); // the stream went on
        Assert.False(service.Segments[0].Gain!.Refused);

        await bench.RestartAsync();
        service = bench.Service;
        string key = WatchGain.KeyFor(state.RadioId, RadioKind.RtlSdr);
        Assert.Equal(new[] { true, true, false }, service.Settings.Watches.Select(w => w.Gains.ContainsKey(key)));
        await service.ResumeAsync();
        await Until(() => service.IsListening, "listening after the restart");
        Assert.Equal(20, radio.LNAGainDb + radio.VGAGainDb);

        // Another radio, or another kind in the same probe, is not touched by it
        Assert.Equal(new WatchGain(24, 14, true), WatchGain.Of(service.Settings.Watches, state.RadioId, RadioKind.HackRf));
    }

    [Fact]
    public async Task AnUnknownSender_AlertsOnce_AndNamingItMakesItsPacketsHistory()
    {
        await using var bench = new Bench();
        var service = bench.Service;
        var now = DateTime.UtcNow;
        bench.Hear(AcuRite, Weather("4.2"), now.AddMinutes(-2));
        bench.Hear(AcuRite, Weather("5.0"), now.AddMinutes(-1));
        Assert.Equal(1, service.NewSenders);
        var sender = Assert.Single(service.Inbox);
        Assert.Equal(2, sender.Events);
        Assert.True(service.HasSignal(sender.Key));
        service.MarkInboxSeen();
        Assert.Equal(0, service.NewSenders);

        service.SaveDevice(Station());
        Assert.Empty(service.Inbox);
        Assert.False(service.HasSignal(sender.Key));
        Assert.Equal(new[] { "5.0", "4.2" }, service.Log.Events("station").Select(e => e.Values.Single().Value));
        Assert.Equal("5.0", service.Devices[0].Latest!.Field("Temperature")!.Value);
        string csv = TelemetryHubLog.ToCsv(service.Log.Events("station"), _ => "=Out,door");
        Assert.Contains("\"'=Out,door\"", csv);
    }

    [Fact]
    public async Task IgnoringASender_EndsItsAlertsAndEntries_ButNamedDevicesAreStillHeard()
    {
        await using var bench = new Bench();
        var service = bench.Service;
        bench.Hear(AcuRite, Weather("4.2", "99"));
        service.Ignore(service.Inbox.Single(), IgnoreScope.Sender);
        bench.Hear(AcuRite, Weather("6.0", "99"));
        Assert.Empty(service.Inbox);
        Assert.Empty(service.Log.Events());
        bench.Hear(AcuRite, Weather("6.0", "100"));
        Assert.Single(service.Inbox);

        service.Ignore(service.Inbox.Single(), IgnoreScope.Protocol);
        bench.Hear(AcuRite, Weather("6.0", "101"));
        Assert.Empty(service.Inbox);
        service.SaveDevice(Station());
        bench.Hear(AcuRite, AcuRiteBits);
        Assert.Single(service.Log.Events("station"));

        foreach (var rule in service.Settings.Ignored)
            service.StopIgnoring(rule.Id);
        bench.Hear(AcuRite, Weather("6.0", "99"));
        Assert.Single(service.Inbox);
    }

    [Fact]
    public async Task RemovingASender_KeepsItsPackets_AndItComesBackWhenHeardAgain()
    {
        await using var bench = new Bench();
        var service = bench.Service;
        bench.Hear(AcuRite, Weather("4.2", "99"));
        bench.Hear(AcuRite, Weather("5.0", "100"));
        var sender = service.Inbox.Single(s => s.Bits == Weather("4.2", "99"));
        service.RemoveFromInbox(sender);
        Assert.NotEqual(sender.Key, Assert.Single(service.Inbox).Key);
        Assert.Equal(1, service.NewSenders);
        Assert.False(service.HasSignal(sender.Key));
        Assert.Equal(2, service.Log.Events().Count);
        Assert.Empty(service.Settings.Ignored);

        bench.Hear(AcuRite, Weather("6.0", "99"));
        Assert.Equal(2, service.Inbox.Count);
        Assert.Equal(2, service.NewSenders);
        Assert.Equal(1, service.Inbox.Single(s => s.Key == sender.Key).Events);
    }

    [Fact]
    public async Task ASensorWithANewId_IsOfferedAsTheSilentOne_AndKeepsItsHistory()
    {
        await using var bench = new Bench();
        var service = bench.Service;
        service.SaveDevice(Station());
        bench.Hear(AcuRite, Weather("4.2"), DateTime.UtcNow.AddMinutes(-10));
        bench.Hear(AcuRite, Weather("4.4", "77"), DateTime.UtcNow.AddMinutes(-1));
        var sender = service.Inbox.Single();
        Assert.Equal("station", service.MayBe(sender).Single().Id);
        Assert.Null(service.Rebind(sender, "station"));
        Assert.Empty(service.Inbox);
        Assert.Equal(2, service.Log.Events("station").Count);
        Assert.Equal(PacketMatcher.Guess(AcuRite, Weather("4.4", "77")).Identity, service.Settings.Devices.Single().Identity);
    }

    [Fact]
    public async Task AMovedDevice_KeepsItsPlace_AfterARestart()
    {
        await using var bench = new Bench();
        foreach (int address in new[] { 1, 2, 3 })
            bench.Service.SaveDevice(FanDevice(address));
        string Order() => string.Join(" ", bench.Service.Devices.Select(d => d.Device.Id));

        bench.Service.MoveDevice("fan1", 2);
        Assert.Equal("fan2 fan3 fan1", Order());
        bench.Service.MoveDevice("fan3", 0);
        Assert.Equal("fan3 fan2 fan1", Order());
        bench.Service.MoveDevice("fan3", 99);
        bench.Service.MoveDevice("gone", 0);
        Assert.Equal("fan2 fan1 fan3", Order());

        await bench.RestartAsync();
        Assert.Equal("fan2 fan1 fan3", Order());
    }

    [Fact]
    public async Task APress_CallsItsWebhook_UnlessWeSentItOurselves()
    {
        await using var bench = new Bench(new Transmitter());
        var service = bench.Service;
        service.SaveDevice(FanDevice() with { Webhooks = new[] { new Webhook { Url = "http://example.test/{{Button}}" } } });
        bench.Hear(Fan, FanBits(19, 0, 1));
        await Until(() => bench.Http.Calls.Count == 1, "the call");

        using (await bench.Scheduler.AcquireAsync(new RadioRequest { Owner = "Transmit", Priority = RadioPriority.Transmit, Transmit = true }).WaitAsync(TimeSpan.FromSeconds(5)))
            bench.Hear(Fan, FanBits(19, 1, 1));
        bench.Hear(Fan, FanBits(19, 0, 1)); // just after, still within the margin
        bench.Hear(Fan, FanBits(19, 1, 1), DateTime.UtcNow.AddSeconds(5));
        await Until(() => bench.Http.Calls.Count == 2, "the later call");
        await Task.Delay(200);
        Assert.Equal(2, bench.Http.Calls.Count);
        Assert.Equal(new[] { "", "Sent by us", "Sent by us", "" }, service.Log.Events("fan19").Select(e => e.Note));
    }

    private sealed class Transmitter : IRadioDevice
    {
        public RadioKind Kind => RadioKind.HackRf;
        public string? Serial => "tx";
        public RadioCapabilities Capabilities => RadioCapabilities.HackRf;
        public string Name => "Transmitter";
        public string Description => Name;
        public bool SupportsSweep => false;
        public bool SupportsTransmit => true;
        public double CarrierFrequencyMHz { set { } }
        public double SampleFrequencyMHz { get; set; }
        public double FilterBandwidthMHz { set { } }
        public double LNAGainDb { set { } }
        public double VGAGainDb { set { } }
        public double TXVGAGainDb { set { } }
        public bool AMPEnable { set { } }
        public bool IsStreaming => false;
        public IRadioRxStream StartRx(bool enableAmp) => throw new NotSupportedException();
        public IRadioRxStream StartSweepRx(HackRfSweepConfig config, bool enableAmp) => throw new NotSupportedException();
        public IRadioTxStream StartTx(bool enableAmp, double sampleRateMHz) => throw new NotSupportedException();
        public void Dispose() { }
    }

    [Fact]
    public async Task TheTimeline_CountsPacketsInRoundSlots_AndShadesTimeNotListenedFor()
    {
        await using var bench = new Bench();
        using var log = new TelemetryHubLog(Path.Combine(bench.Directory, "timeline.db"));
        var now = new DateTime(2026, 5, 4, 12, 3, 0, DateTimeKind.Utc);
        void Heard(DateTime utc, string? device, string protocol) =>
            log.Add(new LoggedEvent { Id = Guid.NewGuid(), Utc = utc, DeviceId = device, WatchId = "w", Protocol = protocol, Bits = AcuRiteBits });
        log.SetCoverage("w", now.AddHours(-10), true, "");
        log.SetCoverage("w", now.AddHours(-4), false, "Stopped");
        log.SetCoverage("w", now.AddHours(-2), true, "");
        Heard(now.AddDays(-2), "a", AcuRite); // before the time shown
        Heard(new DateTime(2026, 5, 4, 11, 1, 0, DateTimeKind.Utc), "a", AcuRite);
        Heard(new DateTime(2026, 5, 4, 11, 5, 59, DateTimeKind.Utc), "a", AcuRite);
        Heard(new DateTime(2026, 5, 4, 11, 6, 0, DateTimeKind.Utc), "a", AcuRite);
        foreach (var (protocol, times) in new[] { ("P1", 6), ("P2", 5), ("P3", 4), ("P4", 3), ("P5", 1) })
            for (int i = 0; i < times; i++)
                Heard(now.AddMinutes(-i), null, protocol);

        var line = PacketTimeline.Build(log, new[] { ("a", "Outdoor", (string?)null), ("b", "Silent", "w") }, true, 24, now);
        Assert.Equal((TimeSpan.FromMinutes(6), new DateTime(2026, 5, 4, 12, 6, 0)), (line.Slot, line.ToUtc));
        Assert.Equal(new[] { "Outdoor", "Silent", "Unknown P1", "Unknown P2", "Unknown P3", "2 other unknown" }, line.Rows.Select(r => r.Name));
        Assert.Equal(new[] { (229, 2), (230, 1) }, line.Rows[0].Marks.Select(m => (m.Slot, m.Count)));
        Assert.Empty(line.Rows[1].Marks);
        Assert.Equal(4, line.Rows[5].Marks.Sum(m => m.Count));

        // An unknown sender is found in the row it shares, in its own slots only
        log.Add(new LoggedEvent { Id = Guid.NewGuid(), Utc = new DateTime(2026, 5, 4, 11, 1, 0, DateTimeKind.Utc), SenderKey = "s", WatchId = "w", Protocol = "P1", Bits = AcuRiteBits });
        var slots = log.SlotsOf("s", line.FromUtc, line.Slot, PacketTimeline.Slots);
        Assert.Equal(new[] { 229 }, slots);
        Assert.Equal("Unknown P1", line.RowOf(new TimelineSender("P1", slots))?.Name);
        Assert.Equal("2 other unknown", line.RowOf(new TimelineSender("P5", slots))?.Name);
        Assert.Null(line.RowOf(new TimelineSender("P1", new HashSet<int>())));

        Assert.Equal(new[] { "Not started", "Stopped" }, line.Rows[0].Gaps.Select(g => g.Reason));
        Assert.Equal((now.AddHours(-4), now.AddHours(-2)), (line.At(line.Rows[0].Gaps[1].From), line.At(line.Rows[0].Gaps[1].To)));
        Assert.Equal(line.Rows[0].Gaps, line.Rows[1].Gaps);

        // On one line: "w" and "v" both off before "v" starts, and then each off on its own
        log.SetCoverage("v", now.AddHours(-3), true, "");
        var shared = PacketTimeline.Build(log, new[] { ("a", "Outdoor", (string?)"w"), ("b", "Silent", "v") }, false, 24, now);
        Assert.Equal(new[] { (true, 2), (false, 1), (true, 2), (false, 1) }, shared.SharedGaps().Select(g => (g.Whole, g.Rows.Count)));
        Assert.Equal(("Silent", "Not started"), shared.SharedGaps()[1].Rows[0]);
        Assert.Equal(("Outdoor", "Stopped"), shared.SharedGaps()[3].Rows[0]);

        var only = PacketTimeline.Build(log, new[] { ("a", "Outdoor", (string?)"w") }, false, 168, now);
        Assert.Equal(4, Assert.Single(only.Rows).Marks.Sum(m => m.Count));
        foreach (int hours in new[] { 1, 24, 168, 2160 })
            Assert.InRange(PacketTimeline.Build(log, Array.Empty<(string, string, string?)>(), true, hours, now).Ticks().Count(), 5, 10);
    }

    [Fact]
    public async Task AfterACrash_TheGapStartsNoEarlierThanTheLastPacket()
    {
        await using var bench = new Bench();
        string path = Path.Combine(bench.Directory, "crash.db");
        using var log = new TelemetryHubLog(path);
        log.SetCoverage("w", T0, true, "");
        log.NoteAlive(T0);
        log.Add(new LoggedEvent { Id = Guid.NewGuid(), Utc = T0.AddSeconds(50), WatchId = "w", Protocol = AcuRite, Bits = AcuRiteBits });
        log.CloseAfterRestart("closed");
        var gap = Assert.Single(log.Coverage(T0.AddHours(-1), T0.AddHours(1), gapsOnly: true));
        Assert.Equal((T0.AddSeconds(50), "closed"), (gap.FromUtc, gap.Reason));
    }

    [Fact]
    public async Task OldEntriesGo_AndADamagedSettingsFileIsKept()
    {
        await using var bench = new Bench();
        var log = bench.Service.Log;
        bench.Service.SaveDevice(Station());
        bench.Hear(AcuRite, AcuRiteBits, DateTime.UtcNow.AddDays(-20));
        bench.Hear(AcuRite, AcuRiteBits, DateTime.UtcNow.AddDays(-100));
        bench.Hear(AcuRite, Weather("1.0", "9"), DateTime.UtcNow.AddDays(-20));
        Assert.Single(log.Prune(DateTime.UtcNow.AddDays(-90), DateTime.UtcNow.AddDays(-7)));
        Assert.Single(log.Events());

        string path = Path.Combine(bench.Directory, "damaged.json");
        File.WriteAllText(path, "{ \"devices\": [");
        var store = new TelemetryHubSettingsStore(path);
        Assert.NotNull(store.Error);
        store.Update(s => s with { KeepInboxDays = 3 });
        Assert.True(File.Exists(path + ".bad"));
        Assert.Equal(3, new TelemetryHubSettingsStore(path).Current.KeepInboxDays);
    }

    [Fact]
    public void FilesFromPacketWatch_AreRenamed_ButNotWhileAnotherAppHasThem()
    {
        string directory = Directory.CreateTempSubdirectory("telemetry-hub-test-").FullName;
        try
        {
            string Old(string end) => Path.Combine(directory, "packet-watch" + end);
            new TelemetryHubSettingsStore(Old(".json")).Update(s => s with { KeepInboxDays = 3 });
            Directory.CreateDirectory(Old("-signals"));
            File.WriteAllText(Path.Combine(Old("-signals"), "a.cs8"), "x");
            using (var running = new TelemetryHubLog(Old(".db")))
            {
                running.Add(new LoggedEvent { Id = Guid.NewGuid(), Utc = DateTime.UtcNow, DeviceId = "station", WatchId = "w", Protocol = AcuRite, Bits = AcuRiteBits });
                Assert.Equal(Old(".db"), TelemetryHubFiles.In(directory).Log);
                Assert.True(File.Exists(Old(".json")));
                Assert.Single(running.Events());
            }

            var files = TelemetryHubFiles.In(directory);
            Assert.Equal(Path.Combine(directory, "telemetry-hub.db"), files.Log);
            using (var log = new TelemetryHubLog(files.Log))
                Assert.Single(log.Events());
            Assert.Equal(3, new TelemetryHubSettingsStore(files.Settings).Current.KeepInboxDays);
            Assert.True(File.Exists(Path.Combine(files.Signals, "a.cs8")));
            Assert.Empty(Directory.GetFileSystemEntries(directory, "packet-watch*"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
