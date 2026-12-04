using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Models.Sparkplug;
using MqttProbe.Core.Services.Sparkplug;

namespace MqttProbe.Core.Services.Chart;

// Replay must not invent a datatype that the message's own birth did not advertise:
// an unresolved integer field is skipped rather than decoded as unsigned.
internal interface IStrictSparkplugMetricTypeResolver : ISparkplugMetricTypeResolver;

public static class SparkplugReplayExtraction
{
    private static readonly IReadOnlyDictionary<string, ExtractedField> _empty =
        new Dictionary<string, ExtractedField>(StringComparer.Ordinal);

    public static bool TryExtract(
        IJsonFieldExtractor extractor,
        MqttMessage message,
        out IReadOnlyDictionary<string, ExtractedField> fields)
    {
        fields = _empty;
        if (message.Payload is not { Length: > 0 } payload)
            return false;

        try
        {
            fields = Extract(extractor, message, payload);
        }
        catch
        {
            fields = _empty;
            return false;
        }

        return fields.Count > 0;
    }

    private static IReadOnlyDictionary<string, ExtractedField> Extract(
        IJsonFieldExtractor extractor, MqttMessage message, string payload)
    {
        if (message.FormatId == "sparkplug-b"
            && message.Topic is { } topic
            && SparkplugTopologyService.TryParseTopic(topic, out var groupId, out _, out var nodeId, out var deviceId))
        {
            if (message.SparkplugProvenance is { } provenance && provenance.MatchesScope(groupId, nodeId, deviceId))
                return extractor.Extract(payload, provenance.AliasNames, new ProvenanceTypeResolver(provenance));

            return extractor.Extract(payload, null, UnresolvedTypeResolver.Instance);
        }

        return extractor.Extract(payload, null, null);
    }

    private sealed class ProvenanceTypeResolver(SparkplugMetricProvenance provenance)
        : IStrictSparkplugMetricTypeResolver
    {
        public uint? Resolve(ulong metricAlias, string? name) =>
            provenance.ResolveDatatype(metricAlias, name);
    }

    private sealed class UnresolvedTypeResolver : IStrictSparkplugMetricTypeResolver
    {
        public static readonly UnresolvedTypeResolver Instance = new();

        public uint? Resolve(ulong metricAlias, string? name) => null;
    }
}
