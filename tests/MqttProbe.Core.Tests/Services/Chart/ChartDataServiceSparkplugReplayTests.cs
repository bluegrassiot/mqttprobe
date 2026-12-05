using Google.Protobuf;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Services.Chart;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Sparkplug;
using MqttProbe.Tests.Utilities;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.Core.Tests.Services.Chart;

[TestFixture]
public class ChartDataServiceSparkplugReplayTests
{
    private IMqttManagedClient _client = null!;
    private Func<MqttApplicationMessageReceivedEventArgs, Task>? _handler;

    [SetUp]
    public void Setup()
    {
        _client = Substitute.For<IMqttManagedClient>();
        SetSubscriptionContext(epoch: 1, revision: 1);
        _handler = null;
        _client
            .When(x => x.ApplicationMessageReceivedAsync +=
                       Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => _handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
    }

    [TearDown]
    public void TearDown() => _client.Dispose();

    [Test]
    public async Task SavingChartAfterAliasReuse_BackfillsRetainedAliasOnlyPointsWithTheirBirthDatatype()
    {
        const ulong alias = 42;
        using var harness = await BuildHarnessAsync();
        var dataTopic = harness.DataTopic;

        await FireAsync(Message(harness.BirthTopic, 1,
            new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
            NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(dataTopic, 2, AliasInt(alias, 254)));
        await FireAsync(Message(dataTopic, 3, AliasInt(alias, 253)));

        harness.Store.TotalStoredMessages.Should().Be(3);
        harness.Store.SelectTopic(dataTopic);
        var retained = (await harness.Store.GetSelectedMessagesAsync(
            harness.Store.GetSelectedTopicState().Token, 10))!;
        retained.Messages.Should().HaveCount(2);
        var newerReceipt = retained.Messages[0].DateTimeReceived;
        var olderReceipt = retained.Messages[1].DateTimeReceived;

        await FireAsync(Message(harness.BirthTopic, 4,
            new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 2 },
            NamedInt("Count", alias, datatype: 5, rawValue: 1)));

        var setpointSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Setpoint" };
        var countSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Count" };
        var savedAt = DateTime.UtcNow;

        await harness.Charts.AddChartAsync(harness.ConnectionId, new ChartConfiguration
        {
            MaxPoints = 100,
            Series = [setpointSeries, countSeries]
        });
        await harness.Chart.WaitForReplayAsync();

        var setpointPoints = harness.Chart.GetPoints(setpointSeries.Id);
        setpointPoints.Select(point => point.Value).Should().Equal(-2.0, -3.0);
        setpointPoints[0].Timestamp.Should().BeCloseTo(olderReceipt, TimeSpan.FromSeconds(1));
        setpointPoints[1].Timestamp.Should().BeCloseTo(newerReceipt, TimeSpan.FromSeconds(1));
        setpointPoints.Should().OnlyContain(point => point.Timestamp < savedAt);
        harness.Chart.GetPoints(countSeries.Id).Should().BeEmpty(
            "the replacement birth mapping must not reinterpret the retained occurrences");
    }

    [Test]
    public async Task OccurrenceFromADifferentConnectionEpoch_IsNotBackfilledFromTheEarlierBirth()
    {
        const ulong alias = 42;
        using var harness = await BuildHarnessAsync();

        await FireAsync(Message(harness.BirthTopic, 1, NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DataTopic, 2, AliasInt(alias, 254)));

        SetSubscriptionContext(epoch: 2, revision: 1);
        await FireAsync(Message(harness.DataTopic, 3, AliasInt(alias, 253)));

        var series = new ChartSeries { Topic = harness.DataTopic, JsonPath = "metrics.Setpoint" };
        await harness.Charts.AddChartAsync(harness.ConnectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(-2.0);
    }

    [Test]
    public async Task SubscriptionRevisionChange_DoesNotBackfillTrustUntilANewBirthIsObserved()
    {
        const ulong alias = 42;
        using var harness = await BuildHarnessAsync();

        await FireAsync(Message(harness.BirthTopic, 1, NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DataTopic, 2, AliasInt(alias, 254)));

        SetSubscriptionContext(epoch: 1, revision: 2);
        await FireAsync(Message(harness.DataTopic, 3, AliasInt(alias, 253)));

        await FireAsync(Message(harness.BirthTopic, 4,
            NamedInt("Setpoint", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DataTopic, 5, AliasInt(alias, 252)));

        var series = new ChartSeries { Topic = harness.DataTopic, JsonPath = "metrics.Setpoint" };
        await harness.Charts.AddChartAsync(harness.ConnectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(series.Id).Select(point => point.Value)
            .Should().Equal(-2.0, -4.0);
    }

    [Test]
    public async Task DeviceAliasOnlyOccurrence_IsNotBackfilledFromTheNodeBirthMapping()
    {
        const ulong alias = 42;
        const string deviceId = "d";
        using var harness = await BuildHarnessAsync();

        await FireAsync(Message(harness.BirthTopic, 1, NamedInt("NodeLevel", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DeviceBirthTopic(deviceId), 2,
            NamedInt("DeviceLevel", alias, datatype: 5, rawValue: 1)));
        await FireAsync(Message(harness.DeviceTopic(deviceId), 3, AliasInt(alias, 255)));

        var nodeLevel = new ChartSeries
        {
            Topic = harness.DeviceTopic(deviceId),
            JsonPath = "metrics.NodeLevel"
        };
        var deviceLevel = new ChartSeries
        {
            Topic = harness.DeviceTopic(deviceId),
            JsonPath = "metrics.DeviceLevel"
        };
        await harness.Charts.AddChartAsync(harness.ConnectionId, new ChartConfiguration
        {
            MaxPoints = 100,
            Series = [nodeLevel, deviceLevel]
        });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(nodeLevel.Id).Should().BeEmpty();
        harness.Chart.GetPoints(deviceLevel.Id).Select(point => point.Value).Should().Equal(255.0);
    }

    [Test]
    public async Task StaleDeviceBirthAfterFreshNodeBirth_IsNotBackfilledUntilANewDeviceBirth()
    {
        const ulong alias = 42;
        const string deviceId = "d";
        using var harness = await BuildHarnessAsync();

        await FireAsync(Message(harness.BirthTopic, 1, NamedInt("NodeLevel", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DeviceBirthTopic(deviceId), 2,
            NamedInt("DeviceLevel", alias, datatype: 5, rawValue: 1)));

        SetSubscriptionContext(epoch: 1, revision: 2);
        await FireAsync(Message(harness.BirthTopic, 3, NamedInt("NodeLevel", alias, datatype: 1, rawValue: 1)));
        await FireAsync(Message(harness.DeviceTopic(deviceId), 4, AliasInt(alias, 255)));

        await FireAsync(Message(harness.DeviceBirthTopic(deviceId), 5,
            NamedInt("DeviceLevel", alias, datatype: 5, rawValue: 1)));
        await FireAsync(Message(harness.DeviceTopic(deviceId), 6, AliasInt(alias, 254)));

        var series = new ChartSeries
        {
            Topic = harness.DeviceTopic(deviceId),
            JsonPath = "metrics.DeviceLevel"
        };
        await harness.Charts.AddChartAsync(harness.ConnectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(254.0);
    }

    [Test]
    public async Task GenericFormatPayloadOnSparkplugTopic_IsBackfilledLikeLive()
    {
        using var harness = await BuildHarnessAsync();

        await FireRawAsync(harness.DataTopic, """{"metrics":[{"name":"x","int_value":1}]}""");

        harness.Store.TotalStoredMessages.Should().Be(1);
        harness.Store.SelectTopic(harness.DataTopic);
        var retained = (await harness.Store.GetSelectedMessagesAsync(
            harness.Store.GetSelectedTopicState().Token, 10))!;
        retained.Messages.Should().ContainSingle();
        retained.Messages[0].FormatId.Should().Be("json");

        var series = new ChartSeries { Topic = harness.DataTopic, JsonPath = "metrics.x" };
        await harness.Charts.AddChartAsync(harness.ConnectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1.0);
    }

    [Test]
    public async Task NamedSelfDescribingMetric_IsBackfilledWithoutAliasProvenance()
    {
        using var harness = await BuildHarnessAsync();

        await FireAsync(Message(harness.BirthTopic, 1,
            new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 }));
        await FireAsync(Message(harness.DataTopic, 2,
            new Payload.Types.Metric
            {
                Name = "Temperature",
                Datatype = 10,
                DoubleValue = 21.5
            }));

        var series = new ChartSeries { Topic = harness.DataTopic, JsonPath = "metrics.Temperature" };
        await harness.Charts.AddChartAsync(harness.ConnectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await harness.Chart.WaitForReplayAsync();

        harness.Chart.GetPoints(series.Id).Select(point => point.Value)
            .Should().Equal(21.5);
    }

    private async Task<Harness> BuildHarnessAsync(string groupId = "g", string nodeId = "n")
    {
        var metadata = new SparkplugMetricMetadataStore();
        var topology = new SparkplugTopologyService(metricMetadataStore: metadata);
        var sparkplug = Substitute.For<ISparkplugSettings>();
        sparkplug.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var performance = Substitute.For<IPerformanceSettings>();
        performance.Performance.Returns(new AppConfiguration().Performance);

        var store = new MessageStoreManager(
            _client, Substitute.For<ILogger<MessageStoreManager>>(), performance,
            Substitute.For<IUxMetricsService>(), TestPipelineHelper.BuildBuiltInPipeline(),
            sparkplug, topology, metricMetadataStore: metadata);
        await store.Start();

        var charts = new ChartSettings(new InMemoryDocument());
        var connectionId = Guid.NewGuid();
        var chart = new ChartDataService(
            _client, new JsonFieldExtractor(), new ChartFieldRegistry(), charts,
            TestPipelineHelper.BuildBuiltInPipeline(), sparkplug, topology, replaySource: store);
        chart.SetConnection(connectionId);
        await chart.StartAsync();

        return new Harness(groupId, nodeId, topology, store, chart, charts, connectionId);
    }

    private void SetSubscriptionContext(long epoch, long revision)
    {
        var snapshot = new MqttSubscriptionSnapshot(epoch, revision, ["spBv1.0/#"]);
        _client.ConnectionEpoch.Returns(epoch);
        _client.InboundConnectionEpoch.Returns(epoch);
        _client.LiveSubscriptionSnapshot.Returns(snapshot);
        _client.InboundSubscriptionSnapshot.Returns(snapshot);
    }

    private Task FireAsync(MqttApplicationMessage message) =>
        (_handler ?? throw new InvalidOperationException("Message handler was not subscribed."))(
            new MqttApplicationMessageReceivedEventArgs(
                "test-client", message, new MQTTnet.Packets.MqttPublishPacket { Topic = message.Topic }, null));

    private Task FireRawAsync(string topic, string payload) =>
        FireAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
            .Build());

    private static MqttApplicationMessage Message(string topic, ulong sequence, params Payload.Types.Metric[] metrics)
    {
        var payload = new Payload
        {
            Timestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Seq = sequence
        };
        payload.Metrics.AddRange(metrics);
        return new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload.ToByteArray())
            .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
    }

    private static Payload.Types.Metric NamedInt(string name, ulong alias, uint datatype, uint rawValue) =>
        new() { Name = name, Alias = alias, Datatype = datatype, IntValue = rawValue };

    private static Payload.Types.Metric AliasInt(ulong alias, uint rawValue) =>
        new() { Alias = alias, IntValue = rawValue };

    private sealed class Harness(
        string groupId,
        string nodeId,
        SparkplugTopologyService topology,
        MessageStoreManager store,
        ChartDataService chart,
        ChartSettings charts,
        Guid connectionId) : IDisposable
    {
        public SparkplugTopologyService Topology { get; } = topology;
        public MessageStoreManager Store { get; } = store;
        public ChartDataService Chart { get; } = chart;
        public ChartSettings Charts { get; } = charts;
        public Guid ConnectionId { get; } = connectionId;
        public string DataTopic { get; } = $"spBv1.0/{groupId}/NDATA/{nodeId}";
        public string BirthTopic { get; } = $"spBv1.0/{groupId}/NBIRTH/{nodeId}";

        public string DeviceTopic(string deviceId) =>
            $"spBv1.0/{groupId}/DDATA/{nodeId}/{deviceId}";

        public string DeviceBirthTopic(string deviceId) =>
            $"spBv1.0/{groupId}/DBIRTH/{nodeId}/{deviceId}";

        public void Dispose()
        {
            Chart.Dispose();
            Store.Dispose();
        }
    }

    private sealed class InMemoryDocument : ISettingsDocument
    {
        public AppConfiguration Config { get; } = new();

        public Task MutateAndSaveAsync(Action<AppConfiguration> mutate)
        {
            mutate(Config);
            return Task.CompletedTask;
        }

        public Task ExclusiveAsync(Func<Task> action) => action();

        public Task SaveAsync() => Task.CompletedTask;
    }
}
