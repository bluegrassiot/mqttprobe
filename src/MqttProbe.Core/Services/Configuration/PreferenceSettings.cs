using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Services.Security;

namespace MqttProbe.Core.Services.Configuration;

internal sealed class PreferenceSettings(ISettingsDocument document)
    : IUiSettings, IPerformanceSettings, IAuthSettings, ISparkplugSettings
{
    public event Action? UiPreferencesChanged;
    public event Action? PerformanceSettingsChanged;
    public event Action? SparkplugSettingsChanged;

    public UiPreferences Ui => document.Config.Ui;
    public PerformanceSettings Performance => document.Config.Performance;
    public Auth Auth => document.Config.Auth;
    public SparkplugSettings Sparkplug => document.Config.Sparkplug ??= new SparkplugSettings();

    public Task SetThemeAsync(string theme) =>
        SetUiAsync(ui => ui.Theme = theme);

    public Task SetFontProfileAsync(string fontProfile) =>
        SetUiAsync(ui => ui.FontProfile = FontProfiles.Normalize(fontProfile));

    public Task SetAutoResubscribeAsync(bool autoResubscribe) =>
        SetUiAsync(ui => ui.AutoResubscribe = autoResubscribe);

    public Task SetGroupSparkplugTopicsByNodeAndDeviceAsync(bool value) =>
        SetUiAsync(ui => ui.GroupSparkplugTopicsByNodeAndDevice = value);

    public Task SetTopicTreeMultiSelectAsync(bool value) =>
        SetUiAsync(ui => ui.TopicTreeMultiSelect = value);

    public Task SetMessageTimeAsync(MessageTimePreferences preferences) =>
        SetUiAsync(ui => ui.MessageTime = MessageTimePreferences.Normalize(preferences));

    public Task DismissHintAsync(string hintId) =>
        IsHintDismissed(hintId)
            ? Task.CompletedTask
            : SetUiAsync(ui => ui.DismissedHints.Add(hintId));

    public bool IsHintDismissed(string hintId) => Ui.DismissedHints.Contains(hintId);

    public Task SetAutoRequestRebirthAsync(bool autoRequest) =>
        SetSparkplugAsync(s => s.AutoRequestRebirth = autoRequest);

    public Task SetRebirthCooldownSecondsAsync(int seconds) =>
        SetSparkplugAsync(s => s.RebirthCooldownSeconds = Math.Clamp(seconds, 5, 600));

    public Task SetEnrichAliasNamesAsync(bool enrich) =>
        SetSparkplugAsync(s => s.EnrichAliasNames = enrich);

    public Task SetAllowNodeRebootAsync(bool allow) =>
        SetSparkplugAsync(s => s.AllowNodeReboot = allow);

    public Task SetAllowMetricWritesAsync(bool allow) =>
        SetSparkplugAsync(s => s.AllowMetricWrites = allow);

    public Task SetReorderTimeoutMillisecondsAsync(int milliseconds) =>
        SetSparkplugAsync(s => s.ReorderTimeoutMilliseconds = Math.Clamp(milliseconds, 0, 60000));

    public Task SetMaxStoredMessagesAsync(int value) =>
        SetPerformanceAsync(p => p.MaxStoredMessages = value);

    public Task SetMaxMessagesPerSecondAsync(int value) =>
        SetPerformanceAsync(p => p.MaxMessagesPerSecond = value);

    public Task SetMaxDisplayMessagesAsync(int value) =>
        SetPerformanceAsync(p => p.MaxDisplayMessages = value);

    public Task SetMaxTopicNodesAsync(int value) =>
        value < 100
            ? Task.CompletedTask
            : SetPerformanceAsync(p => p.MaxTopicNodes = value);

    public Task SetMaxInboundPayloadBytesAsync(int value) =>
        SetPerformanceAsync(p => p.MaxInboundPayloadBytes = value);

    public bool VerifyCredentials(string username, string password)
    {
        var auth = Auth;
        if (string.IsNullOrEmpty(auth.PasswordHash)) return false;
        return string.Equals(username, auth.Username, StringComparison.Ordinal)
               && PasswordHasher.Verify(password, auth.PasswordHash);
    }

    public Task SetPasswordAsync(string username, string newPassword)
    {
        // Hashed outside the mutation because PBKDF2 at 600k iterations would otherwise
        // hold the settings lock for the best part of a second.
        var hash = PasswordHasher.Hash(newPassword);
        return document.MutateAndSaveAsync(config =>
        {
            config.Auth.Username = username;
            config.Auth.PasswordHash = hash;
        });
    }

    private async Task SetUiAsync(Action<UiPreferences> mutate)
    {
        await document.MutateAndSaveAsync(config => mutate(config.Ui));
        UiPreferencesChanged?.Invoke();
    }

    private async Task SetPerformanceAsync(Action<PerformanceSettings> mutate)
    {
        await document.MutateAndSaveAsync(config => mutate(config.Performance));
        PerformanceSettingsChanged?.Invoke();
    }

    private async Task SetSparkplugAsync(Action<SparkplugSettings> mutate)
    {
        await document.MutateAndSaveAsync(config =>
        {
            config.Sparkplug ??= new SparkplugSettings();
            mutate(config.Sparkplug);
        });
        SparkplugSettingsChanged?.Invoke();
    }
}
