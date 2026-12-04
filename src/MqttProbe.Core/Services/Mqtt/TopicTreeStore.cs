using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;

namespace MqttProbe.Core.Services.Mqtt;

internal sealed partial class TopicTreeStore(IPerformanceSettings performanceSettings, ILogger logger)
{
    // Alias history is not bounded by the message or node limits, so a spray of distinct
    // noncanonical spellings is capped on its own: one entry per node budget plus a fixed
    // aggregate character budget. Canonical names and already-recorded spellings stay admissible.
    private const int MaxAliasCharacters = 4 * 1024 * 1024;

    private readonly Lock _storeSync = new();
    private readonly LinkedList<RetentionEntry> _retentionOrder = new();
    private readonly HashSet<string> _aliasSpellings = new(StringComparer.Ordinal);

    private int _totalNodeCount;
    private int _totalMessageCount;
    private int _rootTopicCount;
    private int _aliasCharacterCount;
    private bool _nodeLimitLogged;
    private bool _aliasLimitLogged;
    private long _globalVersion;

    private readonly ConcurrentDictionary<string, MessageStore> _messageStores = new(StringComparer.Ordinal);

    public int MaxStoredMessages => performanceSettings.Performance.MaxStoredMessages;

    public int MaxTopicNodes => performanceSettings.Performance.MaxTopicNodes;

    public int TotalStoredMessages
    {
        get { lock (_storeSync) { return _totalMessageCount; } }
    }

    public int TopicNodeCount => Volatile.Read(ref _totalNodeCount);

    public long Version => Interlocked.Read(ref _globalVersion);

    internal int AliasEntryCount
    {
        get { lock (_storeSync) { return _aliasSpellings.Count; } }
    }

    internal int AliasCharacterCount
    {
        get { lock (_storeSync) { return _aliasCharacterCount; } }
    }

    public StoreWriteResult Add(string fullTopic, MqttMessage message)
    {
        lock (_storeSync)
        {
            if (fullTopic.Length == 0) return Dropped();

            var rawTopic = message.Topic;
            var hasOwnTopic = rawTopic is not null;
            rawTopic ??= fullTopic;

            // The tree keeps the published spelling, so a message whose own topic differs would
            // land in a node its raw name does not describe.
            if (hasOwnTopic && !string.Equals(rawTopic, fullTopic, StringComparison.Ordinal))
                return Dropped();

            if (IsUnseenAlias(rawTopic, fullTopic) && AliasBudgetExhausted(rawTopic.Length))
            {
                LogAliasLimit();
                return Dropped();
            }

            var firstSlash = fullTopic.IndexOf('/', StringComparison.Ordinal);
            var rootKey = firstSlash >= 0 ? fullTopic[..firstSlash] : fullTopic;

            if (!_messageStores.TryGetValue(rootKey, out var messageStore))
            {
                if (_totalNodeCount >= MaxTopicNodes)
                {
                    LogNodeLimit();
                    return Dropped();
                }

                var candidate = new MessageStore { Topic = rootKey, FullTopic = rootKey };
                messageStore = _messageStores.GetOrAdd(rootKey, candidate);
                if (ReferenceEquals(messageStore, candidate))
                {
                    Interlocked.Increment(ref _totalNodeCount);
                    _rootTopicCount++;
                    Interlocked.Increment(ref _globalVersion);
                    InvalidateTopicTree();
                }
            }

            return firstSlash >= 0
                ? AddData(fullTopic, firstSlash + 1, messageStore, message, rawTopic)
                : StoreMessage(messageStore, message, rawTopic);
        }
    }

    public void Clear()
    {
        lock (_storeSync)
        {
            _messageStores.Clear();
            InvalidateSelection();
            ResetTiming();
            _totalNodeCount = 0;
            _rootTopicCount = 0;
            _totalMessageCount = 0;
            _retentionOrder.Clear();
            _storeGeneration++;
            _destructiveRevision++;
            _nodeLimitLogged = false;
            _aliasSpellings.Clear();
            _aliasCharacterCount = 0;
            _aliasLimitLogged = false;
            Interlocked.Increment(ref _globalVersion);
            InvalidateTopicTree();
        }
    }

