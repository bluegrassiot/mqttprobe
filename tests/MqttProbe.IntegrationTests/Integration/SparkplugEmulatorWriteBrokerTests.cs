using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.IntegrationTests.Integration;

public sealed partial class SparkplugSequenceRecoveryTests
{
    private const long WrittenCount = 9_007_199_254_740_993;

    [TestCase(false)]
    [TestCase(true)]
    public async Task EmulatorDeviceWrites_AreHeldAndPublishedInDeviceData(bool useMetricAliases)
    {
        var groupId = $"emuwrite-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const string deviceId = "dev";
        var dbirthTopic = $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";
        var ddataTopic = $"spBv1.0/{groupId}/DDATA/{nodeId}/{deviceId}";
        var dcmdTopic = $"spBv1.0/{groupId}/DCMD/{nodeId}/{deviceId}";

        var certStore = new CertificateAssetStore(
            new InMemoryEnvelopeKeyStore(),
            Path.GetTempPath(),
            Substitute.For<ILogger<CertificateAssetStore>>());
        var connection = new Connection
        {
            Name = "Emulator write",
            Host = "127.0.0.1",
            Port = _broker!.Port,
            UseTls = true,
            AllowUntrustedCertificate = true,
            ClientId = "emulator-write"
        };
        connection.ClientCertificateAssetId = await certStore.ImportAsync(
            connection.Id,
            new CertificateImportRequest(
                CertificateInputMode.Pfx, _broker.ClientPfxBytes, null, _broker.ClientPfxPassword));

        var config = new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.SparkplugB,
            GroupId = groupId,
            NodeId = nodeId,
            UseMetricAliases = useMetricAliases,
            Devices =
            [
                new EmulatorDeviceConfig
                {
                    DeviceId = deviceId,
                    Metrics =
                    [
                        new EmulatorMetricConfig { Name = "Speed", Waveform = WaveformKind.Constant, ConstantValue = 5 },
                        new EmulatorMetricConfig
                        {
                            Name = "Count",
                            ValueType = MetricValueType.Int64,
                            Waveform = WaveformKind.Constant,
                            ConstantValue = 1
                        },
                        new EmulatorMetricConfig
                        {
                            Name = "Running",
                            ValueType = MetricValueType.Boolean,
                            Waveform = WaveformKind.FixedBoolean
                        },
                        new EmulatorMetricConfig
                        {
                            Name = SparkplugControlMetrics.DeviceScanRate,
                            Waveform = WaveformKind.Constant,
                            ConstantValue = 1000
                        }
                    ]
                }
            ]
        };

        var settings = Substitute.For<ISparkplugSettings>();
        settings.Sparkplug.Returns(new SparkplugSettings { AllowMetricWrites = true });
        var store = new SparkplugMetricMetadataStore();
        var topology = new SparkplugTopologyService(metricMetadataStore: store);
        var pipeline = BuildRebuildPipeline();
        var client = new MqttManagedClient();
        var commands = new SparkplugCommandService(
            client, Substitute.For<ILogger<SparkplugCommandService>>(), settings, topology);

        var received = new ConcurrentQueue<(string Topic, Payload Payload)>();
        using var observer = new MqttClientFactory().CreateMqttClient();
        using var commander = new MqttClientFactory().CreateMqttClient();
        var runner = new SparkplugNodeRunner(
            config, new SparkplugNodeFactory(), connection, [],
            certStore, Substitute.For<ICertificateSessionQuarantine>(), Substitute.For<ILogger>());
        var aliases = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var tick = 0;

