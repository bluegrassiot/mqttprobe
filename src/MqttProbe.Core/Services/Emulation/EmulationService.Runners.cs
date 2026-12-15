using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Services.Emulation;

public partial class EmulationService
{
    private INodeRunner CreateRunner(
        EmulatorNodeConfig node, Connection connection, IReadOnlyList<Metric> initialKnownMetrics)
    {
        if (node.Type != EmulatorNodeType.SparkplugB)
            return new GenericNodeRunner(node, _managedMqttClient, _pipeline, _logger);

        var restartable = _restartableRunners.Take(node, connection);
        if (restartable is not null)
        {
            restartable.PrepareForStart(initialKnownMetrics);
            return restartable;
        }

        return new SparkplugNodeRunner(node, _nodeFactory, connection, initialKnownMetrics,
            _certStore, _quarantine, _logger, _activityGate, NotifyRunnerStateChanged);
    }

    // UI-only repaint. This fires on the node's own disconnect callback, so it must not
    // wait on the lifecycle semaphore that a stop or dispose may already hold.
    private void NotifyRunnerStateChanged() => StateChanged?.Invoke();

    private async Task StartRunnersAsync(
        List<INodeRunner> runners, List<INodeRunner> started, int totalNodes)
    {
        foreach (var runner in runners)
        {
            _activityGate.EnsureActive();
            await runner.StartAsync();
            started.Add(runner);
            _startProgress = new EmulationStartProgress(started.Count, totalNodes);
            StateChanged?.Invoke();
        }
    }

