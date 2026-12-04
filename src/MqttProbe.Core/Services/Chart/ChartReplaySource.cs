using System.Collections.Immutable;
using MQTTnet;
using MqttProbe.Core.Models.Mqtt;

namespace MqttProbe.Core.Services.Chart;

public sealed record ChartMessageOccurrence(
    MqttApplicationMessageReceivedEventArgs Args,
    DateTime Timestamp,
    long? RetainedSequence,
    long StoreGeneration,
    long DestructiveRevision,
    Guid? OwnerConnectionId);

public sealed record RetainedReplayEntry(long Sequence, MqttMessage Message);

public sealed record ReplayCapture(
    long StoreGeneration,
    long DestructiveRevision,
    long Watermark,
    ImmutableArray<RetainedReplayEntry> Messages);

public sealed record ReplayRequest(
    IReadOnlySet<string> Topics,
    Guid ConnectionId = default,
    int MaxExamined = 10_000,
    int MaxMatching = 2_000,
    int MaxPayloadCharacters = 131_072,
    int MaxTotalCharacters = 4_194_304);

public interface IChartReplaySource
{
    public bool IsCaptureActive { get; }

    public long StoreGeneration { get; }

    public event Func<ChartMessageOccurrence, Task>? MessageResolved;

    public event Action? CaptureStateChanged;

    public IChartReplayScope CreateReplayScope(IReadOnlySet<string> topics);

    public ReplayCapture CaptureReplay(ReplayRequest request, Action<ReplayCapture>? onCaptured = null);

    public bool TryPublishReplay(ReplayCapture? capture, IChartReplayScope scope, Action<bool> publish);
}

// IsCleared may only be read from inside the publish callback, where the source holds its
// store lock and a concurrent clear cannot slip between filtering and publication.
public interface IChartReplayScope : IDisposable
{
    public bool IsCleared(string topic, long storeGeneration, long destructiveRevision);
}
