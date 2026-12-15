using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SparkplugNet.Core;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.Core.Node;
using SparkplugNet.VersionB;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Services.Sparkplug;

public interface ISparkplugNode
{
    public bool IsConnected { get; }
    public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Connected;
    public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Disconnected;
    public event Func<string, IReadOnlyList<Metric>, Task>? DeviceMetricsWritten;
    public Task Start(SparkplugNodeOptions options);
    // CA1716: "Stop" matches a VB keyword. Plugin-facing public API — do not rename.
#pragma warning disable CA1716
    public Task Stop();
#pragma warning restore CA1716
    public Task PublishMetrics(IReadOnlyList<Metric> metrics);
    public Task PublishNodeDeathMessage();
    public Task PublishDeviceBirthMessage(string deviceId, IReadOnlyList<Metric> metrics);
    public Task PublishDeviceMetrics(string deviceId, IReadOnlyList<Metric> metrics);
}

public interface ISparkplugNodeFactory
{
    public ISparkplugNode Create(IReadOnlyList<Metric> knownMetrics, SparkplugSpecificationVersion version,
        CancellationToken cancellationToken = default);
    public ISparkplugNode Create(IReadOnlyList<Metric> knownMetrics, SparkplugSpecificationVersion version,
        IReadOnlyList<string>? deviceIds, Func<string, IReadOnlyList<Metric>>? getDeviceBirthMetrics,
        CancellationToken cancellationToken = default);
}

// Tracks metrics by alias and keeps two metric kinds that SparkplugNet's FilterMetrics
// would drop: alias-only NDATA/DDATA values (matched on alias and datatype) and the
// DCMD "Device Control/Rebirth" control, which is filtered against node metrics.
internal sealed class AliasAwareKnownMetricStorage : SparkplugBase<Metric>.KnownMetricStorage
{
    private readonly ConcurrentDictionary<ulong, DataType> _knownAliases = new();

    public AliasAwareKnownMetricStorage(IEnumerable<Metric> knownMetrics,
        ILogger<SparkplugBase<Metric>.KnownMetricStorage>? logger = null)
        : base(knownMetrics, logger)
    {
        foreach (var metric in knownMetrics)
        {
            if (metric.Alias.HasValue && metric.Alias.Value != 0)
                _knownAliases[metric.Alias.Value] = metric.DataType;
        }
    }

    public override IEnumerable<Metric> FilterMetrics(
        IEnumerable<Metric> metrics, SparkplugMessageType sparkplugMessageType)
    {
        var isBirth = sparkplugMessageType is SparkplugMessageType.NodeBirth
            or SparkplugMessageType.DeviceBirth;

        var aliasOnlyMetrics = new List<Metric>();
        var deviceCommandMetrics = new List<Metric>();
        var otherMetrics = new List<Metric>();

        foreach (var metric in metrics)
        {
            if (!isBirth && string.IsNullOrWhiteSpace(metric.Name) && metric.Alias.HasValue)
                aliasOnlyMetrics.Add(metric);
            else if (sparkplugMessageType == SparkplugMessageType.DeviceCommand
                     && !string.IsNullOrWhiteSpace(metric.Name))
                deviceCommandMetrics.Add(metric);
            else
                otherMetrics.Add(metric);
        }

        var result = new List<Metric>(base.FilterMetrics(otherMetrics, sparkplugMessageType));

        // SparkplugNet filters DCMD metrics against the node's metrics, where a device
        // metric is never known, so it would be dropped before the handler runs. The
        // handler checks them against the device instead.
        result.AddRange(deviceCommandMetrics);

        // Accept alias-only data metrics that match a known alias + datatype.
        // Unknown aliases or datatype mismatches are silently dropped (no arbitrary aliases).
        foreach (var metric in aliasOnlyMetrics)
        {
            if (_knownAliases.TryGetValue(metric.Alias!.Value, out var expectedType)
                && metric.DataType == expectedType)
            {
                result.Add(metric);
            }
        }

        return result;
    }