    public void ApplyRetentionLimit()
    {
        lock (_storeSync) { TrimToLimit(); }
    }

    public void RemoveMatchingTopic(string filter) =>
        RemoveMatchingTopics(topic => TopicExcludeService.Matches(topic, filter));

    public void RemoveMatchingTopics(Func<string, bool> predicate)
    {
        lock (_storeSync)
        {
            var removed = false;
            foreach (var (key, store) in _messageStores.ToArray())
            {
                if (!PurgeNode(store, predicate, out var nodeRemoved))
                    continue;

                removed = true;
                if (nodeRemoved && _messageStores.TryRemove(key, out _))
                    _rootTopicCount--;
            }

            if (!removed)
                return;

            _destructiveRevision++;
            RecalculateCounters();
            RebuildRetentionOrder();
            if (HasSelection())
                _selectionContentVersion++;
            Interlocked.Increment(ref _globalVersion);
            InvalidateTopicTree();
        }
    }

    private MessageStore? FindNode(string fullTopic)
    {
        var segments = fullTopic.Split('/');
        if (segments.Length == 0) return null;

        if (!_messageStores.TryGetValue(segments[0], out var current))
            return null;

        for (var i = 1; i < segments.Length; i++)
        {
            if (current.SubTopics is null || !current.SubTopics.TryGetValue(segments[i], out current))
                return null;
        }

        return current;
    }

    private StoreWriteResult AddData(
        string fullTopic, int startIndex, MessageStore parent, MqttMessage message, string rawTopic)
    {
        var nextSlash = fullTopic.IndexOf('/', startIndex);
        var hasChildren = nextSlash >= 0;
        var segEnd = hasChildren ? nextSlash : fullTopic.Length;
        var levelKey = fullTopic.Substring(startIndex, segEnd - startIndex);

        MessageStore? child = null;
        parent.SubTopics?.TryGetValue(levelKey, out child);
        if (child == null)
        {
            if (_totalNodeCount >= MaxTopicNodes)
            {
                LogNodeLimit();
                return Dropped();
            }

            var fullPath = fullTopic[..segEnd];
            var candidate = new MessageStore { Topic = levelKey, FullTopic = fullPath, Parent = parent };
            var subTopics = parent.SubTopics ??= new ConcurrentDictionary<string, MessageStore>(StringComparer.Ordinal);
            child = subTopics.GetOrAdd(levelKey, candidate);
            if (ReferenceEquals(child, candidate))
            {
                Interlocked.Increment(ref _totalNodeCount);
                IncrementTopicCounts(parent);
                if (SelectionIncludes(child))
                    _selectionContentVersion++;
                Interlocked.Increment(ref _globalVersion);
                InvalidateTopicTree();
            }
        }

        return hasChildren
            ? AddData(fullTopic, nextSlash + 1, child, message, rawTopic)
            : StoreMessage(child, message, rawTopic);
    }

    private StoreWriteResult StoreMessage(MessageStore store, MqttMessage message, string rawTopic)
    {
        var sequence = _commitSequence + 1;
        message.RetainedSequence = sequence;
        RecordTiming(message, rawTopic);
        (store.ObservedRawTopics ??= new HashSet<string>(StringComparer.Ordinal)).Add(rawTopic);
        if (!string.Equals(rawTopic, store.FullTopic, StringComparison.Ordinal)
            && _aliasSpellings.Add(rawTopic))
            _aliasCharacterCount += rawTopic.Length;
        store.Messages ??= new ConcurrentQueue<MqttMessage>();
        store.Messages.Enqueue(message);
        _retentionOrder.AddLast(new RetentionEntry(store, message));
        _totalMessageCount++;
        IncrementMessageCounts(store);
        AppendToScopedSelection(store);
        Interlocked.Increment(ref _globalVersion);
        InvalidateTopicTree();
        if (SelectionCovers(store, message))
            _selectionContentVersion++;
        if (TrimToLimit(message))
        {
            message.RetainedSequence = 0;
            return new StoreWriteResult(null, _storeGeneration, _destructiveRevision);
        }

        _commitSequence = sequence;
        return new StoreWriteResult(sequence, _storeGeneration, _destructiveRevision);
    }

