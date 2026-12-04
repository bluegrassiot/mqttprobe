using Microsoft.Extensions.Logging;
using MQTTnet;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Metrics;
using MqttProbe.Core.Services.Mqtt;
using MqttProbe.TestInfrastructure;
using MqttProbe.Tests.Utilities;

namespace MqttProbe.Core.Tests.Services.Mqtt;

[TestFixture]
public class SessionSelectionOwnershipTests
{
    private IMqttManagedClient _mockClient = null!;
    private SessionState _sessionState = null!;
    private MessageStoreManager _manager = null!;
    private Func<MqttApplicationMessageReceivedEventArgs, Task>? _capturedHandler;

    [SetUp]
    public async Task Setup()
    {
        _mockClient = Substitute.For<IMqttManagedClient>();
        _sessionState = new SessionState();
        var config = new AppConfiguration();
        var mockPerformance = Substitute.For<IPerformanceSettings>();
        mockPerformance.Performance.Returns(config.Performance);
        var mockSparkplug = Substitute.For<ISparkplugSettings>();
        mockSparkplug.Sparkplug.Returns(new SparkplugSettings { EnrichAliasNames = true });
        _manager = new MessageStoreManager(_mockClient, Substitute.For<ILogger<MessageStoreManager>>(),
            mockPerformance, Substitute.For<IUxMetricsService>(), TestPipelineHelper.BuildBuiltInPipeline(),
            mockSparkplug, sessionState: _sessionState);

        _capturedHandler = null;
        _mockClient.When(x =>
            x.ApplicationMessageReceivedAsync +=
                Arg.Any<Func<MqttApplicationMessageReceivedEventArgs, Task>>())
            .Do(x => _capturedHandler =
                x.Arg<Func<MqttApplicationMessageReceivedEventArgs, Task>>());

        await _manager.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _manager.Dispose();
        _mockClient.Dispose();
    }

    private Task Fire(string topic, string payload)
    {
        var appMsg = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .Build();
        var publishPacket = new MQTTnet.Packets.MqttPublishPacket { Topic = topic };
        return _capturedHandler!(new MqttApplicationMessageReceivedEventArgs("test-client", appMsg, publishPacket, null));
    }

    private static Connection CreateConnection() =>
        new() { Name = "Broker", Host = "broker.local", ClientId = "client" };

    [Test]
    public async Task SelectingConnectionWithIdenticalSettingsButDifferentId_OwnsSubsequentMessages()
    {
        var first = CreateConnection();
        var second = CreateConnection();
        second.Id.Should().NotBe(first.Id);
        second.Equals(first).Should().BeTrue("only the identity distinguishes these connections");

        _sessionState.SelectedConnection = first;
        _sessionState.SelectedConnection = second;

        await Fire("sensors", "42");

        var stored = await MessageStoreReads.ReadMessagesAsync(_manager, "sensors", 10);
        stored.Should().ContainSingle();
        stored[0].OwnerConnectionId.Should().Be(second.Id);
    }

    [Test]
    public async Task SelectingConnectionWithIdenticalSettingsButDifferentId_SwitchesOwnership()
    {
        var first = CreateConnection();
        var second = CreateConnection();

        _sessionState.SelectedConnection = first;
        await Fire("sensors", "from-first");

        _sessionState.SelectedConnection = second;
        await Fire("sensors", "from-second");

        var stored = await MessageStoreReads.ReadMessagesAsync(_manager, "sensors", 10);
        stored.Should().HaveCount(2);
        stored.Single(m => m.Payload == "from-first").OwnerConnectionId.Should().Be(first.Id);
        stored.Single(m => m.Payload == "from-second").OwnerConnectionId.Should().Be(second.Id);
    }
}
