using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;

namespace MqttProbe.Core.Services.Emulation;

public interface IEmulationService : IDisposable
{
    public IReadOnlyList<EmulatorNodeConfig> Nodes { get; }
    public int PublishIntervalMs { get; }
    public bool IsRunning { get; }
    public EmulationStartProgress? StartProgress { get; }
    public event Action? StateChanged;

    public void SetConnection(Guid connectionId);
    public Task ResetForConnectionAsync(Guid connectionId);
    public Task AddNodeAsync(EmulatorNodeConfig node);
    public Task UpdateNodeAsync(EmulatorNodeConfig node);
    public Task RemoveNodeAsync(Guid nodeId);
    public Task RemoveAllNodesAsync();
    public Task<IReadOnlyList<EmulatorNodeConfig>> DuplicateNodeAsync(Guid nodeId, int copies);
    public Task SetPublishIntervalAsync(int intervalMs);
    public Task StartAsync();
    public Task StopAsync();
    public NodeRuntimeStatus GetStatus(Guid nodeId);
}

public sealed record EmulationStartProgress(int InitializedNodeCount, int TotalNodeCount);

public partial class EmulationService : IEmulationService
{
    private readonly IEmulatorSettings _emulatorSettings;
    private readonly ISparkplugNodeFactory _nodeFactory;
    private readonly ISessionState _sessionState;
    private readonly IMqttManagedClient _managedMqttClient;
    private readonly IUxMetricsService _metrics;
    private readonly ICertificateAssetStore _certStore;
    private readonly ICertificateSessionQuarantine _quarantine;
    private readonly PayloadPipeline _pipeline;
    private readonly ILogger<EmulationService> _logger;
    private readonly NodeHealthMetricsProvider _healthMetrics;
    private readonly ISessionActivityGate _activityGate;

    private List<INodeRunner> _runners = [];
    private readonly SparkplugRunnerCache _restartableRunners = new();
    private readonly Lock _generationLock = new();
    private CancellationTokenSource? _cts;
    private Task? _publishLoop;
    private long _publishCycles;
    private long _loopStartTimestamp;
    private long _generation;
    private volatile bool _disposed;
    private Guid _connectionId;
    private EmulationStartProgress? _startProgress;
    private readonly SemaphoreSlim _lifecycleSemaphore = new(1, 1);

    public EmulationStartProgress? StartProgress => _startProgress;

    public EmulationService(IEmulatorSettings emulatorSettings,
        ISparkplugNodeFactory nodeFactory,
        ISessionState sessionState,
        IMqttManagedClient managedMqttClient,
        IUxMetricsService metrics,
        ICertificateAssetStore certStore,
        ICertificateSessionQuarantine quarantine,
        PayloadPipeline pipeline,
        ILogger<EmulationService> logger,
        IAppHealthMetricsCollector healthCollector,
        ISessionActivityGate? activityGate = null)
    {
        _emulatorSettings = emulatorSettings;
        _nodeFactory = nodeFactory;
        _sessionState = sessionState;
        _managedMqttClient = managedMqttClient;
        _metrics = metrics;
        _certStore = certStore;
        _quarantine = quarantine;
        _pipeline = pipeline;
        _logger = logger;
        _healthMetrics = new NodeHealthMetricsProvider(healthCollector);
        _activityGate = activityGate ?? new AlwaysActiveSessionActivityGate();
        _emulatorSettings.EmulatorsChanged += OnEmulatorsChanged;
        _managedMqttClient.DisconnectedAsync += OnMainClientDisconnected;
    }

    public event Action? StateChanged;

    public IReadOnlyList<EmulatorNodeConfig> Nodes => _emulatorSettings.GetEmulatorNodes(_connectionId);

    public int PublishIntervalMs => _emulatorSettings.GetEmulatorPublishIntervalMs(_connectionId);

    public bool IsRunning => _cts is { IsCancellationRequested: false };

    public void SetConnection(Guid connectionId)
    {
        // Swap and bump inside one critical section: a start captures both under this same
        // lock, so it can never pair the new generation with the connection it replaced and
        // then commit runners built from the old connection's settings.
        lock (_generationLock)
        {
            if (_connectionId != connectionId)
            {
                _generation++;
                _connectionId = connectionId;
                _restartableRunners.Clear();
            }
        }

        StateChanged?.Invoke();
    }

