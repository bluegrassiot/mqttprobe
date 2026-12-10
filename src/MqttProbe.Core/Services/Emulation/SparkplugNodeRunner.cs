using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using SparkplugNet.Core;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Services.Emulation;

public partial class SparkplugNodeRunner(
    EmulatorNodeConfig config,
    ISparkplugNodeFactory nodeFactory,
    Connection connection,
    IReadOnlyList<Metric> initialKnownMetrics,
    ICertificateAssetStore certStore,
    ICertificateSessionQuarantine quarantine,
    ILogger logger,
    ISessionActivityGate? activityGate = null,
    Action? onUnexpectedDisconnect = null) : INodeRunner
{
    private readonly Dictionary<Guid, WaveformState> _states = [];
    private readonly ConcurrentDictionary<Guid, object> _writtenValues = new();
    private readonly string _sessionSuffix = "-" + Guid.NewGuid().ToString("N")[..6];
    private readonly Lock _statusLock = new();
    private IReadOnlyList<Metric> _initialKnownMetrics = initialKnownMetrics;
    private MetricAliasMap? _aliases;
    private ISparkplugNode? _node;
    private ISparkplugNode? _restartableNode;
    private CertificateSessionResource? _certResource;
    private CancellationToken _revocationToken = CancellationToken.None;
    private RunSession? _runSession;
    private Func<SparkplugBase<Metric>.SparkplugEventArgs, Task>? _disconnectedHandler;
    private bool _stopping;
    private bool _faulted;

    public Guid NodeId => config.Id;

    public NodeRuntimeStatus Status { get; private set; } = NodeRuntimeStatus.Idle;

    internal EmulatorNodeConfig Config => config;

    internal Connection Connection => connection;

    internal bool CanRestart => !_faulted && _restartableNode is not null;

    internal void PrepareForStart(IReadOnlyList<Metric> nodeHealthMetrics) =>
        _initialKnownMetrics = nodeHealthMetrics;

    internal void DiscardRestartableNode() => _restartableNode = null;

    public async Task PublishTickAsync(double tSeconds, IReadOnlyList<Metric> nodeHealthMetrics)
    {
        if (_node is not { IsConnected: true }) return;
        if (activityGate?.IsActive == false) return;

        var healthMetrics = _aliases?.ApplyToNodeMetrics(nodeHealthMetrics, isBirth: false)
                            ?? [.. nodeHealthMetrics];
        var tasks = new List<Task> { _node.PublishMetrics(healthMetrics) };
        tasks.AddRange(config.Devices
            .Where(d => d.Metrics.Count > 0)
            .Select(d => _node.PublishDeviceMetrics(d.DeviceId, SampleDeviceMetrics(d, tSeconds, isBirth: false))));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private List<Metric> SampleDeviceMetrics(EmulatorDeviceConfig device, double tSeconds, bool isBirth = false)
    {
        var metrics = new List<Metric>(device.Metrics.Count);
        foreach (var metric in device.Metrics)
        {
            if (!_states.TryGetValue(metric.Id, out var state))
            {
                state = WaveformSampler.CreateState(metric);
                _states[metric.Id] = state;
            }

            var value = _writtenValues.TryGetValue(metric.Id, out var written)
                ? written
                : GeneratedValue(metric, WaveformSampler.Next(metric, state, tSeconds));
            var alias = _aliases?.DeviceAlias(device.DeviceId, metric.Name) ?? 0;
            metrics.Add(ToSparkplugMetric(metric, value, alias, isBirth));
        }

        return metrics;
    }

    private Task OnDeviceMetricsWritten(string deviceId, IReadOnlyList<Metric> metrics)
    {
        var device = config.Devices.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
        foreach (var written in metrics)
        {
            var metric = device?.Metrics.FirstOrDefault(m => string.Equals(m.Name, written.Name, StringComparison.Ordinal));
            var value = metric is null ? null : WrittenValue(metric.ValueType, written);
            if (metric is null || value is null)
            {
                logger.LogWarning(
                    "Write ignored for {NodeId}/{DeviceId} metric {MetricName}: not advertised as {DataType}",
                    config.NodeId, deviceId, written.Name, written.DataType);
                continue;
            }

            _writtenValues[metric.Id] = value;
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("Write applied to {NodeId}/{DeviceId} metric {MetricName}",
                    config.NodeId, deviceId, metric.Name);
        }

        return Task.CompletedTask;
    }

    private static object? WrittenValue(MetricValueType valueType, Metric written) =>
        (valueType, written.DataType, written.Value) switch
        {
            (MetricValueType.Boolean, DataType.Boolean, bool value) => value,
            (MetricValueType.Int64, DataType.Int64, long value) => value,
            (MetricValueType.Double, DataType.Double, double value) => value,
            _ => null
        };

    private static object GeneratedValue(EmulatorMetricConfig metric, double value) => metric.ValueType switch
    {
        MetricValueType.Boolean => value >= 0.5,
        MetricValueType.Int64 => (long)Math.Round(value),
        _ => value
    };

    private static Metric ToSparkplugMetric(EmulatorMetricConfig metric, object value, ulong alias, bool isBirth)
    {
        var dataType = metric.ValueType switch
        {
            MetricValueType.Boolean => DataType.Boolean,
            MetricValueType.Int64 => DataType.Int64,
            _ => DataType.Double
        };
        var m = new Metric(metric.Name, dataType, value);

        if (alias != 0)
        {
            m.Alias = alias;
            if (!isBirth)
                m.Name = null!;
        }

        return m;
    }
}
