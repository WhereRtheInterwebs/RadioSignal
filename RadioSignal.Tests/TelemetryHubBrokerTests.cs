using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RadioSignalUI.Services.TelemetryHub;
using Xunit;

namespace RadioSignal.Tests;

/// <summary>Telemetry Hub's MQTT over a real connection, to a broker in this process.</summary>
public class TelemetryHubBrokerTests
{
    private static async Task<(MqttServer Broker, int Port)> StartBrokerAsync()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(port).Build());
        broker.ValidatingConnectionAsync += e =>
        {
            if (e.UserName != "radio" || e.Password != "right")
                e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        await broker.StartAsync();
        return (broker, port);
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out: " + what);
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ItSignsIn_PublishesRetained_AndSaysOfflineWhenItGoes()
    {
        var (broker, port) = await StartBrokerAsync();
        using var _ = broker;
        IReadOnlyList<string> topics = Array.Empty<string>();
        const string bits = "00111110100000000111011100011101";
        var station = new WatchDevice
        {
            Id = "station", Name = "Outdoor", Protocol = "AcuRite 606TX", Identity = PacketMatcher.Guess("AcuRite 606TX", bits).Identity,
            Keep = new[] { "Temperature" }, PublishMqtt = true,
        };
        async Task<string?> Retained(string topic) =>
            (await broker.GetRetainedMessagesAsync()).FirstOrDefault(m => m.Topic == topic)?.ConvertPayloadToString();

        await using (var mqtt = new MqttPublisher(() => topics, t => topics = t))
        {
            var settings = new MqttSettings { Enabled = true, Host = "127.0.0.1", Port = port, User = "radio", Password = "wrong" };
            mqtt.Configure(settings, new[] { station }, running: true);
            await Until(() => Task.FromResult(mqtt.Status.Contains("user or password")), "the refusal, was: " + mqtt.Status);

            mqtt.Configure(settings with { Password = "right" }, new[] { station }, running: true);
            await Until(async () => await Retained(MqttPublisher.StatusTopic) == "online", "signing in");
            mqtt.Publish(new DeviceEvent(Guid.NewGuid(), DateTime.UtcNow, station, PacketMatcher.Read(station.Protocol, null, bits)!.Fields));
            await Until(async () => (await Retained(MqttPublisher.StateTopic("station")))?.Contains("Temperature") == true, "the reading");
            Assert.Contains(await broker.GetRetainedMessagesAsync(), m => m.Topic.StartsWith("homeassistant/sensor/"));
        }
        await Until(async () => await Retained(MqttPublisher.StatusTopic) == "offline", "going offline");
        await broker.StopAsync();
    }
}
