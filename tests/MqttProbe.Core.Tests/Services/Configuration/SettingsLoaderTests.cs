using System.Text.Json;
using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Models.Mqtt;
using MqttProbe.Core.Services.Configuration;
using MqttProbe.Core.Services.Security;

namespace MqttProbe.Core.Tests.Services.Configuration;

[TestFixture]
public class SettingsLoaderTests
{
    private string _configPath = null!;
    private SettingsDocument _document = null!;
    private SettingsLoader _loader = null!;

    [SetUp]
    public void Setup()
    {
        _configPath = Path.Combine(Path.GetTempPath(), $"mqttprobe_settings_{Guid.NewGuid()}.json");
        if (File.Exists(_configPath)) File.Delete(_configPath);
        _document = new SettingsDocument(_configPath);
        _loader = new SettingsLoader(_document, new ConnectionSecrets(null, null), false, null);
    }

    [TearDown]
    public void TearDown()
    {
        _document.Dispose();
        if (File.Exists(_configPath)) File.Delete(_configPath);
    }

    [Test]
    public async Task LoadAsync_WhenFileDoesNotExist_SeedsThePickedPublicBrokers()
    {
        await _loader.LoadAsync();

        var conns = _document.Config.Connections;
        conns.Should().HaveCount(3);
        conns.Should().Contain(c =>
            c.Host == "broker.hivemq.com" && c.Port == 1883 &&
            c.Protocol == Protocol.Mqtt && !c.UseTls);
        conns.Should().Contain(c =>
            c.Name == "EMQX — WebSocket TLS 8084" &&
            c.Host == "broker.emqx.io" && c.Port == 8084 &&
            c.Protocol == Protocol.WebSocket && c.UseTls &&
            !c.AllowUntrustedCertificate && c.WebsocketBasePath == "mqtt");
        conns.Should().Contain(c =>
            c.Host == "broker.emqx.io" && c.Port == 8883 &&
            c.Protocol == Protocol.Mqtt && c.UseTls && !c.AllowUntrustedCertificate);
    }

    [Test]
    public async Task LoadAsync_WhenFileDoesNotExist_SeededBrokersSubscribeToSparkplugAndHaveUniqueClientIds()
    {
        await _loader.LoadAsync();

        _document.Config.Connections.Should()
            .AllSatisfy(c => c.SubscribedTopics.Should().Contain(s => s.Topic == "spBv1.0/#"));
        var clientIds = _document.Config.Connections.Select(c => c.ClientId).ToList();
        clientIds.Should().OnlyHaveUniqueItems("shared client IDs evict each other on public brokers");
        clientIds.Should().AllSatisfy(id => id.Should().StartWith("mqttprobe_"));
    }

    [Test]
    public async Task LoadAsync_PersistsSeededBrokersSoSecondLoadDoesNotReSeed()
    {
        await _loader.LoadAsync();

        using var document2 = new SettingsDocument(_configPath);
        await new SettingsLoader(document2, new ConnectionSecrets(null, null), false, null).LoadAsync();

        document2.Config.Connections.Should().HaveCount(3, "seeding happens only when the file is first created");
    }

