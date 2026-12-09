using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.IntegrationTests.Integration;

public sealed partial class SparkplugSequenceRecoveryTests
{
    [Test]
    public async Task EmulatorNormalStop_PublishesExactlyOneNDEATHPerCycle()
    {
        const int cycles = 3;
        var groupId = $"emu-stop-{Guid.NewGuid():N}";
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
            Name = "Emulator stop",
            Host = "127.0.0.1",
            Port = _broker!.Port,
            UseTls = true,
            AllowUntrustedCertificate = true,
            ClientId = "emulator-stop"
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

        var received = new ConcurrentQueue<(string Topic, Payload Payload)>();
        using var observer = new MqttClientFactory().CreateMqttClient();
        SparkplugNodeRunner? runner = null;

        int Count(string topic) => received.Count(message => message.Topic == topic);

        try
        {
            await observer.ConnectAsync(BuildTlsConnectOptions("emulator-stop-observer", _broker).ClientOptions);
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
                runner = new SparkplugNodeRunner(
                    config, new SparkplugNodeFactory(), connection, [],
                    certStore, Substitute.For<ICertificateSessionQuarantine>(), Substitute.For<ILogger>());
                await runner.StartAsync();
                await WaitForAsync(
                    () => Count(nbirthTopic) >= cycle && Count(dbirthTopic) >= cycle,
                    TimeSpan.FromSeconds(15),
                    $"cycle {cycle} did not publish its births");
                Count(ndeathTopic).Should().Be(cycle - 1, "starting must not publish a node death");
                var sessionBdSeq = BirthDeathSequence(
                    received.Last(message => message.Topic == nbirthTopic).Payload);

                await runner.StopAsync();
                runner = null;

                var markerTopic = $"spBv1.0/{groupId}/test-marker/{cycle}";
                await observer.PublishAsync(new MqttApplicationMessageBuilder()
                    .WithTopic(markerTopic)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build()).WaitAsync(TimeSpan.FromSeconds(8));
                await WaitForAsync(
                    () => Count(markerTopic) > 0,
                    TimeSpan.FromSeconds(8),
                    $"cycle {cycle} did not drain broker messages through the post-stop marker");

                Count(ndeathTopic).Should().Be(cycle,
                    $"cycle {cycle} must publish exactly one NDEATH for one normal stop");
                BirthDeathSequence(received.Last(message => message.Topic == ndeathTopic).Payload)
                    .Should().Be(sessionBdSeq, $"cycle {cycle} NDEATH must carry its session's NBIRTH bdSeq");
            }
        }
        finally
        {
            if (runner is not null)
                await runner.StopAsync();
            if (observer.IsConnected)
                await observer.DisconnectAsync();
        }
    }

    [Test]
    public async Task EmulatorRevokedStop_PublishesNoNDEATH_AndReleasesTheNode()
    {
        var groupId = $"emu-revoke-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const string deviceId = "dev";
        var nbirthTopic = $"spBv1.0/{groupId}/NBIRTH/{nodeId}";
        var ndeathTopic = $"spBv1.0/{groupId}/NDEATH/{nodeId}";
        var dbirthTopic = $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";
        var markerTopic = $"spBv1.0/{groupId}/test-marker/revoke";

        var certStore = new CertificateAssetStore(
            new InMemoryEnvelopeKeyStore(),
            Path.GetTempPath(),
            Substitute.For<ILogger<CertificateAssetStore>>());
        var connection = new Connection
        {
            Name = "Emulator revoke",
            Host = "127.0.0.1",
            Port = _broker!.Port,
            UseTls = true,
            AllowUntrustedCertificate = true,
            ClientId = "emulator-revoke"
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

        var received = new ConcurrentQueue<(string Topic, Payload Payload)>();
        using var observer = new MqttClientFactory().CreateMqttClient();
        using var gate = new RevocableSessionActivityGate();
        var quarantine = Substitute.For<ICertificateSessionQuarantine>();
        SparkplugNodeRunner? runner = null;

        int Count(string topic) => received.Count(message => message.Topic == topic);

        try
        {
            await observer.ConnectAsync(BuildTlsConnectOptions("emulator-revoke-observer", _broker).ClientOptions);
            observer.ApplicationMessageReceivedAsync += args =>
            {
                var message = args.ApplicationMessage;
                received.Enqueue((message.Topic, Payload.Parser.ParseFrom(message.Payload.ToArray())));
                return Task.CompletedTask;
            };
            await observer.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(Filter($"spBv1.0/{groupId}/#"))
                .Build());

            runner = new SparkplugNodeRunner(
                config, new SparkplugNodeFactory(), connection, [],
                certStore, quarantine, Substitute.For<ILogger>(), gate);
            await runner.StartAsync();
            await WaitForAsync(
                () => Count(nbirthTopic) >= 1 && Count(dbirthTopic) >= 1,
                TimeSpan.FromSeconds(15),
                "the node did not publish its births before revocation");
            Count(ndeathTopic).Should().Be(0, "starting must not publish a node death");

            gate.Revoke();
            await gate.RevocationCompletion.WaitAsync(TimeSpan.FromSeconds(8));

            await runner.StopAsync();
            var status = runner.Status;
            runner = null;

            status.Should().Be(NodeRuntimeStatus.Idle, "a revoked stop is a clean teardown, not a fault");
            quarantine.DidNotReceiveWithAnyArgs().Quarantine(
                Arg.Any<CertificateSessionResource>(), Arg.Any<string>());

            await observer.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(markerTopic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build()).WaitAsync(TimeSpan.FromSeconds(8));
            await WaitForAsync(
                () => Count(markerTopic) > 0,
                TimeSpan.FromSeconds(8),
                "the revoked stop did not drain broker messages through the post-stop marker");

            Count(ndeathTopic).Should().Be(0,
                "a revoked stop must not send an NDEATH, either explicitly or as the broker's LWT");
        }
        finally
        {
            if (runner is not null)
                await runner.StopAsync();
            if (observer.IsConnected)
                await observer.DisconnectAsync();
        }
    }
}
