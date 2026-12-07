using AccountManager.Core.Dsh;
using AccountManager.Core.Accounts;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AccountManager.App.Services;

public enum AppearancePreference
{
    FollowSystem,
    Light,
    Dark,
}

/// <summary>Persisted user preferences: target, auto-refresh, window size and sync.</summary>
public sealed class AppSettings
{
    /// <summary>Legacy source directory, read only for the one-time API migration.</summary>
    public string? DshHome { get; set; }

    /// <summary>Legacy profile, read only for the one-time API migration.</summary>
    public string? DshProfile { get; set; }

    /// <summary>CODEX_HOME override for the Codex CLI's auth.json (null = <c>CODEX_HOME</c> environment variable or <c>~/.codex</c>).</summary>
    public string? CodexHome { get; set; }

    /// <summary>OpenCode CLI executable override (null = auto-detect).</summary>
    public string? OpenCodeCliPath { get; set; }

    /// <summary>pi's agent directory; null = <c>PI_CODING_AGENT_DIR</c>, else <c>~/.pi/agent</c>.</summary>
    public string? PiAgentDir { get; set; }

    /// <summary>Hermes profile directory override; null uses HERMES_HOME or the platform default.</summary>
    public string? HermesHome { get; set; }

    /// <summary>The selected client. Removed and unknown targets fall back to Codex.</summary>
    [JsonConverter(typeof(SwitchTargetConverter))]
    public SwitchTarget SwitchTarget { get; set; } = SwitchTarget.Codex;

    /// <summary>
    /// Legacy (0.1.7 - 0.1.8) "also switch the Codex CLI" flag. Only read so an old settings file loads; it has no effect
    /// and is dropped on the next save (the switch target replaced it).
    /// </summary>
    public bool? SwitchCodexCliToo { get; set; }

    /// <summary>API provider ids this tool wrote into Codex's config.toml (same rule).</summary>
    public List<string> SharedCodexApis { get; set; } = new();

    /// <summary>API provider ids explicitly imported into OMP by the manager.</summary>
    public List<string> SharedOmpApis { get; set; } = new();

    /// <summary>API ids explicitly shared to each Hermes profile, keyed by its resolved home.</summary>
    public Dictionary<string, List<string>> SharedHermesApis { get; set; } = new();

    [JsonConverter(typeof(AppearancePreferenceConverter))]
    public AppearancePreference Appearance { get; set; } = AppearancePreference.FollowSystem;

    public int AutoRefreshMinutes { get; set; } = 5;

    public double WindowWidth { get; set; } = 860;

    public double WindowHeight { get; set; } = 480;

    public bool LogExpanded { get; set; }

    public bool OmpPoolCollapsed { get; set; }

    public bool HermesPoolCollapsed { get; set; }

    /// <summary>WebDAV server URL for the manual account sync (empty = not configured).</summary>
    public string? WebDavUrl { get; set; }

    public string? WebDavUsername { get; set; }

    /// <summary>App password wrapped with <c>SecretProtector</c> (never stored in plaintext).</summary>
    public string? WebDavPassword { get; set; }
}

internal sealed class AppearancePreferenceConverter : JsonConverter<AppearancePreference>
{
    public override AppearancePreference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            Enum.TryParse<AppearancePreference>(reader.GetString(), ignoreCase: true, out var value) && Enum.IsDefined(value))
            return value;

        // A newer or malformed preference must not cause unrelated settings to be discarded.
        reader.Skip();
        return AppearancePreference.FollowSystem;
    }

    public override void Write(Utf8JsonWriter writer, AppearancePreference value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}

internal sealed class SwitchTargetConverter : JsonConverter<SwitchTarget>
{
    internal static SwitchTarget SupportedOrDefault(SwitchTarget target)
        => target is SwitchTarget.Codex or SwitchTarget.Omp or SwitchTarget.OpenCode or SwitchTarget.Pi or SwitchTarget.Hermes
            ? target : SwitchTarget.Codex;

    public override SwitchTarget Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && Enum.TryParse<SwitchTarget>(reader.GetString(), ignoreCase: true, out var target))
            return SupportedOrDefault(target);
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
            return SupportedOrDefault((SwitchTarget)value);
        reader.Skip();
        return SwitchTarget.Codex;
    }

    public override void Write(Utf8JsonWriter writer, SwitchTarget value, JsonSerializerOptions options)
        => writer.WriteStringValue(SupportedOrDefault(value).ToString());
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private readonly string _path;
    private readonly string? _inheritedPath;

    public SettingsStore(string? path = null, string? inheritedPath = null)
    {
        _path = path ?? DefaultPath();
        // Explicit paths stay isolated (tests and portable callers). Normal app saves keep a
        // last-used copy so a fresh timestamped release can inherit preferences, not reset them.
        _inheritedPath = inheritedPath ?? (path is null ? LegacyPath() : null);
    }

    public static string DefaultPath() => Path.Combine(PortablePaths.Data, "avalonia-settings.json");

    /// <summary>Same per-user folder as the default path (before 0.2.3 it was only a last-used copy of the settings kept beside the executable one).</summary>
    public static string LegacyPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "DshAccountManager", "avalonia-settings.json");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "DshAccountManager", "avalonia-settings.json");
    }

    public AppSettings Load()
    {
        var local = TryLoad(_path);
        if (local is not null) { return local; }
        if (_inheritedPath is not null && !string.Equals(_inheritedPath, _path, StringComparison.OrdinalIgnoreCase))
        {
            var inherited = TryLoad(_inheritedPath);
            if (inherited is not null)
            {
                Save(inherited);
                return inherited;
            }
        }
        return new AppSettings();
    }

    public void Save(AppSettings settings)
    {
        SaveTo(_path, settings);
        if (_inheritedPath is not null && !string.Equals(_inheritedPath, _path, StringComparison.OrdinalIgnoreCase))
        { SaveTo(_inheritedPath, settings); }
    }

    private static AppSettings? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) { return null; }
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options);
            if (settings is not null) { settings.SwitchCodexCliToo = null; }

            return settings;
        }
        catch { return null; }
    }

    private static void SaveTo(string path, AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(settings, Options));
        }
        catch
        {
            // Best effort.
        }
    }
}

/// <summary>
/// Where the app keeps its settings and logs: the per-user data folder (Windows
/// <c>%LOCALAPPDATA%\DshAccountManager</c>, Linux <c>~/.config/DshAccountManager</c>), next to the account vault.
/// Before 0.2.3 they lived beside the executable (the Desktop, for most people);
/// <see cref="LegacyDataMigration"/> moves those over.
/// </summary>
public static class PortablePaths
{
    private static readonly Lazy<string> Resolved = new(AccountVault.DefaultDirectory);

    /// <summary>Directory for settings and logs.</summary>
    public static string Data => Resolved.Value;

    public static string Logs => Path.Combine(Data, "logs");
}
