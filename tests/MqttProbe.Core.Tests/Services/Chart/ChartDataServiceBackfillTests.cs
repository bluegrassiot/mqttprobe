using Google.Protobuf;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Chart;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Sparkplug;
using MqttProbe.TestInfrastructure;
using MqttProbe.Tests.Utilities;
using Org.Eclipse.Tahu.Protobuf;

namespace MqttProbe.Core.Tests.Services.Chart;

[TestFixture]
public class ChartDataServiceBackfillTests
{
    private IMqttManagedClient _client = null!;
    private InMemorySettingsDocument _document = null!;
    private ChartSettings _charts = null!;
    private MessageStoreManager _store = null!;
    private ChartDataService _chart = null!;
    private TopicExcludeService _excludes = null!;
    private GateExtractor _extractor = null!;
    private Func<MqttApplicationMessageReceivedEventArgs, Task>? _handler;
    private PerformanceSettings _performance = null!;

    [SetUp]
    public async Task Setup()
    {
        _client = Substitute.For<IMqttManagedClient>();
        _document = new InMemorySettingsDocument();
        _charts = new ChartSettings(_document);
        _performance = new AppConfiguration().Performance;
        var performanceSettings = Substitute.For<IPerformanceSettings>();
        performanceSettings.Performance.Returns(_performance);
        var sparkplugSettings = Substitute.For<ISparkplugSettings>();
        sparkplugSettings.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var pipeline = TestPipelineHelper.BuildBuiltInPipeline();
        _excludes = new TopicExcludeService(
            Substitute.For<ILogger<TopicExcludeService>>(),
            Substitute.For<IConnectionSettings>(),
            new SessionState { SelectedConnection = new Connection() });

        _handler = null;
        _client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => _handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
        _store = new MessageStoreManager(_client, Substitute.For<ILogger<MessageStoreManager>>(),
            performanceSettings, Substitute.For<IUxMetricsService>(), pipeline, sparkplugSettings,
            topicExcludeService: _excludes);
        await _store.Start();

        _extractor = new GateExtractor();
        _chart = new ChartDataService(_client, _extractor, new ChartFieldRegistry(), _charts,
            pipeline, sparkplugSettings, topicExcludeService: _excludes, replaySource: _store);
        await _chart.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        _chart.Dispose();
        _store.Dispose();
        _excludes.Dispose();
        await _client.DisposeAsync();
    }

    [Test]
    public async Task NewChart_BackfillsMatchingRetainedMessages_WithOriginalTimestamp()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("sensors/temp", """{"temperature": 21.5}""");
        var retained = await MessageStoreReads.ReadMessagesAsync(_store, "sensors/temp", 10);
        var series = new ChartSeries { Topic = "sensors/temp", JsonPath = "temperature" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        var points = _chart.GetPoints(series.Id);
        points.Should().ContainSingle();
        points[0].Value.Should().BeApproximately(21.5, 0.001);
        points[0].Timestamp.Should().Be(retained[0].DateTimeReceived);
    }

    [Test]
    public async Task NewSeriesOnExistingChart_BackfillsOnlyTheNewSeries()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("sensors/existing", """{"value": 1}""");
        var existingSeries = new ChartSeries { Topic = "sensors/existing", JsonPath = "value" };
        var chart = new ChartConfiguration { MaxPoints = 100, Series = [existingSeries] };
        await _charts.AddChartAsync(connectionId, chart);
        await _chart.WaitForReplayAsync();
        await FireAsync("sensors/added", """{"value": 2}""");

        var addedSeries = new ChartSeries { Topic = "sensors/added", JsonPath = "value" };
        chart.Series.Add(addedSeries);
        await _charts.UpdateChartAsync(connectionId, chart);
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(existingSeries.Id).Should().ContainSingle().Which.Value.Should().Be(1);
        _chart.GetPoints(addedSeries.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task Backfill_UsesExactTopicCaseAndChronologicalOrder()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("Sensors/temp", """{"value": 99}""");
        await FireAsync("sensors/temp", """{"value": 1}""");
        await Task.Delay(2);
        await FireAsync("sensors/temp", """{"value": 2}""");
        await Task.Delay(2);
        await FireAsync("sensors/temp", """{"value": 3}""");
        var series = new ChartSeries { Topic = "sensors/temp", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        var points = _chart.GetPoints(series.Id);
        points.Select(point => point.Value).Should().Equal(1, 2, 3);
        points.Select(point => point.Timestamp).Should().BeInAscendingOrder();
    }

    [Test]
    public async Task Backfill_ConsidersAtMostTwoThousandMatchingMessages()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        for (var i = 0; i < 2_001; i++)
            await FireAsync("limits/matching", $$"""{"value": {{i}}}""");
        var series = new ChartSeries { Topic = "limits/matching", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 3_000, Series = [series] });
        await _chart.WaitForReplayAsync();

