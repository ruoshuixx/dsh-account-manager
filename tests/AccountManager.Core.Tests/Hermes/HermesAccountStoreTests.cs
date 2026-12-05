using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Security;
using Xunit;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesAccountStoreTests : IDisposable
{
    private const string Provider = "openai-codex";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hermes-pool-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;
    private readonly BackupService _backups;
    private readonly HermesAccountStore _store;

    public HermesAccountStoreTests()
    {
        _home = Path.Combine(_root, "hermes");
        Directory.CreateDirectory(_home);
        File.WriteAllText(Path.Combine(_home, "config.yaml"), "model: {}\n");
        _backups = new BackupService(Path.Combine(_root, "backup"), Obfuscate, Obfuscate);
        _store = new HermesAccountStore(_backups, _home);
    }

    [Fact]
    public void AppendsNewPrincipalsAndPreservesExistingCredentialsAndSettings()
    {
        var existing = Row("seat1", "team-a", "member-a", "saved-refresh", priority: 7);
        existing["last_status"] = "exhausted";
        existing["last_error_reset_at"] = 4102444800L;
        existing["plugin_data"] = new JsonObject { ["new"] = true };
        var before = Seed(existing);
        var singleton = new JsonObject { ["tokens"] = Account("team-a", "singleton", "other-refresh")["tokens"]!.DeepClone() };
        before["providers"]![Provider] = singleton;
        var raw = before.ToJsonString();
        File.WriteAllText(_store.AuthPath, raw);

        // All share the same email. Workspace+member, not email or workspace alone, is the identity.
        var records = new[]
        {
            Account("team-a", "member-a", "stale-refresh", sub: "different-idp"),
            Account("team-a", "singleton", "different-singleton-refresh"),
            Account("team-b", "member-a", "second-workspace"),
            Account("team-a", "member-b", "second-member"),
            Account("team-a", "member-b", "second-member"),
        };
        var result = _store.Import(records);

        Assert.Equal(2, result.Added);
        Assert.Equal(3, result.Existing);
        Assert.Equal(raw, _backups.Read(Assert.Single(_backups.ListBackups()))!["configText"]!.GetValue<string>());
        var after = JsonNode.Parse(File.ReadAllText(_store.AuthPath))!;
        var pool = after["credential_pool"]![Provider]!.AsArray();
        Assert.Equal(3, pool.Count);
        Assert.True(JsonNode.DeepEquals(existing, pool[0]));
        Assert.True(JsonNode.DeepEquals(before["providers"], after["providers"]));
        Assert.True(JsonNode.DeepEquals(before["credential_pool"]!["other"], after["credential_pool"]!["other"]));
        Assert.Equal("other", after["active_provider"]!.GetValue<string>());
        Assert.Equal(new[] { 8, 9 }, pool.Skip(1).Select(row => row!["priority"]!.GetValue<int>()));
        Assert.Equal(new[] { "second-workspace", "second-member" }, pool.Skip(1).Select(row => row!["refresh_token"]!.GetValue<string>()));
        Assert.All(pool.Skip(1), row =>
        {
            Assert.Equal("manual:device_code", row!["source"]!.GetValue<string>());
            Assert.Equal("oauth", row["auth_type"]!.GetValue<string>());
        });
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_store.AuthPath));

        var written = File.ReadAllBytes(_store.AuthPath);
        Assert.Equal(5, _store.Import(records).Existing);
        Assert.Equal(written, File.ReadAllBytes(_store.AuthPath));
        Assert.Single(_backups.ListBackups());
    }

    [Fact]
    public void ImportsAnExpiredAccessTokenForHermesToRenewButRejectsIncompleteOrInconsistentLogins()
    {
        var invalid = Account("team", "member", "");
        var mismatch = Account("team", "member", "mismatch");
        mismatch["account_id"] = "wrong-workspace";
        var result = _store.Import([Account("team", "member", "old-refresh", expires: 100), invalid, mismatch]);
        Assert.Equal(new HermesImportResult(1, 0, 1, 1, 1, null), result);
        Assert.Equal("old-refresh", Assert.Single(_store.Logins())["refresh"]!.GetValue<string>());
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void DoesNotShadowAnInheritedPoolAndReadsTheInheritedLogin()
    {
        var rootJson = Seed(Row("root", "team", "root-member", "root-refresh", 0)).ToJsonString();
        File.WriteAllText(_store.AuthPath, rootJson);
        var profileHome = Path.Combine(_home, "profiles", "work");
        Directory.CreateDirectory(profileHome);
        File.WriteAllText(Path.Combine(profileHome, "config.yaml"), "model: {}\n");
        var profile = new HermesAccountStore(_backups, profileHome);
        Assert.Equal("root-refresh", Assert.Single(profile.Logins())["refresh"]!.GetValue<string>());
        var error = Assert.Throws<DshException>(() => profile.Import([Account("team", "new-member", "new-refresh")]));
        Assert.Contains("继承", error.Message);
        Assert.False(File.Exists(profile.AuthPath));
        Assert.Equal(rootJson, File.ReadAllText(_store.AuthPath));
    }

    [Fact]
    public void DoesNotChooseBetweenTwoRefreshTokensForTheSamePrincipal()
    {
        var result = _store.Import([Account("team", "member", "refresh-one"), Account("team", "member", "refresh-two")]);
        Assert.Equal(2, result.Conflicts);
        Assert.False(File.Exists(_store.AuthPath));
    }

    [Fact]
    public void DoesNotShadowAnInheritedSingletonFromANonstandardProfileUnderTheNativeHome()
    {
        var root = Seed();
        root["providers"]![Provider] = new JsonObject { ["tokens"] = Account("team", "old-member", "root-token")["tokens"]!.DeepClone() };
        File.WriteAllText(_store.AuthPath, root.ToJsonString());
        var home = Path.Combine(_home, "work");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.yaml"), "model: {}");
        var profile = new HermesAccountStore(_backups, home, _home);
        Assert.Equal("root-token", Assert.Single(profile.Logins())["refresh"]!.GetValue<string>());
        Assert.Contains("继承", Assert.Throws<DshException>(() => profile.Import([Account("team", "member", "new")] )).Message);
        Assert.False(File.Exists(profile.AuthPath));
    }

    [Fact]
    public void AProfileWithItsOwnPoolDoesNotListOrCopyAHiddenRootLogin()
    {
        File.WriteAllText(_store.AuthPath, Seed(Row("root", "team", "root-member", "root-token", 0)).ToJsonString());
        var home = Path.Combine(_home, "profiles", "work");
        Directory.CreateDirectory(home);
        var profile = new HermesAccountStore(_backups, home);
        File.WriteAllText(profile.AuthPath, Seed(Row("local", "team", "local-member", "local-token", 0)).ToJsonString());
        Assert.Equal("local-token", Assert.Single(profile.Logins())["refresh"]!.GetValue<string>());
        var before = File.ReadAllBytes(profile.AuthPath);
        var result = profile.Import([Account("team", "root-member", "different-root-token")]);
        Assert.Equal(1, result.InRoot);
        Assert.Equal(0, result.Existing);
        Assert.Equal(before, File.ReadAllBytes(profile.AuthPath));
    }

    [Fact]
    public void RejectsDirectoryLinksEvenIfTheyAreIntroducedAfterDestinationSelection()
    {
        if (OperatingSystem.IsWindows()) return;
        var otherHome = Path.Combine(_root, "other");
        Directory.Move(_home, otherHome);
        Directory.CreateSymbolicLink(_home, otherHome);
        Assert.Throws<DshException>(() => _store.Import([Account("team", "member", "refresh")]));
        Assert.False(File.Exists(Path.Combine(otherHome, "auth.json")));
        Assert.False(File.Exists(Path.Combine(otherHome, "auth.lock")));
    }

    [Fact]
    public void WindowsCreatesAPrivateStoreAndPreservesItsAclOnReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        _store.Import([Account("team", "member-a", "refresh-a")]);
        var file = new FileInfo(_store.AuthPath);
        var acl = file.GetAccessControl(AccessControlSections.Access);
        Assert.True(acl.AreAccessRulesProtected);
        using var identity = WindowsIdentity.GetCurrent();
        var rule = Assert.Single(acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>());
        Assert.Equal(identity.User, rule.IdentityReference);
        var before = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        _store.Import([Account("team", "member-b", "refresh-b")]);
        Assert.Equal(before, file.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access));
    }

    [Theory]
    [InlineData("{not JSON")]
    [InlineData("{\"version\":99}")]
    [InlineData("{\"version\":1,\"credential_pool\":{\"openai-codex\":false}}")]
    public void DoesNotOverwriteAnUnreadableOrUnsupportedStore(string raw)
    {
        File.WriteAllText(_store.AuthPath, raw);
        Assert.Throws<DshException>(() => _store.Import([Account("team", "member", "refresh")]));
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void DoesNotWriteWhileAnotherWriterHoldsTheHermesLock()
    {
        var before = Seed().ToJsonString();
        File.WriteAllText(_store.AuthPath, before);
        var lockPath = Path.Combine(_home, "auth.lock");
        using var peer = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            OperatingSystem.IsWindows() ? FileShare.ReadWrite : FileShare.None);
        if (OperatingSystem.IsWindows()) peer.Lock(0, 1);

        Assert.Contains("锁定", Assert.Throws<DshException>(() => _store.Import([Account("team", "member", "new-refresh")])).Message);
        Assert.Equal(before, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void LeavesStoreUnchangedWhenEncryptedBackupFails()
    {
        var before = Seed().ToJsonString();
        File.WriteAllText(_store.AuthPath, before);
        var broken = new BackupService(_backups.DirectoryPath, _ => throw new IOException("backup failed"), Obfuscate);
        Assert.Throws<IOException>(() => new HermesAccountStore(broken, _home).Import([Account("team", "member", "refresh")]));
        Assert.Equal(before, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    private static JsonObject Seed(params JsonObject[] entries) => new()
    {
        ["version"] = 1,
        ["active_provider"] = "other",
        ["providers"] = new JsonObject { ["other"] = new JsonObject { ["settings"] = "keep-me" } },
        ["credential_pool"] = new JsonObject { [Provider] = new JsonArray(entries), ["other"] = new JsonArray(new JsonObject { ["id"] = "unrelated" }) },
    };

    private static JsonObject Row(string id, string team, string member, string refresh, int priority) => new()
    {
        ["id"] = id, ["auth_type"] = "oauth", ["source"] = "manual:device_code", ["priority"] = priority,
        ["access_token"] = Token(team, member, 4102444800L, "original-idp"), ["refresh_token"] = refresh,
    };

    private static JsonObject Account(string team, string member, string refresh, long expires = 4102444800L, string sub = "new-idp") => new()
    {
        ["account_id"] = team,
        ["tokens"] = new JsonObject { ["access_token"] = Token(team, member, expires, sub), ["refresh_token"] = refresh },
    };

    private static string Token(string team, string member, long expiry, string sub)
    {
        var claims = new JsonObject
        {
            ["exp"] = expiry, ["sub"] = sub, ["email"] = "same@example.test",
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = team, ["chatgpt_user_id"] = member },
        };
        return "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".test";
    }

    private static byte[] Obfuscate(byte[] payload) => payload.Select(b => (byte)(b ^ 0xa5)).ToArray();

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
