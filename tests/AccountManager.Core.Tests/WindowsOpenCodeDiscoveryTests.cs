using AccountManager.Core.OpenCode;
using Xunit;

namespace AccountManager.Core.Tests;

/// <summary>Windows OpenCode CLI discovery over a temporary folder tree, so it runs on every OS and touches no real install.</summary>
public sealed class WindowsOpenCodeDiscoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opencode-win-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FindsTheStagedCliOfTheNativeDesktopApp()
    {
        var cli = Add("Roaming", "rune-opencode.stable", "cli", "2.7.0-x64-0123456789ab", "opencode-cli.exe");
        Assert.Equal(cli, Find());
    }

    [Fact]
    public void FindsTheStagedCliOfTheElectronDesktopApp()
    {
        var cli = Add("Roaming", "ai.opencode.desktop", "cli", "2.4.1-x64", "opencode-cli.exe");
        Assert.Equal(cli, Find());
    }

    [Fact]
    public void AnUpgradedPcUsesTheNewestVersionOfBothApps()
    {
        Add("Roaming", "ai.opencode.desktop", "cli", "2.5.1-x64", "opencode-cli.exe");
        Add("Roaming", "rune-opencode.stable", "cli", "2.6.7-x64-0123456789ab", "opencode-cli.exe");
        var newest = Add("Roaming", "rune-opencode.stable", "cli", "2.10.0-x64-0123456789ab", "opencode-cli.exe");
        Assert.Equal(newest, Find());
    }

    [Theory]
    [InlineData("ai.opencode.desktop/opencode-cli.exe")]
    [InlineData("@opencodedesktop/resources/opencode-cli.exe")]
    [InlineData("OpenCode/resources/bin/opencode-cli.exe")]
    public void FindsTheCliOfAnInstalledAppThatNeverRan(string relative)
    {
        var cli = Add(new[] { "Local", "Programs" }.Concat(relative.Split('/')).ToArray());
        Assert.Equal(cli, Find());
    }

    [Fact]
    public void FindsAStandaloneCliOnPathThenInTheUserBin()
    {
        var user = Add("User", ".opencode", "bin", "opencode.exe");
        Assert.Equal(user, Find());
        var path = Add("Path", "opencode.exe");
        Assert.Equal(path, Find());
    }

    [Fact]
    public void ReturnsNullWithoutAnInstall() => Assert.Null(Find());

    private string? Find() => WindowsOpenCodeDiscovery.FindCli(new WindowsCliFolders(
        Path.Combine(_root, "Roaming"), Path.Combine(_root, "Local"), Path.Combine(_root, "User"),
        new[] { Path.Combine(_root, "ProgramFiles"), string.Empty }, new[] { Path.Combine(_root, "Path") }));

    private string Add(params string[] parts)
    {
        var path = Path.Combine(parts.Prepend(_root).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }
}
