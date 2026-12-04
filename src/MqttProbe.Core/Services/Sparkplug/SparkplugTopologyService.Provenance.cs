using MqttProbe.Core.Models.Sparkplug;

namespace MqttProbe.Core.Services.Sparkplug;

public sealed partial class SparkplugTopologyService
{
    public SparkplugMetricScopeSnapshot? TryGetTrustedMetricScope(
        string topic,
        ulong? payloadSequence,
        long? connectionEpoch,
        IReadOnlyCollection<ulong> aliases,
        IReadOnlyCollection<string> names)
    {
        if (!TryParseTopic(topic, out var groupId, out var verb, out var nodeId, out var deviceId)
            || verb is not ("NBIRTH" or "NDATA" or "DBIRTH" or "DDATA"))
            return null;

        if (!_groups.TryGetValue(groupId, out var group)
            || !group.Nodes.TryGetValue(nodeId, out var node))
            return null;

        lock (node.SyncRoot)
        {
            // Fail closed: observed birth, known-complete lifecycle coverage in this epoch, and
            // an in-order sequence. The complete flag is cleared on any connection/revision
            // discontinuity, so a tracker cannot resume trust before a new accepted birth.
            if (node.Status != SpbNodeStatus.Online
                || node.LastBirthAt is null
                || !node.SequenceObservationComplete
                || node.Sequence.State != SpbSequenceState.InOrder)
                return null;

            if (connectionEpoch != node.SequenceConnectionEpoch)
                return null;

            if (verb is "NDATA" or "DDATA" && payloadSequence is null)
                return null;

            if (payloadSequence is { } sequence && node.Sequence.ReceivedSequence != sequence)
                return null;

            if (deviceId is null)
                return _metricMetadata.Snapshot(groupId, nodeId, null, aliases, names);

            if (!node.Devices.TryGetValue(deviceId, out var device))
                return null;

            lock (device.SyncRoot)
            {
                if (device.Status != SpbNodeStatus.Online
                    || device.LastBirthAt is null
                    || device.BirthNodeEpisodeId != node.BirthEpisodeId)
                    return null;

                return _metricMetadata.Snapshot(groupId, nodeId, deviceId, aliases, names);
            }
        }
    }
}