    private bool TrimToLimit(MqttMessage? newest = null)
    {
        var removedNewest = false;
        var limit = MaxStoredMessages;
        while (_totalMessageCount > limit && _retentionOrder.First is { } first)
        {
            var oldest = first.Value;
            _retentionOrder.RemoveFirst();
            oldest.Store.Messages?.TryDequeue(out _);
            _totalMessageCount--;
            DecrementMessageCounts(oldest.Store);
            Interlocked.Increment(ref _globalVersion);
            InvalidateTopicTree();
            if (ReferenceEquals(oldest.Message, newest))
                removedNewest = true;
            if (SelectionCovers(oldest.Store, oldest.Message))
                _selectionContentVersion++;
        }

        return removedNewest;
    }

    private bool PurgeNode(MessageStore node, Func<string, bool> predicate, out bool nodeRemoved)
    {
        var pathMatched = predicate(node.FullTopic ?? string.Empty);
        var changed = pathMatched;
        if (node.SubTopics is not null)
        {
            foreach (var (key, child) in node.SubTopics.ToArray())
            {
                if (!PurgeNode(child, predicate, out var childRemoved))
                    continue;

                changed = true;
                if (childRemoved || IsEmpty(child))
                    node.SubTopics.TryRemove(key, out _);
            }

            if (node.SubTopics.IsEmpty)
                node.SubTopics = null;
        }

        if (node.Messages is { IsEmpty: false })
        {
            var remaining = new ConcurrentQueue<MqttMessage>();
            while (node.Messages.TryDequeue(out var message))
            {
                if (predicate(message.Topic ?? node.FullTopic ?? string.Empty))
                {
                    message.IntentionallyCleared = true;
                    changed = true;
                }
                else
                {
                    remaining.Enqueue(message);
                }
            }

            node.Messages = remaining.IsEmpty ? null : remaining;
        }

        // History is retired by the raw names it was observed under, never by normalized
        // FullTopic matching, so a matching alias retires history even with no message left.
        if (RetireExcludedObservedTopics(node, predicate))
            changed = true;

        nodeRemoved = changed && IsEmpty(node);

        return changed;
    }

    private bool RetireExcludedObservedTopics(MessageStore node, Func<string, bool> predicate)
    {
        var observed = node.ObservedRawTopics;
        if (observed is null)
            return false;

        var retired = 0;
        foreach (var raw in observed.ToArray())
        {
            if (!predicate(raw))
                continue;

            observed.Remove(raw);
            retired++;
            if (string.Equals(raw, node.FullTopic, StringComparison.Ordinal)
                || !_aliasSpellings.Remove(raw))
                continue;

            _aliasCharacterCount -= raw.Length;
        }

        if (retired == 0)
            return false;

        if (observed.Count == 0)
            node.ObservedRawTopics = null;

        return true;
    }

    // Observed history counts as node content: a node is pruned only once its messages,
    // subtopics and raw names are all gone, so unmatched history keeps the node alive.
    private static bool IsEmpty(MessageStore store) =>
        (store.Messages is null || store.Messages.IsEmpty)
        && (store.SubTopics is null || store.SubTopics.IsEmpty)
        && !store.HasObservedDirectTopic;

    private void RecalculateCounters()
    {
        _totalNodeCount = 0;
        _totalMessageCount = 0;
        _rootTopicCount = _messageStores.Count;
        foreach (var store in _messageStores.Values)
            RecalculateNode(store);

        if (!SelectionStillCovered())
            InvalidateSelection();
    }

