using System.Text.RegularExpressions;

namespace AccountManager.Core.OpenCode;

/// <summary>The Windows folders the discovery looks in; tests point them at a temporary directory.</summary>
internal sealed record WindowsCliFolders(
    string RoamingAppData, string LocalAppData, string UserProfile, IReadOnlyList<string> ProgramFiles, IReadOnlyList<string> PathDirectories)
{
    public static WindowsCliFolders Current() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) },
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

/// <summary>
/// Finds the OpenCode CLI on Windows. The desktop app copies its CLI to <c>&lt;data&gt;\cli\&lt;version&gt;-…\</c>:
/// up to 2.5 (Electron) the data folder is <c>ai.opencode.desktop</c>, from 2.6 (native) <c>rune-opencode.stable</c>.
/// </summary>
internal static class WindowsOpenCodeDiscovery
{
    private const string CliName = "opencode-cli.exe";

    public static string? FindCli(WindowsCliFolders folders)
        => FindStaged(folders.RoamingAppData) ?? FindInstalled(folders) ?? FindStandalone(folders);

    /// <summary>The highest version over both data folders: an upgraded PC still has the old app's copies.</summary>
    private static string? FindStaged(string roaming)
    {
        if (string.IsNullOrEmpty(roaming)) { return null; }
        return new[] { "rune-opencode.stable", "ai.opencode.desktop" }
            .SelectMany(app => Subdirectories(Path.Combine(roaming, app, "cli")))
            .Select(directory => (Path: Path.Combine(directory, CliName), Version: ParseVersion(Path.GetFileName(directory))))
            .Where(c => c.Version is not null && File.Exists(c.Path))
            .OrderByDescending(c => c.Version)
            .ThenByDescending(c => SafeWriteTime(c.Path))
            .Select(c => c.Path)
            .FirstOrDefault();
    }

    /// <summary>The CLI next to the installed app (from 2.6), or in the resources of the Electron app.</summary>
    private static string? FindInstalled(WindowsCliFolders folders)
    {
        var bases = folders.ProgramFiles.Prepend(string.IsNullOrEmpty(folders.LocalAppData) ? string.Empty : Path.Combine(folders.LocalAppData, "Programs"));
        return bases.Where(b => !string.IsNullOrEmpty(b))
            .SelectMany(b => new[] { "ai.opencode.desktop", "@opencodedesktop", "OpenCode" }.Select(app => Path.Combine(b, app)))
            .SelectMany(root => new[]
            {
                Path.Combine(root, CliName),
                Path.Combine(root, "resources", CliName),
                Path.Combine(root, "resources", "bin", CliName),
            })
            .FirstOrDefault(File.Exists);
    }

    private static string? FindStandalone(WindowsCliFolders folders)
    {
        foreach (var name in new[] { CliName, "opencode.exe" })
        {
            foreach (var directory in folders.PathDirectories)
            {
                try
                {
                    var candidate = Path.Combine(directory, name);
                    if (File.Exists(candidate)) { return candidate; }
                }
                catch (ArgumentException) { /* Ignore malformed PATH entries. */ }
            }
        }

        if (string.IsNullOrEmpty(folders.UserProfile)) { return null; }
        return new[] { ".opencode", ".bun", ".local" }
            .Select(d => Path.Combine(folders.UserProfile, d, "bin", "opencode.exe"))
            .FirstOrDefault(File.Exists);
    }

    private static IReadOnlyList<string> Subdirectories(string root)
    {
        try { return Directory.Exists(root) ? Directory.GetDirectories(root) : Array.Empty<string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    private static Version? ParseVersion(string name)
    {
        var match = Regex.Match(name, @"^\d+\.\d+\.\d+");
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }
}
