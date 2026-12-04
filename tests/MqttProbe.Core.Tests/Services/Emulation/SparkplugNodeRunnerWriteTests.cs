using Microsoft.Extensions.Logging;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Emulation;
using MqttProbe.Core.Services.Security;
using MqttProbe.Core.Services.Sparkplug;
using SparkplugNet.Core.Enumerations;
using SparkplugNet.VersionB.Data;

namespace MqttProbe.Core.Tests.Services.Emulation;

[TestFixture]
public class SparkplugNodeRunnerWriteTests
{
    private const string DeviceId = "Device-1";
    private const long LargeCount = 9_007_199_254_740_993;

    private ISparkplugNodeFactory _factory = null!;
    private ISparkplugNode _node = null!;
    private Func<string, IReadOnlyList<Metric>>? _birthCallback;
    private IReadOnlyList<Metric>? _published;

    [SetUp]
    public void Setup()
    {
        _birthCallback = null;
        _published = null;
        _node = Substitute.For<ISparkplugNode, IDisposable>();
        _node.IsConnected.Returns(true);
        _node.When(n => n.PublishDeviceMetrics(Arg.Any<string>(), Arg.Any<IReadOnlyList<Metric>>()))
            .Do(ci => _published = ci.Arg<IReadOnlyList<Metric>>());

        _factory = Substitute.For<ISparkplugNodeFactory>();
        _factory.Create(Arg.Any<IReadOnlyList<Metric>>(), Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<CancellationToken>())
            .Returns(_node);
        _factory.Create(
                Arg.Any<IReadOnlyList<Metric>>(),
                Arg.Any<SparkplugSpecificationVersion>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Func<string, IReadOnlyList<Metric>>>(),
                Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                _birthCallback = ci.Arg<Func<string, IReadOnlyList<Metric>>>();
                return _node;
            });
    }

    private SparkplugNodeRunner Runner(bool useAliases = false)
    {
        var config = new EmulatorNodeConfig { NodeId = "Press-01", GroupId = "Plant", UseMetricAliases = useAliases };
        config.Devices.Add(new EmulatorDeviceConfig
        {
            DeviceId = DeviceId,
            Metrics =
            [
                new EmulatorMetricConfig { Name = "Temp", Waveform = WaveformKind.Constant, ConstantValue = 5 },
                new EmulatorMetricConfig
                {
                    Name = "Count",
                    ValueType = MetricValueType.Int64,
                    Waveform = WaveformKind.Constant,
                    ConstantValue = 1
                },
                new EmulatorMetricConfig
                {
                    Name = "On",
                    ValueType = MetricValueType.Boolean,
                    Waveform = WaveformKind.FixedBoolean
                }
            ]
        });
        var connection = new Connection { Name = "Test", Host = "broker.local", Port = 1883, ClientId = "primary" };
        return new SparkplugNodeRunner(
            config, _factory, connection, [],
            Substitute.For<ICertificateAssetStore>(), Substitute.For<ICertificateSessionQuarantine>(),
            Substitute.For<ILogger>());
    }

    private void Write(string deviceId, params Metric[] metrics) =>
        _node.DeviceMetricsWritten += Raise.Event<Func<string, IReadOnlyList<Metric>, Task>>(deviceId, metrics);

    private async Task<object?[]> TickAsync(SparkplugNodeRunner runner, double tSeconds)
    {
        await runner.PublishTickAsync(tSeconds, []);
        return [.. _published!.Select(metric => metric.Value)];
    }

    [Test]
    public async Task Write_ReplacesTheGeneratedValueOnEveryLaterTick()
    {
        var runner = Runner();
        await runner.StartAsync();

        Write(
            DeviceId,
            new Metric("Temp", DataType.Double, 12.5),
            new Metric("Count", DataType.Int64, LargeCount),
            new Metric("On", DataType.Boolean, true));

        (await TickAsync(runner, 1)).Should().Equal(12.5, LargeCount, true);
        (await TickAsync(runner, 2)).Should().Equal(12.5, LargeCount, true);
    }

    [Test]
    public async Task Write_LeavesOtherMetricsGenerating()
    {
        var runner = Runner();
        await runner.StartAsync();

        Write(DeviceId, new Metric("Count", DataType.Int64, 7L));

        (await TickAsync(runner, 1)).Should().Equal(5.0, 7L, false);
    }

    [Test]
    public async Task Write_WithAliases_IsPublishedAliasOnlyAndInTheDeviceBirth()
    {
        var runner = Runner(useAliases: true);
        await runner.StartAsync();

        Write(DeviceId, new Metric("Temp", DataType.Double, 12.5));
        await runner.PublishTickAsync(1, []);

        _published![0].Name.Should().BeNull();
        _published[0].Alias.Should().Be(1);
        _published[0].Value.Should().Be(12.5);
        var birth = _birthCallback!(DeviceId);
        birth[0].Name.Should().Be("Temp");
        birth[0].Value.Should().Be(12.5);
    }

    [Test]
    public async Task Write_ToUnknownDeviceOrMetricOrWithWrongDatatype_IsIgnored()
    {
        var runner = Runner();
        await runner.StartAsync();

        Write("Other-Device", new Metric("Temp", DataType.Double, 12.5));
        Write(
            DeviceId,
            new Metric("Ghost", DataType.Double, 12.5),
            new Metric("temp", DataType.Double, 12.5),
            new Metric("Temp", DataType.Int64, 12L),
            new Metric("Count", DataType.Double, 7.0),
            new Metric("On", DataType.Int64, 1L));

        (await TickAsync(runner, 1)).Should().Equal(5.0, 1L, false);
    }

    [Test]
    public async Task Stop_DropsWrittenValues()
    {
        var runner = Runner();
        await runner.StartAsync();
        Write(DeviceId, new Metric("Temp", DataType.Double, 12.5));
        (await TickAsync(runner, 1)).Should().Equal(12.5, 1L, false);

        await runner.StopAsync();
        await runner.StartAsync();

        (await TickAsync(runner, 1)).Should().Equal(5.0, 1L, false);
    }
}