    internal const string DeviceRebirthMetricName = "Device Control/Rebirth";

    internal static bool IsDeviceRebirth(Metric metric) =>
        string.Equals(metric.Name, DeviceRebirthMetricName, StringComparison.Ordinal)
        && metric.DataType == DataType.Boolean;
}

internal interface ISparkplugNodeSessionRestarter
{
    public bool CanStartNewSession => true;
    public Task StartNewSession(
        SparkplugNodeOptions options, IReadOnlyList<Metric> knownMetrics, CancellationToken revocationToken);
}

internal sealed class SparkplugSessionBudget
{
    internal const int MaxSessions = 256;
    private int _completedSessions;

    internal bool CanStartAnotherSession => Volatile.Read(ref _completedSessions) < MaxSessions;

    internal void RecordCompletedSession() => Interlocked.Increment(ref _completedSessions);
}

internal sealed class SparkplugNodeAdapter : ISparkplugNode, ISparkplugNodeSessionRestarter
{
    private readonly SparkplugNode _node;
    private readonly ILogger? _logger;
    private readonly IReadOnlyList<string>? _deviceIds;
    private readonly Func<string, IReadOnlyList<Metric>>? _getDeviceBirthMetrics;
    private readonly SparkplugSessionBudget _sessionBudget = new();
    private CancellationToken _revocationToken;

    public bool CanStartNewSession => _sessionBudget.CanStartAnotherSession;

    public SparkplugNodeAdapter(SparkplugNode node, IReadOnlyList<Metric> knownMetrics,
        IReadOnlyList<string>? deviceIds = null,
        Func<string, IReadOnlyList<Metric>>? getDeviceBirthMetrics = null,
        ILogger? logger = null,
        CancellationToken revocationToken = default)
    {
        _node = node;
        _deviceIds = deviceIds;
        _getDeviceBirthMetrics = getDeviceBirthMetrics;
        _logger = logger;
        _revocationToken = revocationToken;
        _node.NodeCommandReceived += OnNodeCommandReceived;
        _node.DeviceCommandReceived += OnDeviceCommandReceived;
    }

    private async Task OnDeviceCommandReceived(SparkplugNodeBase<Metric>.DeviceCommandEventArgs args)
    {
        if (_revocationToken.IsCancellationRequested || !_node.IsConnected)
            return;

        var deviceId = args.DeviceIdentifier;
        var written = args.Metrics
            .Where(m => !string.IsNullOrWhiteSpace(m.Name) && !SparkplugControlMetrics.IsControlMetric(m.Name))
            .ToList();
        if (written.Count > 0 && DeviceMetricsWritten is { } onWritten)
        {
            await onWritten(deviceId, written).ConfigureAwait(false);
            StoreWrittenValues(deviceId, written);
        }

        var hasRebirth = args.Metrics.Any(m =>
            AliasAwareKnownMetricStorage.IsDeviceRebirth(m) && m.Value is bool b && b);
        if (!hasRebirth)
            return;

        IReadOnlyList<Metric>? metrics = null;
        if (_getDeviceBirthMetrics is not null && _deviceIds?.Contains(deviceId, StringComparer.Ordinal) == true)
            metrics = _getDeviceBirthMetrics(deviceId);
        else if (_node.KnownDevices.TryGetValue(deviceId, out var knownDevice))
            metrics = knownDevice.Metrics;

        if (metrics is null)
        {
            _logger?.LogWarning("Device rebirth ignored for {GroupId}/{NodeId}/{DeviceId}: unknown device",
                args.GroupIdentifier, args.EdgeNodeIdentifier, deviceId);
            return;
        }

        if (_logger?.IsEnabled(LogLevel.Information) == true)
            _logger.LogInformation("Rebirth command received for device {GroupId}/{NodeId}/{DeviceId}",
                args.GroupIdentifier, args.EdgeNodeIdentifier, deviceId);

        try
        {
            await PublishDeviceBirthMessage(deviceId, metrics).ConfigureAwait(false);
        }
        catch (MQTTnet.Exceptions.MqttClientDisconnectedException ex)
        {
            _logger?.LogWarning(ex, "Device rebirth aborted for {GroupId}/{NodeId}/{DeviceId}: disconnected",
                args.GroupIdentifier, args.EdgeNodeIdentifier, deviceId);
        }
    }

