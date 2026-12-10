using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using MqttProbe.PluginContracts;
using MqttProbe.Tests.Utilities;
using SparkplugNet.Core;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.Core.Node;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Tests.Services.Emulation;

[TestFixture]
public class EmulationServiceTests
{
    private static readonly string[] _expectedHealthMetricNames =
    [
        "CPU Usage (%)",
        "Managed Heap (MB)",
        "Working Set (MB)",
        "Thread Count",
        "ThreadPool Queue",
        "GC Gen2 Collections",
        "Uptime (s)",
        "Publishers Online",
        "Publish Cycles"
    ];

    private string _filePath = null!;
    private SettingsDocument _document = null!;
    private IEmulatorSettings _emulatorSettings = null!;
    private ISparkplugNodeFactory _mockNodeFactory = null!;
    private IMqttManagedClient _mockMqttClient = null!;
    private ISessionState _mockSessionState = null!;
    private IUxMetricsService _mockMetrics = null!;
    private ICertificateAssetStore _mockCertStore = null!;
    private ICertificateSessionQuarantine _mockQuarantine = null!;
    private IAppHealthMetricsCollector _mockHealthCollector = null!;
    private PayloadPipeline _pipeline = null!;
    private EmulationService _service = null!;
    private Func<MqttClientDisconnectedEventArgs, Task>? _disconnectedHandler;

    [SetUp]
    public async Task Setup()
    {
        _filePath = Path.Combine(Path.GetTempPath(), $"emulation_service_test_{Guid.NewGuid()}.json");
        _document = new SettingsDocument(_filePath);
        _emulatorSettings = new EmulatorSettings(_document);
        await new SettingsLoader(_document, new ConnectionSecrets(null, null), false, null)
            .LoadAsync();

        _mockSessionState = new SessionState();
        _mockSessionState.SelectedConnection = new Connection();

        await _emulatorSettings.SetEmulatorPublishIntervalAsync(_mockSessionState.SelectedConnection.Id, 120_000);
        _mockNodeFactory = Substitute.For<ISparkplugNodeFactory>();
        _mockMqttClient = Substitute.For<IMqttManagedClient>();
        _mockMqttClient.EnqueueAsync(Arg.Any<MqttApplicationMessage>()).Returns(Task.CompletedTask);
        _mockMetrics = Substitute.For<IUxMetricsService>();
        _mockCertStore = Substitute.For<ICertificateAssetStore>();
        _mockQuarantine = Substitute.For<ICertificateSessionQuarantine>();
        _mockHealthCollector = Substitute.For<IAppHealthMetricsCollector>();
        _mockHealthCollector.GetSnapshot().Returns(new AppHealthMetricsSnapshot(
            CpuUsagePercent: 0, ManagedHeapMb: 0,
            WorkingSetMb: 0, ThreadCount: 0, ThreadPoolQueueLength: 0,
            GcGen2Collections: 0, UptimeSeconds: 0));

        _disconnectedHandler = null;
        _mockMqttClient
            .When(x => x.DisconnectedAsync += Arg.Any<Func<MqttClientDisconnectedEventArgs, Task>>())
            .Do(x => _disconnectedHandler = x.Arg<Func<MqttClientDisconnectedEventArgs, Task>>());

        SetupSuccessfulNode();

        _pipeline = TestPipelineHelper.BuildBuiltInPipeline();

        _service = new EmulationService(
            _emulatorSettings,
            _mockNodeFactory,
            _mockSessionState,
            _mockMqttClient,
            _mockMetrics,
            _mockCertStore,
            _mockQuarantine,
            _pipeline,
            Substitute.For<ILogger<EmulationService>>(),
            _mockHealthCollector);
        _service.SetConnection(_mockSessionState.SelectedConnection.Id);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _service.StopAsync();
        _service.Dispose();
        _mockMqttClient.Dispose();
        _mockHealthCollector.Dispose();
        _document.Dispose();
        if (File.Exists(_filePath)) File.Delete(_filePath);
    }

    private ISparkplugNode SetupSuccessfulNode(bool isConnected = true)
    {
        var node = Substitute.For<ISparkplugNode>();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        node.Stop().Returns(Task.CompletedTask);
        node.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node.PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node.PublishDeviceMetrics(Arg.Any<string>(), Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node.IsConnected.Returns(isConnected);
        var restartable = new RestartableNode(node);
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(restartable);
        _mockNodeFactory.Create(
                Arg.Any<List<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, List<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(restartable);
        return node;
    }

    // Only a session-restartable node is kept for reuse, so every reuse assertion runs
    // against this wrapper while the calls stay observable on the inner substitute.
    private sealed class RestartableNode(ISparkplugNode inner) : ISparkplugNode, ISparkplugNodeSessionRestarter
    {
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

        public Task StartNewSession(
            SparkplugNodeOptions options, IReadOnlyList<Metric> knownMetrics, CancellationToken revocationToken) =>
            inner.Start(options);

        public Task Stop() => inner.Stop();

        public Task PublishMetrics(IReadOnlyList<Metric> metrics) => inner.PublishMetrics(metrics);

        public Task PublishNodeDeathMessage() => inner.PublishNodeDeathMessage();

        public Task PublishDeviceBirthMessage(string deviceId, IReadOnlyList<Metric> metrics) =>
            inner.PublishDeviceBirthMessage(deviceId, metrics);

        public Task PublishDeviceMetrics(string deviceId, IReadOnlyList<Metric> metrics) =>
            inner.PublishDeviceMetrics(deviceId, metrics);
    }

    private static EmulatorNodeConfig SparkplugNode(string nodeId = "Node-1", params string[] deviceMetricNames)
    {
        var node = new EmulatorNodeConfig { Type = EmulatorNodeType.SparkplugB, NodeId = nodeId };
        if (deviceMetricNames.Length > 0)
            node.Devices.Add(new EmulatorDeviceConfig
            {
                DeviceId = "Device-1",
                Metrics = deviceMetricNames.Select(n => new EmulatorMetricConfig { Name = n }).ToList()
            });
        return node;
    }

    [Test]
    public async Task Nodes_DelegatesToStore()
    {
        await _service.AddNodeAsync(new EmulatorNodeConfig { NodeId = "Press-01" });

        _service.Nodes.Should().HaveCount(1);
        _service.Nodes[0].NodeId.Should().Be("Press-01");
        _emulatorSettings.GetEmulatorNodes(_mockSessionState.SelectedConnection.Id).Should().HaveCount(1);
    }

    [Test]
    public async Task SetPublishIntervalAsync_DelegatesToStore()
    {
        await _service.SetPublishIntervalAsync(750);

        _service.PublishIntervalMs.Should().Be(750);
        _emulatorSettings.GetEmulatorPublishIntervalMs(_mockSessionState.SelectedConnection.Id).Should().Be(750);
    }

    [Test]
    public async Task StartAsync_SetsIsRunning()
    {
        await _service.AddNodeAsync(SparkplugNode());

        await _service.StartAsync();

        _service.IsRunning.Should().BeTrue();
    }

    [Test]
    public async Task StopAsync_ClearsIsRunning()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        await _service.StopAsync();

        _service.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task StopAsync_InFlight_WhenDispose_Lands_StillReleases()
    {
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var node = SetupSuccessfulNode();
        node.Stop().Returns(async _ =>
        {
            stopEntered.SetResult();
            await releaseStop.Task;
        });

        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        var stop = _service.StopAsync();
        await stopEntered.Task;

        // Dispose lands while the stop still holds the semaphore. Releasing a disposed
        // semaphore throws, which would surface as a failed teardown.
        _service.Dispose();
        releaseStop.SetResult();

        await stop;
    }

    [Test]
    public async Task StopAsync_OneNodeFailsToStop_PreservesHealthySiblingAndSettles()
    {
        var stopFailure = new Exception("stop failed");
        var stopFailed = false;

        var healthy = Substitute.For<ISparkplugNode>();
        healthy.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        healthy.Stop().Returns(Task.CompletedTask);
        healthy.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        healthy.IsConnected.Returns(true);

        var failing = Substitute.For<ISparkplugNode>();
        failing.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        failing.Stop().Returns(_ =>
        {
            if (stopFailed) return Task.CompletedTask;
            stopFailed = true;
            throw stopFailure;
        });
        failing.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        failing.IsConnected.Returns(true);

        ISparkplugNode[] sequence = [healthy, failing, failing, failing];
        var created = 0;
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => new RestartableNode(sequence[created++]));

        var healthyConfig = SparkplugNode("Node-1");
        var failingConfig = SparkplugNode("Node-2");
        await _service.AddNodeAsync(healthyConfig);
        await _service.AddNodeAsync(failingConfig);
        await _service.StartAsync();

        var thrown = await FluentActions.Awaiting(() => _service.StopAsync())
            .Should().ThrowAsync<Exception>();
        thrown.Which.Should().BeSameAs(stopFailure,
            "the runner's original stop failure must surface unchanged");

        _service.IsRunning.Should().BeFalse();
        _mockMetrics.Received(1).ClearEmulatorHealth();
        _service.GetStatus(healthyConfig.Id).Should().Be(NodeRuntimeStatus.Idle);
        _service.GetStatus(failingConfig.Id).Should().Be(NodeRuntimeStatus.Idle);

        // The healthy sibling stopped cleanly, so its adapter is reused on the next start;
        // only the node that failed to stop is rebuilt.
        await _service.StartAsync();

        _service.IsRunning.Should().BeTrue();
        _mockNodeFactory.Received(3).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await healthy.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task StartAsync_WhileRunning_DoesNotStartTwice()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        await _service.StartAsync();

        _mockNodeFactory.Received(1).Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_AfterCleanStop_ReusesSparkplugRunner()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1", "Flow Rate"));

        await _service.StartAsync();
        await _service.StopAsync();
        await _service.StartAsync();

        _mockNodeFactory.Received(1).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
        await node.Received(2).PublishDeviceBirthMessage("Device-1", Arg.Any<List<Metric>>());
    }

    [Test]
    public async Task StartAsync_AfterNodeConfigChange_DoesNotReuseSparkplugRunner()
    {
        var node = SetupSuccessfulNode();
        var config = SparkplugNode("Node-1");
        await _service.AddNodeAsync(config);

        await _service.StartAsync();
        await _service.StopAsync();

        config.NodeId = "Node-2";
        await _service.UpdateNodeAsync(config);
        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task StartAsync_AfterConnectionChange_DoesNotReuseSparkplugRunner()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        await _service.StartAsync();
        await _service.StopAsync();

        var changed = _mockSessionState.SelectedConnection.Clone();
        changed.Host = "other-broker.local";
        _mockSessionState.SelectedConnection = changed;
        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task SetPublishIntervalAsync_AfterStop_StillReusesSparkplugRunner()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1", "Flow Rate"));

        await _service.StartAsync();
        await _service.StopAsync();
        await _service.SetPublishIntervalAsync(1000);
        await _service.StartAsync();

        _mockNodeFactory.Received(1).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task AddNodeAsync_AfterStop_StillReusesUntouchedSparkplugRunner()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        await _service.StartAsync();
        await _service.StopAsync();
        await _service.AddNodeAsync(SparkplugNode("Node-2"));
        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(3).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task RemoveNodeAsync_DiscardsOnlyThatNodeFromReuse()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));
        await _service.StartAsync();
        await _service.StopAsync();

