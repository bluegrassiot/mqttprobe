using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MqttProbe.Core;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Services.Chart;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Platform;
using MqttProbe.Core.Services.Sparkplug;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.IntegrationTests.Integration;

public sealed partial class SparkplugSequenceRecoveryTests
{
    [Test]
    public async Task SavingChartAfterAliasReuse_BackfillsRetainedAliasOnlyPointsWithTheirBirthDatatypeThenCollectsLive()
    {
        var groupId = $"backfill-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const ulong alias = 42;
        var dataTopic = $"spBv1.0/{groupId}/NDATA/{nodeId}";
        var configDirectory = TempConfigDirectory();

        var provider = BuildBackfillServices(configDirectory);
        using var publisher = new MqttClientFactory().CreateMqttClient();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var chartSettings = scope.ServiceProvider.GetRequiredService<IChartSettings>();
            var client = scope.ServiceProvider.GetRequiredService<IMqttManagedClient>();
            var store = scope.ServiceProvider.GetRequiredService<IMessageStoreManager>();
            var chartData = scope.ServiceProvider.GetRequiredService<IChartDataService>();
            var topology = scope.ServiceProvider.GetRequiredService<ISparkplugTopologyService>();
            var connectionId = Guid.NewGuid();

            try
            {
                await StartBackfillCollectorAsync(publisher, client, store, chartData, connectionId, "backfill",
                    groupId, nodeId);

                await publisher.PublishAsync(Message($"spBv1.0/{groupId}/NBIRTH/{nodeId}", 1,
                    new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
                    NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
                await publisher.PublishAsync(Message(dataTopic, 2, AliasInt(alias, 254)));
                await publisher.PublishAsync(Message(dataTopic, 3, AliasInt(alias, 253)));

                await WaitForAsync(
                    () => store.TotalStoredMessages == 3
                          && HasMetric(NodeMetrics(topology, groupId, nodeId), "Setpoint", "int8", "-3"),
                    TimeSpan.FromSeconds(8),
                    "the retained alias-only occurrences were not stored under the first birth");

                store.SelectTopic(dataTopic);
                var retained = (await store.GetSelectedMessagesAsync(store.GetSelectedTopicState().Token, 10))!;
                retained.Messages.Should().HaveCount(2);
                var newerReceipt = retained.Messages[0].DateTimeReceived;
                var olderReceipt = retained.Messages[1].DateTimeReceived;

                await publisher.PublishAsync(Message($"spBv1.0/{groupId}/NBIRTH/{nodeId}", 4,
                    new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 2 },
                    NamedInt("Count", alias, datatype: 5, rawValue: 1)));

                await WaitForAsync(
                    () => HasMetric(NodeMetrics(topology, groupId, nodeId), "Count", "uint8", "1")
                          && NodeMetrics(topology, groupId, nodeId)?.All(metric => metric.Name != "Setpoint") == true,
                    TimeSpan.FromSeconds(8),
                    "the replacement birth did not rebind the reused alias to the new metric");

                var setpointSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Setpoint" };
                var countSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Count" };
                var savedAt = DateTime.UtcNow;

                await chartSettings.AddChartAsync(connectionId, new ChartConfiguration
                {
                    MaxPoints = 100,
                    Series = [setpointSeries, countSeries]
                });

                await WaitForAsync(
                    () => chartData.GetPoints(setpointSeries.Id).Count == 2,
                    TimeSpan.FromSeconds(8),
                    "saving the chart did not backfill the retained alias-only occurrences");

                var setpointPoints = chartData.GetPoints(setpointSeries.Id);
                setpointPoints.Select(point => point.Value).Should().Equal(-2, -3);
                setpointPoints[0].Timestamp.Should().BeCloseTo(olderReceipt, TimeSpan.FromSeconds(1),
                    "replayed points must keep the original receipt timestamps");
                setpointPoints[1].Timestamp.Should().BeCloseTo(newerReceipt, TimeSpan.FromSeconds(1));
                setpointPoints.Should().OnlyContain(point => point.Timestamp < savedAt);
                chartData.GetPoints(countSeries.Id).Should().BeEmpty(
                    "the replacement birth's alias mapping must not reinterpret the retained occurrences");

                await publisher.PublishAsync(Message(dataTopic, 5,
                    AliasInt(alias, 7),
                    NamedInt("Setpoint", alias + 1, datatype: 1, rawValue: 250)));

                await WaitForAsync(
                    () => chartData.GetPoints(countSeries.Id).Count == 1
                          && chartData.GetPoints(setpointSeries.Id).Count == 3,
                    TimeSpan.FromSeconds(8),
                    "live updates after the chart save did not continue from the backfilled history");

                chartData.GetPoints(countSeries.Id).Single().Value.Should().Be(7);
                chartData.GetPoints(setpointSeries.Id).Select(point => point.Value).Should().Equal(-2, -3, -6);
            }
            finally
            {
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

    [Test]
    public async Task SavingDeviceChartAfterDeviceBirthReplacement_BackfillsDeviceAliasHistoryWithoutBorrowingNodeAliases()
    {
        var groupId = $"backfill-device-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const string deviceId = "dev";
        const ulong alias = 42;
        var birthTopic = $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";
        var dataTopic = $"spBv1.0/{groupId}/DDATA/{nodeId}/{deviceId}";
        var configDirectory = TempConfigDirectory();

        var provider = BuildBackfillServices(configDirectory);
        using var publisher = new MqttClientFactory().CreateMqttClient();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var chartSettings = scope.ServiceProvider.GetRequiredService<IChartSettings>();
            var client = scope.ServiceProvider.GetRequiredService<IMqttManagedClient>();
            var store = scope.ServiceProvider.GetRequiredService<IMessageStoreManager>();
            var chartData = scope.ServiceProvider.GetRequiredService<IChartDataService>();
            var topology = scope.ServiceProvider.GetRequiredService<ISparkplugTopologyService>();
            var connectionId = Guid.NewGuid();

            try
            {
                await StartBackfillCollectorAsync(publisher, client, store, chartData, connectionId, "device-backfill",
                    groupId, nodeId);

                await publisher.PublishAsync(Message($"spBv1.0/{groupId}/NBIRTH/{nodeId}", 1,
                    new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
                    NamedInt("NodeTemp", alias, datatype: 1, rawValue: 1)));
                await publisher.PublishAsync(Message(birthTopic, 2,
                    NamedInt("DeviceTemp", alias, datatype: 2, rawValue: 402)));
                await publisher.PublishAsync(Message(dataTopic, 3, AliasInt(alias, 402)));
                await publisher.PublishAsync(Message(dataTopic, 4, AliasInt(alias, 403)));

                await WaitForAsync(
                    () => store.TotalStoredMessages == 4
                          && HasMetric(DeviceMetrics(topology, groupId, nodeId, deviceId),
                              "DeviceTemp", "int16", "403"),
                    TimeSpan.FromSeconds(8),
                    "the retained device-scoped alias-only occurrences were not stored under the device birth");

                store.SelectTopic(dataTopic);
                var retained = (await store.GetSelectedMessagesAsync(store.GetSelectedTopicState().Token, 10))!;
                retained.Messages.Should().HaveCount(2);
                var newerReceipt = retained.Messages[0].DateTimeReceived;
                var olderReceipt = retained.Messages[1].DateTimeReceived;

                await publisher.PublishAsync(Message(birthTopic, 5,
                    NamedInt("DeviceCount", alias, datatype: 5, rawValue: 1)));

                await WaitForAsync(
                    () => HasMetric(DeviceMetrics(topology, groupId, nodeId, deviceId), "DeviceCount", "uint8", "1")
                          && DeviceMetrics(topology, groupId, nodeId, deviceId)
                              ?.All(metric => metric.Name != "DeviceTemp") == true,
                    TimeSpan.FromSeconds(8),
                    "the replacement device birth did not rebind the reused device alias");

                var deviceSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.DeviceTemp" };
                var replacementSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.DeviceCount" };
                var nodeAliasSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.NodeTemp" };
                var savedAt = DateTime.UtcNow;

                await chartSettings.AddChartAsync(connectionId, new ChartConfiguration
                {
                    MaxPoints = 100,
                    Series = [deviceSeries, replacementSeries, nodeAliasSeries]
                });

                await WaitForAsync(
                    () => chartData.GetPoints(deviceSeries.Id).Count == 2,
                    TimeSpan.FromSeconds(8),
                    "saving the chart did not backfill the retained device alias-only occurrences");

                var devicePoints = chartData.GetPoints(deviceSeries.Id);
                devicePoints.Select(point => point.Value).Should().Equal(402, 403);
                devicePoints[0].Timestamp.Should().BeCloseTo(olderReceipt, TimeSpan.FromSeconds(1),
                    "replayed points must keep the original receipt timestamps");
                devicePoints[1].Timestamp.Should().BeCloseTo(newerReceipt, TimeSpan.FromSeconds(1));
                devicePoints.Should().OnlyContain(point => point.Timestamp < savedAt);
                chartData.GetPoints(replacementSeries.Id).Should().BeEmpty(
                    "the replacement device birth must not reinterpret the retained occurrences");
                chartData.GetPoints(nodeAliasSeries.Id).Should().BeEmpty(
                    "device occurrences must resolve against the device scope, not the node alias map");
            }
            finally
            {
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

    [Test]
    public async Task SavingChartAfterUnresolvedAliasOccurrence_BackfillsOnlyTheOccurrencesWithTrustedBirthContext()
    {
        var groupId = $"backfill-unresolved-{Guid.NewGuid():N}";
        const string nodeId = "node";
        const ulong alias = 42;
        var dataTopic = $"spBv1.0/{groupId}/NDATA/{nodeId}";
        var configDirectory = TempConfigDirectory();

        var provider = BuildBackfillServices(configDirectory);
        using var publisher = new MqttClientFactory().CreateMqttClient();
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var chartSettings = scope.ServiceProvider.GetRequiredService<IChartSettings>();
            var client = scope.ServiceProvider.GetRequiredService<IMqttManagedClient>();
            var store = scope.ServiceProvider.GetRequiredService<IMessageStoreManager>();
            var chartData = scope.ServiceProvider.GetRequiredService<IChartDataService>();
            var topology = scope.ServiceProvider.GetRequiredService<ISparkplugTopologyService>();
            var connectionId = Guid.NewGuid();

            try
            {
                await StartBackfillCollectorAsync(publisher, client, store, chartData, connectionId, "unresolved",
                    groupId, nodeId);

                await publisher.PublishAsync(Message(dataTopic, 1, AliasInt(alias, 254)));
                await WaitForAsync(
                    () => store.TotalStoredMessages == 1,
                    TimeSpan.FromSeconds(8),
                    "the pre-birth alias-only occurrence was not stored");

                await publisher.PublishAsync(Message($"spBv1.0/{groupId}/NBIRTH/{nodeId}", 2,
                    new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
                    NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
                await publisher.PublishAsync(Message(dataTopic, 3, AliasInt(alias, 253)));

                await WaitForAsync(
                    () => store.TotalStoredMessages == 3
                          && HasMetric(NodeMetrics(topology, groupId, nodeId), "Setpoint", "int8", "-3"),
                    TimeSpan.FromSeconds(8),
                    "the valid alias-only occurrence after the birth was not stored");

                store.SelectTopic(dataTopic);
                var retained = (await store.GetSelectedMessagesAsync(store.GetSelectedTopicState().Token, 10))!;
                retained.Messages.Should().HaveCount(2);
                var validReceipt = retained.Messages[0].DateTimeReceived;

                var setpointSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Setpoint" };
                await chartSettings.AddChartAsync(connectionId, new ChartConfiguration
                {
                    MaxPoints = 100,
                    Series = [setpointSeries]
                });

                await WaitForAsync(
                    () => chartData.GetPoints(setpointSeries.Id).Count == 1,
                    TimeSpan.FromSeconds(8),
                    "the occurrence with trusted birth context was not backfilled");

                var point = chartData.GetPoints(setpointSeries.Id).Single();
                point.Value.Should().Be(-3,
                    "the pre-birth occurrence has no trusted alias context and must be skipped");
                point.Timestamp.Should().BeCloseTo(validReceipt, TimeSpan.FromSeconds(1));
            }
            finally
            {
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

    private static ServiceProvider BuildBackfillServices(string configDirectory, IJsonFieldExtractor? extractor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMqttProbeCore(HostSessionModel.SingleSession);
        services.AddMqttProbeSettings(Path.Combine(configDirectory, "config.json"));
        services.AddMqttProbeChartData();
        if (extractor is not null)
            services.AddSingleton(extractor);
        services.AddSingleton(Substitute.For<IUserNotifier>());
        services.AddSingleton(BuildRebuildPipeline());
        var metricMetadata = new SparkplugMetricMetadataStore();
        services.AddSingleton(metricMetadata);
        services.AddSingleton<ISparkplugTopologyService>(
            new SparkplugTopologyService(metricMetadataStore: metricMetadata));
        return services.BuildServiceProvider();
    }

    private static async Task StartBackfillCollectorAsync(
        IMqttClient publisher,
        IMqttManagedClient client,
        IMessageStoreManager store,
        IChartDataService chartData,
        Guid connectionId,
        string suffix,
        string groupId,
        string nodeId)
    {
        await publisher.ConnectAsync(BuildTlsConnectOptions($"{suffix}-publisher").ClientOptions);

        chartData.SetConnection(connectionId);
        await store.Start();
        await chartData.StartAsync();
        await client.SubscribeAsync(SparkplugSequenceFilters(groupId, nodeId).Select(Filter).ToArray());
        await client.StartAsync(BuildTlsConnectOptions($"{suffix}-client"));
    }

    // Node and device data both need complete sequence coverage before the store trusts
    // an occurrence's birth context.
    private static string[] SparkplugSequenceFilters(string groupId, string nodeId) =>
    [
        $"spBv1.0/{groupId}/NBIRTH/{nodeId}",
        $"spBv1.0/{groupId}/NDATA/{nodeId}",
        $"spBv1.0/{groupId}/DBIRTH/{nodeId}/+",
        $"spBv1.0/{groupId}/DDATA/{nodeId}/+",
        $"spBv1.0/{groupId}/DDEATH/{nodeId}/+"
    ];

    private static string TempConfigDirectory() =>
        Path.Combine(Path.GetTempPath(), "opencode", $"mqttprobe-backfill-{Guid.NewGuid():N}");

    private static void DeleteConfigDirectory(string configDirectory)
    {
        if (Directory.Exists(configDirectory))
            Directory.Delete(configDirectory, recursive: true);
    }

    private static Payload.Types.Metric NamedInt(string name, ulong alias, uint datatype, uint rawValue) =>
        new() { Name = name, Alias = alias, Datatype = datatype, IntValue = rawValue };

    private static Payload.Types.Metric AliasInt(ulong alias, uint rawValue) =>
        new() { Alias = alias, IntValue = rawValue };
}