        var points = _chart.GetPoints(series.Id);
        points.Should().HaveCount(2_000);
        points[0].Value.Should().Be(1);
        points[^1].Value.Should().Be(2_000);
    }

    [Test]
    public async Task Backfill_SkipsPayloadsAboveThePerMessageCharacterLimit()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/large", PayloadOfLength(1, 131_073));
        await FireAsync("limits/large", """{"value": 2}""");
        var series = new ChartSeries { Topic = "limits/large", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task Backfill_StopsAtTheTotalCharacterBudget()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        for (var i = 0; i < 40; i++)
            await FireAsync("limits/total", PayloadOfLength(i, 110_000));
        var series = new ChartSeries { Topic = "limits/total", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        var points = _chart.GetPoints(series.Id);
        points.Should().HaveCount(38);
        points[0].Value.Should().Be(2);
        points[^1].Value.Should().Be(39);
    }

    [Test]
    public async Task Backfill_ExaminesAtMostTheNewestTenThousandRetainedEntries()
    {
        _performance.MaxStoredMessages = 15_000;
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/oldest", """{"value": 1}""");
        for (var i = 0; i < 10_000; i++)
            await FireAsync("limits/other", $$"""{"value": {{i}}}""");
        var series = new ChartSeries { Topic = "limits/oldest", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();
    }

    [Test]
    public async Task ClearedRetainedMessages_AreNotBackfilled()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/cleared", """{"value": 1}""");
        await _store.ClearAllMessages();
        await FireAsync("limits/cleared", """{"value": 2}""");
        var series = new ChartSeries { Topic = "limits/cleared", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task ExcludedRetainedMessages_AreNotBackfilled()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/excluded", """{"value": 1}""");
        await FireAsync("limits/kept", """{"value": 2}""");
        (await _excludes.Add("limits/excluded")).IsValid.Should().BeTrue();
        var excluded = new ChartSeries { Topic = "limits/excluded", JsonPath = "value" };
        var kept = new ChartSeries { Topic = "limits/kept", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [excluded, kept] });
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(excluded.Id).Should().BeEmpty();
        _chart.GetPoints(kept.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task DestructiveClearDuringReplay_DiscardsTheSnapshot()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/cleared-during-replay", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/cleared-during-replay", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _store.ClearAllMessages();
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();
    }

    [Test]
    public async Task ConnectionChangeDuringReplay_DiscardsTheSnapshot()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/connection", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/connection", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        _chart.SetConnection(Guid.NewGuid());
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();
    }

    [Test]
    public async Task LiveMessageDuringReplay_IsMergedChronologicallyWithoutDuplicates()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/live", """{"value": 1}""");
        await Task.Delay(2);
        await FireAsync("limits/live", """{"value": 2}""");
        var series = new ChartSeries { Topic = "limits/live", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await Task.Delay(2);
        await FireAsync("limits/live", """{"value": 3}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        var points = _chart.GetPoints(series.Id);
        points.Select(point => point.Value).Should().Equal(1, 2, 3);
        points.Select(point => point.Timestamp).Should().BeInAscendingOrder();
    }

    [Test]
    public async Task StoreCapacityDecline_DoesNotSuppressLiveChartPoints()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        var series = new ChartSeries { Topic = "limits/capacity", JsonPath = "value" };
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        _performance.MaxTopicNodes = 0;
        await FireAsync("limits/capacity", """{"value": 1}""");

        _store.TotalStoredMessages.Should().Be(0);
        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(1);
    }

    [Test]
    public async Task StoreRateLimit_DoesNotSuppressLiveChartPoints()
    {
        var client = Substitute.For<IMqttManagedClient>();
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
        var performance = new PerformanceSettings { MaxMessagesPerSecond = 1 };
        var performanceSettings = Substitute.For<IPerformanceSettings>();
        performanceSettings.Performance.Returns(performance);
        var sparkplugSettings = Substitute.For<ISparkplugSettings>();
        sparkplugSettings.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var pipeline = TestPipelineHelper.BuildBuiltInPipeline();
        using var excludes = new TopicExcludeService(
            Substitute.For<ILogger<TopicExcludeService>>(),
            Substitute.For<IConnectionSettings>(),
            new SessionState { SelectedConnection = new Connection() });
        using var store = new MessageStoreManager(client, Substitute.For<ILogger<MessageStoreManager>>(),
            performanceSettings, Substitute.For<IUxMetricsService>(), pipeline, sparkplugSettings,
            topicExcludeService: excludes);
        await store.Start();
        var document = new InMemorySettingsDocument();
        var charts = new ChartSettings(document);
        var connectionId = Guid.NewGuid();
        var series = new ChartSeries { Topic = "limits/rate", JsonPath = "value" };
        await charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        using var chart = new ChartDataService(client, new JsonFieldExtractor(), new ChartFieldRegistry(), charts,
            pipeline, sparkplugSettings, topicExcludeService: excludes, replaySource: store);
        chart.SetConnection(connectionId);
        await chart.StartAsync();

        await handler!(MakeArgs("limits/rate", """{"value": 1}"""));
        await handler!(MakeArgs("limits/rate", """{"value": 2}"""));

        store.TotalStoredMessages.Should().Be(1);
        chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2);
        await client.DisposeAsync();
    }

    [Test]
    public async Task EditedExistingSeries_DoesNotReplayRetainedMessages()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/edit", """{"value": 1, "other": 2}""");
        var series = new ChartSeries { Topic = "limits/edit", JsonPath = "value" };
        var chart = new ChartConfiguration { MaxPoints = 100, Series = [series] };
        await _charts.AddChartAsync(connectionId, chart);
        await _chart.WaitForReplayAsync();
        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(1);

        series.JsonPath = "other";
        await _charts.UpdateChartAsync(connectionId, chart);
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();

        await FireAsync("limits/edit", """{"value": 1, "other": 3}""");
        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(3);
    }

    [Test]
    public async Task LiveMessageAfterReplay_AppendsWithoutRepeatingHistory()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/after", """{"value": 1}""");
        await Task.Delay(2);
        await FireAsync("limits/after", """{"value": 2}""");
        var series = new ChartSeries { Topic = "limits/after", JsonPath = "value" };
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();
        await Task.Delay(2);

        await FireAsync("limits/after", """{"value": 3}""");

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2, 3);
    }

    [Test]
    public async Task ClearBuffersDuringReplay_CancelsReplayAndAcceptsNewLivePoints()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/cleared-buffers", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/cleared-buffers", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        _chart.ClearBuffers();
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        await FireAsync("limits/cleared-buffers", """{"value": 2}""");

        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task Backfill_HonorsTheChartPointLimit()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        for (var i = 1; i <= 5; i++)
            await FireAsync("limits/points", $$"""{"value": {{i}}}""");
        var series = new ChartSeries { Topic = "limits/points", JsonPath = "value" };

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 2, Series = [series] });
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(4, 5);
    }

    [Test]
    public async Task StoreStopped_FallsBackToRawLiveAndResumesCaptureWhenStarted()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        var series = new ChartSeries { Topic = "limits/fallback", JsonPath = "value" };
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        await _store.Stop();
        await FireAsync("limits/fallback", """{"value": 1}""");
        _store.TotalStoredMessages.Should().Be(0);
        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(1);

        await _store.Start();
        await FireAsync("limits/fallback", """{"value": 2}""");
        _store.TotalStoredMessages.Should().Be(1);
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2);
    }

    [Test]
    public async Task LivePointAfterClearDuringReplay_IsRetainedAndPendingEnds()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/live-after-clear", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/live-after-clear", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _store.ClearAllMessages();
        await FireAsync("limits/live-after-clear", """{"value": 2}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(2);

        await FireAsync("limits/live-after-clear", """{"value": 3}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(2, 3);
    }

    [Test]
    public async Task LivePointAfterUnrelatedClearDuringReplay_KeepsSnapshotAndPendingLive()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/replay-topic", """{"value": 1}""");
        await FireAsync("limits/unrelated", """{"value": 10}""");
        var series = new ChartSeries { Topic = "limits/replay-topic", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _store.ClearMessagesForTopicsAsync(["limits/unrelated"]);
        await FireAsync("limits/replay-topic", """{"value": 2}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2);

        await FireAsync("limits/replay-topic", """{"value": 3}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2, 3);
    }

    [Test]
    public async Task LivePointBeyondReplayBudget_IsNotDedupedAgainstDelayedSnapshot()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/first-replay", """{"value": 1}""");
        var first = new ChartSeries { Topic = "limits/first-replay", JsonPath = "value" };
        var second = new ChartSeries { Topic = "limits/second-replay", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [first] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [second] });
        await FireAsync("limits/second-replay", PayloadOfLength(7, 131_073));
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(second.Id).Should().ContainSingle().Which.Value.Should().Be(7);
    }

    [Test]
    public async Task LivePointEvictedImmediately_IsNotDedupedAgainstDelayedSnapshot()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/first-replay", """{"value": 1}""");
        var first = new ChartSeries { Topic = "limits/first-replay", JsonPath = "value" };
        var second = new ChartSeries { Topic = "limits/zero-retention", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [first] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        _performance.MaxStoredMessages = 0;
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [second] });
        await FireAsync("limits/zero-retention", """{"value": 5}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(second.Id).Should().ContainSingle().Which.Value.Should().Be(5);
    }

    [Test]
    public async Task ProfileHistory_DoesNotLeakAcrossConnectionsSharingEndpoint()
    {
        var client = Substitute.For<IMqttManagedClient>();
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
        var performance = new PerformanceSettings();
        var performanceSettings = Substitute.For<IPerformanceSettings>();
        performanceSettings.Performance.Returns(performance);
        var sparkplugSettings = Substitute.For<ISparkplugSettings>();
        sparkplugSettings.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var pipeline = TestPipelineHelper.BuildBuiltInPipeline();
        var profileA = new Connection { Host = "shared.local", Port = 1883 };
        var profileB = new Connection { Host = "shared.local", Port = 1883 };
        var session = new SessionState { SelectedConnection = profileA };
        using var store = new MessageStoreManager(client, Substitute.For<ILogger<MessageStoreManager>>(),
            performanceSettings, Substitute.For<IUxMetricsService>(), pipeline, sparkplugSettings,
            sessionState: session);
        await store.Start();
        var charts = new ChartSettings(new InMemorySettingsDocument());
        using var chart = new ChartDataService(client, new JsonFieldExtractor(), new ChartFieldRegistry(), charts,
            pipeline, sparkplugSettings, replaySource: store);
        chart.SetConnection(profileA.Id);
        await chart.StartAsync();
        await handler!(MakeArgs("profiles/shared", """{"value": 1}"""));

        chart.SetConnection(profileB.Id);
        var series = new ChartSeries { Topic = "profiles/shared", JsonPath = "value" };
        await charts.AddChartAsync(profileB.Id,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await chart.WaitForReplayAsync();
        chart.GetPoints(series.Id).Should().BeEmpty();

        await handler!(MakeArgs("profiles/shared", """{"value": 2}"""));
        chart.GetPoints(series.Id).Should().BeEmpty();

        session.SelectedConnection = profileB;
        await handler!(MakeArgs("profiles/shared", """{"value": 3}"""));
        chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(3);

        await client.DisposeAsync();
    }

    [Test]
    public async Task CapturedMessageEviction_DoesNotLoseSnapshotOrLivePoints()
    {
        _performance.MaxStoredMessages = 1;
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/evicted-capture", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/evicted-capture", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/evicted-capture", """{"value": 2}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(1, 2);
    }

    [Test]
    public async Task EvictedCapturedMessageThenTopicClear_DoesNotPublishSnapshot()
    {
        _performance.MaxStoredMessages = 1;
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/evicted-then-clear", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/evicted-then-clear", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/evicted-then-clear", """{"value": 2}""");
        await _store.ClearMessagesForTopicsAsync(["limits/evicted-then-clear"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();

        await FireAsync("limits/evicted-then-clear", """{"value": 3}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3);
    }

    [Test]
    public async Task PendingLivePoints_AreBoundedByTheChartPointLimit()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/pending-first", """{"value": 1}""");
        var first = new ChartSeries { Topic = "limits/pending-first", JsonPath = "value" };
        var second = new ChartSeries { Topic = "limits/pending-second", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [first] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 2, Series = [second] });
        for (var i = 1; i <= 10; i++)
            await FireAsync("limits/pending-second", $$"""{"value": {{i}}}""");

        _chart.PendingPointCount(second.Id).Should().Be(2);

        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(second.Id).Select(point => point.Value).Should().Equal(9, 10);
    }

    [Test]
    public async Task ParkedReplay_DoesNotDedupeLiveEligibleSparkplugAliasWithoutProvenance()
    {
        var client = Substitute.For<IMqttManagedClient>();
        var snapshot = new MqttSubscriptionSnapshot(1, 1, ["spBv1.0/#"]);
        client.ConnectionEpoch.Returns(1);
        client.InboundConnectionEpoch.Returns(1);
        client.LiveSubscriptionSnapshot.Returns(snapshot);
        client.InboundSubscriptionSnapshot.Returns(snapshot);
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
        var performance = new PerformanceSettings();
        var performanceSettings = Substitute.For<IPerformanceSettings>();
        performanceSettings.Performance.Returns(performance);
        var sparkplugSettings = Substitute.For<ISparkplugSettings>();
        sparkplugSettings.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var pipeline = TestPipelineHelper.BuildBuiltInPipeline();
        var metadata = new SparkplugMetricMetadataStore();
        var topology = new SparkplugTopologyService(metricMetadataStore: metadata);
        using var store = new MessageStoreManager(client, Substitute.For<ILogger<MessageStoreManager>>(),
            performanceSettings, Substitute.For<IUxMetricsService>(), pipeline, sparkplugSettings, topology,
            metricMetadataStore: metadata);
        await store.Start();
        var charts = new ChartSettings(new InMemorySettingsDocument());
        var extractor = new GateExtractor();
        using var chart = new ChartDataService(client, extractor, new ChartFieldRegistry(), charts,
            pipeline, sparkplugSettings, topology, replaySource: store);
        var connectionId = Guid.NewGuid();
        chart.SetConnection(connectionId);
        await chart.StartAsync();
        const string groupId = "g";
        const string nodeId = "n";
        const ulong alias = 42;
        var birthTopic = $"spBv1.0/{groupId}/NBIRTH/{nodeId}";
        var dataTopic = $"spBv1.0/{groupId}/NDATA/{nodeId}";
        await handler!(SparkArgs(SparkMessage(birthTopic, 1,
            new Payload.Types.Metric { Name = "bdSeq", Datatype = 5, IntValue = 1 },
            SparkNamedInt("Setpoint", alias, datatype: 1, rawValue: 1))));
        var parkedSeries = new ChartSeries { Topic = birthTopic, JsonPath = "metrics.Setpoint" };
        var liveSeries = new ChartSeries { Topic = dataTopic, JsonPath = "metrics.Setpoint" };

        extractor.BlockNext();
        await charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [parkedSeries] });
        (await extractor.WaitEnteredAsync()).Should().BeTrue();

        await charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [liveSeries] });
        await handler!(SparkArgs(SparkMessage(dataTopic, 99, SparkAliasInt(alias, 254))));
        extractor.Release();
        await chart.WaitForReplayAsync();

        chart.GetPoints(liveSeries.Id).Should().ContainSingle().Which.Value.Should().Be(-2);
    }

    [Test]
    public async Task ExtractionFailure_EndsPendingReplayAndAllowsLaterLivePoints()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/extraction-failure", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/extraction-failure", JsonPath = "value" };

        _extractor.ThrowNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        await _chart.WaitForReplayAsync();

        await FireAsync("limits/extraction-failure", """{"value": 2}""");

        _chart.GetPoints(series.Id).Should().ContainSingle().Which.Value.Should().Be(2);
    }

    [Test]
    public async Task ScopedClearOfCapturedTopicDuringReplay_DiscardsSnapshot()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/scoped-clear", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/scoped-clear", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _store.ClearMessagesForTopicsAsync(["limits/scoped-clear"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();
    }

    [Test]
    public async Task PendingLivePointBeforeScopedClearDuringReplay_IsNotResurrected()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/pending-clear", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/pending-clear", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/pending-clear", """{"value": 2}""");
        await _store.ClearMessagesForTopicsAsync(["limits/pending-clear"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();
        _chart.PendingPointCount(series.Id).Should().Be(0);

        await FireAsync("limits/pending-clear", """{"value": 3}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3);
    }

    [Test]
    public async Task ScopedClearOfAnotherCapturedTopic_KeepsPendingLivePointOnUnaffectedTopic()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/cleared-captured", """{"value": 1}""");
        await FireAsync("limits/kept-captured", """{"value": 10}""");
        var cleared = new ChartSeries { Topic = "limits/cleared-captured", JsonPath = "value" };
        var kept = new ChartSeries { Topic = "limits/kept-captured", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [cleared, kept] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/kept-captured", """{"value": 11}""");
        await _store.ClearMessagesForTopicsAsync(["limits/cleared-captured"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(cleared.Id).Should().BeEmpty();
        _chart.GetPoints(kept.Id).Select(point => point.Value).Should().Equal(11);

        await FireAsync("limits/kept-captured", """{"value": 12}""");
        _chart.GetPoints(kept.Id).Select(point => point.Value).Should().Equal(11, 12);
    }

    [Test]
    public async Task RateLimitedPendingLivePointBeforeScopedClearDuringReplay_IsNotResurrected()
    {
        var client = Substitute.For<IMqttManagedClient>();
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());
        var performance = new PerformanceSettings { MaxMessagesPerSecond = 1 };
        var performanceSettings = Substitute.For<IPerformanceSettings>();
        performanceSettings.Performance.Returns(performance);
        var sparkplugSettings = Substitute.For<ISparkplugSettings>();
        sparkplugSettings.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        var pipeline = TestPipelineHelper.BuildBuiltInPipeline();
        using var store = new MessageStoreManager(client, Substitute.For<ILogger<MessageStoreManager>>(),
            performanceSettings, Substitute.For<IUxMetricsService>(), pipeline, sparkplugSettings);
        await store.Start();
        var charts = new ChartSettings(new InMemorySettingsDocument());
        var extractor = new GateExtractor();
        var connectionId = Guid.NewGuid();
        var series = new ChartSeries { Topic = "limits/rate-clear", JsonPath = "value" };
        using var chart = new ChartDataService(client, extractor, new ChartFieldRegistry(), charts,
            pipeline, sparkplugSettings, replaySource: store);
        chart.SetConnection(connectionId);
        await chart.StartAsync();
        await handler!(MakeArgs("limits/rate-clear", """{"value": 1}"""));

        extractor.BlockNext();
        await charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await extractor.WaitEnteredAsync()).Should().BeTrue();

        await handler!(MakeArgs("limits/rate-clear", """{"value": 2}"""));
        await store.ClearMessagesForTopicsAsync(["limits/rate-clear"]);
        extractor.Release();
        await chart.WaitForReplayAsync();

        chart.GetPoints(series.Id).Should().BeEmpty();
        await client.DisposeAsync();
    }

    [Test]
    public async Task PendingLivePointBetweenUnrelatedClearAndTopicClear_IsNotResurrected()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/cutoff", """{"value": 1}""");
        await FireAsync("limits/unrelated-first", """{"value": 10}""");
        await FireAsync("limits/unrelated-second", """{"value": 20}""");
        var series = new ChartSeries { Topic = "limits/cutoff", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await _store.ClearMessagesForTopicsAsync(["limits/unrelated-first"]);
        await FireAsync("limits/cutoff", """{"value": 2}""");
        await _store.ClearMessagesForTopicsAsync(["limits/cutoff"]);
        await FireAsync("limits/cutoff", """{"value": 3}""");
        await _store.ClearMessagesForTopicsAsync(["limits/unrelated-second"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3);

        await FireAsync("limits/cutoff", """{"value": 4}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3, 4);
    }

    [Test]
    public async Task PendingLivePointOnTopicMissingFromCapture_IsNotReintroducedByClear()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/captured-other", """{"value": 10}""");
        var absent = new ChartSeries { Topic = "limits/absent-capture", JsonPath = "value" };
        var captured = new ChartSeries { Topic = "limits/captured-other", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [absent, captured] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/absent-capture", """{"value": 2}""");
        await _store.ClearMessagesForTopicsAsync(["limits/absent-capture"]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(absent.Id).Should().BeEmpty();
        _chart.GetPoints(captured.Id).Select(point => point.Value).Should().Equal(10);

        await FireAsync("limits/absent-capture", """{"value": 3}""");
        _chart.GetPoints(absent.Id).Select(point => point.Value).Should().Equal(3);
    }

    [Test]
    public async Task PendingLivePointsBeforeFullClearDuringReplay_AreNotResurrected()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/full-clear", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/full-clear", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/full-clear", """{"value": 2}""");
        await _store.ClearAllMessages();
        await FireAsync("limits/full-clear", """{"value": 3}""");
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3);

        await FireAsync("limits/full-clear", """{"value": 4}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3, 4);
    }

    [Test]
    public async Task BranchClearDuringReplay_CutsPendingLivePointOnCoveredTopic()
    {
        var connectionId = Guid.NewGuid();
        _chart.SetConnection(connectionId);
        await FireAsync("limits/branch/topic", """{"value": 1}""");
        var series = new ChartSeries { Topic = "limits/branch/topic", JsonPath = "value" };

        _extractor.BlockNext();
        await _charts.AddChartAsync(connectionId,
            new ChartConfiguration { MaxPoints = 100, Series = [series] });
        (await _extractor.WaitEnteredAsync()).Should().BeTrue();

        await FireAsync("limits/branch/topic", """{"value": 2}""");
        await _store.ClearMessagesForBranchesAsync(
            [new TopicBranchTarget(TopicBranchKind.Raw, "limits/branch")]);
        _extractor.Release();
        await _chart.WaitForReplayAsync();

        _chart.GetPoints(series.Id).Should().BeEmpty();

        await FireAsync("limits/branch/topic", """{"value": 3}""");
        _chart.GetPoints(series.Id).Select(point => point.Value).Should().Equal(3);
    }

    private Task FireAsync(string topic, string payload) => _handler!(MakeArgs(topic, payload));

    private static MqttApplicationMessage SparkMessage(
        string topic, ulong sequence, params Payload.Types.Metric[] metrics)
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

    private static MqttApplicationMessageReceivedEventArgs SparkArgs(MqttApplicationMessage message) =>
        new("test-client", message, new MQTTnet.Packets.MqttPublishPacket { Topic = message.Topic }, null);

    private static Payload.Types.Metric SparkNamedInt(
        string name, ulong alias, uint datatype, uint rawValue) =>
        new() { Name = name, Alias = alias, Datatype = datatype, IntValue = rawValue };

    private static Payload.Types.Metric SparkAliasInt(ulong alias, uint rawValue) =>
        new() { Alias = alias, IntValue = rawValue };

    private static string PayloadOfLength(int value, int length)
    {
        var prefix = "{\"value\": " + value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                     + ", \"pad\": \"";
        const string suffix = "\"}";
        return prefix + new string('x', length - prefix.Length - suffix.Length) + suffix;
    }

    private static MqttApplicationMessageReceivedEventArgs MakeArgs(string topic, string payload)
    {
        var appMsg = new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(payload).Build();
        var packet = new MQTTnet.Packets.MqttPublishPacket { Topic = topic };
        return new MqttApplicationMessageReceivedEventArgs("test-client", appMsg, packet, null);
    }

    private sealed class GateExtractor : IJsonFieldExtractor
    {
        private readonly JsonFieldExtractor _inner = new();
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();
        private int _blockNext;
        private int _throwNext;

        public void BlockNext() => Interlocked.Exchange(ref _blockNext, 1);

        public void ThrowNext() => Interlocked.Exchange(ref _throwNext, 1);

        public Task<bool> WaitEnteredAsync() =>
            Task.Run(() => _entered.Wait(TimeSpan.FromSeconds(10)));

        public void Release() => _release.Set();

        public IReadOnlyDictionary<string, ExtractedField> Extract(string jsonPayload) =>
            Extract(jsonPayload, null, null);

        public IReadOnlyDictionary<string, ExtractedField> Extract(
            string jsonPayload, IReadOnlyDictionary<ulong, string>? aliasNames) =>
            Extract(jsonPayload, aliasNames, null);

        public IReadOnlyDictionary<string, ExtractedField> Extract(
            string jsonPayload,
            IReadOnlyDictionary<ulong, string>? aliasNames,
            ISparkplugMetricTypeResolver? sparkplugTypes)
        {
            if (Interlocked.Exchange(ref _throwNext, 0) == 1)
                throw new InvalidOperationException("extraction failed");

            if (Interlocked.Exchange(ref _blockNext, 0) == 1)
            {
                _entered.Set();
                _release.Wait(TimeSpan.FromSeconds(10));
            }

            return _inner.Extract(jsonPayload, aliasNames, sparkplugTypes);
        }
    }

    internal sealed class InMemorySettingsDocument : ISettingsDocument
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