        await _service.RemoveNodeAsync(_service.Nodes.Single(n => n.NodeId == "Node-2").Id);
        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(3).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task SetConnection_WhileStopping_DoesNotResurrectStoppedRunner()
    {
        var connectionId = _mockSessionState.SelectedConnection.Id;
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        await _service.StartAsync();

        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = new SemaphoreSlim(0);
        node.Stop().Returns(_ =>
        {
            stopEntered.Release();
            return stopGate.Task;
        });

        var stop = _service.StopAsync();
        await stopEntered.WaitAsync(TimeSpan.FromSeconds(5));

        _service.SetConnection(Guid.NewGuid());
        stopGate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        _service.SetConnection(connectionId);
        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task ResetForConnectionAsync_WhileStarting_StopsTheEmulationItStarted()
    {
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ =>
        {
            startEntered.Release();
            return startGate.Task;
        });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await startEntered.WaitAsync(TimeSpan.FromSeconds(5));

        var reset = _service.ResetForConnectionAsync(Guid.NewGuid());
        startGate.SetResult();

        await start.WaitAsync(TimeSpan.FromSeconds(5));
        await reset.WaitAsync(TimeSpan.FromSeconds(5));

        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task MainClientDisconnect_WhileStarting_AbortsStartAndStopsRunner()
    {
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ =>
        {
            startEntered.Release();
            return startGate.Task;
        });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await startEntered.WaitAsync(TimeSpan.FromSeconds(5));

        await _disconnectedHandler!(new MqttClientDisconnectedEventArgs(
                false, null!, MqttClientDisconnectReason.NormalDisconnection, null!, null!, null!))
            .WaitAsync(TimeSpan.FromSeconds(5));
        startGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<InvalidOperationException>();
        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task MainClientDisconnect_WhileStopping_DoesNotReenterTeardown()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.StartAsync();

        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopEntered = new SemaphoreSlim(0);
        node.Stop().Returns(_ =>
        {
            stopEntered.Release();
            return stopGate.Task;
        });

        var stop = _service.StopAsync();
        await stopEntered.WaitAsync(TimeSpan.FromSeconds(5));

        // The handler must not wait on the lifecycle semaphore the stop already holds.
        await _disconnectedHandler!(new MqttClientDisconnectedEventArgs(
                false, null!, MqttClientDisconnectReason.NormalDisconnection, null!, null!, null!))
            .WaitAsync(TimeSpan.FromSeconds(5));

        stopGate.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task Dispose_WhileStarting_AbortsStartWithoutRunning()
    {
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ =>
        {
            startEntered.Release();
            return startGate.Task;
        });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await startEntered.WaitAsync(TimeSpan.FromSeconds(5));

        _service.Dispose();
        startGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<ObjectDisposedException>();
        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task Dispose_WhileFirstTickRuns_DoesNotStartPublishLoop()
    {
        var publishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishInvoked = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.PublishMetrics(Arg.Any<List<Metric>>())
            .Returns(_ =>
            {
                publishInvoked.Release();
                return publishGate.Task;
            });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await publishInvoked.WaitAsync(TimeSpan.FromSeconds(5));

        _service.Dispose();
        publishGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<ObjectDisposedException>();
        _service.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task SetConnection_WhileFirstTickRuns_RollsBackCommittedRun()
    {
        var connectionId = _mockSessionState.SelectedConnection.Id;
        var publishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishInvoked = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.PublishMetrics(Arg.Any<List<Metric>>())
            .Returns(_ =>
            {
                publishInvoked.Release();
                return publishGate.Task;
            });
        var config = SparkplugNode("Node-1");
        await _service.AddNodeAsync(config);

        var start = _service.StartAsync();
        await publishInvoked.WaitAsync(TimeSpan.FromSeconds(5));

        // The first tick runs after TryCommitStart, so this invalidates a run that is
        // already committed but has no publish loop yet.
        _service.SetConnection(Guid.NewGuid());
        publishGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<InvalidOperationException>();
        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();

        // A committed run left behind would make IsRunning true and turn this into a no-op.
        _service.SetConnection(connectionId);
        _mockMetrics.ClearReceivedCalls();
        await _service.StartAsync();

        _service.IsRunning.Should().BeTrue();
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
        _mockMetrics.Received(1).UpdateEmulatorHealth(
            Arg.Any<int>(), Arg.Is<long>(cycles => cycles == 1), Arg.Any<int>());
    }

    [Test]
    public async Task StartAsync_SelectionReplacedDuringFirstTick_DoesNotStartPublishLoop()
    {
        var publishGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishInvoked = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.PublishMetrics(Arg.Any<List<Metric>>())
            .Returns(_ =>
            {
                publishInvoked.Release();
                return publishGate.Task;
            });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await publishInvoked.WaitAsync(TimeSpan.FromSeconds(5));

        // The first tick runs after TryCommitStart. A same-id edit replaces the selection
        // without moving the service generation, so only the activation fence can stop this
        // stale session from publishing on.
        var replaced = _mockSessionState.SelectedConnection.Clone();
        replaced.Host = "edited-broker.local";
        _mockSessionState.SelectedConnection = replaced;
        publishGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<InvalidOperationException>();
        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
        await node.Received(1).PublishMetrics(Arg.Any<List<Metric>>());
    }

    [Test]
    public async Task StartAsync_AfterDispose_ThrowsObjectDisposed()
    {
        _service.Dispose();

        var act = () => _service.StartAsync();

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Test]
    public async Task StartAsync_DisposedInsidePreCaptureGateCheck_ThrowsObjectDisposedWithoutCreatingNodes()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode());

        var gate = Substitute.For<ISessionActivityGate>();
        using var service = new EmulationService(
            _emulatorSettings,
            _mockNodeFactory,
            _mockSessionState,
            _mockMqttClient,
            _mockMetrics,
            _mockCertStore,
            _mockQuarantine,
            _pipeline,
            Substitute.For<ILogger<EmulationService>>(),
            _mockHealthCollector,
            gate);
        service.SetConnection(_mockSessionState.SelectedConnection.Id);

        // Dispose lands after the initial precheck, inside the gate check, and before
        // CaptureStartContext rechecks under the generation lock.
        gate.When(g => g.EnsureActive()).Do(_ => service.Dispose());

        var act = () => service.StartAsync();
        await act.Should().ThrowExactlyAsync<ObjectDisposedException>();

        _mockNodeFactory.DidNotReceiveWithAnyArgs().Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<CancellationToken>());
        _mockNodeFactory.DidNotReceiveWithAnyArgs().Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<Func<string, List<Metric>>>(),
            Arg.Any<CancellationToken>());
        await node.DidNotReceiveWithAnyArgs().Start(Arg.Any<SparkplugNodeOptions>());
        service.IsRunning.Should().BeFalse();
        service.StartProgress.Should().BeNull();
    }

    [Test]
    public async Task StartAsync_StartsOneSparkplugNodePerSparkplugConfig()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        await _service.StartAsync();

        _mockNodeFactory.Received(2).Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await node.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task StartAsync_PassesGroupAndNodeIdentifiersToNodeOptions()
    {
        var node = SetupSuccessfulNode();
        SparkplugNodeOptions? captured = null;
        node.Start(Arg.Do<SparkplugNodeOptions>(o => captured = o)).Returns(Task.CompletedTask);
        var config = SparkplugNode("Press-01");
        config.GroupId = "BoilerRoom";
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        captured.Should().NotBeNull();
        captured!.GroupIdentifier.Should().Be("BoilerRoom");
        captured.EdgeNodeIdentifier.Should().Be("Press-01");
    }

    [Test]
    public async Task StartAsync_PublishesDeviceBirthPerDeviceWithItsOwnMetricList()
    {
        var node = SetupSuccessfulNode();
        var births = new List<(string DeviceId, List<string> MetricNames)>();
        node.PublishDeviceBirthMessage(
                Arg.Any<string>(),
                Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => births.Add((ci.ArgAt<string>(0), ci.ArgAt<List<Metric>>(1).Select(m => m.Name).ToList())));

        var config = new EmulatorNodeConfig { Type = EmulatorNodeType.SparkplugB, NodeId = "Node-1" };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Flow-1",
            Metrics = [new EmulatorMetricConfig { Name = "Flow Rate" }, new EmulatorMetricConfig { Name = "Pressure" }]
        });
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Valve-1",
            Metrics = [new EmulatorMetricConfig { Name = "Position" }]
        });
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        births.Should().HaveCount(2);
        births.Should().ContainSingle(b => b.DeviceId == "Flow-1")
            .Which.MetricNames.Should().BeEquivalentTo("Flow Rate", "Pressure");
        births.Should().ContainSingle(b => b.DeviceId == "Valve-1")
            .Which.MetricNames.Should().BeEquivalentTo("Position");
    }

    [Test]
    public async Task StartAsync_FirstTick_PublishesNdataWithHealthMetricNames()
    {
        var node = SetupSuccessfulNode();
        List<string>? publishedNames = null;
        node.PublishMetrics(Arg.Do<List<Metric>>(m => publishedNames = m.Select(x => x.Name).ToList()))
            .Returns(Task.CompletedTask);
        await _service.AddNodeAsync(SparkplugNode());

        await _service.StartAsync();

        publishedNames.Should().NotBeNull();
        publishedNames.Should().BeEquivalentTo(_expectedHealthMetricNames);
    }

    [Test]
    public async Task StartAsync_FirstTick_PublishesDdataOnlyForDevicesWithMetrics()
    {
        var node = SetupSuccessfulNode();
        var config = SparkplugNode("Node-1", "Flow Rate");
        config.Devices.Add(new EmulatorDeviceConfig { DeviceId = "Empty-1" });
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        await node.Received(1).PublishDeviceMetrics("Device-1", Arg.Any<List<Metric>>());
        await node.DidNotReceive().PublishDeviceMetrics("Empty-1", Arg.Any<List<Metric>>());
    }

    [Test]
    public async Task StartAsync_GenericJsonNode_EnqueuesOneMessagePerDeviceOnRenderedTopic()
    {
        var messages = new List<MqttApplicationMessage>();
        await _mockMqttClient.EnqueueAsync(Arg.Do<MqttApplicationMessage>(messages.Add));

        var config = new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.Generic,
            GroupId = "Plant1",
            NodeId = "Press-01",
            PayloadFormatId = "json"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Sensor-1",
            Metrics = [new EmulatorMetricConfig { Name = "Flow Rate" }, new EmulatorMetricConfig { Name = "Valve Open", ValueType = MetricValueType.Boolean, Waveform = WaveformKind.FixedBoolean }]
        });
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        messages.Should().HaveCount(1);
        messages[0].Topic.Should().Be("Plant1/Press-01/Sensor-1");
        var payload = Encoding.UTF8.GetString(messages[0].GetPayloadSegment());
        payload.Should().Contain("\"Flow Rate\"");
        payload.Should().Contain("\"Valve Open\"");
        payload.Should().Contain("\"timestamp\"");
    }

    [Test]
    public async Task StartAsync_GenericPlainTextNode_EnqueuesOneMessagePerMetric()
    {
        var messages = new List<MqttApplicationMessage>();
        await _mockMqttClient.EnqueueAsync(Arg.Do<MqttApplicationMessage>(messages.Add));

        var config = new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.Generic,
            GroupId = "Plant1",
            NodeId = "Press-01",
            PayloadFormatId = "plaintext"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Sensor-1",
            Metrics = [new EmulatorMetricConfig { Name = "Flow Rate" }, new EmulatorMetricConfig { Name = "Pressure" }]
        });
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        messages.Should().HaveCount(2);
        messages.Select(m => m.Topic).Should().BeEquivalentTo(
            "Plant1/Press-01/Sensor-1/Flow Rate",
            "Plant1/Press-01/Sensor-1/Pressure");
    }

    [Test]
    public async Task AddNodeAsync_WhileRunning_ThrowsInvalidOperation()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        var act = () => _service.AddNodeAsync(new EmulatorNodeConfig());

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task UpdateNodeAsync_WhileRunning_ThrowsInvalidOperation()
    {
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        var act = () => _service.UpdateNodeAsync(config);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task RemoveNodeAsync_WhileRunning_ThrowsInvalidOperation()
    {
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        var act = () => _service.RemoveNodeAsync(config.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task RemoveAllNodesAsync_WhileRunning_ThrowsInvalidOperation()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        var act = () => _service.RemoveAllNodesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task SetPublishIntervalAsync_WhileRunning_ThrowsInvalidOperation()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        var act = () => _service.SetPublishIntervalAsync(1000);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task DuplicateNodeAsync_WhileRunning_ThrowsInvalidOperation()
    {
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        var act = () => _service.DuplicateNodeAsync(config.Id, 1);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Test]
    public async Task StopAsync_LeavesNodeDeathToTheNodeStop()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        await _service.StopAsync();

        await node.DidNotReceive().PublishNodeDeathMessage();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task MainClientDisconnect_WhileRunning_StopsEmulation()
    {
        _disconnectedHandler.Should().NotBeNull("service should subscribe to DisconnectedAsync in constructor");
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();
        _service.IsRunning.Should().BeTrue();

        await _disconnectedHandler!(new MqttClientDisconnectedEventArgs(
            false, null!, MqttClientDisconnectReason.NormalDisconnection, null!, null!, null!));

        _service.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task DuplicateNodeAsync_NoSuffix_StartsNumberingAtTwo()
    {
        var source = SparkplugNode("FlowMeter");
        await _service.AddNodeAsync(source);

        var copies = await _service.DuplicateNodeAsync(source.Id, 3);

        copies.Select(c => c.NodeId).Should().Equal("FlowMeter-2", "FlowMeter-3", "FlowMeter-4");
        _service.Nodes.Should().HaveCount(4);
    }

    [Test]
    public async Task DuplicateNodeAsync_ZeroPaddedSuffix_PreservesPadding()
    {
        var source = SparkplugNode("Press-07");
        await _service.AddNodeAsync(source);

        var copies = await _service.DuplicateNodeAsync(source.Id, 2);

        copies.Select(c => c.NodeId).Should().Equal("Press-08", "Press-09");
    }

    [Test]
    public async Task DuplicateNodeAsync_SkipsNodeIdsAlreadyTakenInSameGroup()
    {
        var source = SparkplugNode("Pump-2");
        await _service.AddNodeAsync(source);
        await _service.AddNodeAsync(SparkplugNode("Pump-3"));

        var copies = await _service.DuplicateNodeAsync(source.Id, 1);

        copies.Single().NodeId.Should().Be("Pump-4");
    }

    [Test]
    public async Task DuplicateNodeAsync_DeepCopiesWithFreshGuids()
    {
        var source = SparkplugNode("Press-01", "Flow Rate");
        await _service.AddNodeAsync(source);

        var copy = (await _service.DuplicateNodeAsync(source.Id, 1)).Single();

        copy.Id.Should().NotBe(source.Id);
        copy.Devices.Single().Id.Should().NotBe(source.Devices.Single().Id);
        copy.Devices.Single().Metrics.Single().Id.Should().NotBe(source.Devices.Single().Metrics.Single().Id);
        copy.Devices.Single().DeviceId.Should().Be("Device-1");
        copy.Devices.Single().Metrics.Single().Name.Should().Be("Flow Rate");

        copy.Devices.Single().Metrics.Single().Max = 999;
        source.Devices.Single().Metrics.Single().Max.Should().NotBe(999);
    }

    [Test]
    public async Task Dispose_WhileRunning_DoesNotThrow_AndNoFurtherPublishesOccur()
    {
        await _service.AddNodeAsync(new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.Generic,
            PayloadFormatId = "plaintext",
            NodeId = "Sensor-1",
            Devices =
            {
                new EmulatorDeviceConfig
                {
                    DeviceId = "Dev-1",
                    Metrics = [new EmulatorMetricConfig { Name = "Value" }]
                }
            }
        });
        await _service.StartAsync();

        var publishCountBeforeDispose = (await _mockMqttClient.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IMqttManagedClient.EnqueueAsync))
            .ToAsyncEnumerable()
            .ToListAsync()).Count;

        var act = () => _service.Dispose();
        act.Should().NotThrow();

        _mockMqttClient.ClearReceivedCalls();
        await Task.Delay(50);
        await _mockMqttClient.DidNotReceive().EnqueueAsync(Arg.Any<MqttApplicationMessage>());
    }

    [Test]
    public void GetStatus_BeforeStart_ReturnsIdle()
    {
        _service.GetStatus(Guid.NewGuid()).Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task GetStatus_AfterStart_ConnectedNodeReportsConnected()
    {
        SetupSuccessfulNode();
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        _service.GetStatus(config.Id).Should().Be(NodeRuntimeStatus.Connected);
    }

    [Test]
    public async Task GetStatus_NodeFailsToStart_StartAsyncThrows()
    {
        var node = Substitute.For<ISparkplugNode>();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns<Task>(_ => throw new Exception("Broker unavailable"));
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>()).Returns(node);
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);

        var act = () => _service.StartAsync();
        await act.Should().ThrowAsync<Exception>().WithMessage("*Broker unavailable*");

        _service.IsRunning.Should().BeFalse();
        _service.GetStatus(config.Id).Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task GetStatus_AfterStop_ReturnsIdle()
    {
        var config = SparkplugNode();
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        await _service.StopAsync();

        _service.GetStatus(config.Id).Should().Be(NodeRuntimeStatus.Idle);
    }

    [Test]
    public async Task StateChanged_FiresOnStartAndStop()
    {
        await _service.AddNodeAsync(SparkplugNode());
        var fired = 0;
        _service.StateChanged += () => fired++;

        await _service.StartAsync();
        await _service.StopAsync();

        fired.Should().BeGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task StateChanged_FiresWhenStoreChanges()
    {
        var fired = false;
        _service.StateChanged += () => fired = true;

        await _emulatorSettings.AddEmulatorNodeAsync(_mockSessionState.SelectedConnection.Id, new EmulatorNodeConfig());

        fired.Should().BeTrue();
    }

    [Test]
    public async Task StartAsync_FiveThousandMetricTick_CompletesWithoutPathologicalCost()
    {
        var config = new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.Generic,
            PayloadFormatId = "plaintext",
            NodeId = "Bulk-1"
        };
        for (var d = 0; d < 10; d++)
        {
            var device = new EmulatorDeviceConfig { DeviceId = $"Device-{d}" };
            for (var m = 0; m < 500; m++)
                device.Metrics.Add(new EmulatorMetricConfig { Name = $"Metric-{m}" });
            config.Devices.Add(device);
        }
        await _service.AddNodeAsync(config);

        var stopwatch = Stopwatch.StartNew();
        await _service.StartAsync();
        stopwatch.Stop();

        stopwatch.ElapsedMilliseconds.Should().BeLessThan(5000);
        await _mockMqttClient.Received(5000).EnqueueAsync(Arg.Any<MqttApplicationMessage>());
    }

    [Test]
    public async Task StartAsync_UnknownPayloadFormatId_SkipsPublishWithoutCrash()
    {
        var messages = new List<MqttApplicationMessage>();
        await _mockMqttClient.EnqueueAsync(Arg.Do<MqttApplicationMessage>(messages.Add));

        var config = new EmulatorNodeConfig
        {
            Type = EmulatorNodeType.Generic,
            GroupId = "Plant1",
            NodeId = "Press-01",
            PayloadFormatId = "nonexistent_format"
        };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Sensor-1",
            Metrics = [new EmulatorMetricConfig { Name = "Flow Rate" }]
        });
        await _service.AddNodeAsync(config);

        var act = () => _service.StartAsync();
        await act.Should().NotThrowAsync();

        messages.Should().BeEmpty();
    }

    [Test]
    public async Task ResetForConnectionAsync_StopsRunningEmulation()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();
        _service.IsRunning.Should().BeTrue();

        var newConnId = Guid.NewGuid();
        await _service.ResetForConnectionAsync(newConnId);

        _service.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task ResetForConnectionAsync_SwitchesConnectionId()
    {
        var newConnId = Guid.NewGuid();
        await _emulatorSettings.AddEmulatorNodeAsync(newConnId, new EmulatorNodeConfig { NodeId = "NewNode" });

        await _service.ResetForConnectionAsync(newConnId);

        _service.Nodes.Should().HaveCount(1);
        _service.Nodes[0].NodeId.Should().Be("NewNode");
    }

    [Test]
    public async Task ResetForConnectionAsync_WhenNotRunning_SwitchesConnectionIdWithoutError()
    {
        var newConnId = Guid.NewGuid();
        await _emulatorSettings.AddEmulatorNodeAsync(newConnId, new EmulatorNodeConfig { NodeId = "Node" });

        await _service.ResetForConnectionAsync(newConnId);

        _service.Nodes.Should().HaveCount(1);
        _service.Nodes[0].NodeId.Should().Be("Node");
    }

    [Test]
    public async Task ResetForConnectionAsync_DoesNotAutoStart()
    {
        await _service.AddNodeAsync(SparkplugNode());
        await _service.StartAsync();

        var newConnId = Guid.NewGuid();
        await _emulatorSettings.AddEmulatorNodeAsync(newConnId, new EmulatorNodeConfig { NodeId = "X" });
        await _service.ResetForConnectionAsync(newConnId);

        _service.IsRunning.Should().BeFalse();
    }

    [Test]
    public async Task ResetForConnectionAsync_FiresStateChanged()
    {
        var fired = false;
        _service.StateChanged += () => fired = true;

        await _service.ResetForConnectionAsync(Guid.NewGuid());

        fired.Should().BeTrue();
    }

    [Test]
    public async Task ResetForConnectionAsync_PreservesSavedNodeConfigs()
    {
        var oldConnId = _mockSessionState.SelectedConnection.Id;
        await _service.AddNodeAsync(SparkplugNode());

        var newConnId = Guid.NewGuid();

        await _service.ResetForConnectionAsync(newConnId);

        _emulatorSettings.GetEmulatorNodes(oldConnId).Should().HaveCount(1);
    }

    [Test]
    public void EmulatorNodeConfig_UseMetricAliases_DefaultsToFalse()
    {
        var config = new EmulatorNodeConfig();
        config.UseMetricAliases.Should().BeFalse();
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_NbirthMetricsHaveNameAndAlias()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? capturedKnownMetrics = null;
        _mockNodeFactory.Create(
                Arg.Any<List<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, List<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedKnownMetrics = ci.ArgAt<List<Metric>>(0);
                return node;
            });

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        capturedKnownMetrics.Should().NotBeNull();
        capturedKnownMetrics!.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        capturedKnownMetrics.All(m => m.Alias is not null and not 0).Should().BeTrue();
        capturedKnownMetrics.Select(m => m.Alias).Should().OnlyHaveUniqueItems();
        capturedKnownMetrics.First().Alias.Should().Be(1UL);
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_DbirthMetricsHaveNameAndAlias()
    {
        var node = SetupSuccessfulNode();
        var births = new List<(string DeviceId, List<Metric> Metrics)>();
        node.PublishDeviceBirthMessage(
                Arg.Any<string>(),
                Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => births.Add((ci.ArgAt<string>(0), ci.ArgAt<List<Metric>>(1))));

        var config = new EmulatorNodeConfig { Type = EmulatorNodeType.SparkplugB, NodeId = "Node-1" };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Flow-1",
            Metrics = [new EmulatorMetricConfig { Name = "Flow Rate" }, new EmulatorMetricConfig { Name = "Pressure" }]
        });
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        births.Should().ContainSingle(b => b.DeviceId == "Flow-1");
        var metrics = births.Single(b => b.DeviceId == "Flow-1").Metrics;
        metrics.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        metrics.All(m => m.Alias is not null and not 0).Should().BeTrue();
        metrics.Select(m => m.Alias).Should().OnlyHaveUniqueItems();
        metrics.First().Alias.Should().Be(1UL);
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_NdataMetricsHaveAliasOnly()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? publishedMetrics = null;
        node.PublishMetrics(Arg.Do<List<Metric>>(m => publishedMetrics = m))
            .Returns(Task.CompletedTask);

        var config = SparkplugNode("Node-1");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        publishedMetrics.Should().NotBeNull();
        publishedMetrics!.All(m => m.Name == null).Should().BeTrue();
        publishedMetrics.All(m => m.Alias is not null and not 0).Should().BeTrue();
        publishedMetrics.Select(m => m.Alias).Should().OnlyHaveUniqueItems();
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_DdataMetricsHaveAliasOnly()
    {
        var node = SetupSuccessfulNode();
        var deviceMetrics = new Dictionary<string, List<Metric>>();
        node.PublishDeviceMetrics(
            Arg.Any<string>(),
            Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => deviceMetrics[ci.ArgAt<string>(0)] = ci.ArgAt<List<Metric>>(1));

        var config = SparkplugNode("Node-1", "Flow Rate", "Pressure");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        deviceMetrics.Should().ContainKey("Device-1");
        var metrics = deviceMetrics["Device-1"];
        metrics.All(m => m.Name == null).Should().BeTrue();
        metrics.All(m => m.Alias is not null and not 0).Should().BeTrue();
        metrics.Select(m => m.Alias).Should().OnlyHaveUniqueItems();
        metrics.First().Alias.Should().Be(1UL);
    }

    [Test]
    public async Task StartAsync_AliasesDisabled_MetricsHaveNameOnlyNoAlias()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? publishedMetrics = null;
        node.PublishMetrics(Arg.Do<List<Metric>>(m => publishedMetrics = m))
            .Returns(Task.CompletedTask);

        var config = SparkplugNode("Node-1");
        config.UseMetricAliases = false;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        publishedMetrics.Should().NotBeNull();
        publishedMetrics!.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        publishedMetrics.All(m => m.Alias == null).Should().BeTrue();
    }

    [Test]
    public async Task StartAsync_AliasesDisabled_NbirthMetricsHaveNameOnlyNoAlias()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? capturedKnownMetrics = null;
        _mockNodeFactory.Create(
            Arg.Do<List<Metric>>(m => capturedKnownMetrics = m),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<CancellationToken>()).Returns(node);

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = false;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        capturedKnownMetrics.Should().NotBeNull();
        capturedKnownMetrics!.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        capturedKnownMetrics.All(m => m.Alias == null).Should().BeTrue();
    }

    [Test]
    public async Task StartAsync_AliasesDisabled_DbirthMetricsHaveNameOnlyNoAlias()
    {
        var node = SetupSuccessfulNode();
        var births = new List<(string DeviceId, List<Metric> Metrics)>();
        node.PublishDeviceBirthMessage(
                Arg.Any<string>(),
                Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => births.Add((ci.ArgAt<string>(0), ci.ArgAt<List<Metric>>(1))));

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = false;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        births.Should().ContainSingle();
        var metrics = births[0].Metrics;
        metrics.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        metrics.All(m => m.Alias == null).Should().BeTrue();
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_AreDeterministicAcrossRuns()
    {
        var node1 = SetupSuccessfulNode();
        List<Metric>? run1Metrics = null;
        node1.PublishMetrics(Arg.Do<List<Metric>>(m => run1Metrics = m))
            .Returns(Task.CompletedTask);
        var config1 = SparkplugNode("Node-1", "Flow Rate");
        config1.UseMetricAliases = true;
        await _service.AddNodeAsync(config1);
        await _service.StartAsync();
        var run1Aliases = run1Metrics!.Select(m => m.Alias).ToList();
        await _service.StopAsync();
        await _service.RemoveAllNodesAsync();

        var node2 = SetupSuccessfulNode();
        List<Metric>? run2Metrics = null;
        node2.PublishMetrics(Arg.Do<List<Metric>>(m => run2Metrics = m))
            .Returns(Task.CompletedTask);
        var config2 = SparkplugNode("Node-1", "Flow Rate");
        config2.UseMetricAliases = true;
        await _service.AddNodeAsync(config2);
        await _service.StartAsync();
        var run2Aliases = run2Metrics!.Select(m => m.Alias).ToList();

        run1Aliases.Should().AllSatisfy(a => a.Should().NotBeNull());
        run2Aliases.Should().AllSatisfy(a => a.Should().NotBeNull());
        run1Aliases.Should().Equal(run2Aliases);
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_MultipleDevicesHaveIndependentAliasSequences()
    {
        var node = SetupSuccessfulNode();
        var deviceMetrics = new Dictionary<string, List<Metric>>();
        node.PublishDeviceMetrics(
            Arg.Any<string>(),
            Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => deviceMetrics[ci.ArgAt<string>(0)] = ci.ArgAt<List<Metric>>(1));

        var config = new EmulatorNodeConfig { Type = EmulatorNodeType.SparkplugB, NodeId = "Node-1" };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Flow-1",
            Metrics =
            [
                new EmulatorMetricConfig { Name = "Flow Rate" },
                new EmulatorMetricConfig { Name = "Pressure" },
                new EmulatorMetricConfig { Name = "Temperature" }
            ]
        });
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = "Valve-1",
            Metrics = [new EmulatorMetricConfig { Name = "Position" }]
        });
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        deviceMetrics.Should().ContainKey("Flow-1");
        deviceMetrics.Should().ContainKey("Valve-1");

        var flowMetrics = deviceMetrics["Flow-1"];
        flowMetrics.Should().HaveCount(3);
        flowMetrics.Select(m => m.Alias).Should().BeEquivalentTo(new ulong?[] { 1, 2, 3 });

        var valveMetrics = deviceMetrics["Valve-1"];
        valveMetrics.Should().HaveCount(1);
        valveMetrics.Single().Alias.Should().Be(1UL);
    }

    [Test]
    public async Task StartAsync_AliasesEnabled_AliasZeroNeverAssigned()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? capturedKnownMetrics = null;
        _mockNodeFactory.Create(
                Arg.Any<List<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, List<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedKnownMetrics = ci.ArgAt<List<Metric>>(0);
                return node;
            });
        List<Metric>? publishedMetrics = null;
        node.PublishMetrics(Arg.Do<List<Metric>>(m => publishedMetrics = m))
            .Returns(Task.CompletedTask);
        var deviceMetrics = new Dictionary<string, List<Metric>>();
        node.PublishDeviceMetrics(
            Arg.Any<string>(),
            Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => deviceMetrics[ci.ArgAt<string>(0)] = ci.ArgAt<List<Metric>>(1));

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);

        await _service.StartAsync();

        capturedKnownMetrics!.All(m => m.Alias is not null and not 0).Should().BeTrue();
        publishedMetrics!.All(m => m.Alias is not null and not 0).Should().BeTrue();
        deviceMetrics["Device-1"].All(m => m.Alias is not null and not 0).Should().BeTrue();
    }

    [Test]
    public async Task Rebirth_AliasesEnabled_KnownMetricsPassedToFactoryHaveAliases()
    {
        var node = SetupSuccessfulNode();
        List<Metric>? capturedKnownMetrics = null;
        _mockNodeFactory.Create(
                Arg.Any<List<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, List<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedKnownMetrics = ci.ArgAt<List<Metric>>(0);
                return node;
            });

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        capturedKnownMetrics.Should().NotBeNull();
        capturedKnownMetrics!.All(m => m.Alias is not null and not 0).Should().BeTrue();
        capturedKnownMetrics.All(m => !string.IsNullOrEmpty(m.Name)).Should().BeTrue();
        capturedKnownMetrics.Select(m => m.Alias).Should().OnlyHaveUniqueItems();
    }

    [Test]
    public async Task Rebirth_AliasesEnabled_DbirthRepublishedWithAliases()
    {
        var node = SetupSuccessfulNode();
        var birthCalls = new List<(string DeviceId, List<Metric> Metrics)>();
        node.PublishDeviceBirthMessage(Arg.Any<string>(), Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask)
            .AndDoes(ci => birthCalls.Add((ci.ArgAt<string>(0), ci.ArgAt<List<Metric>>(1))));

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = true;
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        birthCalls.Should().ContainSingle();
        birthCalls[0].Metrics.All(m => m.Alias is not null and not 0).Should().BeTrue();

        _mockNodeFactory.Received(1).Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<Func<string, List<Metric>>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Rebirth_AliasesDisabled_NoDeviceCallbackPassed()
    {
        var node = SetupSuccessfulNode();

        var config = SparkplugNode("Node-1", "Flow Rate");
        config.UseMetricAliases = false;
        await _service.AddNodeAsync(config);
        await _service.StartAsync();

        _mockNodeFactory.Received(1).Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<CancellationToken>());
        _mockNodeFactory.DidNotReceive().Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<Func<string, List<Metric>>>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public void SparkplugNet_Metric_AliasIsSettableAndSerializes()
    {
        var metric = new Metric("Test", DataType.Double, 42.0);
        metric.Alias = 7;

        metric.Alias.Should().Be(7UL);

        var bytes = SerializeMetricThroughPayload(metric);
        var roundtripped = DeserializePayloadToMetric(bytes);

        roundtripped.Name.Should().Be("Test");
        roundtripped.Alias.Should().Be(7UL);
    }

    [Test]
    public void SparkplugNet_Metric_NameNull_OmitsFieldInSerialization()
    {
        var metric = new Metric("Test", DataType.Double, 42.0);
        metric.Alias = 7;
        metric.Name = null!;

        var bytesWithName = SerializeMetricThroughPayload(new Metric("Test", DataType.Double, 42.0) { Alias = 7 });
        var bytesNullName = SerializeMetricThroughPayload(metric);

        bytesNullName.Length.Should().BeLessThan(bytesWithName.Length,
            "Name=null must omit the name field from the serialized payload");

        var roundtripped = DeserializePayloadToMetric(bytesNullName);
        roundtripped.Alias.Should().Be(7UL);
    }

    private static byte[] SerializeMetricThroughPayload(Metric metric)
    {
        var payload = new Payload();
        payload.Metrics.Add(metric);

        var sparkplugAsm = typeof(Metric).Assembly;
        var converterType = sparkplugAsm.GetType("SparkplugNet.VersionB.PayloadConverter")!;
        var protoPayloadType = sparkplugAsm.GetType("SparkplugNet.VersionB.ProtoBuf.ProtoBufPayload")!;
        var helperType = sparkplugAsm.GetType("SparkplugNet.Core.PayloadHelper")!;

        var convertMethod = converterType.GetMethod("ConvertVersionBPayload",
            BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(Payload) }, null)!;
        var protoPayload = convertMethod.Invoke(null, new object[] { payload })!;

        var serializeMethod = helperType
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .First(m => m.Name == "Serialize" && m.GetParameters().Length == 1);
        var genericSerialize = serializeMethod.MakeGenericMethod(protoPayloadType);

        return (byte[])genericSerialize.Invoke(null, new object[] { protoPayload })!;
    }

    private static Metric DeserializePayloadToMetric(byte[] data)
    {
        var sparkplugAsm = typeof(Metric).Assembly;
        var converterType = sparkplugAsm.GetType("SparkplugNet.VersionB.PayloadConverter")!;
        var protoPayloadType = sparkplugAsm.GetType("SparkplugNet.VersionB.ProtoBuf.ProtoBufPayload")!;
        var helperType = sparkplugAsm.GetType("SparkplugNet.Core.PayloadHelper")!;

        var deserializeMethod = helperType
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .First(m => m.Name == "Deserialize" && m.GetParameters().Length == 1);
        var genericDeserialize = deserializeMethod.MakeGenericMethod(protoPayloadType);
        var protoPayload = genericDeserialize.Invoke(null, new object[] { data })!;

        var convertMethod = converterType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "ConvertVersionBPayload"
                        && m.GetParameters()[0].ParameterType != typeof(Payload));
        // Reflection does not apply optional parameter defaults; Type.Missing does.
        var convertArgs = new object?[convertMethod.GetParameters().Length];
        convertArgs[0] = protoPayload;
        for (var i = 1; i < convertArgs.Length; i++)
            convertArgs[i] = Type.Missing;
        var payload = (Payload)convertMethod.Invoke(null, convertArgs)!;

        return payload.Metrics[0];
    }

    [Test]
    public async Task StartAsync_FirstTick_CallsUpdateEmulatorHealth()
    {
        await _service.AddNodeAsync(SparkplugNode("node-01"));
        await _service.StartAsync();

        _mockMetrics.Received(1).UpdateEmulatorHealth(
            Arg.Is<int>(n => n >= 0),
            Arg.Is<long>(n => n >= 0),
            Arg.Is<int>(n => n >= 0));
    }

    [Test]
    public async Task StopAsync_CallsClearEmulatorHealth()
    {
        await _service.AddNodeAsync(SparkplugNode("node-01"));
        await _service.StartAsync();
        await _service.StopAsync();

        _mockMetrics.Received(1).ClearEmulatorHealth();
    }

    [Test]
    public void StartProgress_BeforeStart_IsNull()
    {
        _service.StartProgress.Should().BeNull();
    }

    [Test]
    public async Task StartAsync_TwoNodes_ExactProgressSequence()
    {
        var tcs1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var node1 = Substitute.For<ISparkplugNode>();
        node1.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ => tcs1.Task);
        node1.Stop().Returns(Task.CompletedTask);
        node1.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node1.IsConnected.Returns(true);

        var node2 = Substitute.For<ISparkplugNode>();
        node2.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ => tcs2.Task);
        node2.Stop().Returns(Task.CompletedTask);
        node2.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node2.IsConnected.Returns(true);

        var callCount = 0;
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => callCount++ == 0 ? node1 : node2);

        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        var events = new List<EmulationStartProgress?>();
        var eventSignal = new SemaphoreSlim(0);
        _service.StateChanged += () =>
        {
            events.Add(_service.StartProgress);
            eventSignal.Release();
        };

        var startTask = _service.StartAsync();

        // Initial (0, 2) fires synchronously before first await yields
        await eventSignal.WaitAsync(TimeSpan.FromSeconds(5));
        events.Should().HaveCount(1);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(2);

        // No increment while first runner is still pending
        _service.StartProgress!.InitializedNodeCount.Should().Be(0);

        // Complete first runner
        tcs1.SetResult();
        await eventSignal.WaitAsync(TimeSpan.FromSeconds(5));
        events.Should().HaveCount(2);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(2);

        // No 2/2 while second runner is still pending
        _service.StartProgress!.InitializedNodeCount.Should().Be(1);

        // Complete second runner → (2,2) then terminal null
        tcs2.SetResult();
        await eventSignal.WaitAsync(TimeSpan.FromSeconds(5));
        await eventSignal.WaitAsync(TimeSpan.FromSeconds(5));

        await startTask;

        events.Should().HaveCount(4);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(2);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(2);
        events[2]!.InitializedNodeCount.Should().Be(2);
        events[2]!.TotalNodeCount.Should().Be(2);
        events[3].Should().BeNull();
    }

    [Test]
    public async Task StartAsync_SecondNodeFails_ThrowsStartupFailed_StopCalledOnce()
    {
        var node1 = Substitute.For<ISparkplugNode>();
        node1.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        node1.Stop().Returns(_ => throw new Exception("rollback failed"));
        node1.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node1.IsConnected.Returns(true);

        var node2 = Substitute.For<ISparkplugNode>();
        node2.Start(Arg.Any<SparkplugNodeOptions>())
            .Returns<Task>(_ => throw new Exception("startup failed"));
        node2.Stop().Returns(Task.CompletedTask);
        node2.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        node2.IsConnected.Returns(true);

        var callCount = 0;
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => callCount++ == 0 ? node1 : node2);

        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        var events = new List<EmulationStartProgress?>();
        _service.StateChanged += () => events.Add(_service.StartProgress);

        var act = () => _service.StartAsync();
        await act.Should().ThrowAsync<Exception>().WithMessage("*startup failed*");

        _ = node1.Received(1).Stop();
        _service.StartProgress.Should().BeNull();

        events.Should().HaveCount(3);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(2);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(2);
        events[2].Should().BeNull();
    }

    [Test]
    public async Task StartAsync_SecondNodeFails_ReusesTheNodeThatRolledBackCleanly()
    {
        var healthy = Substitute.For<ISparkplugNode>();
        healthy.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        healthy.Stop().Returns(Task.CompletedTask);
        healthy.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        healthy.IsConnected.Returns(true);

        var failing = Substitute.For<ISparkplugNode>();
        failing.Start(Arg.Any<SparkplugNodeOptions>()).Returns<Task>(_ => throw new Exception("startup failed"));
        failing.Stop().Returns(Task.CompletedTask);
        failing.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        failing.IsConnected.Returns(true);

        ISparkplugNode[] sequence = [healthy, failing, failing, failing];
        var created = 0;
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => new RestartableNode(sequence[created++]));

        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        await FluentActions.Awaiting(() => _service.StartAsync())
            .Should().ThrowAsync<Exception>().WithMessage("*startup failed*");
        _service.IsRunning.Should().BeFalse();
        await healthy.Received(1).Stop();

        failing.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        await _service.StartAsync();

        _service.IsRunning.Should().BeTrue();
        // Node-1's cleanly rolled-back adapter is reused; only Node-2 needs a new one.
        _mockNodeFactory.Received(3).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
        await healthy.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
        await failing.Received(2).Start(Arg.Any<SparkplugNodeOptions>());
    }

    [Test]
    public async Task StartAsync_RollbackStopFails_DoesNotReuseThatNode()
    {
        var stopFailed = false;
        var unhealthy = Substitute.For<ISparkplugNode>();
        unhealthy.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        unhealthy.Stop().Returns(_ =>
        {
            if (stopFailed) return Task.CompletedTask;
            stopFailed = true;
            throw new Exception("rollback stop failed");
        });
        unhealthy.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        unhealthy.IsConnected.Returns(true);

        var failing = Substitute.For<ISparkplugNode>();
        failing.Start(Arg.Any<SparkplugNodeOptions>()).Returns<Task>(_ => throw new Exception("startup failed"));
        failing.Stop().Returns(Task.CompletedTask);
        failing.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        failing.IsConnected.Returns(true);

        ISparkplugNode[] sequence = [unhealthy, failing, unhealthy, failing];
        var created = 0;
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(_ => new RestartableNode(sequence[created++]));

        await _service.AddNodeAsync(SparkplugNode("Node-1"));
        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        await FluentActions.Awaiting(() => _service.StartAsync())
            .Should().ThrowAsync<Exception>().WithMessage("*startup failed*");

        failing.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        await _service.StartAsync();

        _service.IsRunning.Should().BeTrue();
        // A node that failed to stop is discarded, so both nodes are built again.
        _mockNodeFactory.Received(4).Create(
            Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_ConnectionSwitchDuringStart_ReadsSettingsForTheCapturedConnection()
    {
        var connectionId = _mockSessionState.SelectedConnection.Id;
        var switchedId = Guid.NewGuid();
        var config = SparkplugNode("Node-1");
        var settings = Substitute.For<IEmulatorSettings>();
        settings.GetEmulatorPublishIntervalMs(Arg.Any<Guid>()).Returns(120_000);

        using var service = new EmulationService(
            settings,
            _mockNodeFactory,
            _mockSessionState,
            _mockMqttClient,
            _mockMetrics,
            _mockCertStore,
            _mockQuarantine,
            _pipeline,
            Substitute.For<ILogger<EmulationService>>(),
            _mockHealthCollector);
        service.SetConnection(connectionId);

        settings.GetEmulatorNodes(connectionId).Returns(_ =>
        {
            // The switch lands after the start captured its context and before its next
            // settings read, so the start must not follow it onto the new connection.
            service.SetConnection(switchedId);
            return [config];
        });

        var act = () => service.StartAsync();
        await act.Should().ThrowAsync<InvalidOperationException>();

        settings.Received(1).GetEmulatorPublishIntervalMs(connectionId);
        settings.DidNotReceive().GetEmulatorPublishIntervalMs(switchedId);
    }

    [Test]
    public async Task StartAsync_SelectionReboundBeforeServiceBind_RejectsWithoutStartingRunners()
    {
        var node = SetupSuccessfulNode();
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        // The new connection attempt replaces the selection before this service is rebound,
        // so its settings key still names the previous connection.
        _mockSessionState.SelectedConnection = new Connection { Host = "next-broker.local" };

        var act = () => _service.StartAsync();
        await act.Should().ThrowAsync<InvalidOperationException>();

        _mockNodeFactory.DidNotReceiveWithAnyArgs().Create(
            Arg.Any<List<Metric>>(),
            Arg.Any<SparkplugSpecificationVersion>(),
            Arg.Any<CancellationToken>());
        await node.DidNotReceiveWithAnyArgs().Start(Arg.Any<SparkplugNodeOptions>());
        _service.IsRunning.Should().BeFalse();
        _service.StartProgress.Should().BeNull();
    }

    [Test]
    public async Task StartAsync_SelectionReplacedDuringStart_RollsBackBeforeCommit()
    {
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new SemaphoreSlim(0);
        var node = SetupSuccessfulNode();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(_ =>
        {
            startEntered.Release();
            return startGate.Task;
        });
        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var start = _service.StartAsync();
        await startEntered.WaitAsync(TimeSpan.FromSeconds(5));

        // Same connection id, edited values: the service generation does not move, so only
        // the selection recheck can see that the runners were built from a stale snapshot.
        var replaced = _mockSessionState.SelectedConnection.Clone();
        replaced.Host = "edited-broker.local";
        _mockSessionState.SelectedConnection = replaced;
        startGate.SetResult();

        await FluentActions.Awaiting(() => start)
            .Should().ThrowAsync<InvalidOperationException>();
        _service.IsRunning.Should().BeFalse();
        await node.Received(1).Stop();
    }

    [Test]
    public async Task StartAsync_RetryAfterFailure_CapturesOnlyRetryEvents()
    {
        var failNode = Substitute.For<ISparkplugNode>();
        failNode.Start(Arg.Any<SparkplugNodeOptions>())
            .Returns<Task>(_ => throw new Exception("fail"));
        failNode.Stop().Returns(Task.CompletedTask);
        failNode.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        failNode.IsConnected.Returns(true);
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(failNode);

        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        try { await _service.StartAsync(); }
        catch { /* expected */ }

        _service.StartProgress.Should().BeNull();

        await _service.RemoveAllNodesAsync();

        var successNode = Substitute.For<ISparkplugNode>();
        successNode.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        successNode.Stop().Returns(Task.CompletedTask);
        successNode.PublishMetrics(Arg.Any<List<Metric>>()).Returns(Task.CompletedTask);
        successNode.IsConnected.Returns(true);
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(successNode);

        await _service.AddNodeAsync(SparkplugNode("Node-2"));

        var events = new List<EmulationStartProgress?>();
        _service.StateChanged += () => events.Add(_service.StartProgress);

        await _service.StartAsync();

        events.Should().HaveCount(3);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(1);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(1);
        events[2].Should().BeNull();
    }

    [Test]
    public async Task StartAsync_FirstTickPending_ProgressHoldsAtOneOfOne()
    {
        var publishTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishInvoked = new SemaphoreSlim(0);

        var node = Substitute.For<ISparkplugNode>();
        node.Start(Arg.Any<SparkplugNodeOptions>()).Returns(Task.CompletedTask);
        node.Stop().Returns(Task.CompletedTask);
        node.PublishMetrics(Arg.Any<List<Metric>>())
            .Returns(_ => publishTcs.Task)
            .AndDoes(_ => publishInvoked.Release());
        node.PublishDeviceMetrics(Arg.Any<string>(), Arg.Any<List<Metric>>())
            .Returns(Task.CompletedTask);
        node.IsConnected.Returns(true);
        _mockNodeFactory.Create(Arg.Any<List<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(), Arg.Any<CancellationToken>())
            .Returns(node);

        await _service.AddNodeAsync(SparkplugNode("Node-1"));

        var events = new List<EmulationStartProgress?>();
        _service.StateChanged += () => events.Add(_service.StartProgress);

        var startTask = _service.StartAsync();

        // Deterministically wait until PublishMetrics is invoked by the first tick
        await publishInvoked.WaitAsync(TimeSpan.FromSeconds(5));

        // Progress is 0/1, 1/1 with no terminal null while tick is pending
        events.Should().HaveCount(2);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(1);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(1);

        // StartProgress holds at 1/1 while the first tick is still pending
        _service.StartProgress!.InitializedNodeCount.Should().Be(1);
        _service.StartProgress!.TotalNodeCount.Should().Be(1);

        // Complete the pending publish so StartAsync can finish
        publishTcs.SetResult();
        await startTask;

        // Final sequence includes the terminal null
        events.Should().HaveCount(3);
        events[0]!.InitializedNodeCount.Should().Be(0);
        events[0]!.TotalNodeCount.Should().Be(1);
        events[1]!.InitializedNodeCount.Should().Be(1);
        events[1]!.TotalNodeCount.Should().Be(1);
        events[2].Should().BeNull();
    }

    [Test]
    public async Task StartAsync_ZeroNodes_EmitsZeroProgress()
    {
        var progressSnapshots = new List<EmulationStartProgress?>();
        _service.StateChanged += () => progressSnapshots.Add(_service.StartProgress);

        await _service.StartAsync();

        // Should see (0,0) then null
        progressSnapshots.Should().HaveCount(2);
        progressSnapshots[0]!.InitializedNodeCount.Should().Be(0);
        progressSnapshots[0]!.TotalNodeCount.Should().Be(0);
        progressSnapshots[1].Should().BeNull();
    }
}
