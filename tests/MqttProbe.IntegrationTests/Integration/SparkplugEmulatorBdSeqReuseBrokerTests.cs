using System.Buffers;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.BuiltIn;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Plugins.Registry;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.IntegrationTests.Integration;

public sealed partial class SparkplugSequenceRecoveryTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task EmulationService_RestartingSameNode_AdvancesBdSeqWithoutDuplicatingBirths(bool useMetricAliases)
    {
        const int cycles = 3;
        var groupId = $"emu-bdseq-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const string deviceId = "dev";
        var nbirthTopic = $"spBv1.0/{groupId}/NBIRTH/{nodeId}";
        var ndeathTopic = $"spBv1.0/{groupId}/NDEATH/{nodeId}";
        var dbirthTopic = $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";

        var certStore = new CertificateAssetStore(
            new InMemoryEnvelopeKeyStore(),
            Path.GetTempPath(),
            Substitute.For<ILogger<CertificateAssetStore>>());
        var connection = new Connection
        {
            Name = "Emulator bdSeq",
            Host = "127.0.0.1",
            Port = _broker!.Port,
            UseTls = true,
            AllowUntrustedCertificate = true,
            ClientId = "emulator-bdseq"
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
                    Metrics = [new EmulatorMetricConfig { Name = "Speed", Waveform = WaveformKind.Constant, ConstantValue = 5 }]
                }
            ]
        };

        var emulatorSettings = Substitute.For<IEmulatorSettings>();
        emulatorSettings.GetEmulatorNodes(Arg.Any<Guid>()).Returns([config]);
        emulatorSettings.GetEmulatorPublishIntervalMs(Arg.Any<Guid>()).Returns(60_000);
        var sessionState = new SessionState { SelectedConnection = connection };
        var healthCollector = Substitute.For<IAppHealthMetricsCollector>();
        healthCollector.GetSnapshot().Returns(new AppHealthMetricsSnapshot(
            CpuUsagePercent: 0, ManagedHeapMb: 0, WorkingSetMb: 0,
            ThreadCount: 0, ThreadPoolQueueLength: 0, GcGen2Collections: 0, UptimeSeconds: 0));
        var registryBuilder = new PluginRegistryBuilder();
        BuiltInPluginRegistration.RegisterBuiltIns(registryBuilder);

        using var managedClient = Substitute.For<IMqttManagedClient>();
        using var service = new EmulationService(
            emulatorSettings, new SparkplugNodeFactory(), sessionState, managedClient,
            Substitute.For<IUxMetricsService>(), certStore, Substitute.For<ICertificateSessionQuarantine>(),
            new PayloadPipeline(registryBuilder.Build(), Substitute.For<ILogger<PayloadPipeline>>()),
            Substitute.For<ILogger<EmulationService>>(), healthCollector);
        service.SetConnection(connection.Id);

        var received = new ConcurrentQueue<(string Topic, Payload Payload)>();
        using var observer = new MqttClientFactory().CreateMqttClient();
        var birthSeqs = new List<ulong>();
        var birthBdSeqs = new List<ulong>();

        int Count(string topic) => received.Count(message => message.Topic == topic);

        try
        {
            await observer.ConnectAsync(BuildTlsConnectOptions("emulator-bdseq-observer", _broker).ClientOptions);
            observer.ApplicationMessageReceivedAsync += args =>
            {
                var message = args.ApplicationMessage;
                received.Enqueue((message.Topic, Payload.Parser.ParseFrom(message.Payload.ToArray())));
                return Task.CompletedTask;
            };
            await observer.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Filter($"spBv1.0/{groupId}/#"))
                .Build());

            for (var cycle = 1; cycle <= cycles; cycle++)
            {
                await service.StartAsync();
                await WaitForAsync(
                    () => Count(nbirthTopic) >= cycle && Count(dbirthTopic) >= cycle,
                    TimeSpan.FromSeconds(15),
                    $"cycle {cycle} did not publish its node and device births");
                Count(nbirthTopic).Should().Be(cycle,
                    $"cycle {cycle} of one start must publish exactly one NBIRTH, with no duplicate birth");
                Count(dbirthTopic).Should().Be(cycle,
                    $"cycle {cycle} of one start must publish exactly one DBIRTH for {deviceId}");
                Count(ndeathTopic).Should().Be(cycle - 1, "starting must not publish a node death");

                var birth = received.Last(message => message.Topic == nbirthTopic).Payload;
                birthSeqs.Add(birth.Seq);
                birthBdSeqs.Add(BirthDeathSequence(birth));

                await service.StopAsync();

                var markerTopic = $"spBv1.0/{groupId}/test-marker/{cycle}";
                await observer.PublishAsync(new MqttApplicationMessageBuilder()
                    .WithTopic(markerTopic)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build()).WaitAsync(TimeSpan.FromSeconds(8));
                await WaitForAsync(
                    () => Count(markerTopic) > 0,
                    TimeSpan.FromSeconds(8),
                    $"cycle {cycle} did not drain broker messages through the post-stop marker");

                Count(nbirthTopic).Should().Be(cycle, $"cycle {cycle} published an NBIRTH after its stop");
                Count(dbirthTopic).Should().Be(cycle, $"cycle {cycle} published a DBIRTH after its stop");
                Count(ndeathTopic).Should().Be(cycle,
                    $"cycle {cycle} must publish exactly one NDEATH for one normal stop");
                BirthDeathSequence(received.Last(message => message.Topic == ndeathTopic).Payload)
                    .Should().Be(birthBdSeqs[^1], $"cycle {cycle} NDEATH must carry its session's NBIRTH bdSeq");
            }

            birthBdSeqs.Should().Equal([0UL, 1UL, 2UL],
                "every restart of the same logical node is a new session and must advance bdSeq");
            birthSeqs.Should().Equal([0UL, 0UL, 0UL],
                "each session restarts the ordinary sequence at zero");
        }
        finally
        {
            await service.StopAsync();
            if (observer.IsConnected)
                await observer.DisconnectAsync();
        }
    }

    [Test]
    public async Task EmulationService_UnexpectedBrokerDisconnect_ParksRetriesAndNeedsManualRestart()
    {
        var groupId = $"emu-loss-{Guid.NewGuid():N}";
        var nodeId = $"node-{Guid.NewGuid():N}";
        const string deviceId = "dev";
        var nbirthTopic = $"spBv1.0/{groupId}/NBIRTH/{nodeId}";
        var ndeathTopic = $"spBv1.0/{groupId}/NDEATH/{nodeId}";
        var dbirthTopic = $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";

        var certStore = new CertificateAssetStore(
            new InMemoryEnvelopeKeyStore(),
            Path.GetTempPath(),
            Substitute.For<ILogger<CertificateAssetStore>>());
        var connection = new Connection
        {
            Name = "Emulator loss",
            Host = "127.0.0.1",
            Port = _broker!.Port,
            UseTls = true,
            AllowUntrustedCertificate = true,
            ClientId = "emulator-loss",
            ReconnectDelay = 1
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
            Devices =
            [
                new EmulatorDeviceConfig
                {
                    DeviceId = deviceId,
                    Metrics = [new EmulatorMetricConfig { Name = "Speed", Waveform = WaveformKind.Constant, ConstantValue = 5 }]
                }
            ]
        };

        var emulatorSettings = Substitute.For<IEmulatorSettings>();
        emulatorSettings.GetEmulatorNodes(Arg.Any<Guid>()).Returns([config]);
        emulatorSettings.GetEmulatorPublishIntervalMs(Arg.Any<Guid>()).Returns(60_000);
        var sessionState = new SessionState { SelectedConnection = connection };
        var healthCollector = Substitute.For<IAppHealthMetricsCollector>();
        healthCollector.GetSnapshot().Returns(new AppHealthMetricsSnapshot(
            CpuUsagePercent: 0, ManagedHeapMb: 0, WorkingSetMb: 0,
            ThreadCount: 0, ThreadPoolQueueLength: 0, GcGen2Collections: 0, UptimeSeconds: 0));
        var registryBuilder = new PluginRegistryBuilder();
        BuiltInPluginRegistration.RegisterBuiltIns(registryBuilder);

        using var managedClient = Substitute.For<IMqttManagedClient>();
        using var service = new EmulationService(
            emulatorSettings, new SparkplugNodeFactory(), sessionState, managedClient,
            Substitute.For<IUxMetricsService>(), certStore, Substitute.For<ICertificateSessionQuarantine>(),
            new PayloadPipeline(registryBuilder.Build(), Substitute.For<ILogger<PayloadPipeline>>()),
            Substitute.For<ILogger<EmulationService>>(), healthCollector);

        var received = new ConcurrentQueue<(string Topic, Payload Payload)>();
        using var observer = new MqttClientFactory().CreateMqttClient();
        var automaticBirth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var birthWatchArmed = 0;
        var stateChanges = 0;

        int Count(string topic) => received.Count(message => message.Topic == topic);

        service.StateChanged += () => Interlocked.Increment(ref stateChanges);
        service.SetConnection(connection.Id);

        try
        {
            await observer.ConnectAsync(BuildTlsConnectOptions("emulator-loss-observer", _broker).ClientOptions);
            observer.ApplicationMessageReceivedAsync += args =>
            {
                var message = args.ApplicationMessage;
                if (message.Topic == nbirthTopic && Volatile.Read(ref birthWatchArmed) == 1)
                    automaticBirth.TrySetResult();
                received.Enqueue((message.Topic, Payload.Parser.ParseFrom(message.Payload.ToArray())));
                return Task.CompletedTask;
            };
            await observer.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Filter($"spBv1.0/{groupId}/#"))
                .Build());

            await service.StartAsync();
            await WaitForAsync(
                () => Count(nbirthTopic) >= 1 && Count(dbirthTopic) >= 1,
                TimeSpan.FromSeconds(15),
                "the emulator never published its first session births");
            Count(nbirthTopic).Should().Be(1, "one emulator start must publish exactly one NBIRTH");
            Count(dbirthTopic).Should().Be(1, "one emulator start must publish exactly one DBIRTH");
            Count(ndeathTopic).Should().Be(0, "starting must not publish a node death");
            var firstBdSeq = BirthDeathSequence(received.Last(message => message.Topic == nbirthTopic).Payload);
            var changesBeforeLoss = Volatile.Read(ref stateChanges);

            var clientId = await WaitForEmulatorClientIdAsync(nodeId);
            var takeoverOptions = BuildTlsConnectOptions("emulator-loss-takeover", _broker).ClientOptions;
            takeoverOptions.ClientId = clientId;
            using var rival = new MqttClientFactory().CreateMqttClient();
            await rival.ConnectAsync(takeoverOptions).WaitAsync(TimeSpan.FromSeconds(8));
            var takeoverMarker = $"spBv1.0/{groupId}/test-marker/takeover";
            await rival.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(takeoverMarker)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build()).WaitAsync(TimeSpan.FromSeconds(8));
            await WaitForAsync(
                () => Count(takeoverMarker) > 0,
                TimeSpan.FromSeconds(8),
                "the broker never acknowledged the same-client-id takeover");
            await rival.DisconnectAsync();

            await WaitForAsync(
                () => Count(ndeathTopic) >= 1,
                TimeSpan.FromSeconds(8),
                "the broker takeover must publish the emulator's Will NDEATH");
            Count(ndeathTopic).Should().Be(1, "the forced disconnect must publish exactly one Will NDEATH");
            BirthDeathSequence(received.First(message => message.Topic == ndeathTopic).Payload)
                .Should().Be(firstBdSeq, "the Will must carry the lost session's bdSeq");

            // Bounded no-arrival window: the old connection setting retried after one second.
            Volatile.Write(ref birthWatchArmed, 1);
            var quietWindow = Task.Delay(TimeSpan.FromSeconds(4));
            var settled = await Task.WhenAny(automaticBirth.Task, quietWindow);
            settled.Should().Be(quietWindow,
                "an unexpected broker disconnect must park the built-in reconnect retry instead of republishing births");
            Volatile.Write(ref birthWatchArmed, 0);
            Count(nbirthTopic).Should().Be(1, "no automatic retry may publish another NBIRTH");
            Count(dbirthTopic).Should().Be(1, "no automatic retry may publish another DBIRTH");

            await WaitForAsync(
                () => service.GetStatus(config.Id) == NodeRuntimeStatus.Error,
                TimeSpan.FromSeconds(5),
                "an unexpected emulator disconnect must surface as Error until a manual restart");
            await WaitForAsync(
                () => Volatile.Read(ref stateChanges) > changesBeforeLoss,
                TimeSpan.FromSeconds(2),
                "an unexpected emulator disconnect must raise StateChanged so status consumers refresh");

            await service.StopAsync();
            service.GetStatus(config.Id).Should().Be(NodeRuntimeStatus.Idle, "a manual stop after the loss must idle the node");

            await service.StartAsync();
            await WaitForAsync(
                () => Count(nbirthTopic) >= 2 && Count(dbirthTopic) >= 2,
                TimeSpan.FromSeconds(15),
                "a manual restart after the loss did not publish the next session births");
            Count(nbirthTopic).Should().Be(2, "a manual restart must publish exactly one new NBIRTH");
            Count(dbirthTopic).Should().Be(2, "a manual restart must publish exactly one new DBIRTH");
            var restartedBdSeq = BirthDeathSequence(received.Last(message => message.Topic == nbirthTopic).Payload);
            restartedBdSeq.Should().Be(firstBdSeq + 1, "a manual restart must advance bdSeq for the new session");
            service.GetStatus(config.Id).Should().Be(NodeRuntimeStatus.Connected, "the manual restart must reconnect the node");

            await service.StopAsync();
            var stopMarker = $"spBv1.0/{groupId}/test-marker/stop";
            await observer.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(stopMarker)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build()).WaitAsync(TimeSpan.FromSeconds(8));
            await WaitForAsync(
                () => Count(stopMarker) > 0,
                TimeSpan.FromSeconds(8),
                "the broker never drained the final stop messages");

            Count(ndeathTopic).Should().Be(2, "the restarted session must publish exactly one NDEATH on its normal stop");
            BirthDeathSequence(received.Last(message => message.Topic == ndeathTopic).Payload)
                .Should().Be(restartedBdSeq, "the normal stop NDEATH must match its restarted NBIRTH bdSeq");
        }
        finally
        {
            await service.StopAsync();
            if (observer.IsConnected)
                await observer.DisconnectAsync();
        }
    }

    private async Task<string> WaitForEmulatorClientIdAsync(string nodeId)
    {
        var pattern = new Regex($@"\bas ({Regex.Escape(nodeId)}-[0-9a-f]{{6}}) \(");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var match = pattern.Match(await _broker!.GetLogsAsync());
            if (match.Success)
                return match.Groups[1].Value;

            await Task.Delay(100);
        }

        Assert.Fail($"broker logs did not report the emitter client id for emulator node {nodeId} within the bounded wait");
        return string.Empty;
    }
}