    [Test]
    public async Task LoadAsync_WhenSavedMosquittoWebSocketConnectionExists_KeepsItAndDoesNotReseed()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[{"name":"Mosquitto — WebSocket TLS 8081","host":"test.mosquitto.org",
             "port":8081,"protocol":"WebSocket","useTls":true,"websocketBasePath":"mqtt",
             "subscribedTopics":[{"topic":"spBv1.0/#"}]}]}
            """);

        await _loader.LoadAsync();

        var connections = _document.Config.Connections;
        connections.Should().ContainSingle("an existing config is never reseeded");
        var legacy = connections[0];
        legacy.Name.Should().Be("Mosquitto — WebSocket TLS 8081");
        legacy.Host.Should().Be("test.mosquitto.org");
        legacy.Port.Should().Be(8081);
        legacy.Protocol.Should().Be(Protocol.WebSocket);
        legacy.UseTls.Should().BeTrue();
        legacy.WebsocketBasePath.Should().Be("mqtt");
        legacy.SubscribedTopics.Should().ContainSingle(s => s.Topic == "spBv1.0/#");
    }

    [Test]
    public async Task LoadAsync_WhenFileExistsWithNoConnections_DoesNotSeed()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"auth":{"username":"","passwordHash":""}}""");

        await _loader.LoadAsync();

        _document.Config.Connections.Should().BeEmpty("an existing config is never reseeded");
    }

    // The pre-multi-connection "charts"/"emulators" keys were deleted from AppConfiguration.
    // Deserialization must keep skipping unknown keys: a parse failure here is swallowed by
    // LoadOrCreateConfigAsync, which would silently reset an existing user's whole config.
    [Test]
    public async Task LoadAsync_WhenFileHasLegacyTopLevelKeys_StillLoadsTheRest()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[{"name":"Kept","host":"h","port":1883}],
             "charts":[{"name":"old-chart"}],
             "emulators":{"publishIntervalMs":250,"nodes":[]}}
            """);

        var loaded = await _loader.LoadAsync();

        loaded.Should().BeTrue("an unknown key must not fail the parse");
        _document.Config.Connections.Should().ContainSingle(c => c.Name == "Kept");
    }

    [Test]
    public async Task LoadAsync_NormalizesInvalidMessageTimeAndKeepsOtherPreferences()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"ui":{"theme":"light","messageTime":{
                "mode":"bogus","zone":"mars","clockFormat":"12h","deltaScope":"topic","future":"ignored"}}}
            """);

        var loaded = await _loader.LoadAsync();

        loaded.Should().BeTrue("invalid values must not fail the parse");
        _document.Config.Ui.Theme.Should().Be("light");
        var messageTime = _document.Config.Ui.MessageTime;
        messageTime.Mode.Should().Be("clock");
        messageTime.Zone.Should().Be("local");
        messageTime.ClockFormat.Should().Be("12h");
        messageTime.DeltaScope.Should().Be("topic");
    }

    [Test]
    public async Task LoadAsync_MissingZoneFallsBackToLocalAndKeepsFormat()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"ui":{"messageTime":{"clockFormat":"12h"}}}""");

        await _loader.LoadAsync();

        var messageTime = _document.Config.Ui.MessageTime;
        messageTime.Zone.Should().Be("local");
        messageTime.ClockFormat.Should().Be("12h");
    }

    [Test]
    public async Task LoadAsync_ExplicitUtcZoneAndFormatSurviveReloadWithoutMigration()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"ui":{"messageTime":{"zone":"utc","clockFormat":"12h"}}}""");

        await _loader.LoadAsync();

        var messageTime = _document.Config.Ui.MessageTime;
        messageTime.Zone.Should().Be("utc");
        messageTime.ClockFormat.Should().Be("12h");
        (await File.ReadAllTextAsync(_configPath)).Should().Contain("\"utc\"");
    }

    [Test]
    public async Task LoadAsync_ExplicitNullMessageTimeUsesDefaults()
    {
        await File.WriteAllTextAsync(_configPath, """{"ui":{"messageTime":null}}""");

        await _loader.LoadAsync();

        var messageTime = _document.Config.Ui.MessageTime;
        messageTime.Mode.Should().Be("clock");
        messageTime.Zone.Should().Be("local");
        messageTime.ClockFormat.Should().Be("24h");
        messageTime.DeltaScope.Should().Be("all");
    }

    [Test]
    public async Task LoadAsync_WhenMobileAndFileDoesNotExist_SeedsReducedPerformanceLimits()
    {
        var loader = new SettingsLoader(_document, new ConnectionSecrets(null, null), isMobile: true, null);

        await loader.LoadAsync();

        // MaxDisplayMessages is excluded: its default is already 500, so it cannot discriminate.
        _document.Config.Performance.MaxStoredMessages.Should().Be(1_000);
        _document.Config.Performance.MaxMessagesPerSecond.Should().Be(1_000);
        _document.Config.Performance.MaxTopicNodes.Should().Be(1_000);
    }

    [Test]
    public async Task LoadAsync_WhenNotMobile_LeavesPerformanceDefaultsAlone()
    {
        var loader = new SettingsLoader(_document, new ConnectionSecrets(null, null), isMobile: false, null);

        await loader.LoadAsync();

        _document.Config.Performance.MaxStoredMessages.Should().Be(10_000);
        _document.Config.Performance.MaxMessagesPerSecond.Should().Be(50_000);
        _document.Config.Performance.MaxTopicNodes.Should().Be(10_000);
    }

    [TestCase(0, TestName = "LoadAsync_WhenMaxInboundPayloadBytesIsZero_FallsBackToDefault")]
    [TestCase(-1, TestName = "LoadAsync_WhenMaxInboundPayloadBytesIsNegative_FallsBackToDefault")]
    public async Task LoadAsync_WhenMaxInboundPayloadBytesIsNotPositive_FallsBackToDefault(int value)
    {
        await File.WriteAllTextAsync(_configPath,
            $$"""
            {"connections":[],"performance":{"maxInboundPayloadBytes":{{value}}}
            }
            """);

        await _loader.LoadAsync();

        _document.Config.Performance.MaxInboundPayloadBytes.Should().Be(1_048_576);
    }

    // The loop body in LoadSecretsAsync (connection.Password = stored) is what restores saved
    // broker passwords at startup on every host; every other test here wires a no-op
    // ConnectionSecrets, so this is the only coverage of that assignment actually running.
    [Test]
    public async Task LoadAsync_WhenSecretStorageHasAStoredPassword_PopulatesConnectionPassword()
    {
        var connection = new Connection { Name = "Stored", Host = "h", Port = 1883 };
        _document.Config = new AppConfiguration { Connections = [connection] };
        await _document.SaveAsync();

        var key = ConnectionSecrets.KeyFor(connection);
        var storage = Substitute.For<ISecretStorage>();
        storage.GetAsync(key).Returns("s3cr3t");

        using var document2 = new SettingsDocument(_configPath);
        var loader = new SettingsLoader(document2, new ConnectionSecrets(storage, null), false, null);

        await loader.LoadAsync();

        document2.Config.Connections.Should().ContainSingle(c => c.Name == "Stored" && c.Password == "s3cr3t");
    }

    [Test]
    public async Task LoadAsync_WhenLegacyUiSparkplugKeys_MigratesToSparkplugSection()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{
                "autoRequestSparkplugRebirth":true,
                "enrichSparkplugAliasNames":false,
                "allowNodeReboot":true
            }}
            """);

        await _loader.LoadAsync();

        _document.Config.Sparkplug.Should().NotBeNull();
        _document.Config.Sparkplug!.AutoRequestRebirth.Should().BeTrue();
        _document.Config.Sparkplug.EnrichAliasNames.Should().BeFalse();
        _document.Config.Sparkplug.AllowNodeReboot.Should().BeTrue();
        _document.Config.Sparkplug.RebirthCooldownSeconds.Should().Be(30);
    }

    [Test]
    public async Task LoadAsync_WhenSparkplugSectionPresent_UsesSparkplugValues()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"sparkplug":{
                "autoRequestRebirth":true,
                "rebirthCooldownSeconds":45,
                "enrichAliasNames":false,
                "allowNodeReboot":true
            }}
            """);

        await _loader.LoadAsync();

        _document.Config.Sparkplug!.AutoRequestRebirth.Should().BeTrue();
        _document.Config.Sparkplug.RebirthCooldownSeconds.Should().Be(45);
        _document.Config.Sparkplug.EnrichAliasNames.Should().BeFalse();
        _document.Config.Sparkplug.AllowNodeReboot.Should().BeTrue();
    }

    [Test]
    public async Task LoadAsync_WhenSparkplugSectionMissing_DefaultsCooldownTo30()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"ui":{}}""");

        await _loader.LoadAsync();

        _document.Config.Sparkplug!.RebirthCooldownSeconds.Should().Be(30);
    }

    [Test]
    public async Task LoadAsync_ClampsCooldownOutOfRange()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"sparkplug":{"rebirthCooldownSeconds":1}}""");

        await _loader.LoadAsync();

        _document.Config.Sparkplug!.RebirthCooldownSeconds.Should().Be(5);
    }

    [Test]
    public async Task LoadAsync_ClampsCooldownAboveMaximum()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"sparkplug":{"rebirthCooldownSeconds":9999}}""");

        await _loader.LoadAsync();

        _document.Config.Sparkplug!.RebirthCooldownSeconds.Should().Be(600);
    }

    [Test]
    public async Task LoadAsync_WhenUiNull_DoesNotWipeConfig()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[{"name":"Kept","host":"h","port":1883}],"ui":null}""");

        var loaded = await _loader.LoadAsync();

        loaded.Should().BeTrue();
        _document.Config.Connections.Should().ContainSingle(c => c.Name == "Kept");
        _document.Config.Sparkplug.Should().NotBeNull();
        _document.Config.Sparkplug!.RebirthCooldownSeconds.Should().Be(30);
    }

    [Test]
    public async Task SaveAsync_AfterMigration_WritesSparkplugSectionAndStripsLegacyKeysFromUi()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{
                "autoRequestSparkplugRebirth":true,
                "enrichSparkplugAliasNames":true,
                "allowNodeReboot":true,
                "dismissedHints":[]
            }}
            """);

        await _loader.LoadAsync();
        await _document.ExclusiveAsync(_document.SaveAsync);

        var savedJson = await File.ReadAllTextAsync(_configPath);
        savedJson.Should().Contain("\"sparkplug\"");

        // Legacy keys must not appear in the ui section
        using var doc = JsonDocument.Parse(savedJson);
        var ui = doc.RootElement.GetProperty("ui");
        ui.TryGetProperty("autoRequestSparkplugRebirth", out _).Should().BeFalse();
        ui.TryGetProperty("enrichSparkplugAliasNames", out _).Should().BeFalse();
        ui.TryGetProperty("allowNodeReboot", out _).Should().BeFalse();
    }

    [Test]
    public async Task LoadAsync_WhenLegacyFontAccessibleTrue_MigratesToAccessibleProfile()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{"fontAccessible":true}}
            """);

        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Accessible);
    }

    [Test]
    public async Task LoadAsync_WhenLegacyFontAccessibleFalse_MigratesToStandardProfile()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{"fontAccessible":false}}
            """);

        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Standard);
    }

    [Test]
    public async Task LoadAsync_WhenFontProfileAbsent_DefaultsToStandard()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"ui":{}}""");

        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Standard);
    }

    [Test]
    public async Task LoadAsync_WhenFontProfilePresent_UsesProfile()
    {
        await File.WriteAllTextAsync(_configPath,
            """{"connections":[],"ui":{"fontProfile":"accessible"}}""");

        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Accessible);
    }

    [Test]
    public async Task SaveAsync_AfterFontMigration_WritesFontProfileAndStripsLegacyFontKeys()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{"fontAccessible":true,"theme":"dark"}}
            """);

        await _loader.LoadAsync();
        await _document.ExclusiveAsync(_document.SaveAsync);

        var savedJson = await File.ReadAllTextAsync(_configPath);

        using var doc = JsonDocument.Parse(savedJson);
        var ui = doc.RootElement.GetProperty("ui");
        ui.GetProperty("fontProfile").GetString().Should().Be(FontProfiles.Accessible);
        ui.TryGetProperty("fontAccessible", out _).Should().BeFalse();
        ui.TryGetProperty("fontFamily", out _).Should().BeFalse();
    }

    [Test]
    public async Task LoadAsync_WhenSparkplugAndLegacyFontInSameFile_StillMigratesFont()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"sparkplug":{"autoRequestRebirth":true},"ui":{"fontAccessible":true}}
            """);

        await _loader.LoadAsync();

        _document.Config.Sparkplug!.AutoRequestRebirth.Should().BeTrue();
        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Accessible);
    }

    [Test]
    public async Task LoadAsync_WhenFontProfileAndLegacyFontAccessible_ProfileWins()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{"fontProfile":"standard","fontAccessible":true}}
            """);

        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Standard);
    }

    [Test]
    public async Task SaveAsync_AfterFontMigration_StripsLegacyFontFamily()
    {
        await File.WriteAllTextAsync(_configPath,
            """
            {"connections":[],"ui":{"fontAccessible":true,"fontFamily":"OpenDyslexic","theme":"dark"}}
            """);

        await _loader.LoadAsync();
        await _document.ExclusiveAsync(_document.SaveAsync);

        var savedJson = await File.ReadAllTextAsync(_configPath);

        using var doc = JsonDocument.Parse(savedJson);
        var ui = doc.RootElement.GetProperty("ui");
        ui.GetProperty("fontProfile").GetString().Should().Be(FontProfiles.Accessible);
        ui.TryGetProperty("fontAccessible", out _).Should().BeFalse();
        ui.TryGetProperty("fontFamily", out _).Should().BeFalse();
    }

    [Test]
    public async Task LoadAsync_WhenFileDoesNotExist_SeededFontProfileIsStandard()
    {
        await _loader.LoadAsync();

        _document.Config.Ui.FontProfile.Should().Be(FontProfiles.Standard);
    }
}
