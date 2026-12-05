using System.Collections.Concurrent;
using System.Collections.Immutable;
using MqttProbe.Core.Models.Chart;

namespace MqttProbe.Core.Services.Chart;

public partial class ChartDataService
{
    private HandlerState CaptureHandlerState()
    {
        lock (_stateLock)
        {
            if (!_sourcesInitialized)
            {
                _sources = CaptureSources(_connectionId);
                _sourcesInitialized = true;
            }

            return new HandlerState(_epoch, _connectionId, _sources);
        }
    }

    private readonly record struct HandlerState(
        long Epoch,
        Guid ConnectionId,
        ImmutableDictionary<Guid, SeriesIdentity> Sources);

    private sealed class SeriesState
    {
        private const long NoTicks = 0;
        // Ticks + 1, so zero means no point yet: one word the lock-free receipt read cannot tear.
        private long _lastTicks;

        public ConcurrentQueue<ChartDataPoint> Buffer { get; } = new();

        public List<PendingPoint> Pending { get; } = [];

        public HashSet<long>? ReplayedSequences { get; private set; }

        public DateTime? LastTimestamp
        {
            get
            {
                var ticks = Volatile.Read(ref _lastTicks);
                return ticks == NoTicks ? null : new DateTime(ticks - 1, DateTimeKind.Utc);
            }
        }

        public void Append(ChartDataPoint point, int maxPoints)
        {
            Buffer.Enqueue(point);
            TrimTo(maxPoints);
            Volatile.Write(ref _lastTicks, point.Timestamp.Ticks + 1);
        }

        public void TrimTo(int maxPoints)
        {
            while (Buffer.Count > maxPoints)
            {
                if (!Buffer.TryDequeue(out _))
                    break;
            }
        }

        public void AddPending(PendingPoint point, int maxPoints)
        {
            var index = Pending.Count;
            while (index > 0 && Pending[index - 1].Point.Timestamp > point.Point.Timestamp)
                index--;

            Pending.Insert(index, point);
            TrimPending(maxPoints);
        }

        public void SetReplayedSequences(HashSet<long> replayedSequences, int maxPoints)
        {
            ReplayedSequences = replayedSequences;
            Pending.RemoveAll(pending => pending.Sequence is { } sequence
                                         && replayedSequences.Contains(sequence));
            TrimPending(maxPoints);
        }

        public void ClearPending() => Pending.Clear();

        public void ResetReplay()
        {
            Pending.Clear();
            ReplayedSequences = null;
        }

        private void TrimPending(int maxPoints)
        {
            if (Pending.Count > maxPoints)
                Pending.RemoveRange(0, Pending.Count - maxPoints);
        }
    }
}
