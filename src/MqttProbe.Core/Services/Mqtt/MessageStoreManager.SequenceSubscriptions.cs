using MqttProbe.Core.Services.Plugins.Protobuf;

namespace MqttProbe.Core.Services.Mqtt;

public partial class MessageStoreManager
{
    private static bool HasCompleteSequenceSubscriptions(
        string groupId, string nodeId, MqttSubscriptionSnapshot subscriptionSnapshot)
    {
        var subscriptions = subscriptionSnapshot.ConfirmedFilters;
        if (subscriptions.Count == 0)
            return false;

        var nodeVerbs = new[] { "NBIRTH", "NDATA" };
        var deviceVerbs = new[] { "DBIRTH", "DDATA", "DDEATH" };
        return nodeVerbs.All(verb => subscriptions.Any(subscription =>
                   MqttTopicMatcher.Matches($"spBv1.0/{groupId}/{verb}/{nodeId}", subscription)))
               && deviceVerbs.All(verb => subscriptions.Any(subscription =>
                   CoversArbitraryDevice(subscription, groupId, verb, nodeId)));
    }

    private static bool CoversArbitraryDevice(string filter, string groupId, string verb, string nodeId)
    {
        var segments = filter.Split('/');
        var deviceWildcard = segments.Length > 4 && segments[4] == "+";
        var broadTerminalWildcard = segments[^1] == "#"
                                    && Array.IndexOf(segments, "#") <= 4;
        return (deviceWildcard || broadTerminalWildcard)
               && MqttTopicMatcher.Matches($"spBv1.0/{groupId}/{verb}/{nodeId}/__sequence_probe__", filter);
    }
}
