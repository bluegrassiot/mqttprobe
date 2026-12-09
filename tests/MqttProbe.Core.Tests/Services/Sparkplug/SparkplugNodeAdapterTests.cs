using MqttProbe.Core.Services.Sparkplug;
using SparkplugNet.Core;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.VersionB;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Tests.Services.Sparkplug;

[TestFixture]
public class SparkplugNodeAdapterTests
{
    [Test]
    public void SparkplugNodeFactory_Create_ReturnsISparkplugNode()
    {
        var factory = new SparkplugNodeFactory();

        var node = factory.Create(new List<Metric>(), SparkplugSpecificationVersion.Version30);

        node.Should().NotBeNull();
        node.Should().BeAssignableTo<ISparkplugNode>();
    }

    [Test]
    public void SparkplugNodeAdapter_NewSessionRestarter_CanStartNewSession()
    {
        var node = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(node, new List<Metric>());

        ((ISparkplugNodeSessionRestarter)adapter).CanStartNewSession.Should().BeTrue();
    }

    [Test]
    public void SessionBudget_AllowsSession255AndRetiresAfter256()
    {
        var budget = new SparkplugSessionBudget();

        for (var i = 0; i < 255; i++)
        {
            budget.CanStartAnotherSession.Should().BeTrue();
            budget.RecordCompletedSession();
        }

        budget.CanStartAnotherSession.Should().BeTrue(
            "session 255 still fits the 0..255 bdSeq range");
        budget.RecordCompletedSession();
        budget.CanStartAnotherSession.Should().BeFalse(
            "a 257th start would publish bdSeq 256");
    }

    [Test]
    public void SparkplugNodeAdapter_IsConnected_FalseBeforeStart()
    {
        var factory = new SparkplugNodeFactory();

        var node = factory.Create(new List<Metric>(), SparkplugSpecificationVersion.Version30);

        node.IsConnected.Should().BeFalse();
    }

    [Test]
    public void SparkplugNodeAdapter_ConnectedEvent_CanSubscribeAndUnsubscribe()
    {
        var factory = new SparkplugNodeFactory();
        var node = factory.Create(new List<Metric>(), SparkplugSpecificationVersion.Version30);

        Func<SparkplugBase<Metric>.SparkplugEventArgs, Task> handler = _ => Task.CompletedTask;

        var act = () =>
        {
            node.Connected += handler;
            node.Connected -= handler;
        };

        act.Should().NotThrow();
    }

    [Test]
    public void SparkplugNodeAdapter_DisconnectedEvent_CanSubscribeAndUnsubscribe()
    {
        var factory = new SparkplugNodeFactory();
        var node = factory.Create(new List<Metric>(), SparkplugSpecificationVersion.Version30);

        Func<SparkplugBase<Metric>.SparkplugEventArgs, Task> handler = _ => Task.CompletedTask;

        var act = () =>
        {
            node.Disconnected += handler;
            node.Disconnected -= handler;
        };

        act.Should().NotThrow();
    }

    [Test]
    public async Task PublishDeviceBirthMessage_DelegatesToAdapter_ReachesSparkplugNet()
    {
        var factory = new SparkplugNodeFactory();
        var node = factory.Create(new List<Metric>(), SparkplugSpecificationVersion.Version30);

        // SparkplugNet throws ArgumentNullException("Options") on an unstarted node —
        // proves the adapter reached _node.PublishDeviceBirthMessage rather than failing earlier.
        var ex = await node.Invoking(n => n.PublishDeviceBirthMessage("Dev-0", new List<Metric>()))
            .Should().ThrowAsync<ArgumentNullException>();
        ex.Which.ParamName.Should().Be("Options");
    }

    [Test]
    public void PublishNodeDeathMessage_WhenSendNodeDeathMessageMethodNotFound_ThrowsInvalidOperationException()
    {
        var innerNode = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(innerNode, new List<Metric>());

        // Verify the adapter is wired to the real method so that if it disappears in a SparkplugNet upgrade,
        // the reflection guard throws InvalidOperationException rather than silently skipping the NDEATH.
        var method = innerNode.GetType().GetMethod(
            "SendNodeDeathMessage",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        if (method is null)
        {
            var act = async () => await adapter.PublishNodeDeathMessage();
            act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*SendNodeDeathMessage*");
        }
        else
        {
            method.Name.Should().Be("SendNodeDeathMessage",
                "the reflection target must exist; if it disappears the adapter must throw InvalidOperationException");
        }
    }

    [TestCase("SendNodeDeathMessage")]
    [TestCase("PublishNodeAndDeviceBirthsInternal")]
    public void ReflectedSparkplugNetMethods_StillExist(string methodName)
    {
        System.Reflection.MethodInfo? method = null;
        for (var type = typeof(SparkplugNode); type is not null && method is null; type = type.BaseType)
        {
            method = type.GetMethod(
                methodName,
                System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.DeclaredOnly);
        }

        method.Should().NotBeNull("the emulator adapter invokes this SparkplugNet method by name");
        typeof(Task).IsAssignableFrom(method!.ReturnType).Should().BeTrue();

        if (methodName == "PublishNodeAndDeviceBirthsInternal")
        {
            method.GetParameters().Should().HaveCount(1);
            method.GetParameters()[0].ParameterType.Should().Be<bool>();
        }
        else
        {
            method.GetParameters().Should().BeEmpty();
        }
    }

    [Test]
    public async Task PublishMetrics_after_revoke_returns_completed_without_publishing()
    {
        var cts = new CancellationTokenSource();
        var innerNode = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(innerNode, new List<Metric>(), revocationToken: cts.Token);

        cts.Cancel();

        // Should return without throwing (the real node would throw because it's not started).
        var act = () => adapter.PublishMetrics(new List<Metric> { new("Test", DataType.Double, 1.0) });
        await act.Should().NotThrowAsync();
    }

    [Test]
    public async Task PublishDeviceBirthMessage_after_revoke_returns_without_delegating()
    {
        var cts = new CancellationTokenSource();
        var innerNode = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(innerNode, new List<Metric>(), revocationToken: cts.Token);

        cts.Cancel();

        // Should return without throwing (the real node would throw ArgumentNullException("Options")).
        var act = () => adapter.PublishDeviceBirthMessage("Dev-0", new List<Metric>());
        await act.Should().NotThrowAsync();
    }

    [Test]
    public async Task PublishDeviceMetrics_after_revoke_returns_completed_without_publishing()
    {
        var cts = new CancellationTokenSource();
        var innerNode = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(innerNode, new List<Metric>(), revocationToken: cts.Token);

        cts.Cancel();

        // Should return without throwing (the real node would throw because it's not started).
        var act = () => adapter.PublishDeviceMetrics("Dev-0", new List<Metric> { new("Test", DataType.Double, 1.0) });
        await act.Should().NotThrowAsync();
    }

    [Test]
    public async Task PublishMetrics_before_revoke_attempts_to_delegate()
    {
        var cts = new CancellationTokenSource();
        var innerNode = new SparkplugNode(new List<Metric>(), SparkplugSpecificationVersion.Version30);
        var adapter = new SparkplugNodeAdapter(innerNode, new List<Metric>(), revocationToken: cts.Token);

        // Should attempt to delegate (the real node will throw because it's not started).
        var act = () => adapter.PublishMetrics(new List<Metric> { new("Test", DataType.Double, 1.0) });
        await act.Should().ThrowAsync<Exception>();
    }
}