    public async Task ResetForConnectionAsync(Guid connectionId)
    {
        await _lifecycleSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            InvalidateGeneration();
            await StopCoreAsync();
            // Runners belong to the connection that just stopped; drop them after the stop
            // so the reuse cache cannot carry them into the new session.
            _restartableRunners.Clear();
            lock (_generationLock)
                _connectionId = connectionId;
        }
        finally
        {
            _lifecycleSemaphore.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task AddNodeAsync(EmulatorNodeConfig node)
    {
        ThrowIfRunning();
        await _emulatorSettings.AddEmulatorNodeAsync(_connectionId, node);
    }

    public async Task UpdateNodeAsync(EmulatorNodeConfig node)
    {
        ThrowIfRunning();
        await _emulatorSettings.UpdateEmulatorNodeAsync(_connectionId, node);
    }

    public async Task RemoveNodeAsync(Guid nodeId)
    {
        ThrowIfRunning();
        _restartableRunners.Remove(nodeId);
        await _emulatorSettings.RemoveEmulatorNodeAsync(_connectionId, nodeId);
    }

    public async Task RemoveAllNodesAsync()
    {
        ThrowIfRunning();
        _restartableRunners.Clear();
        await _emulatorSettings.RemoveAllEmulatorNodesAsync(_connectionId);
    }

    public async Task<IReadOnlyList<EmulatorNodeConfig>> DuplicateNodeAsync(Guid nodeId, int copies)
    {
        ThrowIfRunning();
        var source = _emulatorSettings.GetEmulatorNodes(_connectionId).FirstOrDefault(n => n.Id == nodeId)
            ?? throw new ArgumentException($"No emulator node with id {nodeId}.", nameof(nodeId));

        var names = GenerateCopyNames(source.NodeId, source.GroupId, _emulatorSettings.GetEmulatorNodes(_connectionId), copies);
        var created = new List<EmulatorNodeConfig>(copies);
        foreach (var name in names)
        {
            var clone = CloneWithFreshIds(source);
            clone.NodeId = name;
            created.Add(clone);
            await _emulatorSettings.AddEmulatorNodeAsync(_connectionId, clone);
        }

        return created;
    }

    public async Task SetPublishIntervalAsync(int intervalMs)
    {
        ThrowIfRunning();
        await _emulatorSettings.SetEmulatorPublishIntervalAsync(_connectionId, intervalMs);
    }

    public async Task StartAsync()
    {
        // Serialized with StopAsync and ResetForConnectionAsync: a runner must not be
        // checked out of the reuse cache while the teardown that would fill it is still
        // running, and a reset must not land between a start and its commit.
        await _lifecycleSemaphore.WaitAsync(CancellationToken.None);
        try
        {
            await StartCoreAsync();
        }
        finally
        {
            _lifecycleSemaphore.Release();
        }
    }

    private async Task StartCoreAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning) return;
        _activityGate.EnsureActive();

        // Captured together before the first await: the commit is fenced against the
        // generation, every settings read uses the same connection id, and the connection
        // the runners use is the one those settings belong to.
        var start = CaptureStartSnapshot();

        var snapshot = CloneNodes(_emulatorSettings.GetEmulatorNodes(start.ConnectionId));
        var totalNodes = snapshot.Count;

        _startProgress = new EmulationStartProgress(0, totalNodes);
        try { StateChanged?.Invoke(); }
        catch { _startProgress = null; throw; }

        var startedRunners = new List<INodeRunner>();
        var newRunners = new List<INodeRunner>();
        CancellationTokenSource? committedCts = null;
        try
        {
            var intervalMs = _emulatorSettings.GetEmulatorPublishIntervalMs(start.ConnectionId);
            var sparkplugCount = snapshot.Count(n => n.Type == EmulatorNodeType.SparkplugB);
            var initialKnownMetrics = _healthMetrics.BuildSnapshot(sparkplugCount, 0);

            foreach (var node in snapshot)
                newRunners.Add(CreateRunner(node, start.Connection, initialKnownMetrics));

            await StartRunnersAsync(newRunners, startedRunners, totalNodes);

            EnsureStartStillCurrent(start.ConnectionId, start.SelectionRevision);

            if (!TryCommitStart(start.Generation, newRunners, out var cts))
                throw StartInvalidated();

            committedCts = cts;

            await FinishStartAsync(start, cts, intervalMs);
        }
        catch (Exception)
        {
            await RollbackStartAsync(startedRunners);
            RollbackCommittedStart(committedCts);
            PreserveRestartableRunners(newRunners, start.CacheGeneration);
            throw;
        }

