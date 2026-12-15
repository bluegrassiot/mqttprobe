using Microsoft.Extensions.Logging;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Services.Emulation;

public partial class SparkplugNodeRunner
{
    public async Task StartAsync()
    {
        if (_faulted)
            throw new InvalidOperationException(
                "Cannot restart a faulted SparkplugNodeRunner. The previous shutdown failed.");

        lock (_statusLock)
            Status = NodeRuntimeStatus.Connecting;

        // A start is a fresh run: waveform positions and written values must not
        // leak across it, even when the underlying node is reused.
        _states.Clear();
        _writtenValues.Clear();

        var attempt = new StartAttempt();
        try
        {
            await StartNodeAsync(attempt).ConfigureAwait(false);
            CommitStart(attempt);
        }
        catch (Exception ex)
        {
            lock (_statusLock)
            {
                Status = NodeRuntimeStatus.Error;
                _node = null;
                _runSession = null;
            }
            _restartableNode = null;
            CloseRevokedSession(attempt.Session);

            logger.LogError(ex, "Emulator node {NodeId} failed to connect to {Host}:{Port}",
                config.NodeId, connection.Host, connection.Port);

            await CleanupAfterStartFailureAsync(ex, attempt).ConfigureAwait(false);

            throw;
        }
    }

    private void CommitStart(StartAttempt attempt)
    {
        // Establish the current run before publishing Connected so a disconnect
        // landing here is visible to the handler instead of being ignored.
        lock (_statusLock)
        {
            _runSession = attempt.Session;
            _node = attempt.Node;
            Status = NodeRuntimeStatus.Connected;
        }

        var session = attempt.Session;
        if (activityGate?.IsActive == false)
            throw new OperationCanceledException(
                "The emulator session gate closed before the start could be committed.",
                session?.Token ?? CancellationToken.None);

        if (session is null || session.Token.IsCancellationRequested)
            throw new OperationCanceledException(
                "The emulator run was cancelled before it could be committed.",
                session?.Token ?? CancellationToken.None);

        if (attempt.Node is not { IsConnected: true })
            throw new InvalidOperationException(
                "The emulator node disconnected before the start completed.");

        _certResource = attempt.Certificate;
    }

    private void CloseRevokedSession(RunSession? session)
    {
        // The gate flips synchronously while its linked token cancellation is
        // asynchronous. Close the exact session before Stop so a revoked run cannot
        // publish an NDEATH from a token callback that has not run yet.
        if (activityGate?.IsActive == false)
            session?.CancelAndDispose();
    }

    private sealed class StartAttempt
    {
        public CertificateSessionResource? Certificate { get; set; }
        public ISparkplugNode? Node { get; set; }
        public RunSession? Session { get; set; }
        public bool Started { get; set; }
    }

    private sealed class RunSession
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _token;
        private int _closed;

        public RunSession(CancellationToken revocationToken)
        {
            _cts = revocationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(revocationToken)
                : new CancellationTokenSource();
            _token = _cts.Token;
        }

        public CancellationToken Token => _token;

        public void ArmStartupTimeout(TimeSpan timeout) => _cts.CancelAfter(timeout);

        public void DisarmStartupTimeout()
        {
            if (Volatile.Read(ref _closed) == 0 && !_cts.IsCancellationRequested)
                _cts.CancelAfter(Timeout.InfiniteTimeSpan);
        }