    // Without a birth callback a rebirth republishes the stored device metrics,
    // so they have to carry the written values too.
    private void StoreWrittenValues(string deviceId, List<Metric> written)
    {
        if (_getDeviceBirthMetrics is not null || !_node.KnownDevices.TryGetValue(deviceId, out var known))
            return;

        var metrics = known.Metrics
            .Select(stored => written.LastOrDefault(metric =>
                    string.Equals(metric.Name, stored.Name, StringComparison.Ordinal)
                    && metric.DataType == stored.DataType) is { } match
                ? new Metric(stored.Name, stored.DataType, match.Value)
                : stored)
            .ToList();
        _node.KnownDevices[deviceId] = new AliasAwareKnownMetricStorage(metrics);
    }

    private async Task OnNodeCommandReceived(SparkplugNodeBase<Metric>.NodeCommandEventArgs args)
    {
        var hasRebirth = args.Metrics.Any(m =>
            m.Name == "Node Control/Rebirth" && m.Value is bool b && b);
        if (!hasRebirth) return;

        if (_revocationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("Rebirth ignored for {GroupId}/{NodeId}: gate revoked",
                args.GroupIdentifier, args.EdgeNodeIdentifier);
            return;
        }

        if (_logger?.IsEnabled(LogLevel.Information) == true)
            _logger.LogInformation("Rebirth command received for node {GroupId}/{NodeId}",
                args.GroupIdentifier, args.EdgeNodeIdentifier);

        if (!_node.IsConnected)
        {
            _logger?.LogWarning("Rebirth ignored for {GroupId}/{NodeId}: not connected",
                args.GroupIdentifier, args.EdgeNodeIdentifier);
            return;
        }

        await ExecuteRebirthAsync(args).ConfigureAwait(false);
    }

    private async Task ExecuteRebirthAsync(SparkplugNodeBase<Metric>.NodeCommandEventArgs args)
    {
        try
        {
            // Not SparkplugNet's Rebirth: older versions publish an NDEATH first, which a rebirth must not do.
            // The bool selects republishing known device births alongside the node birth.
            await InvokeNodeMethod("PublishNodeAndDeviceBirthsInternal", true).ConfigureAwait(false);
        }
        catch (MQTTnet.Exceptions.MqttClientDisconnectedException ex)
        {
            _logger?.LogWarning(ex, "Rebirth aborted for {GroupId}/{NodeId}: disconnected",
                args.GroupIdentifier, args.EdgeNodeIdentifier);
            return;
        }

        if (_revocationToken.IsCancellationRequested)
        {
            _logger?.LogWarning("Rebirth completed but device births skipped for {GroupId}/{NodeId}: gate revoked",
                args.GroupIdentifier, args.EdgeNodeIdentifier);
            return;
        }

        await RepublishDeviceBirthsAsync().ConfigureAwait(false);
    }

    private async Task RepublishDeviceBirthsAsync()
    {
        if (_getDeviceBirthMetrics is null || _deviceIds is null) return;

        foreach (var deviceId in _deviceIds)
        {
            if (_revocationToken.IsCancellationRequested)
            {
                _logger?.LogWarning("Device birth skipped for {DeviceId}: gate revoked", deviceId);
                return;
            }

            var metrics = _getDeviceBirthMetrics(deviceId);
            await _node.PublishDeviceBirthMessage(metrics.ToList(), deviceId).ConfigureAwait(false);
        }
    }

    public bool IsConnected => _node.IsConnected;

    public event Func<string, IReadOnlyList<Metric>, Task>? DeviceMetricsWritten;

    public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Connected
    {
        add => _node.Connected += value;
        remove => _node.Connected -= value;
    }

