using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.BuiltIn;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Plugins.Registry;
using MqttProbe.Core.Services.Sparkplug;
using MqttProbe.PluginContracts;
using MqttProbe.TestInfrastructure;
using MqttProbe.Tests.Utilities;

namespace MqttProbe.Core.Tests.Services.Mqtt;

public partial class MessageStoreManagerMessageHandlerTests
{
    [Test]
    public async Task MessageHandler_PayloadAtConfiguredLimit_Stored_OneByteOver_DroppedAndCountedSeparately()
    {
        var performance = BuildPerformanceSettings(p => p.MaxInboundPayloadBytes = 8);
        var metrics = new UxMetricsService(Substitute.For<ILogger<UxMetricsService>>(),
            performance, Substitute.For<IAppHealthMetricsCollector>());
        var plugin = new RecordingPayloadPlugin();
        var built = await BuildManagerAsync(performance, metrics, BuildRecordingPipeline(plugin));
        using var manager = built.Manager;
        var resolvedTopics = new List<string>();
        manager.MessageResolved += occurrence =>
        {
            resolvedTopics.Add(occurrence.Args.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };

        await built.Handler(MakeArgs("limit/at", "12345678"));
        await built.Handler(MakeArgs("limit/over", "123456789"));

        plugin.DetectedTopics.Should().Equal(new[] { "limit/at" });
        plugin.DecodedMessages.Should().Equal(new[] { ("limit/at", "12345678") },
            "only the at-limit payload may reach the plugin decoder");
        resolvedTopics.Should().ContainSingle().Which.Should().Be("limit/at");

        var stored = await MessageStoreReads.ReadMessagesAsync(manager, "limit/at", 10);
        stored.Should().ContainSingle("the payload at the configured limit is allowed");
        stored.Single().Payload.Should().Be("12345678");
        (await MessageStoreReads.ReadMessagesAsync(manager, "limit/over", 10))
            .Should().BeEmpty("the payload one byte over the limit is dropped before decode");

        var snapshot = metrics.GetSnapshot();
        snapshot.MessagesOversizedDropped.Should().Be(1);
        snapshot.MessagesProcessed.Should().Be(1, "the oversized payload must not reach the decoder");
        snapshot.MessagesDropped.Should().Be(0, "oversized drops are counted separately from the rate limiter");
    }

    [Test]
    public async Task OversizedDrop_DoesNotConsumeInboundRateBudget()
    {
        var performance = BuildPerformanceSettings(p =>
        {
            p.MaxInboundPayloadBytes = 8;
            p.MaxMessagesPerSecond = 1;
        });
        var metrics = new UxMetricsService(Substitute.For<ILogger<UxMetricsService>>(),
            performance, Substitute.For<IAppHealthMetricsCollector>());
        var built = await BuildManagerAsync(performance, metrics);
        using var manager = built.Manager;

        await built.Handler(MakeArgs("rate/oversized", "123456789"));
        await built.Handler(MakeArgs("rate/normal", "ok"));

        (await MessageStoreReads.ReadMessagesAsync(manager, "rate/normal", 10))
            .Should().ContainSingle("the guard runs before the rate limiter, so it must not spend the permit");
        metrics.GetSnapshot().MessagesDropped.Should().Be(0);
    }

    [Test]
    public async Task OversizedMessage_OnExcludedTopic_CountsAsExcluded()
    {
        using var excludes = BuildTopicExcludes();
        (await excludes.Add("excluded/#")).IsValid.Should().BeTrue();

        var performance = BuildPerformanceSettings(p => p.MaxInboundPayloadBytes = 8);
        var metrics = new UxMetricsService(Substitute.For<ILogger<UxMetricsService>>(),
            performance, Substitute.For<IAppHealthMetricsCollector>());
        var built = await BuildManagerAsync(performance, metrics, topicExcludeService: excludes);
        using var manager = built.Manager;

        await built.Handler(MakeArgs("excluded/topic", "123456789"));

        var snapshot = metrics.GetSnapshot();
        snapshot.MessagesExcluded.Should().Be(1);
        snapshot.MessagesOversizedDropped.Should().Be(0,
            "topic excludes run before the payload guard");
    }

    [Test]
    public async Task OversizedDrop_ReleasesTopicExclusionGate()
    {
        using var excludes = BuildTopicExcludes();

        var built = await BuildManagerAsync(BuildPerformanceSettings(p => p.MaxInboundPayloadBytes = 8),
            Substitute.For<IUxMetricsService>(), topicExcludeService: excludes);
        using var manager = built.Manager;

        await built.Handler(MakeArgs("late/gate", "123456789"));

        var added = await excludes.Add("late/#").WaitAsync(TimeSpan.FromSeconds(10));

        added.IsValid.Should().BeTrue("an oversized drop must dispose the exclusion gate, not park the purge");
    }

    [Test]
    public async Task OversizedMessage_OnSparkplugTopic_MarksSequenceObservationIncomplete()
    {
        var topology = new SparkplugTopologyService();
        var built = await BuildManagerAsync(BuildPerformanceSettings(p => p.MaxInboundPayloadBytes = 64),
            Substitute.For<IUxMetricsService>(), topology: topology);
        using var manager = built.Manager;

        await built.Handler(MakeBinaryArgs("spBv1.0/g/NBIRTH/n1", SparkplugPayload()));
        var node = topology.Groups["g"].Nodes["n1"];
        node.SequenceObservationComplete = true;

        await built.Handler(MakeBinaryArgs("spBv1.0/g/NDATA/n1", new byte[65]));

        node.SequenceObservationComplete.Should().BeFalse(
            "an oversized drop leaves sequence observation incomplete, like other dropped messages");
    }

    private static IPerformanceSettings BuildPerformanceSettings(Action<PerformanceSettings> configure)
    {
        var settings = new AppConfiguration().Performance;
        configure(settings);
        var performance = Substitute.For<IPerformanceSettings>();
        performance.Performance.Returns(settings);
        return performance;
    }

    private static TopicExcludeService BuildTopicExcludes()
    {
        var session = new SessionState { SelectedConnection = new Connection() };
        return new TopicExcludeService(
            Substitute.For<ILogger<TopicExcludeService>>(),
            Substitute.For<IConnectionSettings>(), session);
    }

    private static async Task<(MessageStoreManager Manager, Func<MqttApplicationMessageReceivedEventArgs, Task> Handler)>
        BuildManagerAsync(
            IPerformanceSettings performance,
            IUxMetricsService metrics,
            PayloadPipeline? pipeline = null,
            ISparkplugTopologyService? topology = null,
            ITopicExcludeService? topicExcludeService = null)
    {
        var client = Substitute.For<IMqttManagedClient>();
        SetCompleteSubscriptionContext(client);
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

        var sparkplug = Substitute.For<ISparkplugSettings>();
        sparkplug.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });

