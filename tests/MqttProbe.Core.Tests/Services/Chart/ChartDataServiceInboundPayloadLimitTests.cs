using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Services.Chart;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.Core.Services.Plugins.BuiltIn;
using MqttProbe.Core.Services.Plugins.Pipeline;
using MqttProbe.Core.Services.Plugins.Registry;
using MqttProbe.PluginContracts;

namespace MqttProbe.Core.Tests.Services.Chart;

[TestFixture]
public class ChartDataServiceInboundPayloadLimitTests
{
    [Test]
    public async Task MessageHandler_PayloadAtConfiguredLimit_DecodesAndCharts_PayloadOneByteOver_NeverReachesDecoder()
    {
        var config = new AppConfiguration();
        config.Performance.MaxInboundPayloadBytes = 7;
        var performance = Substitute.For<IPerformanceSettings>();
        performance.Performance.Returns(config.Performance);

        var decoder = new CountingDecoder();
        var pipeline = BuildPipelineWithCountingDecoder(decoder);

        var seriesId = Guid.NewGuid();
        var settings = Substitute.For<IChartSettings>();
        settings.GetCharts(Arg.Any<Guid>()).Returns(
        [
            new ChartConfiguration
            {
                MaxPoints = 100,
                Series = [new ChartSeries { Id = seriesId, Topic = "limit/test", JsonPath = "v" }]
            }
        ]);

        var client = Substitute.For<IMqttManagedClient>();
        Func<MqttApplicationMessageReceivedEventArgs, Task>? handler = null;
        client.When(x => x.ApplicationMessageReceivedAsync += Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => handler = x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

        using var service = new ChartDataService(client, new JsonFieldExtractor(), new ChartFieldRegistry(),
            settings, pipeline, Substitute.For<ISparkplugSettings>(), performanceSettings: performance);
        await service.StartAsync();

        await handler!(MakeArgs("limit/test", """{"v":1}"""));
        await handler!(MakeArgs("limit/test", """{"v":1} """));

        decoder.DecodeCalls.Should().Be(1,
            "the payload one byte over the configured limit must be discarded before the plugin decoder runs");
        service.GetPoints(seriesId).Should().ContainSingle().Which.Value.Should().Be(1.0);
    }

    private static PayloadPipeline BuildPipelineWithCountingDecoder(CountingDecoder decoder)
    {
        var builder = new PluginRegistryBuilder();
        BuiltInPluginRegistration.RegisterBuiltIns(builder);
        builder.RegisterPlugin("limit-probe", context =>
        {
            context.RegisterDetector(new TopicDetector("limit-probe", "limit/"));
            context.RegisterDecoder(decoder);
        });
        return new PayloadPipeline(builder.Build(), Substitute.For<ILogger<PayloadPipeline>>());
    }

    private static MqttApplicationMessageReceivedEventArgs MakeArgs(string topic, string payload)
    {
        var appMsg = new MqttApplicationMessageBuilder()
            .WithTopic(topic).WithPayload(payload).Build();
        var packet = new MQTTnet.Packets.MqttPublishPacket { Topic = topic };
        return new MqttApplicationMessageReceivedEventArgs("test-client", appMsg, packet, null);
    }

    private sealed class TopicDetector(string formatId, string topicPrefix) : IPayloadDetector
    {
        public string FormatId => formatId;
        public int Priority => 10_000;
        public string? DisplayName => formatId;

        public bool CanDetect(MqttApplicationMessageReceivedEventArgs e) =>
            e.ApplicationMessage.Topic.StartsWith(topicPrefix, StringComparison.Ordinal);
    }

    private sealed class CountingDecoder : IPayloadDecoder
    {
        public string FormatId => "limit-probe";
        public int DecodeCalls { get; private set; }

        public DecodedPayloadEnvelope Decode(MqttApplicationMessageReceivedEventArgs e)
        {
            DecodeCalls++;
            var raw = e.ApplicationMessage.GetPayloadSegment().ToArray();
            return DecodedPayloadEnvelope.CreateSuccess(
                FormatId, e.ApplicationMessage.Topic, raw, Encoding.UTF8.GetString(raw));
        }
    }
}
