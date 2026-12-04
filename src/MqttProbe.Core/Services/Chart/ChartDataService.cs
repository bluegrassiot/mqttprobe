using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Sparkplug;

namespace MqttProbe.Core.Services.Chart;

public interface IChartDataService : IDisposable
{
    public IReadOnlyList<ChartDataPoint> GetPoints(Guid seriesId);
    public DateTime? GetLastPointTimestamp(Guid seriesId);
    public (DateTime First, DateTime Last)? GetPointBounds(Guid seriesId);
    public event Action? OnDataUpdated;
    public Task StartAsync();
    public Task StopAsync();
    public bool IsListening { get; }
    public void SetConnection(Guid connectionId);
    public void ClearBuffers();
}

public partial class ChartDataService(
    IMqttManagedClient client,
    IJsonFieldExtractor extractor,
    IChartFieldRegistry registry,
    IChartSettings chartSettings,
    PayloadPipeline pipeline,
    ISparkplugSettings sparkplugSettings,
    ISparkplugTopologyService? topologyService = null,
    ILogger<ChartDataService>? logger = null,
    ITopicExcludeService? topicExcludeService = null,
    IChartReplaySource? replaySource = null)
    : IChartDataService
{
    private readonly ConcurrentDictionary<Guid, SeriesState> _seriesStates = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private ImmutableDictionary<Guid, SeriesIdentity> _sources = ImmutableDictionary<Guid, SeriesIdentity>.Empty;
    private Guid _connectionId;
    private bool _sourcesInitialized;
    private long _epoch;
    private int _exclusionHooks;
    private int _purgedNotify;
    private readonly ITopicExcludeService? _topicExcludeService = topicExcludeService;

    public event Action? OnDataUpdated;
    public bool IsListening { get; private set; }

    public void SetConnection(Guid connectionId)
    {
        lock (_stateLock)
        {
            if (_connectionId == connectionId) return;

            _connectionId = connectionId;
            _epoch++;
            _seriesStates.Clear();
            _sources = CaptureSources(connectionId);
            _sourcesInitialized = true;
        }
    }

    public void ClearBuffers()
    {
        lock (_stateLock)
        {
            _epoch++;
            _seriesStates.Clear();
            ClearReplayPending();
        }

        OnDataUpdated?.Invoke();
    }

    public IReadOnlyList<ChartDataPoint> GetPoints(Guid seriesId) =>
        _seriesStates.TryGetValue(seriesId, out var state) ? [.. state.Buffer] : [];

    public DateTime? GetLastPointTimestamp(Guid seriesId) =>
        _seriesStates.TryGetValue(seriesId, out var state) ? state.LastTimestamp : null;

    public (DateTime First, DateTime Last)? GetPointBounds(Guid seriesId)
    {
        lock (_stateLock)
        {
            if (!_seriesStates.TryGetValue(seriesId, out var state) || !state.Buffer.TryPeek(out var first))
                return null;

            return state.LastTimestamp is { } last ? (first.Timestamp, last) : null;
        }
    }

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (IsListening) return;

            chartSettings.ChartsChanged += OnChartsChanged;

            lock (_stateLock)
            {
                // Without a snapshot the first message captures current charts and sees
                // stopped-time edits anyway; only a captured map can be stale.
                if (_sourcesInitialized)
                    _sources = ReconcileSources(_connectionId, replayPlanned: false, out _);
            }

            AttachIngress();
            AttachExclusionHooks();
            IsListening = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsListening) return;
            DetachIngress();
            chartSettings.ChartsChanged -= OnChartsChanged;

            // Exclusion hooks deliberately survive StopAsync: stopping listening must not
            // blind the service to purges, or a handler admitted before the stop can write
            // registry and buffer data that then outlives the exclusion into the next start.
            IsListening = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void AttachExclusionHooks()
    {
        if (_topicExcludeService is null)
            return;

        if (Interlocked.Exchange(ref _exclusionHooks, 1) != 0)
            return;

        _topicExcludeService.PurgeExcludedTopic += OnPurgeExcludedTopic;
        _topicExcludeService.TopicExcluded += OnTopicExcluded;
        _topicExcludeService.PurgeExcludedSparkplug += OnPurgeExcludedSparkplug;
        _topicExcludeService.SparkplugExcluded += OnSparkplugExcluded;
    }

    private void DetachExclusionHooks()
    {
        if (_topicExcludeService is null)
            return;

        if (Interlocked.Exchange(ref _exclusionHooks, 0) == 0)
            return;

        _topicExcludeService.PurgeExcludedTopic -= OnPurgeExcludedTopic;
        _topicExcludeService.TopicExcluded -= OnTopicExcluded;
        _topicExcludeService.PurgeExcludedSparkplug -= OnPurgeExcludedSparkplug;
        _topicExcludeService.SparkplugExcluded -= OnSparkplugExcluded;
    }

    private Task MessageHandler(MqttApplicationMessageReceivedEventArgs e) =>
        ProcessMessageAsync(e, DateTime.UtcNow, retainedSequence: null, storeGeneration: 0,
            destructiveRevision: 0, ownerConnectionId: null);

    private Task HandleResolvedMessage(ChartMessageOccurrence occurrence)
    {
        if (_replaySource is { } source && occurrence.StoreGeneration < source.StoreGeneration)
            return Task.CompletedTask;

        return ProcessMessageAsync(occurrence.Args, occurrence.Timestamp, occurrence.RetainedSequence,
            occurrence.StoreGeneration, occurrence.DestructiveRevision, occurrence.OwnerConnectionId);
    }

    private async Task ProcessMessageAsync(
        MqttApplicationMessageReceivedEventArgs e, DateTime timestamp, long? retainedSequence,
        long storeGeneration, long destructiveRevision, Guid? ownerConnectionId)
    {
        var topic = e.ApplicationMessage.Topic;
        var state = CaptureHandlerState();
        if (ownerConnectionId is { } owner && owner != Guid.Empty && owner != state.ConnectionId)
            return;
        IDisposable? exclusionGate = null;
        if (_topicExcludeService is { } excludes)
        {
            exclusionGate = excludes.TryEnter(topic);
            if (exclusionGate is null)
                return;
        }

        try
        {
            var result = pipeline.ProcessInbound(e);
            var payload = result.Envelope.DisplayText;

            IReadOnlyDictionary<ulong, string>? aliasNames = null;
            ISparkplugMetricTypeResolver? sparkplugTypes = null;
            if (result.Envelope.FormatId == "sparkplug-b"
                && !result.Envelope.IsFailure
                && SparkplugTopologyService.TryParseTopic(topic, out _, out _, out _, out _))
            {
                sparkplugTypes = new SparkplugChartMetricTypeResolver(topic, topologyService);
                if (sparkplugSettings.Sparkplug.EnrichAliasNames && topologyService is not null)
                    aliasNames = SparkplugAliasResolver.Resolve(topic, result.Envelope, topologyService.Groups);
            }

            if (!TryExtractFields(payload, aliasNames, sparkplugTypes, out var fields))
                return;

            registry.Update(topic, fields);

            var updated = UpdateBuffers(state, topic, fields, timestamp, retainedSequence,
                storeGeneration, destructiveRevision);

            // Released before the notification: a subscriber that calls Add would wait on this gate.
            exclusionGate?.Dispose();
            exclusionGate = null;
            if (updated) OnDataUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error processing chart data message on topic {Topic}", e.ApplicationMessage.Topic);
        }
        finally
        {
            exclusionGate?.Dispose();
        }
    }

    private void OnPurgeExcludedTopic(string filter) =>
        MarkPurged(PurgeChart(topic => TopicExcludeService.Matches(topic, filter)));

    private void OnPurgeExcludedSparkplug(SparkplugTopicExclude rule) =>
        MarkPurged(PurgeChart(topic =>
            TopicBranchMatcher.MatchesSparkplug(rule.Scope, rule.MessageType, topic)));

    private void MarkPurged(bool changed)
    {
        // Notification stays out of the purge itself: it runs while the exclude service
        // holds its locks. One coalesced flag is enough, and a purge whose observer never
        // runs cannot leave per-filter state behind to misfire on a later exclusion.
        if (changed)
            Interlocked.Exchange(ref _purgedNotify, 1);
    }

    private bool PurgeChart(Func<string, bool> predicate)
    {
        var changed = registry.RemoveMatchingTopics(predicate);
        foreach (var config in chartSettings.GetCharts(_connectionId))
        {
            foreach (var series in config.Series)
            {
                if (!predicate(series.Topic))
                    continue;

                lock (_stateLock)
                {
                    changed |= _seriesStates.TryRemove(series.Id, out _);
                }
            }
        }

        return changed;
    }

    // Runs right after the matching purge on the same thread, so consuming the flag here
    // notifies only when that purge actually changed chart state.
    private void OnTopicExcluded(string filter) => NotifyIfPurged();

    private void OnSparkplugExcluded(SparkplugTopicExclude rule) => NotifyIfPurged();

    private void NotifyIfPurged()
    {
        if (Interlocked.Exchange(ref _purgedNotify, 0) != 0)
            OnDataUpdated?.Invoke();
    }

    private bool TryExtractFields(
        string? payload,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes,
        out IReadOnlyDictionary<string, ExtractedField> fields)
    {
        fields = new Dictionary<string, ExtractedField>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(payload))
            return false;

        try
        {
            fields = extractor.Extract(payload, aliasNames, sparkplugTypes);
        }
        catch
        {
            return false;
        }

        return fields.Count > 0;
    }

    private ImmutableDictionary<Guid, SeriesIdentity> ReconcileSources(
        Guid connectionId, bool replayPlanned, out List<SeriesIdentityActivation> added)
    {
        added = [];
        var builder = ImmutableDictionary.CreateBuilder<Guid, SeriesIdentity>();

        foreach (var config in chartSettings.GetCharts(connectionId))
        {
            foreach (var series in config.Series)
            {
                if (_sources.TryGetValue(series.Id, out var existing))
                {
                    if (string.Equals(existing.Topic, series.Topic, StringComparison.Ordinal)
                        && string.Equals(existing.JsonPath, series.JsonPath, StringComparison.Ordinal))
                    {
                        builder[series.Id] = existing with { MaxPoints = config.MaxPoints };
                        if (_seriesStates.TryGetValue(series.Id, out var state))
                            state.TrimTo(config.MaxPoints);
                        continue;
                    }

                    _seriesStates.TryRemove(series.Id, out _);
                    builder[series.Id] = new SeriesIdentity(
                        new object(), series.Topic, series.JsonPath, config.MaxPoints, ReplayPending: false);
                    continue;
                }

                var identity = new SeriesIdentity(
                    new object(), series.Topic, series.JsonPath, config.MaxPoints, ReplayPending: replayPlanned);
                builder[series.Id] = identity;
                added.Add(new SeriesIdentityActivation(series.Id, identity));
            }
        }

        foreach (var (seriesId, _) in _sources)
        {
            if (!builder.ContainsKey(seriesId))
                _seriesStates.TryRemove(seriesId, out _);
        }

        return builder.ToImmutable();
    }

    private ImmutableDictionary<Guid, SeriesIdentity> CaptureSources(Guid connectionId)
    {
        var builder = ImmutableDictionary.CreateBuilder<Guid, SeriesIdentity>();
        foreach (var config in chartSettings.GetCharts(connectionId))
        {
            foreach (var series in config.Series)
            {
                builder[series.Id] = new SeriesIdentity(
                    new object(), series.Topic, series.JsonPath, config.MaxPoints, ReplayPending: false);
            }
        }

        return builder.ToImmutable();
    }

    private sealed record SeriesIdentity(
        object Token, string Topic, string JsonPath, int MaxPoints, bool ReplayPending);

    private bool UpdateBuffers(
        HandlerState state,
        string topic,
        IReadOnlyDictionary<string, ExtractedField> fields,
        DateTime timestamp,
        long? retainedSequence,
        long storeGeneration,
        long destructiveRevision)
    {
        var updated = false;
        foreach (var config in chartSettings.GetCharts(state.ConnectionId))
        {
            updated |= UpdateBuffersForConfiguration(state, topic, fields, timestamp, retainedSequence,
                storeGeneration, destructiveRevision, config);
        }

        return updated;
    }

    private bool UpdateBuffersForConfiguration(
        HandlerState state,
        string topic,
        IReadOnlyDictionary<string, ExtractedField> fields,
        DateTime timestamp,
        long? retainedSequence,
        long storeGeneration,
        long destructiveRevision,
        ChartConfiguration config)
    {
        var updated = false;

        foreach (var series in config.Series)
        {
            if (!string.Equals(series.Topic, topic, StringComparison.Ordinal))
                continue;

            if (!fields.TryGetValue(series.JsonPath, out var extracted))
                continue;

            var point = new ChartDataPoint(timestamp, extracted.Value);
            if (TryEnqueue(state, series.Id, series.Topic, series.JsonPath, point, retainedSequence,
                    storeGeneration, destructiveRevision))
            {
                updated = true;
            }
        }

        return updated;
    }

    private bool TryEnqueue(
        HandlerState state,
        Guid seriesId,
        string topic,
        string jsonPath,
        ChartDataPoint point,
        long? retainedSequence,
        long storeGeneration,
        long destructiveRevision)
    {
        lock (_stateLock)
        {
            if (state.Epoch != _epoch)
                return false;

            if (!state.Sources.TryGetValue(seriesId, out var captured))
                return false;

            if (!string.Equals(captured.Topic, topic, StringComparison.Ordinal)
                || !string.Equals(captured.JsonPath, jsonPath, StringComparison.Ordinal))
            {
                return false;
            }

            if (!_sources.TryGetValue(seriesId, out var current)
                || !ReferenceEquals(captured.Token, current.Token))
            {
                return false;
            }

            var seriesState = _seriesStates.GetOrAdd(seriesId, static _ => new SeriesState());
            if (current.ReplayPending)
            {
                if (retainedSequence is { } pendingSequence
                    && seriesState.ReplayedSequences?.Contains(pendingSequence) == true)
                {
                    return false;
                }

                seriesState.AddPending(new PendingPoint(
                    retainedSequence, storeGeneration, destructiveRevision, point), current.MaxPoints);
                return false;
            }

            if (retainedSequence is { } sequence
                && seriesState.ReplayedSequences?.Contains(sequence) == true)
            {
                return false;
            }

            seriesState.Append(point, current.MaxPoints);
            return true;
        }
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            DetachIngress();
            chartSettings.ChartsChanged -= OnChartsChanged;
            DetachExclusionHooks();

            IsListening = false;
            _gate.Dispose();
        }
        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private bool _disposed;
}
