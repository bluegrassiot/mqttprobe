using MqttProbe.Core.Models.Sparkplug;
using MqttProbe.PluginContracts;

namespace MqttProbe.Core.Services.Sparkplug;

public sealed partial class SparkplugTopologyService
{
    private void ApplyDeviceBirth(DeviceBirthEvent evt, SpbMetricSnapshot[] metrics)
    {
        lock (_lifecycleGate)
        {
            var node = GetOrCreateNode(evt.GroupId, evt.NodeId);
            var device = node.Devices.GetOrAdd(evt.DeviceId, id => new SpbDevice
            {
                DeviceId = id,
                NodeId = evt.NodeId,
                GroupId = evt.GroupId
            });

            lock (device.SyncRoot)
            {
                device.Status = SpbNodeStatus.Online;
                device.LastBirthAt = DateTime.UtcNow;
                device.BirthNodeEpisodeId = node.BirthEpisodeId;
                device.AliasMap.Clear();
                PopulateAliasMap(device.AliasMap, metrics);
                device.Metrics = metrics;
            }

            _metricMetadata.Record(evt.GroupId, evt.NodeId, evt.DeviceId, evt.Metrics);
        }

        TopologyChanged?.Invoke();
    }
}
