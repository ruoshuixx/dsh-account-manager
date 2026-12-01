using AccountManager.Core.Pi;
using AccountManager.Core.Sharing;
using Xunit;
namespace AccountManager.Core.Tests.Dsh;
public class OmpIntegrationTests
{
    // Opt-in: exercise the native executable, isolated from the user's OMP and credentials.
    [Fact]
    public async Task NativeCliSwitchesAccountsAndSyncsProviderLifecycle()
    {
        var binary = Environment.GetEnvironmentVariable("OMP_TEST_BINARY");
        if (!OperatingSystem.IsLinux() || binary is null) return;
        using var f = new DshFixture();
        var wrapper = Path.Combine(f.Root, "omp"); var dir = Path.Combine(f.Root, ".omp", "agent");
        Directory.CreateDirectory(dir);
        File.WriteAllText(wrapper, $"#!/bin/sh\nexport HOME='{f.Root}' PI_CODING_AGENT_DIR='{dir}'\nexec '{binary}' \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(wrapper, "auth export") { RedirectStandardOutput = true })) { p!.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        var store = new OmpStore(f.Backups, wrapper);
        var a = await f.AddCodexAsync("a@example.test", "acct-1", "refresh-a", activate: true); var b = await f.AddCodexAsync("a@example.test", "acct-2", "refresh-b");
        var first = f.Vault.FindById(a)!; var second = f.Vault.FindById(b)!;
        Assert.Equal(2, store.SyncAccounts([first, second]));
        var backups = f.Backups.ListBackups().Count();
        Assert.Equal(1, store.SyncAccounts([first]));
        Assert.Equal(backups, f.Backups.ListBackups().Count());
        Assert.Equal(2, store.Logins().Count);
        var newer = first.DeepClone().AsObject();
        newer["expires"] = AccountManager.Core.Dsh.VaultCredentialMapper.ExpiresOf(first) + 60000;
        newer["tokens"]!["refresh_token"] = "rotated-test-token";
        Assert.Equal(1, store.SyncAccounts([newer]));
        Assert.Equal(2, store.SyncAccounts([first, second]));
        Assert.Contains(store.Logins(), g => (string?)g["refresh"] == "rotated-test-token");
        Assert.Contains(store.Logins(), g => (string?)g["refresh"] == "refresh-b");
        var api = new SharedApi("fixture", "Fixture", "https://example.test/v1", true, new[] { new SharedModel("tiny", "Tiny", null) }, "test-key");
        var (ids, changed) = store.Sync(new[] { api }, Array.Empty<string>()); Assert.True(changed); Assert.False(store.Sync(new[] { api }, ids).Item2);
        var path = Path.Combine(dir, "models.yml"); Assert.DoesNotContain(api.Key, File.ReadAllText(path)); Assert.Contains("openai-responses", File.ReadAllText(path)); Assert.True(store.Sync(Array.Empty<SharedApi>(), ids).Item2); Assert.DoesNotContain("dsh-managed-fixture", File.ReadAllText(path));
    }
}