    // A selection survives a purge only while every path it covers stays in the tree, and a
    // canonical selection is dropped when a purge retires an observed spelling, even if an
    // alias or descendant keeps the node alive.
    private bool SelectionStillCovered()
    {
        if (_selectionMode == TopicSelectionMode.Branches)
            return true;

        if (_selectedRoots.Count == 0)
            return true;

        if (_selectionMode == TopicSelectionMode.MultipleTopics)
            return ReconcileExactSelection();

        foreach (var selected in _selectedRoots)
        {
            if (selected.FullTopic is not { } path || !ReferenceEquals(FindNode(path), selected))
                return false;

            if (_selectionRequiresCanonical && !IsCanonicallyObserved(selected))
                return false;
        }

        return true;
    }

    // Bulk selection prunes only raw spellings a purge actually retired; surviving spellings
    // stay selected and the key follows the surviving set.
    private bool ReconcileExactSelection()
    {
        if (_selectionPaths.IsDefaultOrEmpty)
            return false;

        var surviving = ResolveExactPaths(_selectionPaths);
        if (surviving.Count == _selectionPaths.Length)
            return true;

        if (surviving.Count == 0)
            return false;

        var paths = SortedExactPaths(surviving.Select(item => item.Path));
        ReplaceSelection(DistinctNodes(surviving.Select(item => item.Node)), TopicSelection.ComposeExactKey(paths),
            ExactSelectionLabel(paths), scope: null, requiresCanonical: false, TopicSelectionMode.MultipleTopics, paths);
        return true;
    }

    private void RecalculateNode(MessageStore node)
    {
        _totalNodeCount++;
        node.MessageCount = node.Messages?.Count ?? 0;
        node.TopicCount = 0;
        _totalMessageCount += node.MessageCount;

        if (node.SubTopics is null)
            return;

        foreach (var child in node.SubTopics.Values)
        {
            child.Parent = node;
            RecalculateNode(child);
            node.TopicCount += child.TopicCount + 1;
            node.MessageCount += child.MessageCount;
        }
    }


    private static IEnumerable<(MessageStore Store, MqttMessage Message)> EnumerateMessages(
        IEnumerable<MessageStore> stores)
    {
        foreach (var store in stores)
        {
            if (store.Messages is not null)
            {
                foreach (var message in store.Messages)
                    yield return (store, message);
            }

            if (store.SubTopics is not null)
            {
                foreach (var item in EnumerateMessages(store.SubTopics.Values))
                    yield return item;
            }
        }
    }

    private static void CollectMessages(MessageStore? store, List<MqttMessage> result)
    {
        if (store == null) return;

        if (store.Messages is { IsEmpty: false })
            foreach (var msg in store.Messages)
                result.Add(msg);

        if (store.SubTopics == null) return;
        foreach (var sub in store.SubTopics.Values)
            CollectMessages(sub, result);
    }

    private static void IncrementTopicCounts(MessageStore parent)
    {
        for (var node = parent; node != null; node = node.Parent)
            node.TopicCount++;
    }

    private static void IncrementMessageCounts(MessageStore leaf)
    {
        for (var node = leaf; node != null; node = node.Parent)
            node.MessageCount++;
    }

    private static void DecrementMessageCounts(MessageStore leaf)
    {
        for (var node = leaf; node != null; node = node.Parent)
            node.MessageCount--;
    }

    private bool IsUnseenAlias(string rawTopic, string normalized) =>
        !string.Equals(rawTopic, normalized, StringComparison.Ordinal)
        && !_aliasSpellings.Contains(rawTopic);

    private bool AliasBudgetExhausted(int aliasLength) =>
        _aliasSpellings.Count >= MaxTopicNodes
        || _aliasCharacterCount > MaxAliasCharacters - aliasLength;

    private void LogNodeLimit()
    {
        if (_nodeLimitLogged) return;
        _nodeLimitLogged = true;
        logger.LogWarning("Topic-tree node limit ({Limit}) reached; new topics will be dropped.", MaxTopicNodes);
    }

    private void LogAliasLimit()
    {
        if (_aliasLimitLogged) return;
        _aliasLimitLogged = true;
        logger.LogWarning("Topic alias limit reached; new alias spellings will be dropped.");
    }
}
