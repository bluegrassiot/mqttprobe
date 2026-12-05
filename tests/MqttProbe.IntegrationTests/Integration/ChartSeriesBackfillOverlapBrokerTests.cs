using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Services.Chart;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Sparkplug;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.IntegrationTests.Integration;

public sealed partial class SparkplugSequenceRecoveryTests
{
    [Test]
    public async Task SavingChartWhileLiveUpdateArrivesDuringReplay_AppendsEachPointOnceInReceiptOrder()
    {
        var groupId = $"backfill-overlap-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const ulong alias = 42;
        var dataTopic = $"spBv1.0/{groupId}/NDATA/{nodeId}";
        var configDirectory = TempConfigDirectory();
        var gated = new GatedExtractor(new JsonFieldExtractor());

        var provider = BuildBackfillServices(configDirectory, gated);
        using var publisher = new MqttClientFactory().CreateMqttClient();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var chartSettings = scope.ServiceProvider.GetRequiredService<IChartSettings>();
            var client = scope.ServiceProvider.GetRequiredService<IMqttManagedClient>();
            var store = scope.ServiceProvider.GetRequiredService<IMessageStoreManager>();
            var chartData = scope.ServiceProvider.GetRequiredService<IChartDataService>();
            var topology = scope.ServiceProvider.GetRequiredService<ISparkplugTopologyService>();
            var replaySource = scope.ServiceProvider.GetRequiredService<IChartReplaySource>();
            var connectionId = Guid.NewGuid();

            var liveHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retainedHandled = 0;
            var armed = 0;
            Task OnResolved(ChartMessageOccurrence occurrence)
            {
                if (!string.Equals(occurrence.Args.ApplicationMessage.Topic, dataTopic, StringComparison.Ordinal))
                    return Task.CompletedTask;

                if (Volatile.Read(ref armed) != 0)
                    liveHandled.TrySetResult();
                else
                    Interlocked.Increment(ref retainedHandled);

                return Task.CompletedTask;
            }

            try
            {
                await StartBackfillCollectorAsync(publisher, client, store, chartData, connectionId, "overlap",
                    groupId, nodeId);

                // Subscribed after the chart service so this runs after its pending-point write.
                replaySource.MessageResolved += OnResolved;

                await publisher.PublishAsync(Message($"spBv1.0/{groupId}/NBIRTH/{nodeId}", 1,
                    new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
                    NamedInt("Setpoint", alias, datatype: 3, rawValue: 1)));
                await publisher.PublishAsync(Message(dataTopic, 2, AliasInt(alias, 987654321)));
                await publisher.PublishAsync(Message(dataTopic, 3, AliasInt(alias, 987654322)));

                await WaitForAsync(
                    () => store.TotalStoredMessages == 3
                          && Volatile.Read(ref retainedHandled) == 2
                          && HasMetric(NodeMetrics(topology, groupId, nodeId), "Setpoint", "int32", "987654322"),
                    TimeSpan.FromSeconds(8),
                    "the retained occurrences were not processed live before the chart save");

                store.SelectTopic(dataTopic);
                var retained = (await store.GetSelectedMessagesAsync(store.GetSelectedTopicState().Token, 10))!;
                retained.Messages.Should().HaveCount(2);
                var newerReceipt = retained.Messages[0].DateTimeReceived;
                var olderReceipt = retained.Messages[1].DateTimeReceived;

                var series = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Setpoint" };
                Volatile.Write(ref armed, 1);
                gated.Arm();
                await chartSettings.AddChartAsync(connectionId, new ChartConfiguration
                {
                    MaxPoints = 100,
                    Series = [series]
                });

                await WaitForAsync(
                    () => gated.IsReplayPaused,
                    TimeSpan.FromSeconds(8),
                    "replay extraction did not pause on the retained occurrences");

                await publisher.PublishAsync(Message(dataTopic, 4, AliasInt(alias, 123456789)));

                await WaitForAsync(
                    () => store.TotalStoredMessages == 4,
                    TimeSpan.FromSeconds(8),
                    "the live update was not stored while replay was paused");

                await WaitForAsync(
                    () => liveHandled.Task.IsCompleted,
                    TimeSpan.FromSeconds(8),
                    "the live occurrence was not handled while replay was paused");

                chartData.GetPoints(series.Id).Should().BeEmpty(
                    "live points must wait at the replay cut until replay publishes");

                gated.ReleaseReplay();

                await WaitForAsync(
                    () => chartData.GetPoints(series.Id).Count == 3,
                    TimeSpan.FromSeconds(8),
                    "replay and the paused live update were not published together");

                store.SelectTopic(dataTopic);
                var afterLive = (await store.GetSelectedMessagesAsync(store.GetSelectedTopicState().Token, 10))!;
                var liveReceipt = afterLive.Messages[0].DateTimeReceived;

                var points = chartData.GetPoints(series.Id);
                points.Select(point => point.Value).Should().Equal(987654321, 987654322, 123456789);
                points[0].Timestamp.Should().BeCloseTo(olderReceipt, TimeSpan.FromSeconds(1),
                    "replayed points must keep the original receipt timestamps");
                points[1].Timestamp.Should().BeCloseTo(newerReceipt, TimeSpan.FromSeconds(1));
                points[2].Timestamp.Should().BeCloseTo(liveReceipt, TimeSpan.FromSeconds(1));
                points.Select(point => point.Timestamp).Should().BeInAscendingOrder();

                await publisher.PublishAsync(Message(dataTopic, 5, AliasInt(alias, 111222333)));

                await WaitForAsync(
                    () => chartData.GetPoints(series.Id).Count == 4,
                    TimeSpan.FromSeconds(8),
                    "the update after replay did not append exactly once");

                chartData.GetPoints(series.Id).Select(point => point.Value)
                    .Should().Equal(987654321, 987654322, 123456789, 111222333);
            }
            finally
            {
                replaySource.MessageResolved -= OnResolved;
                gated.ReleaseReplay();
                await client.StopAsync();
                if (publisher.IsConnected)
                    await publisher.DisconnectAsync();
            }
        }
        finally
        {
            await provider.DisposeAsync();
            DeleteConfigDirectory(configDirectory);
        }
    }

    // Armed after the retained occurrences were already ingested, so this gate holds only
    // the replay extraction while the live payload still reaches the chart service.
    private sealed class GatedExtractor(IJsonFieldExtractor inner) : IJsonFieldExtractor
    {
        private const string ReplaySentinel = "987654321";
        private readonly ManualResetEventSlim _replayRelease = new();
        private volatile bool _replayPaused;
        private volatile bool _armed;

        public bool IsReplayPaused => _replayPaused;

        public void Arm() => _armed = true;

        public void ReleaseReplay() => _replayRelease.Set();

        public IReadOnlyDictionary<string, ExtractedField> Extract(string jsonPayload) =>
            inner.Extract(jsonPayload);

        public IReadOnlyDictionary<string, ExtractedField> Extract(
            string jsonPayload, IReadOnlyDictionary<ulong, string>? aliasNames) =>
            inner.Extract(jsonPayload, aliasNames);

        public IReadOnlyDictionary<string, ExtractedField> Extract(
            string jsonPayload,
            IReadOnlyDictionary<ulong, string>? aliasNames,
            ISparkplugMetricTypeResolver? sparkplugTypes)
        {
            if (_armed && jsonPayload.Contains(ReplaySentinel, StringComparison.Ordinal))
            {
                _replayPaused = true;
                if (!_replayRelease.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("the test did not release the paused replay extraction");
            }

            return inner.Extract(jsonPayload, aliasNames, sparkplugTypes);
        }
    }
}