        public void CancelAndDispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _cts.Cancel(); }
            finally { _cts.Dispose(); }
        }
    }

    private async Task StartNodeAsync(StartAttempt attempt)
    {
        attempt.Certificate = await LoadCertificateAsync().ConfigureAwait(false);

        var birthMetrics = BuildBirthMetrics();
        _revocationToken = activityGate?.RevocationToken ?? CancellationToken.None;

        var session = new RunSession(_revocationToken);
        attempt.Session = session;
        var sessionToken = session.Token;

        var node = TakeReusableNode() ?? CreateNode(birthMetrics, sessionToken);
        attempt.Node = node;

        node.DeviceMetricsWritten += OnDeviceMetricsWritten;
        _disconnectedHandler = _ => OnNodeDisconnectedAsync(node, session);
        node.Disconnected += _disconnectedHandler;

        var options = SparkplugNodeOptionsBuilder.Build(
            connection, config, attempt.Certificate, config.NodeId + _sessionSuffix, sessionToken);

        // Bound the initial connect so a black-holed broker cannot hold Start forever.
        // The timer is switched off as soon as Start returns; the token itself must
        // stay live for the session so a graceful Stop can still publish its NDEATH.
        session.ArmStartupTimeout(ConnectionTimeout);
        try
        {
            if (node is ISparkplugNodeSessionRestarter restartable)
                await restartable.StartNewSession(options, birthMetrics, sessionToken).ConfigureAwait(false);
            else
                await node.Start(options).ConfigureAwait(false);
            attempt.Started = true;
        }
        finally
        {
            session.DisarmStartupTimeout();
        }

        await PublishDeviceBirthsAsync(node, sessionToken).ConfigureAwait(false);
    }

    private ISparkplugNode? TakeReusableNode()
    {
        var node = _restartableNode;
        _restartableNode = null;

        // A reused adapter that has already published bdSeq 255 must not be started
        // again: SparkplugNet only wraps the session number at long.MaxValue.
        if (node is ISparkplugNodeSessionRestarter { CanStartNewSession: false })
        {
            if (node is IDisposable disposable)
                disposable.Dispose();
            return null;
        }

        return node;
    }

    private ISparkplugNode CreateNode(IReadOnlyList<Metric> birthMetrics, CancellationToken sessionToken) =>
        config.UseMetricAliases
            ? nodeFactory.Create(birthMetrics, SparkplugSpecificationVersion.Version30,
                [.. config.Devices.Select(d => d.DeviceId)],
                deviceId => SampleDeviceMetrics(
                    config.Devices.First(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)), 0, isBirth: true),
                sessionToken)
            : nodeFactory.Create(birthMetrics, SparkplugSpecificationVersion.Version30, sessionToken);

    // Builds the alias map as a side effect: it has to be derived from the exact metric
    // list the NBIRTH carries, and every later publish depends on it already existing.
    private List<Metric> BuildBirthMetrics()
    {
        var nodeMetrics = new List<Metric>(_initialKnownMetrics)
        {
            new("Node Control/Rebirth", DataType.Boolean, false)
        };

        _aliases = config.UseMetricAliases
            ? MetricAliasMap.Build(nodeMetrics, config.Devices)
            : null;

        return _aliases?.ApplyToNodeMetrics(nodeMetrics, isBirth: true) ?? nodeMetrics;
    }

    private async Task PublishDeviceBirthsAsync(ISparkplugNode node, CancellationToken sessionToken)
    {
        foreach (var device in config.Devices)
        {
            // IsActive flips synchronously on revoke; the linked token cancellation
            // is asynchronous, so the gate is the authoritative stop signal here.
            if (activityGate?.IsActive == false)
            {
                logger.LogWarning("Device birth aborted for {DeviceId} on node {NodeId}: gate revoked",
                    device.DeviceId, config.NodeId);
                throw new OperationCanceledException(
                    "The emulator session gate closed while publishing device births.", sessionToken);
            }

            sessionToken.ThrowIfCancellationRequested();
            await node.PublishDeviceBirthMessage(device.DeviceId, SampleDeviceMetrics(device, 0, isBirth: true)).ConfigureAwait(false);
        }
    }

    private async Task<CertificateSessionResource?> LoadCertificateAsync()
    {
        if (!connection.UseTls || connection.ClientCertificateAssetId is null)
            return null;

        var resource = new CertificateSessionResource();
        var bundle = await certStore.LoadAsync(
            connection.Id, connection.ClientCertificateAssetId).ConfigureAwait(false);
        if (bundle is null)
        {
            resource.Dispose();
            throw new CertificateAssetUnavailableException(connection.ClientCertificateAssetId);
        }

        resource.Set(bundle.Certificate);
        return resource;
    }

    private TimeSpan ConnectionTimeout =>
        TimeSpan.FromSeconds(connection.ConnectTimeout > 0 ? connection.ConnectTimeout : 15);

    private async Task CleanupAfterStartFailureAsync(Exception ex, StartAttempt attempt)
    {
        var localNode = attempt.Node;
        var localCertResource = attempt.Certificate;
        var session = attempt.Session;

        try
        {
            if (localNode is null)
            {
                localCertResource?.Dispose();
                return;
            }

            DetachNodeHandlers(localNode);

            // Once Start succeeded the underlying client may still hold the session
            // open, so it has to be stopped before the certificate can be released.
            if (attempt.Started)
            {
                try
                {
                    await localNode.Stop().ConfigureAwait(false);
                }
                catch (OperationCanceledException stopEx)
                    when (IsExpectedRevocationCancellation(stopEx, session?.Token ?? CancellationToken.None))
                {
                    // Revocation cancelled the NDEATH publish inside Stop; it disconnected anyway.
                }
                catch (Exception stopEx)
                {
                    _faulted = true;
                    logger.LogWarning(stopEx, "Emulator node {NodeId} failed to stop after a failed start", config.NodeId);
                    QuarantineCertificate(localCertResource,
                        $"StartAsync failed ({ex.Message}), node.Stop also failed ({stopEx.Message})");
                    localCertResource = null;
                }
            }

            try { (localNode as IDisposable)?.Dispose(); }
            catch (Exception disposeEx)
            {
                _faulted = true;
                QuarantineCertificate(localCertResource,
                    $"StartAsync failed ({ex.Message}), node.Dispose also failed ({disposeEx.Message})");
                localCertResource = null;
            }

            localCertResource?.Dispose();
        }
        finally
        {
            session?.CancelAndDispose();
        }
    }

    private void QuarantineCertificate(CertificateSessionResource? resource, string reason)
    {
        if (resource is null) return;
        quarantine.Quarantine(resource, reason);
    }

    private Task OnNodeDisconnectedAsync(ISparkplugNode node, RunSession session)
    {
        lock (_statusLock)
        {
            // A deliberate Stop and a stale callback must not turn into a fault.
            if (_stopping) return Task.CompletedTask;
            if (!ReferenceEquals(_node, node) || !ReferenceEquals(_runSession, session))
                return Task.CompletedTask;
            if (activityGate?.IsActive == false || _revocationToken.IsCancellationRequested)
                return Task.CompletedTask;
            if (Status != NodeRuntimeStatus.Connected || node.IsConnected)
                return Task.CompletedTask;

            Status = NodeRuntimeStatus.Error;
        }

        // The session is already lost and retry is disabled. Closing this exact run
        // releases SparkplugNet's parked reconnect delay now instead of at Stop.
        try { session.CancelAndDispose(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to close the lost emulator session for node {NodeId}", config.NodeId);
        }

        logger.LogWarning(
            "Emulator node {NodeId} lost its broker connection; automatic reconnect is parked until a manual restart",
            config.NodeId);

        try { onUnexpectedDisconnect?.Invoke(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unexpected-disconnect handler failed for node {NodeId}", config.NodeId);
        }

        return Task.CompletedTask;
    }

    private void DetachNodeHandlers(ISparkplugNode node)
    {
        node.DeviceMetricsWritten -= OnDeviceMetricsWritten;

        if (_disconnectedHandler is not null)
        {
            node.Disconnected -= _disconnectedHandler;
            _disconnectedHandler = null;
        }
    }

    private bool IsExpectedRevocationCancellation(OperationCanceledException ex, CancellationToken sessionToken)
    {
        var revoked = activityGate?.IsActive == false || _revocationToken.IsCancellationRequested;
        if (!revoked) return false;

        if (ex.CancellationToken == sessionToken) return true;
        return _revocationToken.CanBeCanceled && ex.CancellationToken == _revocationToken;
    }

    public async Task StopAsync()
    {
        ISparkplugNode? node;
        lock (_statusLock)
            node = _node;

        if (node is null)
        {
            RunSession? idleSession;
            lock (_statusLock)
            {
                idleSession = _runSession;
                _runSession = null;
            }
            idleSession?.CancelAndDispose();
            return;
        }

        lock (_statusLock)
            _stopping = true;

        DetachNodeHandlers(node);
        _writtenValues.Clear();
        CloseRevokedSession(_runSession);

        try
        {
            await StopNodeAsync(node).ConfigureAwait(false);

            lock (_statusLock)
            {
                _node = null;
                Status = NodeRuntimeStatus.Idle;
            }

            _certResource?.Dispose();
            _certResource = null;
        }
        catch (Exception ex)
        {
            await HandleStopFailureAsync(ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            RunSession? session;
            lock (_statusLock)
            {
                session = _runSession;
                _runSession = null;
                _stopping = false;
            }

            // A graceful Stop keeps the token live until its NDEATH is published above.
            // An unexpected-loss handler may already have closed the same session.
            session?.CancelAndDispose();
        }
    }

    private async Task StopNodeAsync(ISparkplugNode node)
    {
        try
        {
            // SparkplugNet's Stop publishes the session NDEATH for a connected node.
            // The session token stays live here so that publish can complete.
            await node.Stop().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
            when (IsExpectedRevocationCancellation(ex, _runSession?.Token ?? CancellationToken.None))
        {
            // Revocation cancels the NDEATH publish inside Stop. Its finally has
            // already disconnected, and the gate forbids further outbound traffic.
        }

        // Only a node that can start a new session without the factory is worth
        // caching; retention is a capability question, not a dispose side effect.
        if (node is ISparkplugNodeSessionRestarter { CanStartNewSession: true })
            _restartableNode = node;
        else if (node is IDisposable disposable)
            disposable.Dispose();
    }

    private async Task HandleStopFailureAsync(Exception ex)
    {
        _faulted = true;
        _restartableNode = null;

        ISparkplugNode? node;
        lock (_statusLock)
        {
            node = _node;
            _node = null;
            Status = NodeRuntimeStatus.Error;
        }

        logger.LogWarning(ex, "Emulator node {NodeId} failed to stop cleanly", config.NodeId);

        if (_certResource is not null)
        {
            quarantine.Quarantine(_certResource, $"StopAsync failed: {ex.Message}");
            _certResource = null;
        }

        // Best-effort teardown after a failed stop; the original failure is logged
        // above and rethrown, so a second exception here would mask it.
        if (node is not null)
        {
            try { await node.PublishNodeDeathMessage().ConfigureAwait(false); } catch { /* broker may already be gone */ }
            try { (node as IDisposable)?.Dispose(); } catch { /* node is being discarded regardless */ }
        }
    }
}
