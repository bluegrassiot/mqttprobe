using MqttProbe.Core.Services.Chart;

namespace MqttProbe.Core.Services.Mqtt;

internal sealed partial class TopicTreeStore
{
    private readonly List<ReplayClearScope> _replayScopes = [];

    public IChartReplayScope CreateReplayScope(IReadOnlySet<string> topics)
    {
        lock (_storeSync)
        {
            var scope = new ReplayClearScope(topics, RemoveReplayScope);
            _replayScopes.Add(scope);
            return scope;
        }
    }

    private void RemoveReplayScope(ReplayClearScope scope)
    {
        lock (_storeSync)
            _replayScopes.Remove(scope);
    }

    // All three helpers run while _storeSync is held, so a scope can never observe a clear
    // between validation and publication.
    private void MarkReplayScopesIfMatched(Func<string, bool> predicate)
    {
        if (!_replayScopes.Any(scope => scope.Matches(predicate)))
            return;

        _destructiveRevision++;
        MarkReplayScopes(predicate, CurrentOwnership());
    }

    private void MarkReplayScopes(Func<string, bool> predicate, StoreOwnership ownership)
    {
        foreach (var scope in _replayScopes)
            scope.Mark(predicate, ownership);
    }

    private void MarkAllReplayScopes(StoreOwnership ownership)
    {
        foreach (var scope in _replayScopes)
            scope.MarkAll(ownership);
    }

    private StoreOwnership CurrentOwnership() => new(_storeGeneration, _destructiveRevision);

    private sealed class ReplayClearScope(
        IReadOnlySet<string> topics, Action<ReplayClearScope> onDispose) : IChartReplayScope
    {
        private readonly HashSet<string> _topics = new(topics, StringComparer.Ordinal);
        private readonly Dictionary<string, StoreOwnership> _cleared = new(StringComparer.Ordinal);
        private bool _disposed;

        public bool IsCleared(string topic, long storeGeneration, long destructiveRevision)
        {
            if (!_cleared.TryGetValue(topic, out var cutoff))
                return false;

            return cutoff.Generation > storeGeneration
                   || (cutoff.Generation == storeGeneration
                       && cutoff.DestructiveRevision > destructiveRevision);
        }

        public bool Matches(Func<string, bool> predicate) => _topics.Any(predicate);

        public void Mark(Func<string, bool> predicate, StoreOwnership ownership)
        {
            foreach (var topic in _topics.Where(predicate))
                _cleared[topic] = ownership;
        }

        public void MarkAll(StoreOwnership ownership)
        {
            foreach (var topic in _topics)
                _cleared[topic] = ownership;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            onDispose(this);
        }
    }
}
