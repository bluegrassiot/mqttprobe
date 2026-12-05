using System.Globalization;
using System.Text.Json;
using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Services.Sparkplug;

namespace MqttProbe.Core.Services.Chart;

public record ExtractedField(double Value, string? ContextJson = null);

public interface IJsonFieldExtractor
{
    public IReadOnlyDictionary<string, ExtractedField> Extract(string jsonPayload);
    public IReadOnlyDictionary<string, ExtractedField> Extract(string jsonPayload, IReadOnlyDictionary<ulong, string>? aliasNames);
    public IReadOnlyDictionary<string, ExtractedField> Extract(
        string jsonPayload,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes);
}

public class JsonFieldExtractor : IJsonFieldExtractor
{
    public IReadOnlyDictionary<string, ExtractedField> Extract(string jsonPayload) =>
        Extract(jsonPayload, null, null);

    public IReadOnlyDictionary<string, ExtractedField> Extract(
        string jsonPayload, IReadOnlyDictionary<ulong, string>? aliasNames) =>
        Extract(jsonPayload, aliasNames, null);

    public IReadOnlyDictionary<string, ExtractedField> Extract(
        string jsonPayload,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes)
    {
        var result = new Dictionary<string, ExtractedField>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(jsonPayload)) return result;

        // Skip any leading non-JSON prefix (e.g. "--" framing markers)
        var jsonStart = jsonPayload.IndexOfAny(['{', '[']);
        if (jsonStart < 0)
        {
            if (ChartFieldPaths.TryParseRootNumber(jsonPayload, out var rootValue))
                result[ChartFieldPaths.Root] = new ExtractedField(rootValue);

            return result;
        }

        if (jsonStart > 0) jsonPayload = jsonPayload[jsonStart..];

