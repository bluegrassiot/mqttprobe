using System.Collections.Immutable;
using System.Runtime.InteropServices;
using MqttProbe.Core.Services.Chart;

namespace MqttProbe.Core.Services.Mqtt;

[StructLayout(LayoutKind.Auto)]
internal readonly record struct StoreOwnership(long Generation, long DestructiveRevision);

[StructLayout(LayoutKind.Auto)]
internal readonly record struct StoreWriteResult(long? Sequence, long Generation, long DestructiveRevision);

internal sealed partial class TopicTreeStore
{
    private long _commitSequence;
    private long _storeGeneration;
    private long _destructiveRevision;

    public StoreOwnership CaptureOwnership()
    {
        lock (_storeSync)
            return new StoreOwnership(_storeGeneration, _destructiveRevision);
    }

    private StoreWriteResult Dropped() => new(null, _storeGeneration, _destructiveRevision);

    public ReplayCapture CaptureReplay(ReplayRequest request, Action<ReplayCapture>? onCaptured = null)
    {
        lock (_storeSync)
        {
            var selected = ImmutableArray.CreateBuilder<RetainedReplayEntry>();
            var examined = 0;
            var totalCharacters = 0;

            for (var node = _retentionOrder.Last;
                 node is not null && examined < request.MaxExamined;
                 node = node.Previous)
            {
                examined++;
                var entry = node.Value;
                var topic = entry.Message.Topic ?? entry.Store.FullTopic ?? string.Empty;
                if (!request.Topics.Contains(topic))
                    continue;

                if (entry.Message.OwnerConnectionId is { } owner
                    && owner != Guid.Empty
                    && request.ConnectionId != Guid.Empty
                    && owner != request.ConnectionId)
                    continue;

                var payloadLength = entry.Message.Payload?.Length ?? 0;
                if (payloadLength > request.MaxPayloadCharacters)
                    continue;

                if (totalCharacters > request.MaxTotalCharacters - payloadLength)
                    break;

                totalCharacters += payloadLength;
                selected.Add(new RetainedReplayEntry(entry.Message.RetainedSequence, entry.Message));

                if (selected.Count >= request.MaxMatching)
                    break;
            }

            var capture = new ReplayCapture(_storeGeneration, _destructiveRevision, _commitSequence,
                selected.ToImmutable());
            onCaptured?.Invoke(capture);
            return capture;
        }
    }

    public bool TryPublishReplay(ReplayCapture? capture, IChartReplayScope scope, Action<bool> publish)
    {
        lock (_storeSync)
        {
            var valid = capture is not null;
            if (capture is not null)
            {
                valid = capture.StoreGeneration == _storeGeneration
                        && !capture.Messages.Any(message =>
                            message.Message.IntentionallyCleared
                            || (message.Message.Topic is { } topic
                                && scope.IsCleared(topic, capture.StoreGeneration,
                                    capture.DestructiveRevision)));
            }

            publish(valid);
            return valid;
        }
    }
}
