using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Services.Chart;

namespace MqttProbe.Core.Services.Mqtt;

public partial class MessageStoreManager
{
    public bool IsCaptureActive => IsListening;

    public long StoreGeneration => _store.CaptureOwnership().Generation;

    public event Func<ChartMessageOccurrence, Task>? MessageResolved;

    public event Action? CaptureStateChanged;

    public ReplayCapture CaptureReplay(ReplayRequest request, Action<ReplayCapture>? onCaptured = null) =>
        _store.CaptureReplay(request, onCaptured);

    public IChartReplayScope CreateReplayScope(IReadOnlySet<string> topics) =>
        _store.CreateReplayScope(topics);

    public bool TryPublishReplay(ReplayCapture? capture, IChartReplayScope scope, Action<bool> publish) =>
        _store.TryPublishReplay(capture, scope, publish);

    private void RaiseCaptureStateChanged()
    {
        try
        {
            CaptureStateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CaptureStateChanged handler failed");
        }
    }

    private static ChartMessageOccurrence BuildOccurrence(
        MqttApplicationMessageReceivedEventArgs args, DateTime timestamp, long? retainedSequence,
        StoreOwnership ownership, Guid? ownerConnectionId) =>
        new(args, timestamp, retainedSequence, ownership.Generation, ownership.DestructiveRevision,
            ownerConnectionId);

    private async Task NotifyMessageResolvedAsync(
        MqttApplicationMessageReceivedEventArgs args, DateTime timestamp, long? retainedSequence,
        StoreOwnership ownership, Guid? ownerConnectionId)
    {
        if (MessageResolved is not { } handler)
            return;

        var occurrence = BuildOccurrence(args, timestamp, retainedSequence, ownership, ownerConnectionId);
        try
        {
            await handler(occurrence).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MessageResolved handler threw on topic {Topic}", args.ApplicationMessage.Topic);
        }
    }
}