        var manager = new MessageStoreManager(client, Substitute.For<ILogger<MessageStoreManager>>(),
            performance, metrics, pipeline ?? TestPipelineHelper.BuildBuiltInPipeline(), sparkplug,
            topology, topicExcludeService: topicExcludeService);
        await manager.Start();
        return (manager, handler!);
    }

    private static PayloadPipeline BuildRecordingPipeline(RecordingPayloadPlugin plugin)
    {
        var builder = new PluginRegistryBuilder();
        BuiltInPluginRegistration.RegisterBuiltIns(builder);
        builder.RegisterPlugin("recording-plugin", context =>
        {
            context.RegisterDetector(plugin);
            context.RegisterDecoder(plugin);
        });
        return new PayloadPipeline(builder.Build(), Substitute.For<ILogger<PayloadPipeline>>());
    }

    private sealed class RecordingPayloadPlugin : IPayloadDetector, IPayloadDecoder
    {
        public string FormatId => "recording";
        public int Priority => int.MaxValue;
        public string? DisplayName => "Recording";

        public List<string> DetectedTopics { get; } = [];
        public List<(string Topic, string Payload)> DecodedMessages { get; } = [];

        public bool CanDetect(MqttApplicationMessageReceivedEventArgs e)
        {
            var topic = e.ApplicationMessage.Topic;
            if (!topic.StartsWith("limit/", StringComparison.Ordinal))
                return false;

            DetectedTopics.Add(topic);
            return true;
        }

        public DecodedPayloadEnvelope Decode(MqttApplicationMessageReceivedEventArgs e)
        {
            var segment = e.ApplicationMessage.GetPayloadSegment();
            var raw = segment.Array is null ? [] : segment.ToArray();
            var text = Encoding.UTF8.GetString(raw);
            DecodedMessages.Add((e.ApplicationMessage.Topic, text));
            return DecodedPayloadEnvelope.CreateSuccess(FormatId, e.ApplicationMessage.Topic, raw, text);
        }
    }
}
