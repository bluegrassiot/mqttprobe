using System.Text.Json;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;

namespace MqttProbe.Core.Services.Emulation;

internal sealed class SparkplugRunnerCache
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, SparkplugNodeRunner> _runners = [];
    private long _invalidation;

    // A teardown reads this before its awaits and hands it back to Add, so a runner that
    // finished stopping after an invalidation is dropped instead of resurrected.
    public long Generation
    {
        get
        {
            lock (_lock)
                return _invalidation;
        }
    }

    public SparkplugNodeRunner? Take(EmulatorNodeConfig node, Connection connection)
    {
        lock (_lock)
        {
            if (!_runners.Remove(node.Id, out var runner))
                return null;

            if (runner.CanRestart
                && runner.Connection.Id == connection.Id
                && runner.Connection.Equals(connection)
                && string.Equals(JsonSerializer.Serialize(runner.Config), JsonSerializer.Serialize(node), StringComparison.Ordinal))
            {
                return runner;
            }

            runner.DiscardRestartableNode();
            return null;
        }
    }

    public void Add(SparkplugNodeRunner runner, long generation)
    {
        lock (_lock)
        {
            if (!runner.CanRestart || generation != _invalidation)
            {
                runner.DiscardRestartableNode();
                return;
            }

            if (_runners.TryGetValue(runner.NodeId, out var existing))
                existing.DiscardRestartableNode();

            _runners[runner.NodeId] = runner;
        }
    }

    public void Remove(Guid nodeId)
    {
        lock (_lock)
        {
            _invalidation++;
            if (_runners.Remove(nodeId, out var runner))
                runner.DiscardRestartableNode();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _invalidation++;
            foreach (var runner in _runners.Values)
                runner.DiscardRestartableNode();

            _runners.Clear();
        }
    }
}
