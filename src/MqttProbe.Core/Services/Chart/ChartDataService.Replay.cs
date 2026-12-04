using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Chart;

namespace MqttProbe.Core.Services.Chart;

public partial class ChartDataService
{
    private readonly IChartReplaySource? _replaySource = replaySource;
    private readonly Lock _replaySync = new();
    private readonly Lock _ingressSync = new();
    private Task _replayTail = Task.CompletedTask;
    private bool _usingReplaySource;
    private bool _attachedRaw;

    private sealed record SeriesIdentityActivation(Guid SeriesId, SeriesIdentity Identity);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct PendingPoint(
        long? Sequence, long StoreGeneration, long DestructiveRevision, ChartDataPoint Point);

    private sealed record ReplayExtraction(
        Dictionary<Guid, List<ChartDataPoint>> Points,
        Dictionary<Guid, HashSet<long>> Sequences);

    internal Task WaitForReplayAsync()
    {
        lock (_replaySync)
            return _replayTail;
    }

    internal int PendingPointCount(Guid seriesId)
    {
        lock (_stateLock)
        {
            return _seriesStates.TryGetValue(seriesId, out var state) ? state.Pending.Count : 0;
        }
    }

    private void AttachIngress()
    {
        if (_replaySource is not null)
            _replaySource.CaptureStateChanged += OnCaptureStateChanged;

        SyncIngress();
    }

    private void DetachIngress()
    {
        if (_replaySource is not null)
            _replaySource.CaptureStateChanged -= OnCaptureStateChanged;

        lock (_ingressSync)
        {
            DetachSource();
            DetachRaw();
        }
    }

    private void OnCaptureStateChanged() => SyncIngress();

    private void SyncIngress()
    {
        lock (_ingressSync)
        {
            if (_replaySource is { IsCaptureActive: true })
            {
                DetachRaw();
                AttachSource();
                return;
            }

            DetachSource();
            CancelPendingReplay();
            AttachRaw();
        }
    }

    private void AttachSource()
    {
        if (_usingReplaySource)
            return;

        _replaySource!.MessageResolved += HandleResolvedMessage;
        _usingReplaySource = true;
    }

    private void DetachSource()
    {
        if (!_usingReplaySource)
            return;

        _replaySource!.MessageResolved -= HandleResolvedMessage;
        _usingReplaySource = false;
    }

    private void AttachRaw()
    {
        if (_attachedRaw)
            return;

        client.ApplicationMessageReceivedAsync += MessageHandler;
        _attachedRaw = true;
    }

    private void DetachRaw()
    {
        if (!_attachedRaw)
            return;

        client.ApplicationMessageReceivedAsync -= MessageHandler;
        _attachedRaw = false;
    }

    private void OnChartsChanged(Guid connectionId)
    {
        var replayAvailable = _usingReplaySource;
        List<SeriesIdentityActivation> added;
        long epoch;

        lock (_stateLock)
        {
            if (connectionId != _connectionId) return;

            epoch = _epoch;
            _sources = ReconcileSources(connectionId, replayAvailable, out added);
            _sourcesInitialized = true;
        }

        if (replayAvailable && added.Count > 0)
            BeginReplay(connectionId, epoch, added);

        OnDataUpdated?.Invoke();
    }

    private void BeginReplay(Guid connectionId, long epoch, List<SeriesIdentityActivation> added)
    {
        var eligible = added.Where(item => item.Identity.ReplayPending).ToList();
        if (eligible.Count == 0)
            return;

        var request = new ReplayRequest(
            eligible.Select(item => item.Identity.Topic).ToHashSet(StringComparer.Ordinal), connectionId);
        QueueReplay(() => CaptureAndCompleteReplayAsync(connectionId, epoch, eligible, request));
    }

    private Task CaptureAndCompleteReplayAsync(
        Guid connectionId, long epoch, List<SeriesIdentityActivation> added, ReplayRequest request)
    {
        ReplayCapture capture;
        try
        {
            capture = _replaySource!.CaptureReplay(request);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Chart replay capture failed for connection {ConnectionId}", connectionId);
            if (ApplyPendingAfterInvalidatedReplay(connectionId, epoch, added, capture: null))
                OnDataUpdated?.Invoke();
            return Task.CompletedTask;
        }

        CompleteReplay(connectionId, epoch, added, capture);
        return Task.CompletedTask;
    }

    private void CancelPendingReplay()
    {
        lock (_stateLock)
        {
            if (!_sources.Any(pair => pair.Value.ReplayPending))
                return;

            foreach (var state in _seriesStates.Values)
                state.ResetReplay();

            ClearReplayPending();
        }
    }

    private void ClearReplayPending()
    {
        if (!_sources.Any(pair => pair.Value.ReplayPending))
            return;

        var builder = _sources.ToBuilder();
        foreach (var (seriesId, identity) in _sources)
        {
            if (identity.ReplayPending)
                builder[seriesId] = identity with { ReplayPending = false };
        }

        _sources = builder.ToImmutable();
    }

    private void QueueReplay(Func<Task> work)
    {
        lock (_replaySync)
        {
            _replayTail = _replayTail
                .ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
        }
    }

    private void CompleteReplay(
        Guid connectionId, long epoch, List<SeriesIdentityActivation> added, ReplayCapture capture)
    {
        ReplayExtraction extraction;
        try
        {
            extraction = ExtractReplayPoints(added, capture);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Chart replay extraction failed for connection {ConnectionId}", connectionId);
            if (ApplyPendingAfterInvalidatedReplay(connectionId, epoch, added, capture: null))
                OnDataUpdated?.Invoke();
            return;
        }

        var updated = false;
        try
        {
            var applied = false;
            var published = _replaySource!.TryPublishReplay(capture,
                () => applied = ApplyReplayExtraction(connectionId, epoch, added, extraction));
            updated |= applied;

            if (!published)
                updated |= ApplyPendingAfterInvalidatedReplay(connectionId, epoch, added, capture);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Chart replay failed for connection {ConnectionId}", connectionId);
            updated |= ApplyPendingAfterInvalidatedReplay(connectionId, epoch, added, capture: null);
        }

        if (updated)
            OnDataUpdated?.Invoke();
    }

