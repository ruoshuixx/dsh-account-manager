using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Pi;
using Xunit;

namespace AccountManager.Core.Tests.Dsh;

/// <summary>pi as the switch target: its auth.json in a temp agent directory. Nothing touches a real ~/.pi.</summary>
public class PiTargetTests
{
    private static async Task<(DshFixture F, string A, string B)> SetupAsync()
    {
        var f = new DshFixture();
        var a = await f.AddCodexAsync("a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await f.AddCodexAsync("b@example.test", "acct-2", "refresh-b");
        f.Target = SwitchTarget.Pi;
        return (f, a, b);
    }

    private static JsonObject ReadPi(DshFixture f) => (JsonObject)JsonNode.Parse(File.ReadAllText(f.PiAuthPath))!;

    [Fact]
    public async Task SwitchingWritesTheChatGptLoginAndKeepsPisOtherKeys()
    {
        var (f, _, b) = await SetupAsync();
        using var _f = f;
        f.UsePi(DshFixture.PiAuthJson("a@example.test", "acct-1", "refresh-a"));
        var dshBefore = File.ReadAllBytes(f.CredentialsPath);

        var result = await f.Switch.SwitchAsync(b);

        Assert.Equal(SwitchTarget.Pi, result.Target);
        Assert.True(result.Changed);
        var root = ReadPi(f);
        var login = root["openai-codex"]!;
        Assert.Equal("oauth", login["type"]!.GetValue<string>());
        Assert.Equal("refresh-b", login["refresh"]!.GetValue<string>());
        Assert.Equal("acct-2", login["accountId"]!.GetValue<string>());
        Assert.Equal(4102444800000L, login["expires"]!.GetValue<long>());
        Assert.Equal("fake-anthropic-key", root["anthropic"]!["key"]!.GetValue<string>());
        // Only pi changed; its old file was backed up first; the lock is gone again.
        Assert.Equal(dshBefore, File.ReadAllBytes(f.CredentialsPath));
        Assert.Single(f.Backups.ListBackups());
        Assert.False(Directory.Exists(f.PiAuthPath + ".lock"));
        if (!OperatingSystem.IsWindows()) { Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(f.PiAuthPath)); }
        Assert.Equal((b, ""), await f.Targets.GetCurrentAsync(SwitchTarget.Pi));
    }

    [Fact]
    public async Task APiWithoutAuthFileGetsOneAndTheSameAccountIsNotWrittenTwice()
    {
        var (f, _, b) = await SetupAsync();
        using var _f = f;
        f.UsePi();

        Assert.True((await f.Switch.SwitchAsync(b)).Changed);
        var written = File.ReadAllBytes(f.PiAuthPath);
        var second = await f.Switch.SwitchAsync(b);

        Assert.False(second.Changed);
        Assert.Equal(written, File.ReadAllBytes(f.PiAuthPath));
    }

    [Fact]
    public async Task AMissingPiFailsClearlyAndCreatesNothing()
    {
        var (f, _, b) = await SetupAsync();
        using var _f = f;

        var ex = await Assert.ThrowsAsync<DshException>(() => f.Switch.SwitchAsync(b));

        Assert.Contains("pi", ex.Message);
        Assert.False(Directory.Exists(f.PiAgentDir));
    }

    [Fact]
    public async Task NewerTokensPiRefreshedAreAbsorbedIntoTheVaultBeforeASwitch()
    {
        var (f, a, b) = await SetupAsync();
        using var _f = f;
        // pi refreshed account B's tokens (later expiry, rotated refresh token).
        f.UsePi(DshFixture.PiAuthJson("b@example.test", "acct-2", "refresh-b-rotated", exp: 4102444900L));

        await f.Switch.SwitchAsync(a);

        var vaultB = f.Vault.FindById(b)!;
        Assert.Equal("refresh-b-rotated", VaultCredentialMapper.RefreshOf(vaultB));
        Assert.Equal("refresh-a", ReadPi(f)["openai-codex"]!["refresh"]!.GetValue<string>());
    }

    [Fact]
    public async Task AFreshLockIsWaitedForAndAStaleOneIsTakenOver()
    {
        var (f, _, b) = await SetupAsync();
        using var _f = f;
        f.UsePi(DshFixture.PiAuthJson("a@example.test", "acct-1", "refresh-a"));
        var lockDir = f.PiAuthPath + ".lock";

        // Held by a live pi: the write gives up after the wait, the file is untouched.
        Directory.CreateDirectory(lockDir);
        var before = File.ReadAllBytes(f.PiAuthPath);
        Directory.SetLastWriteTimeUtc(lockDir, DateTime.UtcNow);
        var timedOut = Assert.Throws<PiLockTimeoutException>(() => PiFileLock.Run(f.PiAuthPath, () => 1, waitMs: 150));
        Assert.Contains(".lock", timedOut.Message);
        Assert.Equal(before, File.ReadAllBytes(f.PiAuthPath));

        // Left behind by a pi that died long ago: taken over.
        Directory.SetLastWriteTimeUtc(lockDir, DateTime.UtcNow.AddMinutes(-5));
        Assert.True((await f.Switch.SwitchAsync(b)).Changed);
        Assert.False(Directory.Exists(lockDir));
    }

    [Fact]
    public void TheAgentDirectoryFollowsTheSettingThenPiCodingAgentDirThenHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "pi-home");
        Assert.Equal(Path.Combine(home, ".pi", "agent"), new PiAuthStore(env: _ => null, userHome: () => home).AgentDir);
        Assert.Equal(Path.Combine(home, "custom"), new PiAuthStore(env: n => n == "PI_CODING_AGENT_DIR" ? "~/custom" : null, userHome: () => home).AgentDir);
        Assert.Equal(Path.GetFullPath(Path.Combine(home, "set")),
            new PiAuthStore(env: _ => "/elsewhere", userHome: () => home, dirOverride: () => Path.Combine(home, "set")).AgentDir);
    }
}
