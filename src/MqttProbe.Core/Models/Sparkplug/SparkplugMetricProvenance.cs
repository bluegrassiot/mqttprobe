using System.Collections.Immutable;

namespace MqttProbe.Core.Models.Sparkplug;

public sealed record SparkplugMetricAlias(string Name, uint Datatype);

public sealed record SparkplugMetricScopeSnapshot(
    string GroupId,
    string NodeId,
    string? DeviceId,
    ImmutableDictionary<ulong, SparkplugMetricAlias> Aliases,
    ImmutableDictionary<string, uint> DatatypesByName);

public sealed class SparkplugMetricProvenance
{
    private readonly ImmutableDictionary<ulong, SparkplugMetricAlias> _aliases;
    private readonly ImmutableDictionary<string, uint> _datatypesByName;

    public SparkplugMetricProvenance(
        string groupId,
        string nodeId,
        string? deviceId,
        ImmutableDictionary<ulong, SparkplugMetricAlias> aliases,
        ImmutableDictionary<string, uint> datatypesByName)
    {
        GroupId = groupId;
        NodeId = nodeId;
        DeviceId = deviceId;
        _aliases = aliases;
        _datatypesByName = datatypesByName;
        AliasNames = aliases.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.Name);
    }

    public string GroupId { get; }
    public string NodeId { get; }
    public string? DeviceId { get; }
    public IReadOnlyDictionary<ulong, string> AliasNames { get; }

    public bool MatchesScope(string groupId, string nodeId, string? deviceId) =>
        string.Equals(GroupId, groupId, StringComparison.Ordinal)
        && string.Equals(NodeId, nodeId, StringComparison.Ordinal)
        && string.Equals(DeviceId, deviceId, StringComparison.Ordinal);

    public uint? ResolveDatatype(ulong metricAlias, string? name)
    {
        if (metricAlias != 0 && _aliases.TryGetValue(metricAlias, out var aliased))
        {
            if (aliased.Datatype != 0)
                return aliased.Datatype;

            return _datatypesByName.TryGetValue(aliased.Name, out var inherited) && inherited != 0
                ? inherited
                : null;
        }

        return !string.IsNullOrEmpty(name)
               && _datatypesByName.TryGetValue(name, out var byName)
               && byName != 0
            ? byName
            : null;
    }
}