        Task HandleAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            var result = pipeline.ProcessInbound(args, store);
            return topology.ApplyTopologyEventsAsync(result.TopologyEvents);
        }

        Payload.Types.Metric? Find(Payload payload, string name) =>
            payload.Metrics.FirstOrDefault(metric =>
                metric.Name == name
                || (metric.Alias != 0 && aliases.GetValueOrDefault(name) == metric.Alias));

        async Task<Payload> TickUntilAsync(Func<Payload, bool> condition, string because)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                var seen = received.Count;
                await runner.PublishTickAsync(++tick, []);
                await WaitForAsync(
                    () => received.Skip(seen).Any(message => message.Topic == ddataTopic),
                    TimeSpan.FromSeconds(8),
                    "the emulator did not publish device data for a tick");
                var latest = received.Last(message => message.Topic == ddataTopic).Payload;
                if (condition(latest))
                    return latest;
            }

            Assert.Fail(because);
            return null!;
        }

        try
        {
            await observer.ConnectAsync(BuildTlsConnectOptions("emuwrite-observer", _broker).ClientOptions);
            observer.ApplicationMessageReceivedAsync += args =>
            {
                var message = args.ApplicationMessage;
                received.Enqueue((message.Topic, Payload.Parser.ParseFrom(message.Payload.ToArray())));
                return Task.CompletedTask;
            };
            await observer.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Filter(dbirthTopic))
                .WithTopicFilter(Filter(ddataTopic))
                .Build());
            await commander.ConnectAsync(BuildTlsConnectOptions("emuwrite-commander", _broker).ClientOptions);

            client.ApplicationMessageReceivedAsync += HandleAsync;
            await client.SubscribeAsync(
            [
                Filter($"spBv1.0/{groupId}/NBIRTH/{nodeId}"),
                Filter(dbirthTopic)
            ]);
            await client.StartAsync(BuildTlsConnectOptions("emuwrite-client", _broker));

            await runner.StartAsync();
            await WaitForAsync(
                () => received.Any(message => message.Topic == dbirthTopic)
                      && DeviceMetrics(topology, groupId, nodeId, deviceId)?.Any(metric => metric.Name == "Speed") == true,
                TimeSpan.FromSeconds(15),
                "the emulator's device birth was not observed");
            foreach (var metric in received.First(message => message.Topic == dbirthTopic).Payload.Metrics)
                aliases[metric.Name] = metric.Alias;

            (await commands.WriteDeviceMetricAsync(groupId, nodeId, deviceId, "Speed", "12.5"))
                .Should().Be(SparkplugCommandResult.Published);
            await TickUntilAsync(
                payload => Find(payload, "Speed")?.DoubleValue == 12.5d,
                "a value written by the app was not published in the emulator's device data");

            await commander.PublishAsync(Message(dcmdTopic, 0,
                new Payload.Types.Metric { Name = "Speed", Datatype = 4, LongValue = 99 },
                new Payload.Types.Metric { Name = "Ghost", Datatype = 10, DoubleValue = 1 },
                new Payload.Types.Metric
                {
                    Name = SparkplugControlMetrics.DeviceScanRate,
                    Datatype = 10,
                    DoubleValue = 250
                }));
            await commander.PublishAsync(Message(dcmdTopic, 0,
                new Payload.Types.Metric { Name = "Count", Datatype = 4, LongValue = WrittenCount },
                new Payload.Types.Metric { Name = "Running", Datatype = 11, BooleanValue = true }));
            var data = await TickUntilAsync(
                payload => Find(payload, "Running")?.BooleanValue == true,
                "a written boolean was not published in the emulator's device data");

            Find(data, "Count")!.LongValue.Should().Be((ulong)WrittenCount, "an Int64 write keeps full precision");
            Find(data, "Speed")!.DoubleValue.Should().Be(12.5d, "a write with the wrong datatype is ignored");
            Find(data, SparkplugControlMetrics.DeviceScanRate)!.DoubleValue
                .Should().Be(1000d, "a control metric is never treated as a value write");
            data.Metrics.Should().NotContain(
                metric => metric.Name == "Ghost", "a write to a metric the device never advertised is ignored");

            var deviceBirths = received.Count(message => message.Topic == dbirthTopic);
            await commander.PublishAsync(Command(dcmdTopic, SparkplugControlMetrics.DeviceRebirth));
            await WaitForAsync(
                () => received.Count(message => message.Topic == dbirthTopic) > deviceBirths,
                TimeSpan.FromSeconds(8),
                "the emulator did not answer a device rebirth command with a DBIRTH");

            var rebirth = received.Last(message => message.Topic == dbirthTopic).Payload;
            rebirth.Metrics.Single(metric => metric.Name == "Speed").DoubleValue.Should().Be(12.5d);
            rebirth.Metrics.Single(metric => metric.Name == "Count").LongValue.Should().Be((ulong)WrittenCount);
            rebirth.Metrics.Single(metric => metric.Name == "Running").BooleanValue.Should().BeTrue();
        }
        finally
        {
            client.ApplicationMessageReceivedAsync -= HandleAsync;
            await client.StopAsync();
            await runner.StopAsync();
            foreach (var raw in new[] { observer, commander })
            {
                if (raw.IsConnected)
                    await raw.DisconnectAsync();
            }

            await client.DisposeAsync();
        }
    }
}