        _startProgress = null;
        StateChanged?.Invoke();
    }

    public async Task StopAsync()
    {
        if (_disposed) return;
        await _lifecycleSemaphore.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleSemaphore.Release();
        }
    }

    // Caller holds _lifecycleSemaphore.
    private async Task StopCoreAsync()
    {
        // Read before the awaits. If anything invalidates the reuse cache while the
        // runners are stopping, their late re-add is dropped instead of resurrecting them.
        var cacheGeneration = _restartableRunners.Generation;
        var wasRunning = IsRunning;
        await StopPublishLoop();

        var runners = _runners;
        Exception? stopFailure = null;
        if (runners.Count > 0)
        {
            // Every runner is stopped before the failure is reported: one broken stop must
            // not hide a sibling's clean stop, because a clean stop is what keeps that
            // node's bdSeq continuous and its cache entry reusable. Only a runner that
            // stopped uncleanly reports CanRestart=false, so the cache drops just that one.
            var failures = await Task.WhenAll(runners.Select(StopRunnerAsync));
            stopFailure = failures.FirstOrDefault(f => f is not null);

            foreach (var runner in runners)
            {
                if (runner is SparkplugNodeRunner sparkplugRunner)
                    _restartableRunners.Add(sparkplugRunner, cacheGeneration);
            }

            _runners = [];
        }

        _metrics.ClearEmulatorHealth();

        if (!_activityGate.IsActive)
            _restartableRunners.Clear();

        if (wasRunning || runners.Count > 0)
            StateChanged?.Invoke();

        if (stopFailure is not null)
            ExceptionDispatchInfo.Capture(stopFailure).Throw();
    }

    // Captured rather than awaited directly so one failing stop cannot replace or hide the
    // other runners' outcome. The runner already logs its own failure.
    private static async Task<Exception?> StopRunnerAsync(INodeRunner runner)
    {
        try
        {
            await runner.StopAsync();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public NodeRuntimeStatus GetStatus(Guid nodeId) =>
        _runners.FirstOrDefault(r => r.NodeId == nodeId)?.Status ?? NodeRuntimeStatus.Idle;

    public static IReadOnlyList<string> GenerateCopyNames(
        string sourceNodeId,
        string groupId,
        IEnumerable<EmulatorNodeConfig> existingNodes,
        int copies) =>
        GenerateCopyNames(
            sourceNodeId,
            existingNodes.Where(n => n.GroupId == groupId).Select(n => n.NodeId),
            copies);

    public static IReadOnlyList<string> GenerateCopyNames(string sourceName, IEnumerable<string> takenNames, int copies)
    {
        var (stem, next, padWidth) = ParseNodeIdSuffix(sourceName);
        var taken = takenNames.ToHashSet(StringComparer.Ordinal);

        var names = new List<string>(Math.Max(0, copies));
        for (var i = 0; i < copies; i++)
        {
            string candidate;
            do
            {
                candidate = $"{stem}-{next.ToString(CultureInfo.InvariantCulture).PadLeft(padWidth, '0')}";
                next++;
            }
            while (taken.Contains(candidate));

            taken.Add(candidate);
            names.Add(candidate);
        }

        return names;
    }

    private static (string Stem, int Next, int PadWidth) ParseNodeIdSuffix(string nodeId)
    {
        var dashIdx = nodeId.LastIndexOf('-');
        if (dashIdx > 0 && dashIdx < nodeId.Length - 1)
        {
            var digits = nodeId[(dashIdx + 1)..];
            if (digits.All(char.IsAsciiDigit) && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                return (nodeId[..dashIdx], n + 1, digits.Length);
        }

        return (nodeId, 2, 1);
    }

    private static EmulatorNodeConfig CloneWithFreshIds(EmulatorNodeConfig source)
    {
        var clone = JsonSerializer.Deserialize<EmulatorNodeConfig>(JsonSerializer.Serialize(source))!;
        clone.Id = Guid.NewGuid();
        foreach (var device in clone.Devices)
        {
            device.Id = Guid.NewGuid();
            foreach (var metric in device.Metrics)
                metric.Id = Guid.NewGuid();
        }

        return clone;
    }

    private static List<EmulatorNodeConfig> CloneNodes(IReadOnlyList<EmulatorNodeConfig> nodes) =>
        JsonSerializer.Deserialize<List<EmulatorNodeConfig>>(JsonSerializer.Serialize(nodes)) ?? [];

    private void ThrowIfRunning()
    {
        if (IsRunning)
            throw new InvalidOperationException("Emulator configuration is locked while the emulator is running.");
    }

    private void OnEmulatorsChanged(Guid connectionId)
    {
        if (connectionId != _connectionId) return;
        // Reuse is validated per node against the live config at checkout, so a settings
        // change only needs to repaint; clearing here would drop runners for untouched nodes.
        StateChanged?.Invoke();
    }

    private async Task OnMainClientDisconnected(MqttClientDisconnectedEventArgs args)
    {
        // Invalidate before anything else: a start that is still connecting fails its
        // commit fence instead of leaving emulation live on a link that already dropped.
        // Runners keep their cache entries — they own their own sessions, and reuse is
        // what keeps bdSeq continuous across a restart.
        var wasRunning = InvalidateGeneration();
        if (!wasRunning) return;

        _logger.LogInformation("Main MQTT client disconnected — stopping emulation");
        await StopAsync();
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            // Stamp the fence and cancel in one step so a commit cannot land between the
            // invalidation and the cancellation and survive a dispose.
            CancelAndInvalidate();
            _restartableRunners.Clear();
            _emulatorSettings.EmulatorsChanged -= OnEmulatorsChanged;
            _managedMqttClient.DisconnectedAsync -= OnMainClientDisconnected;
            if (_publishLoop != null)
            {
                // The token was cancelled in CancelAndInvalidate above, so cancellation is
                // the expected outcome here, not a failure. Anything else propagates.
                try { _publishLoop.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { /* expected: we cancelled it */ }
                catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException)) { /* same, wrapped */ }
            }

            _cts?.Dispose();
            _cts = null;
            _publishLoop = null;
            // Left undisposed on purpose: a StopAsync already past WaitAsync must still be
            // able to Release. Disposing here would turn its finally into an
            // ObjectDisposedException and strand the teardown it was performing.
        }

        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
