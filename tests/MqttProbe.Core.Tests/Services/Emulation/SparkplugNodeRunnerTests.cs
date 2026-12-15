using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using MqttProbe.TestInfrastructure.Security;
using SparkplugNet.Core;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.Core.Node;
using SparkplugNet.VersionB;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Tests.Services.Emulation;

[TestFixture]
public class SparkplugNodeRunnerTests
{
    private ISparkplugNodeFactory _factory = null!;
    private ICertificateAssetStore _certStore = null!;
    private ICertificateSessionQuarantine _quarantine = null!;
    private ILogger _logger = null!;

    [SetUp]
    public void Setup()
    {
        _factory = Substitute.For<ISparkplugNodeFactory>();
        _certStore = Substitute.For<ICertificateAssetStore>();
        _quarantine = Substitute.For<ICertificateSessionQuarantine>();
        _logger = Substitute.For<ILogger>();
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
    }

    private static Connection TcpConnection() => new()
    {
        Name = "Test",
        Host = "broker.local",
        Port = 1883,
        Protocol = Protocol.Mqtt,
        ClientId = "primary-client",
        User = "u",
        Password = "p",
        ReconnectDelay = 5
    };

    private static EmulatorNodeConfig NodeConfig(bool useAliases = false)
    {
        var config = new EmulatorNodeConfig
        {
            NodeId = "Press-01",
            GroupId = "Plant",
            UseMetricAliases = useAliases
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Device-1",
            Metrics = [new EmulatorMetricConfig { Name = "Temp", ValueType = MetricValueType.Double }]
        });
        return config;
    }

    // Substituted as IDisposable too: the runner disposes the node through that cast,
    // and the failure paths under test hinge on Dispose throwing.
    private ISparkplugNode SetupNode(bool isConnected = true)
    {
        var node = Substitute.For<ISparkplugNode, IDisposable>();
        node.IsConnected.Returns(isConnected);
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(node);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(node);
        return node;
    }

    private SparkplugNodeRunner Runner(
        EmulatorNodeConfig config, Connection connection, params Metric[] knownMetrics) =>
        new(config, _factory, connection, knownMetrics, _certStore, _quarantine, _logger);

    private SparkplugNodeRunner Runner(
        EmulatorNodeConfig config, Connection connection, ISessionActivityGate? gate, params Metric[] knownMetrics) =>
        new(config, _factory, connection, knownMetrics, _certStore, _quarantine, _logger, gate);

    private SparkplugNodeRunner RunnerWithCallback(
        EmulatorNodeConfig config, Connection connection, Action onUnexpectedDisconnect,
        ISessionActivityGate? gate = null, params Metric[] knownMetrics) =>
        new(config, _factory, connection, knownMetrics, _certStore, _quarantine, _logger,
            gate, onUnexpectedDisconnect);

    private static void RaiseDisconnected(ISparkplugNode node) =>
        node.Disconnected += Raise.Event<Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>>(DisconnectedArgs());

    private static SparkplugBase<Metric>.SparkplugEventArgs DisconnectedArgs()
    {
        var sender = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        return new SparkplugBase<Metric>.SparkplugEventArgs(sender);
    }

    [Test]
    public async Task StartAsync_WithCertificateAsset_PassesCertificateToNodeOptions()
    {
        var conn = TcpConnection();
        conn.UseTls = true;
        conn.ClientCertificateAssetId = "asset-1";
        using var cert = TestCertFactory.CreateRsaCert();
        _certStore.LoadAsync(conn.Id, "asset-1").Returns(new ClientCertificateBundle(cert));

        var node = SetupNode();
        SparkplugNodeOptions? captured = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => captured = ci.Arg<SparkplugNodeOptions>());

        var runner = Runner(NodeConfig(), conn);
        await runner.StartAsync();

        runner.Status.Should().Be(NodeRuntimeStatus.Connected);
        captured.Should().NotBeNull();
        var clientCerts = captured!.MqttTlsOptions?.ClientCertificatesProvider?.GetCertificates();
        clientCerts.Should().NotBeNull();
        clientCerts.Count.Should().Be(1);
    }

    [Test]
    public async Task StartAsync_MissingCertificateAsset_ThrowsAndReportsError()
    {
        var conn = TcpConnection();
        conn.UseTls = true;
        conn.ClientCertificateAssetId = "missing";
        _certStore.LoadAsync(conn.Id, "missing").Returns((ClientCertificateBundle?)null);

        var runner = Runner(NodeConfig(), conn);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<CertificateAssetUnavailableException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StartAsync_WhenStartAndDisposeBothFail_QuarantinesCertificate()
    {
        var conn = TcpConnection();
        conn.UseTls = true;
        conn.ClientCertificateAssetId = "asset-1";
        using var cert = TestCertFactory.CreateRsaCert();
        _certStore.LoadAsync(conn.Id, "asset-1").Returns(new ClientCertificateBundle(cert));

        var node = SetupNode();
        node.Start(Arg.Any<SparkplugNodeOptions>())
            .Returns(Task.FromException(new InvalidOperationException("connect failed")));
        ((IDisposable)node).When(d => d.Dispose())
            .Do(_ => throw new InvalidOperationException("dispose failed"));

        var runner = Runner(NodeConfig(), conn);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("connect failed");
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        _quarantine.Received(1).Quarantine(
            Arg.Any<CertificateSessionResource>(),
            Arg.Is<string>(reason => reason != null && reason.Contains("dispose failed", StringComparison.Ordinal)));
    }

    [Test]
    public async Task StartAsync_AfterFailedStop_RefusesToRestart()
    {
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();

        node.Stop().Returns(Task.FromException(new InvalidOperationException("stop failed")));
        var stop = () => runner.StopAsync();
        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop failed");
        runner.Status.Should().Be(NodeRuntimeStatus.Error);

        var restart = () => runner.StartAsync();

        await restart.Should().ThrowAsync<InvalidOperationException>().WithMessage("*faulted*");
    }

    [Test]
    public async Task StopAsync_WhenStopFails_QuarantinesCertificateAndPublishesDeath()
    {
        var conn = TcpConnection();
        conn.UseTls = true;
        conn.ClientCertificateAssetId = "asset-1";
        using var cert = TestCertFactory.CreateRsaCert();
        _certStore.LoadAsync(conn.Id, "asset-1").Returns(new ClientCertificateBundle(cert));

        var node = SetupNode();
        var runner = Runner(NodeConfig(), conn);
        await runner.StartAsync();

        node.Stop().Returns(Task.FromException(new InvalidOperationException("stop failed")));

        var act = () => runner.StopAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop failed");
        _quarantine.Received(1).Quarantine(
            Arg.Any<CertificateSessionResource>(),
            Arg.Is<string>(reason => reason != null && reason.Contains("StopAsync failed", StringComparison.Ordinal)));
        // Only the best-effort teardown after the failed Stop; the normal path leaves NDEATH to Stop.
        await node.Received(1).PublishNodeDeathMessage();
    }

    [Test]
    public async Task StartAsync_WithAliases_DeviceBirthCallbackReturnsNamedAliasedMetrics()
    {
        var node = SetupNode();
        Func<string, IReadOnlyList<Metric>>? birthCallback = null;
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                birthCallback = ci.Arg<Func<string, IReadOnlyList<Metric>>>();
                return node;
            });

        var runner = Runner(NodeConfig(useAliases: true), TcpConnection());
        await runner.StartAsync();

        birthCallback.Should().NotBeNull();
        var birthMetrics = birthCallback!("Device-1");

        birthMetrics.Should().HaveCount(1);
        birthMetrics[0].Name.Should().Be("Temp");
        birthMetrics[0].Alias.Should().Be(1);
    }

    [Test]
    public async Task PublishTickAsync_WithAliases_SendsAliasOnlyDeviceMetrics()
    {
        var node = SetupNode();
        var runner = Runner(
            NodeConfig(useAliases: true), TcpConnection(), new Metric("Health", DataType.Double, 1.0));
        await runner.StartAsync();

        IReadOnlyList<Metric>? published = null;
        node.When(n => n.PublishDeviceMetrics(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>()))
            .Do(ci => published = ci.Arg<IReadOnlyList<Metric>>());

        await runner.PublishTickAsync(1.0, [new Metric("Health", DataType.Double, 2.0)]);

        published.Should().NotBeNull();
        published!.Should().HaveCount(1);
        published[0].Name.Should().BeNull();
        published[0].Alias.Should().Be(1);
    }

    [Test]
    public async Task StartAsync_passes_per_run_session_token_to_factory()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        CancellationToken capturedToken = default;
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Do<CancellationToken>(t => capturedToken = t))
            .Returns(node);

        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();

        capturedToken.CanBeCanceled.Should().BeTrue();
        capturedToken.Should().NotBe(gate.RevocationToken,
            "SparkplugNet must receive the per-run token, not the long-lived gate token");
        gate.Revoke();
        await gate.RevocationCompletion;
        capturedToken.IsCancellationRequested.Should().BeTrue(
            "the per-run token is linked to the activity gate");
    }

    [Test]
    public async Task StartAsync_gate_closed_during_first_device_birth_aborts_without_second_birth()
    {
        // Token stays uncancelled on purpose: IsActive must be the authoritative signal.
        var gate = new SynchronousGate();
        var node = SetupNode();
        var deviceBirthCount = 0;
        node.PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>())
            .Returns(ci =>
            {
                deviceBirthCount++;
                gate.Revoke();
                return Task.CompletedTask;
            });

        var config = new EmulatorNodeConfig
        {
            NodeId = "Press-01",
            GroupId = "Plant"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Device-1",
            Metrics = [new EmulatorMetricConfig { Name = "Temp", ValueType = MetricValueType.Double }]
        });
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Device-2",
            Metrics = [new EmulatorMetricConfig { Name = "Pressure", ValueType = MetricValueType.Double }]
        });

        var runner = Runner(config, TcpConnection(), gate);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        deviceBirthCount.Should().Be(1, "the gate closed during the first birth, so no second birth may go out");
        await node.Received(1).Stop();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StartAsync_gate_inactive_before_first_birth_aborts_without_births()
    {
        var gate = new SynchronousGate();
        gate.Revoke();
        var node = SetupNode();

        var config = new EmulatorNodeConfig
        {
            NodeId = "Press-01",
            GroupId = "Plant"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Device-1",
            Metrics = [new EmulatorMetricConfig { Name = "Temp", ValueType = MetricValueType.Double }]
        });

        var runner = Runner(config, TcpConnection(), gate);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        await node.DidNotReceive().PublishDeviceBirthMessage(
            Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>());
        await node.Received(1).Stop();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StartAsync_revoked_before_any_birth_skips_all_device_births()
    {
        var gate = new RevocableSessionActivityGate();
        gate.Revoke();
        var node = SetupNode();

        var config = new EmulatorNodeConfig
        {
            NodeId = "Press-01",
            GroupId = "Plant"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Device-1",
            Metrics = [new EmulatorMetricConfig { Name = "Temp", ValueType = MetricValueType.Double }]
        });

        var runner = Runner(config, TcpConnection(), gate);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        await node.DidNotReceive().PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>());
    }

    [Test]
    public async Task PublishTickAsync_after_revoke_does_not_publish()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();

        gate.Revoke();

        await runner.PublishTickAsync(1.0, [new Metric("Health", DataType.Double, 2.0)]);

        await node.DidNotReceive().PublishMetrics(Arg.Any<IReadOnlyList<Metric>>());
        await node.DidNotReceive().PublishDeviceMetrics(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>());
    }

    [Test]
    public async Task PublishTickAsync_before_revoke_publishes_normally()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();

        await runner.PublishTickAsync(1.0, [new Metric("Health", DataType.Double, 2.0)]);

        await node.Received(1).PublishMetrics(Arg.Any<IReadOnlyList<Metric>>());
    }

    [Test]
    public async Task StopAsync_after_revoke_still_stops_the_node()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();

        gate.Revoke();

        await runner.StopAsync();

        await node.DidNotReceive().PublishNodeDeathMessage();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task StopAsync_after_revoke_treats_cancelled_stop_as_clean_teardown()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();
        node.Stop().Returns(Task.FromException(
            new OperationCanceledException("death publish cancelled", gate.RevocationToken)));
        node.IsConnected.Returns(false);

        gate.Revoke();
        var act = () => runner.StopAsync();

        await act.Should().NotThrowAsync();
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
        _quarantine.DidNotReceiveWithAnyArgs().Quarantine(
            Arg.Any<CertificateSessionResource>(), Arg.Any<string>());
        ((IDisposable)node).Received(1).Dispose();
    }

    [Test]
    public async Task StopAsync_after_revoke_with_unrelated_cancellation_faults_and_quarantines()
    {
        var conn = TcpConnection();
        conn.UseTls = true;
        conn.ClientCertificateAssetId = "asset-1";
        using var cert = TestCertFactory.CreateRsaCert();
        _certStore.LoadAsync(conn.Id, "asset-1").Returns(new ClientCertificateBundle(cert));

        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        var runner = Runner(NodeConfig(), conn, gate);
        await runner.StartAsync();
        node.Stop().Returns(Task.FromException(new OperationCanceledException("disconnect timed out")));
        node.IsConnected.Returns(false);

        gate.Revoke();
        var act = () => runner.StopAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        _quarantine.Received(1).Quarantine(
            Arg.Any<CertificateSessionResource>(),
            Arg.Is<string>(reason => reason != null && reason.Contains("StopAsync failed", StringComparison.Ordinal)));
    }

    [Test]
    public async Task StopAsync_cancelled_without_revocation_still_faults()
    {
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();
        node.Stop().Returns(Task.FromException(new TaskCanceledException("canceled by something else")));

        var act = () => runner.StopAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StopAsync_normal_stop_leaves_ndeath_to_node_stop()
    {
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();

        await runner.StopAsync();

        await node.DidNotReceive().PublishNodeDeathMessage();
        await node.Received(1).Stop();
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task StartAsync_AfterCleanStop_ReusesRestartableNode()
    {
        var inner = Substitute.For<ISparkplugNode>();
        inner.IsConnected.Returns(true);
        inner.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        inner.Stop().Returns(Task.CompletedTask);
        var node = new RestartableNode(inner);
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(node);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(node);

        var runner = Runner(NodeConfig(), TcpConnection());

        await runner.StartAsync();
        await runner.StopAsync();
        await runner.StartAsync();

        _factory.Received(1).Create(
            Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<CancellationToken>());
        node.StartNewSessionCount.Should().Be(2);
        await inner.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
        runner.Status.Should().Be(NodeRuntimeStatus.Connected);
    }

    [Test]
    public async Task StartAsync_AfterCleanStop_NonRestartableNode_IsNotRetained()
    {
        var first = Substitute.For<ISparkplugNode>();
        first.IsConnected.Returns(true);
        first.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        first.Stop().Returns(Task.CompletedTask);

        var second = Substitute.For<ISparkplugNode>();
        second.IsConnected.Returns(true);
        second.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);

        var created = 0;
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);

        var runner = Runner(NodeConfig(), TcpConnection());

        await runner.StartAsync();
        await runner.StopAsync();
        await runner.StartAsync();

        created.Should().Be(2, "only a node with the restart capability may be retained");
        await second.Received(1).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task StartAsync_AfterCleanStop_CappedRestartableNode_IsNotRetained()
    {
        var firstInner = Substitute.For<ISparkplugNode>();
        firstInner.IsConnected.Returns(true);
        firstInner.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        firstInner.Stop().Returns(Task.CompletedTask);
        var first = new RestartableNode(firstInner) { CanStartNewSession = false };

        var secondInner = Substitute.For<ISparkplugNode>();
        secondInner.IsConnected.Returns(true);
        secondInner.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        var second = new RestartableNode(secondInner);

        var created = 0;
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);

        var runner = Runner(NodeConfig(), TcpConnection());

        await runner.StartAsync();
        await runner.StopAsync();
        await runner.StartAsync();

        created.Should().Be(2, "an adapter that has used its 256 sessions must not be retained");
        first.StartNewSessionCount.Should().Be(1);
        second.StartNewSessionCount.Should().Be(1);
    }

    [Test]
    public async Task UnexpectedDisconnect_MarksErrorNotifiesOnceAndClosesSession()
    {
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());
        var notifications = 0;
        var runner = RunnerWithCallback(NodeConfig(), TcpConnection(), () => notifications++);
        await runner.StartAsync();

        node.IsConnected.Returns(false);
        RaiseDisconnected(node);

        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        notifications.Should().Be(1);
        options!.CancellationToken!.Value.IsCancellationRequested.Should().BeTrue(
            "a definitively lost session must release SparkplugNet's parked reconnect callback");

        RaiseDisconnected(node);
        notifications.Should().Be(1, "a parked node must not notify again until it is restarted");
    }

    [Test]
    public async Task UnexpectedDisconnect_ThenStop_IsSafe()
    {
        var node = SetupNode();
        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();

        node.IsConnected.Returns(false);
        RaiseDisconnected(node);

        var act = () => runner.StopAsync();

        await act.Should().NotThrowAsync();
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
        await node.Received(1).Stop();
    }

    [Test]
    public async Task UnexpectedDisconnect_WhileStillConnected_DoesNotNotify()
    {
        var node = SetupNode();
        var notifications = 0;
        var runner = RunnerWithCallback(NodeConfig(), TcpConnection(), () => notifications++);
        await runner.StartAsync();

        RaiseDisconnected(node);

        runner.Status.Should().Be(NodeRuntimeStatus.Connected);
        notifications.Should().Be(0);
    }

    [Test]
    public async Task CleanStop_DoesNotTreatDisconnectedEventAsUnexpected()
    {
        var node = SetupNode();
        var notifications = 0;
        node.When(n => n.Stop()).Do(_ => RaiseDisconnected(node));

        var runner = RunnerWithCallback(NodeConfig(), TcpConnection(), () => notifications++);
        await runner.StartAsync();
        await runner.StopAsync();

        notifications.Should().Be(0);
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task StaleDisconnectFromOldRun_DoesNotOverwriteNewRunStatus()
    {
        var first = Substitute.For<ISparkplugNode>();
        first.IsConnected.Returns(true);
        first.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        first.Stop().Returns(Task.CompletedTask);

        Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? staleHandler = null;
        first.When(n => n.Disconnected += Arg.Any<Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>>())
            .Do(ci => staleHandler = ci.Arg<Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>>());

        var second = Substitute.For<ISparkplugNode>();
        second.IsConnected.Returns(true);
        second.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);

        var created = 0;
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);

        var notifications = 0;
        var runner = RunnerWithCallback(NodeConfig(), TcpConnection(), () => notifications++);

        await runner.StartAsync();
        staleHandler.Should().NotBeNull();
        await runner.StopAsync();
        await runner.StartAsync();

        runner.Status.Should().Be(NodeRuntimeStatus.Connected);
        await staleHandler!(DisconnectedArgs());

        runner.Status.Should().Be(NodeRuntimeStatus.Connected,
            "a stale old-session callback must not overwrite the new run's status");
        notifications.Should().Be(0);
    }

    [Test]
    public async Task StopAsync_keeps_session_token_alive_for_ndeath_then_cancels_it()
    {
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());
        var canceledInsideStop = true;
        node.When(n => n.Stop())
            .Do(_ => canceledInsideStop = options!.CancellationToken!.Value.IsCancellationRequested);

        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();
        var sessionToken = options?.CancellationToken
            ?? throw new AssertionException("Expected Sparkplug start options to include a session token.");
        sessionToken.IsCancellationRequested.Should().BeFalse();

        await runner.StopAsync();

        canceledInsideStop.Should().BeFalse(
            "the token must stay live while Stop publishes the session NDEATH");
        sessionToken.IsCancellationRequested.Should().BeTrue(
            "Stop cancels the per-run token so SparkplugNet's parked reconnect callback exits");
    }

    [Test]
    public async Task StopAsync_with_closed_gate_cancels_session_before_node_stop()
    {
        var gate = new SynchronousGate();
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());
        var canceledBeforeStop = false;
        node.When(n => n.Stop())
            .Do(_ => canceledBeforeStop = options!.CancellationToken!.Value.IsCancellationRequested);

        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();

        gate.Revoke();
        await runner.StopAsync();

        canceledBeforeStop.Should().BeTrue(
            "a revoked gate must close the session token before Stop can publish its NDEATH");
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task StartAsync_WhenConnectHangs_TimesOutFromConnectTimeout()
    {
        var conn = TcpConnection();
        conn.ConnectTimeout = 1;
        var node = SetupNode();
        node.Start(Arg.Any<SparkplugNodeOptions>())
            .Returns(ci => Task.Delay(
                Timeout.InfiniteTimeSpan, ci.Arg<SparkplugNodeOptions>().CancellationToken!.Value));

        var runner = Runner(NodeConfig(), conn);

        var act = () => runner.StartAsync().WaitAsync(TimeSpan.FromSeconds(4));

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StartAsync_NodeDisconnectsBeforeCommit_RollsBackInsteadOfClaimingConnected()
    {
        var node = SetupNode(isConnected: false);
        var runner = Runner(NodeConfig(), TcpConnection());

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*disconnected before the start completed*");
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        await node.Received(1).Stop();
    }

    [Test]
    public async Task StartAsync_RevokedDuringDeviceBirth_DoesNotClaimConnected()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        node.PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>())
            .Returns(_ => RevokeGateAsync(gate));
        var runner = Runner(NodeConfig(), TcpConnection(), gate);

        var act = () => runner.StartAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        await node.Received(1).Stop();
    }

    private static async Task RevokeGateAsync(RevocableSessionActivityGate gate)
    {
        gate.Revoke();
        await gate.RevocationCompletion;
    }

    [Test]
    public async Task StartAsync_SuccessfulStart_StopsConnectionTimeoutTimer()
    {
        var conn = TcpConnection();
        conn.ConnectTimeout = 1;
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());

        var runner = Runner(NodeConfig(), conn);
        await runner.StartAsync();

        await Task.Delay(TimeSpan.FromSeconds(1.4));

        options!.CancellationToken!.Value.IsCancellationRequested.Should().BeFalse(
            "the startup timeout must not stay armed once Start has completed");
    }

    [Test]
    public async Task StopAsync_cancelled_by_revoked_run_token_is_clean_teardown()
    {
        var gate = new RevocableSessionActivityGate();
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());
        var runner = Runner(NodeConfig(), TcpConnection(), gate);
        await runner.StartAsync();
        node.Stop().Returns(_ => Task.FromException(
            new OperationCanceledException("death publish cancelled", options!.CancellationToken!.Value)));

        gate.Revoke();
        var act = () => runner.StopAsync();

        await act.Should().NotThrowAsync();
        runner.Status.Should().Be(NodeRuntimeStatus.Idle);
        _quarantine.DidNotReceiveWithAnyArgs().Quarantine(
            Arg.Any<CertificateSessionResource>(), Arg.Any<string>());
    }

    [Test]
    public async Task StopAsync_cancelled_with_unrelated_session_token_still_faults()
    {
        var node = SetupNode();
        SparkplugNodeOptions? options = null;
        node.When(n => n.Start(Arg.Any<SparkplugNodeOptions>()))
            .Do(ci => options = ci.Arg<SparkplugNodeOptions>());
        var runner = Runner(NodeConfig(), TcpConnection());
        await runner.StartAsync();
        node.Stop().Returns(_ => Task.FromException(
            new OperationCanceledException("cancelled by something else", options!.CancellationToken!.Value)));

        var act = () => runner.StopAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Status.Should().Be(NodeRuntimeStatus.Error);
    }

    [Test]
    public async Task StartAsync_DeviceBirthFailure_StopsNodeAndDiscardsReuse()
    {
        var first = Substitute.For<ISparkplugNode>();
        first.IsConnected.Returns(true);
        first.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        first.Stop().Returns(Task.CompletedTask);
        first.PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>())
            .Returns(Task.FromException(new InvalidOperationException("birth failed")));

        var second = Substitute.For<ISparkplugNode>();
        second.IsConnected.Returns(true);
        second.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);

        var created = 0;
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => created++ == 0 ? first : second);

        var runner = Runner(NodeConfig(), TcpConnection());

        var act = () => runner.StartAsync();
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("birth failed");

        runner.Status.Should().Be(NodeRuntimeStatus.Error);
        await first.Received(1).Stop();
        _quarantine.DidNotReceiveWithAnyArgs().Quarantine(
            Arg.Any<CertificateSessionResource>(), Arg.Any<string>());

        await runner.StartAsync();

        created.Should().Be(2);
        await second.Received(1).Start(Arg.Any<SparkplugNodeOptions>());
        await second.Received(1).PublishDeviceBirthMessage(
            "Device-1", Arg.Any<IReadOnlyList<Metric>>());
    }

    private sealed class SynchronousGate : ISessionActivityGate
    {
        private volatile bool _active = true;

        public bool IsActive => _active;
        public CancellationToken RevocationToken => CancellationToken.None;

        public void EnsureActive()
        {
            if (!_active)
                throw new InvalidOperationException("Session activity gate has been revoked.");
        }

        public void Revoke() => _active = false;
    }

    private sealed class RestartableNode(ISparkplugNode inner) : ISparkplugNode, ISparkplugNodeSessionRestarter
    {
        public int StartNewSessionCount { get; private set; }

        public bool CanStartNewSession { get; set; } = true;

        public bool IsConnected => inner.IsConnected;

        public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Connected
        {
            add => inner.Connected += value;
            remove => inner.Connected -= value;
        }

        public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Disconnected
        {
            add => inner.Disconnected += value;
            remove => inner.Disconnected -= value;
        }

        public event Func<string, IReadOnlyList<Metric>, Task>? DeviceMetricsWritten
        {
            add => inner.DeviceMetricsWritten += value;
            remove => inner.DeviceMetricsWritten -= value;
        }

        public Task Start(SparkplugNodeOptions options) => inner.Start(options);
        public Task Stop() => inner.Stop();
        public Task PublishMetrics(IReadOnlyList<Metric> metrics) => inner.PublishMetrics(metrics);
        public Task PublishNodeDeathMessage() => inner.PublishNodeDeathMessage();

        public Task PublishDeviceBirthMessage(string deviceId, IReadOnlyList<Metric> metrics) =>
            inner.PublishDeviceBirthMessage(deviceId, metrics);

        public Task PublishDeviceMetrics(string deviceId, IReadOnlyList<Metric> metrics) =>
            inner.PublishDeviceMetrics(deviceId, metrics);

        public Task StartNewSession(
            SparkplugNodeOptions options, IReadOnlyList<Metric> knownMetrics, CancellationToken revocationToken)
        {
            StartNewSessionCount++;
            return inner.Start(options);
        }
    }
}