        try
        {
            // Collapse consecutive commas emitted by malformed upstream publishers (e.g. ", , ," → ",")
            // Explicit timeout: this runs over untrusted MQTT payloads, so a pathological
            // input must not be able to hang the pattern (MA0009/S6444 ReDoS guard).
            jsonPayload = System.Text.RegularExpressions.Regex.Replace(
                jsonPayload, @",(?:\s*,)+", ",",
                System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(250));

            var options = new JsonDocumentOptions { AllowTrailingCommas = true };
            using var doc = JsonDocument.Parse(jsonPayload, options);
            Walk(doc.RootElement, "", result, aliasNames, sparkplugTypes);
        }
        catch
        {
            // Invalid JSON — return empty
        }
        return result;
    }

    private static void Walk(
        JsonElement element, string prefix,
        Dictionary<string, ExtractedField> result,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WalkObject(element, prefix, result, aliasNames, sparkplugTypes);
                break;

            case JsonValueKind.Array:
                WalkArray(element, prefix, result, aliasNames, sparkplugTypes);
                break;

            case JsonValueKind.Number:
                AddNumericField(element, prefix, result);
                break;

            case JsonValueKind.String:
                AddStringNumericField(element, prefix, result);
                break;

            case JsonValueKind.True:
                AddBooleanField(prefix, result, true);
                break;

            case JsonValueKind.False:
                AddBooleanField(prefix, result, false);
                break;
        }
    }

    private static void WalkObject(
        JsonElement element, string prefix,
        Dictionary<string, ExtractedField> result,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes)
    {
        foreach (var prop in element.EnumerateObject())
            Walk(prop.Value, BuildChildPath(prefix, prop.Name), result, aliasNames, sparkplugTypes);
    }

    private static void WalkArray(
        JsonElement element, string prefix,
        Dictionary<string, ExtractedField> result,
        IReadOnlyDictionary<ulong, string>? aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes)
    {
        if (TryExtractNamedValueArray(element, sparkplugTypes, out var pairs))
        {
            foreach (var (name, value, contextJson) in pairs)
                result[BuildChildPath(prefix, name)] = new ExtractedField(value, contextJson);

            return;
        }

        var didAliasExtraction = false;

        if (aliasNames is not null
            && TryExtractAliasValueArray(element, aliasNames, sparkplugTypes, out var aliasPairs))
        {
            foreach (var (name, value, contextJson) in aliasPairs)
                result[BuildChildPath(prefix, name)] = new ExtractedField(value, contextJson);

            didAliasExtraction = true;
        }
        else if (aliasNames is not null
                 && TryExtractMixedValueArray(element, aliasNames, sparkplugTypes, out var mixedPairs))
        {
            foreach (var (name, value, contextJson) in mixedPairs)
                result[BuildChildPath(prefix, name)] = new ExtractedField(value, contextJson);

            didAliasExtraction = true;
        }

        // Always add indexed entries for backward compatibility with
        // chart configurations that use raw array-index paths.
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var itemPrefix = $"{prefix}[{index++}]";
            Walk(item, itemPrefix, result, null, sparkplugTypes);
            if (sparkplugTypes is not null && item.ValueKind == JsonValueKind.Object)
                DecodeIndexedIntegerFields(item, itemPrefix, result, sparkplugTypes);
        }

        if (didAliasExtraction)
            return;
    }

    private static void DecodeIndexedIntegerFields(
        JsonElement item,
        string itemPrefix,
        Dictionary<string, ExtractedField> result,
        ISparkplugMetricTypeResolver sparkplugTypes)
    {
        foreach (var prop in item.EnumerateObject())
        {
            if (!IsIntegerValueFieldName(prop.Name) || !TryReadRawInteger(prop.Value, out var rawValue))
                continue;

            var path = BuildChildPath(itemPrefix, prop.Name);
            var datatype = ResolveMetricDatatype(item, sparkplugTypes);
            if (datatype is null && sparkplugTypes is IStrictSparkplugMetricTypeResolver)
            {
                result.Remove(path);
                continue;
            }

            result[path] = new ExtractedField(
                (double)SparkplugMetricValueConverter.DecodeInteger(datatype ?? 0, rawValue));
        }
    }

    private static string BuildChildPath(string prefix, string name) =>
        string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";

    private static void AddNumericField(JsonElement element, string prefix, Dictionary<string, ExtractedField> result)
    {
        if (!string.IsNullOrEmpty(prefix) && element.TryGetDouble(out var num))
            result[prefix] = new ExtractedField(num);
    }

    private static void AddStringNumericField(JsonElement element, string prefix, Dictionary<string, ExtractedField> result)
    {
        if (!string.IsNullOrEmpty(prefix)
            && element.GetString() is { } s
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            result[prefix] = new ExtractedField(num);
    }

    private static void AddBooleanField(string prefix, Dictionary<string, ExtractedField> result, bool value)
    {
        if (!string.IsNullOrEmpty(prefix))
            result[prefix] = new ExtractedField(value ? 1.0 : 0.0);
    }

    private static bool TryExtractNamedValueArray(
        JsonElement array,
        ISparkplugMetricTypeResolver? sparkplugTypes,
        out List<(string name, double value, string? contextJson)> pairs)
    {
        pairs = [];
        var sawNamedMetric = false;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetMetricName(item, out var name))
                return false;

            sawNamedMetric = true;

            if (!TryGetMetricValue(item, sparkplugTypes, out var value))
                continue;

            pairs.Add((name, value, item.GetRawText()));
        }

        return sawNamedMetric;
    }

    private static bool TryExtractAliasValueArray(
        JsonElement array,
        IReadOnlyDictionary<ulong, string> aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes,
        out List<(string name, double value, string? contextJson)> pairs)
    {
        pairs = [];
        var sawAliasMetric = false;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetMetricAlias(item, out var alias))
                return false;

            if (!aliasNames.TryGetValue(alias, out var resolvedName))
                return false;

            sawAliasMetric = true;

            if (!TryGetMetricValue(item, sparkplugTypes, out var value))
                continue;

            pairs.Add((resolvedName, value, item.GetRawText()));
        }

        return sawAliasMetric;
    }

    private static bool TryExtractMixedValueArray(
        JsonElement array,
        IReadOnlyDictionary<ulong, string> aliasNames,
        ISparkplugMetricTypeResolver? sparkplugTypes,
        out List<(string name, double value, string? contextJson)> pairs)
    {
        pairs = [];
        var sawResolvable = false;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return false;

            string? resolvedName = null;
            if (TryGetMetricName(item, out var metricName))
            {
                resolvedName = metricName;
            }
            else if (TryGetMetricAlias(item, out var alias)
                     && aliasNames.TryGetValue(alias, out var aliasName))
            {
                resolvedName = aliasName;
            }

            if (resolvedName is null)
                return false;

            sawResolvable = true;

            if (!TryGetMetricValue(item, sparkplugTypes, out var value))
                continue;

            pairs.Add((resolvedName, value, item.GetRawText()));
        }

        return sawResolvable;
    }

    private static bool TryGetMetricAlias(JsonElement item, out ulong alias)
    {
        alias = 0;
        foreach (var prop in item.EnumerateObject())
        {
            if (prop is not { Name: "alias" })
                continue;

            if (prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetUInt64(out var parsedAlias)
                && parsedAlias != 0)
            {
                alias = parsedAlias;
                return true;
            }

            if (prop.Value.ValueKind == JsonValueKind.String
                && prop.Value.GetString() is { } aliasStr
                && ulong.TryParse(aliasStr, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAliasStr)
                && parsedAliasStr != 0)
            {
                alias = parsedAliasStr;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetMetricName(JsonElement item, out string name)
    {
        name = string.Empty;
        foreach (var prop in item.EnumerateObject())
        {
            if (prop is not { Name: "name", Value.ValueKind: JsonValueKind.String })
                continue;

            var parsedName = prop.Value.GetString();
            if (parsedName is null)
                return false;

            name = parsedName;
            return true;
        }

        return false;
    }

    private static bool TryGetMetricValue(
        JsonElement item,
        ISparkplugMetricTypeResolver? sparkplugTypes,
        out double value)
    {
        value = 0;
        foreach (var prop in item.EnumerateObject())
        {
            if (!IsMetricValueFieldName(prop.Name))
                continue;

            var propValue = prop.Value;

            if (sparkplugTypes is not null
                && IsIntegerValueFieldName(prop.Name)
                && TryReadRawInteger(propValue, out var rawValue))
            {
                var datatype = ResolveMetricDatatype(item, sparkplugTypes);
                if (datatype is null && sparkplugTypes is IStrictSparkplugMetricTypeResolver)
                    continue;

                value = (double)SparkplugMetricValueConverter.DecodeInteger(datatype ?? 0, rawValue);
                return true;
            }

            if (propValue.ValueKind == JsonValueKind.Number && propValue.TryGetDouble(out var parsedValue))
            {
                value = parsedValue;
                return true;
            }

            if (propValue.ValueKind == JsonValueKind.String
                && propValue.GetString() is { } stringValue
                && double.TryParse(stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue))
            {
                value = parsedValue;
                return true;
            }

            if (propValue.ValueKind == JsonValueKind.True || propValue.ValueKind == JsonValueKind.False)
            {
                value = propValue.ValueKind == JsonValueKind.True ? 1.0 : 0.0;
                return true;
            }
        }

        return false;
    }

    private static uint? ResolveMetricDatatype(JsonElement item, ISparkplugMetricTypeResolver sparkplugTypes)
    {
        if (TryGetMetricDatatype(item, out var datatype) && datatype != 0)
            return datatype;

        TryGetMetricAlias(item, out var alias);
        var name = TryGetMetricName(item, out var metricName) ? metricName : null;
        return sparkplugTypes.Resolve(alias, name);
    }

    private static bool TryGetMetricDatatype(JsonElement item, out uint datatype)
    {
        datatype = 0;
        foreach (var prop in item.EnumerateObject())
        {
            if (prop.Name != "datatype")
                continue;

            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetUInt32(out datatype))
                return true;

            if (prop.Value.ValueKind == JsonValueKind.String
                && uint.TryParse(prop.Value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out datatype))
                return true;

            return false;
        }

        return false;
    }

    private static bool TryReadRawInteger(JsonElement value, out ulong rawValue)
    {
        rawValue = 0;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetUInt64(out rawValue);

        return value.ValueKind == JsonValueKind.String
            && ulong.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out rawValue);
    }

    private static bool IsIntegerValueFieldName(string propertyName) =>
        propertyName is "int_value" or "long_value" or "intValue" or "longValue";

    private static bool IsMetricValueFieldName(string propertyName) =>
        propertyName is "value" or "int_value" or "float_value" or "double_value" or "long_value" or "boolean_value"
            or "intValue" or "floatValue" or "doubleValue" or "longValue" or "booleanValue";
}