    public event Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? Disconnected
    {
        add => _node.Disconnected += value;
        remove => _node.Disconnected -= value;
    }

    public Task Start(SparkplugNodeOptions options) => _node.Start(options);
    public Task Stop() => _node.Stop();

    async Task ISparkplugNodeSessionRestarter.StartNewSession(
        SparkplugNodeOptions options, IReadOnlyList<Metric> knownMetrics, CancellationToken revocationToken)
    {
        _revocationToken = revocationToken;
        // A deliberate restart starts a new session. Clear the device births the
        // previous session registered so Start does not replay them before the
        // runner publishes its own DBIRTHs; implicit reconnects keep their replay.
        _node.KnownDevices.Clear();
        await _node.Start(options, new AliasAwareKnownMetricStorage(knownMetrics)).ConfigureAwait(false);
        _sessionBudget.RecordCompletedSession();
    }

    public Task PublishMetrics(IReadOnlyList<Metric> metrics)
    {
        if (_revocationToken.IsCancellationRequested)
            return Task.CompletedTask;
        return _node.PublishMetrics(metrics);
    }

    public Task PublishNodeDeathMessage() => InvokeNodeMethod("SendNodeDeathMessage");

    private Task InvokeNodeMethod(string name, params object?[] arguments)
    {
        System.Reflection.MethodInfo? method = null;
        for (var type = _node.GetType(); type is not null; type = type.BaseType)
        {
            method = type.GetMethod(
                name,
                System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.DeclaredOnly); // NOSONAR — not exposed publicly by SparkplugNet
            if (method is not null)
                break;
        }

        if (method is not null)
            return (Task)method.Invoke(_node, arguments)!;

        throw new InvalidOperationException(
            $"SparkplugNet method '{name}' was not found via reflection. " +
            "The method may have been renamed or removed in a SparkplugNet update. " +
            "Update the reflection call in SparkplugNodeAdapter.");
    }

    public async Task PublishDeviceBirthMessage(string deviceId, IReadOnlyList<Metric> metrics)
    {
        if (_revocationToken.IsCancellationRequested)
            return;
        // SparkplugNet takes IEnumerable<T> everywhere except this one method,
        // which requires a List<T>.
        await _node.PublishDeviceBirthMessage(metrics.ToList(), deviceId);
        // SparkplugNet installs a plain KnownMetricStorage for the device; keep the
        // alias-aware one so the device's DCMD rebirth control survives FilterMetrics.
        _node.KnownDevices[deviceId] = new AliasAwareKnownMetricStorage(metrics);
    }

    public Task PublishDeviceMetrics(string deviceId, IReadOnlyList<Metric> metrics)
    {
        if (_revocationToken.IsCancellationRequested)
            return Task.CompletedTask;
        return _node.PublishDeviceData(metrics, deviceId);
    }
}

public class SparkplugNodeFactory(ILogger<SparkplugNodeFactory>? logger = null) : ISparkplugNodeFactory
{
    public ISparkplugNode Create(IReadOnlyList<Metric> knownMetrics, SparkplugSpecificationVersion version,
        CancellationToken cancellationToken = default)
    {
        var storage = new AliasAwareKnownMetricStorage(knownMetrics);
        return new SparkplugNodeAdapter(new SparkplugNode(storage, version), knownMetrics,
            logger: logger, revocationToken: cancellationToken);
    }

    public ISparkplugNode Create(IReadOnlyList<Metric> knownMetrics, SparkplugSpecificationVersion version,
        IReadOnlyList<string>? deviceIds, Func<string, IReadOnlyList<Metric>>? getDeviceBirthMetrics,
        CancellationToken cancellationToken = default)
    {
        var storage = new AliasAwareKnownMetricStorage(knownMetrics);
        return new SparkplugNodeAdapter(new SparkplugNode(storage, version), knownMetrics,
            deviceIds, getDeviceBirthMetrics, logger, cancellationToken);
    }
}