    // Generation and connection id are read as a pair: a start that saw the new generation
    // with the connection it replaced would commit runners for the wrong settings.
    private (long Generation, Guid ConnectionId, long CacheGeneration) CaptureStartContext()
    {
        lock (_generationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_generation, _connectionId, _restartableRunners.Generation);
        }
    }

    private readonly record struct StartContext(
        long Generation, Guid ConnectionId, long CacheGeneration, Connection Connection, long SelectionRevision);

    // The authoritative inputs for one start: the generation the commit is fenced against,
    // the settings key every read must use, the reuse epoch, and the connection the runners
    // will use. The UI replaces SessionState on a new connection attempt before it rebinds
    // this service, so a selection that already belongs to the next connection is rejected
    // here instead of sending this connection's settings to the other broker.
    private StartContext CaptureStartSnapshot()
    {
        var (generation, connectionId, cacheGeneration) = CaptureStartContext();
        var (selection, selectionRevision) = _sessionState.CaptureSelectedConnection();
        if (selection.Id != connectionId)
            throw ConnectionSelectionMismatch();

        return new StartContext(
            generation, connectionId, cacheGeneration, selection.Clone(), selectionRevision);
    }

    private static InvalidOperationException ConnectionSelectionMismatch() => new(
        "The selected connection changed before the emulator was bound to it.");

    // Final recheck after all runners started: if revocation or a selection change raced
    // the last runner start, roll back everything rather than committing a half-live state.
    private void EnsureStartStillCurrent(Guid connectionId, long selectionRevision)
    {
        _activityGate.EnsureActive();

        // A same-id edit moves the selection without moving the service generation, so the
        // fence alone cannot see that the runners were built from a stale snapshot.
        if (!IsSelectionCurrent(connectionId, selectionRevision))
            throw StartInvalidated();
    }

    private bool IsSelectionCurrent(Guid connectionId, long revision)
    {
        var (selection, currentRevision) = _sessionState.CaptureSelectedConnection();
        return selection.Id == connectionId && currentRevision == revision;
    }

    // Returns whether emulation was live at the moment of invalidation. Reading the live
    // state under the commit's own lock is what makes the answer exact: no start can slip
    // its commit in between the bump and the read.
    private bool InvalidateGeneration()
    {
        lock (_generationLock)
        {
            _generation++;
            return _cts is { IsCancellationRequested: false };
        }
    }

    // Cancel and invalidate together: a commit landing after the bump would otherwise
    // publish past a dispose that already looked for the token to cancel.
    private void CancelAndInvalidate()
    {
        lock (_generationLock)
        {
            _disposed = true;
            _generation++;
            _cts?.Cancel();
        }
    }

    private Exception StartInvalidated() => _disposed
        ? new ObjectDisposedException(nameof(EmulationService))
        : new InvalidOperationException(
            "Emulation start was cancelled because the session changed while it was starting.");

    private bool TryCommitStart(
        long generation, List<INodeRunner> runners, out CancellationTokenSource cts)
    {
        lock (_generationLock)
        {
            if (_disposed || generation != _generation)
            {
                cts = null!;
                return false;
            }

            _runners = runners;
            _publishCycles = 0;
            _loopStartTimestamp = Stopwatch.GetTimestamp();
            cts = _activityGate.RevocationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_activityGate.RevocationToken)
                : new CancellationTokenSource();
            _cts = cts;
            return true;
        }
    }

    // A start that aborts after TryCommitStart owns a live run that no publish loop will
    // ever pick up. Release exactly that run — token, counter and runner list — so
    // IsRunning cannot stay true and a later start is not skipped as already running.
    // Reference equality keeps an older start from tearing down a newer commit.
    private void RollbackCommittedStart(CancellationTokenSource? committed)
    {
        if (committed is null) return;

        lock (_generationLock)
        {
            if (!ReferenceEquals(_cts, committed)) return;

            _cts = null;
            _publishLoop = null;
            _runners = [];
            _publishCycles = 0;
            _loopStartTimestamp = 0;
        }

        committed.Cancel();
        committed.Dispose();
    }

    private async Task RollbackStartAsync(List<INodeRunner> startedRunners)
    {
        foreach (var started in startedRunners)
        {
            try { await started.StopAsync(); }
            catch (Exception stopEx)
            {
                _logger.LogWarning(stopEx,
                    "Failed to stop runner {NodeId} during StartAsync rollback",
                    started.NodeId);
            }
        }

        _startProgress = null;
        try { StateChanged?.Invoke(); }
        catch (Exception notifyEx) { _logger.LogWarning(notifyEx, "StateChanged handler failed during startup rollback"); }
    }

    // A failed start must not throw away runners that were never at fault. The ones that
    // rolled back cleanly and the ones still waiting their turn are healthy, and keeping
    // them is what keeps their bdSeq continuous across the retry. A runner that failed or
    // stopped uncleanly reports CanRestart=false, so the cache drops it instead of keeping
    // a poisoned one.
    private void PreserveRestartableRunners(List<INodeRunner> runners, long cacheGeneration)
    {
        if (!_activityGate.IsActive)
        {
            _restartableRunners.Clear();
            return;
        }

        foreach (var runner in runners)
        {
            if (runner is SparkplugNodeRunner sparkplugRunner)
                _restartableRunners.Add(sparkplugRunner, cacheGeneration);
        }
    }

    // The hand-off to the publish loop is the last point a start can be invalidated, so
    // the checks and the assignment share the commit's lock. A same-id selection edit moves
    // no service generation, so the activation is fenced on the selection the runners were
    // built from instead of on the generation alone. The loop parks on the activation task
    // until the starter releases every lock, so no runner is touched on this thread.
    private bool TryActivatePublishLoop(
        StartContext start, CancellationTokenSource cts, int intervalMs, Task activation)
    {
        lock (_generationLock)
        {
            if (_disposed
                || start.Generation != _generation
                || !ReferenceEquals(_cts, cts)
                || cts.IsCancellationRequested)
            {
                return false;
            }

            return _sessionState.TryExecuteForSelectedConnection(
                start.ConnectionId,
                start.SelectionRevision,
                () => _publishLoop = RunPublishLoop(intervalMs, activation, cts.Token),
                out _);
        }
    }

    private async Task FinishStartAsync(
        StartContext start, CancellationTokenSource cts, int intervalMs)
    {
        await TickSafelyAsync();

        _activityGate.EnsureActive();

        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryActivatePublishLoop(start, cts, intervalMs, activation.Task))
            throw StartInvalidated();

        activation.SetResult();
    }

    // ConfigureAwait(false) throughout this chain: Dispose blocks on _publishLoop with
    // GetAwaiter().GetResult(), so on MAUI (which has a real SynchronizationContext) a
    // captured context here would deadlock against the thread doing the disposing.
    private async Task RunPublishLoop(int rateMs, Task activation, CancellationToken ct)
    {
        await activation.ConfigureAwait(false);

        var lastTickDuration = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            if (!_activityGate.IsActive) break;
            var remaining = TimeSpan.FromMilliseconds(rateMs) - lastTickDuration;
            if (remaining > TimeSpan.Zero)
            {
                try { await Task.Delay(remaining, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            if (ct.IsCancellationRequested) break;

            var start = Stopwatch.GetTimestamp();
            await TickSafelyAsync().ConfigureAwait(false);
            lastTickDuration = Stopwatch.GetElapsedTime(start);
        }
    }

    private async Task TickSafelyAsync()
    {
        try
        {
            Interlocked.Increment(ref _publishCycles);
            var tSeconds = Stopwatch.GetElapsedTime(_loopStartTimestamp).TotalSeconds;
            var runners = _runners;
            var publishersOnline = runners.Count(r => r is SparkplugNodeRunner && r.Status == NodeRuntimeStatus.Connected);
            var nodesInError = runners.Count(r => r.Status == NodeRuntimeStatus.Error);
            var health = _healthMetrics.BuildSnapshot(publishersOnline, Interlocked.Read(ref _publishCycles));

            _metrics.UpdateEmulatorHealth(publishersOnline, Interlocked.Read(ref _publishCycles), nodesInError);

            await Task.WhenAll(runners.Select(r => r.PublishTickAsync(tSeconds, health))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during emulator publish tick");
        }
    }

    private async Task StopPublishLoop()
    {
        var cts = _cts;
        if (cts == null) return;
        await cts.CancelAsync();
        if (_publishLoop != null)
        {
            try { await _publishLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected */ }
        }

        cts.Dispose();
        _cts = null;
        _publishLoop = null;
    }
}
