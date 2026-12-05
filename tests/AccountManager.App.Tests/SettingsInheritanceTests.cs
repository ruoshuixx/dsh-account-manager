using AccountManager.App.Services;
using Xunit;

namespace AccountManager.App.Tests;

public class SettingsInheritanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "account-settings-" + Guid.NewGuid().ToString("N"));
    private string PathFor(string folder) => Path.Combine(_root, folder, "settings.json");

    [Fact]
    public void NewTimestampedDirectoryInheritsLastSavedPreferencesWithoutPlaintextPassword()
    {
        var shared = PathFor("user");
        new SettingsStore(PathFor("old-release"), shared).Save(new AppSettings
        {
            AutoRefreshMinutes = 7,
            WebDavPassword = "protected-password-placeholder",
        });
        var inherited = new SettingsStore(PathFor("new-release"), shared).Load();
        Assert.Equal(7, inherited.AutoRefreshMinutes);
        Assert.Equal("protected-password-placeholder", inherited.WebDavPassword);
        Assert.True(File.Exists(PathFor("new-release")));
    }

    [Fact]
    public void ExistingPortablePreferencesAreNotOverwrittenBySharedDefaults()
    {
        var portable = PathFor("portable");
        var shared = PathFor("user");
        new SettingsStore(portable).Save(new AppSettings { AutoRefreshMinutes = 11 });
        new SettingsStore(shared).Save(new AppSettings { AutoRefreshMinutes = 2 });
        var settings = new SettingsStore(portable, shared).Load();
        Assert.Equal(11, settings.AutoRefreshMinutes);
    }

    [Fact]
    public void CorruptPortableSettingsCanRecoverFromLastSavedPreferences()
    {
        var portable = PathFor("portable");
        var shared = PathFor("user");
        Directory.CreateDirectory(Path.GetDirectoryName(portable)!);
        File.WriteAllText(portable, "broken-json");
        new SettingsStore(shared).Save(new AppSettings { AutoRefreshMinutes = 9 });
        Assert.Equal(9, new SettingsStore(portable, shared).Load().AutoRefreshMinutes);
    }

    [Fact]
    public void RemovedSettingsAreIgnoredAndNotResaved()
    {
        var path = PathFor("portable");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "{\"CliPath\":\"/usr/bin/some-cli\",\"UseSystemProxy\":true,\"DshHome\":\"/tmp/h\",\"DshProfile\":\"tauri\","
            + "\"AutoSwitchAccount\":true,\"ProxyUrl\":\"http://127.0.0.1:7890\",\"DesktopPath\":\"/opt/x\",\"AutoRefreshMinutes\":8}");

        var store = new SettingsStore(path);
        var settings = store.Load();

        Assert.Equal("/tmp/h", settings.DshHome);
        Assert.Equal("tauri", settings.DshProfile);
        Assert.Equal(8, settings.AutoRefreshMinutes);
        store.Save(settings);
        Assert.DoesNotContain("AutoSwitchAccount", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(AppearancePreference.Light)]
    [InlineData(AppearancePreference.Dark)]
    [InlineData(AppearancePreference.FollowSystem)]
    public void SwitchingAppearanceSurvivesRestart(AppearancePreference appearance)
    {
        var store = new SettingsStore(PathFor("portable"));
        var settings = new AppSettings { Appearance = AppearancePreference.Dark, AutoRefreshMinutes = 23 };
        store.Save(settings);
        settings.Appearance = appearance;
        store.Save(settings);
        var restored = store.Load();
        Assert.Equal(appearance, restored.Appearance);
        Assert.Equal(23, restored.AutoRefreshMinutes);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"Appearance\":\"FutureTheme\"")]
    public void LegacyAndUnknownAppearanceFollowSystemWithoutLosingOtherSettings(string field)
    {
        var path = PathFor("portable");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"AutoRefreshMinutes\":17" + field + "}");
        var restored = new SettingsStore(path).Load();
        Assert.Equal(AppearancePreference.FollowSystem, restored.Appearance);
        Assert.Equal(17, restored.AutoRefreshMinutes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }
}
