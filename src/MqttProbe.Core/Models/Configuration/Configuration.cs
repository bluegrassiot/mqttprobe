using MqttProbe.Core.Models.Chart;
using MqttProbe.Core.Models.Emulation;
using MqttProbe.Core.Models.Mqtt;

namespace MqttProbe.Core.Models.Configuration;

public class Auth
{
    public string Username { get; set; } = string.Empty;
    // PBKDF2-SHA256: "<base64-salt>:<base64-hash>:<iterations>"
    public string PasswordHash { get; set; } = string.Empty;
}

public class PerformanceSettings
{
    public const int DefaultMaxInboundPayloadBytes = 1_048_576;

    private int _maxInboundPayloadBytes = DefaultMaxInboundPayloadBytes;

    public int MaxStoredMessages { get; set; } = 10_000;

    public int MaxMessagesPerSecond { get; set; } = 50_000;

    public int MaxDisplayMessages { get; set; } = 500;

    public int MaxTopicNodes { get; set; } = 10_000;

    public int MaxInboundPayloadBytes
    {
        get => _maxInboundPayloadBytes;
        set => _maxInboundPayloadBytes = value > 0 ? value : DefaultMaxInboundPayloadBytes;
    }
}

public class SparkplugSettings
{
    private int _reorderTimeoutMilliseconds = 5000;
    public bool AutoRequestRebirth { get; set; }
    public int RebirthCooldownSeconds { get; set; } = 30;
    public bool EnrichAliasNames { get; set; } = true;
    public bool AllowNodeReboot { get; set; }
    public bool AllowMetricWrites { get; set; }
    public int ReorderTimeoutMilliseconds
    {
        get => _reorderTimeoutMilliseconds;
        set => _reorderTimeoutMilliseconds = Math.Clamp(value, 0, 60000);
    }
}

public static class FontProfiles
{
    public const string Standard = "standard";
    public const string Accessible = "accessible";

    public static string Normalize(string? value) =>
        string.Equals(value, Accessible, StringComparison.OrdinalIgnoreCase) ? Accessible : Standard;

    public static bool IsAccessible(string? value) =>
        string.Equals(Normalize(value), Accessible, StringComparison.OrdinalIgnoreCase);
}

public class UiPreferences
{
    public string FontProfile { get; set; } = FontProfiles.Standard;
    public string Theme { get; set; } = "dark";
    public bool AutoResubscribe { get; set; } = true;
    public bool GroupSparkplugTopicsByNodeAndDevice { get; set; } = true;
    public bool TopicTreeMultiSelect { get; set; } = true;
    public MessageTimePreferences MessageTime { get; set; } = new();

    public List<string> DismissedHints { get; set; } = [];
}

public class AppConfiguration
{
    public List<Connection> Connections { get; set; } = [];
    public Auth Auth { get; set; } = new();
    public PerformanceSettings Performance { get; set; } = new();
    public UiPreferences Ui { get; set; } = new();
    public SparkplugSettings? Sparkplug { get; set; }

    public Dictionary<Guid, List<ChartConfiguration>> ChartsByConnection { get; set; } = [];

    public Dictionary<Guid, EmulatorDocument> EmulatorsByConnection { get; set; } = [];
}