    private bool ApplyReplayExtraction(
        Guid connectionId, long epoch, List<SeriesIdentityActivation> added, ReplayExtraction extraction)
    {
        lock (_stateLock)
        {
            if (epoch != _epoch || connectionId != _connectionId)
                return false;

            var updated = false;
            var builder = _sources.ToBuilder();
            foreach (var item in added)
            {
                if (!builder.TryGetValue(item.SeriesId, out var current)
                    || !ReferenceEquals(current.Token, item.Identity.Token)
                    || !current.ReplayPending)
                {
                    continue;
                }

                var state = _seriesStates.GetOrAdd(item.SeriesId, static _ => new SeriesState());
                state.SetReplayedSequences(
                    extraction.Sequences.GetValueOrDefault(item.SeriesId) ?? [],
                    current.MaxPoints);
                var points = MergeReplayAndPending(
                    state, extraction.Points.GetValueOrDefault(item.SeriesId), current.MaxPoints);
                foreach (var point in points)
                    state.Append(point, current.MaxPoints);

                updated |= points.Count > 0;
                builder[item.SeriesId] = current with { ReplayPending = false };
            }

            _sources = builder.ToImmutable();
            return updated;
        }
    }

    private static List<ChartDataPoint> MergeReplayAndPending(
        SeriesState state, List<ChartDataPoint>? replayPoints, int maxPoints)
    {
        var replay = replayPoints ?? [];
        var result = new List<ChartDataPoint>(replay.Count + state.Pending.Count);
        var replayIndex = 0;
        var pendingIndex = 0;

        while (replayIndex < replay.Count || pendingIndex < state.Pending.Count)
        {
            if (pendingIndex >= state.Pending.Count
                || (replayIndex < replay.Count
                    && replay[replayIndex].Timestamp <= state.Pending[pendingIndex].Point.Timestamp))
            {
                result.Add(replay[replayIndex++]);
            }
            else
            {
                result.Add(state.Pending[pendingIndex++].Point);
            }
        }

        if (result.Count > maxPoints)
            result.RemoveRange(0, result.Count - maxPoints);

        state.ClearPending();
        return result;
    }

    private bool ApplyPendingAfterInvalidatedReplay(
        Guid connectionId, long epoch, List<SeriesIdentityActivation> added, ReplayCapture? capture)
    {
        lock (_stateLock)
        {
            if (epoch != _epoch || connectionId != _connectionId)
                return false;

            var replayedSequences = capture?.Messages
                .Select(message => message.Sequence)
                .ToHashSet();
            var updated = false;
            var builder = _sources.ToBuilder();
            foreach (var item in added)
            {
                if (!builder.TryGetValue(item.SeriesId, out var current)
                    || !ReferenceEquals(current.Token, item.Identity.Token)
                    || !current.ReplayPending)
                {
                    continue;
                }

                var state = _seriesStates.GetOrAdd(item.SeriesId, static _ => new SeriesState());
                var points = capture is null
                    ? state.Pending
                    : state.Pending.Where(pending =>
                        IsNewerThanCapture(pending, capture)
                        || pending.Sequence is not { } sequence
                        || replayedSequences?.Contains(sequence) != true).ToList();
                if (points.Count > current.MaxPoints)
                    points = points.GetRange(points.Count - current.MaxPoints, current.MaxPoints);

                foreach (var pending in points)
                {
                    state.Append(pending.Point, current.MaxPoints);
                    updated = true;
                }

                state.ResetReplay();
                builder[item.SeriesId] = current with { ReplayPending = false };
            }

            _sources = builder.ToImmutable();
            return updated;
        }
    }

    private static bool IsNewerThanCapture(PendingPoint pending, ReplayCapture capture) =>
        pending.StoreGeneration > capture.StoreGeneration
        || (pending.StoreGeneration == capture.StoreGeneration
            && pending.DestructiveRevision > capture.DestructiveRevision);

    private ReplayExtraction ExtractReplayPoints(
        List<SeriesIdentityActivation> added, ReplayCapture capture)
    {
        var result = new Dictionary<Guid, List<ChartDataPoint>>();
        var sequences = new Dictionary<Guid, HashSet<long>>();
        var byTopic = added
            .Where(item => item.Identity.ReplayPending)
            .GroupBy(item => item.Identity.Topic, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);

        for (var i = capture.Messages.Length - 1; i >= 0; i--)
        {
            var message = capture.Messages[i].Message;
            if (message.Topic is not { } topic || !byTopic.TryGetValue(topic, out var seriesList))
                continue;

            if (!SparkplugReplayExtraction.TryExtract(extractor, message, out var fields))
                continue;

            foreach (var item in seriesList)
            {
                if (!fields.TryGetValue(item.Identity.JsonPath, out var extracted))
                    continue;

                if (!result.TryGetValue(item.SeriesId, out var points))
                    result[item.SeriesId] = points = [];

                points.Add(new ChartDataPoint(message.DateTimeReceived, extracted.Value));

                if (message.RetainedSequence > 0)
                {
                    if (!sequences.TryGetValue(item.SeriesId, out var replayed))
                        sequences[item.SeriesId] = replayed = [];

                    replayed.Add(message.RetainedSequence);
                }
            }
        }

        return new ReplayExtraction(result, sequences);
    }
}
