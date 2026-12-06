using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Security;
using Xunit;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesPoolOrderTests : IDisposable
{
    private const string Codex = "openai-codex";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "hermes-order-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _backupKey = RandomNumberGenerator.GetBytes(32);
    private readonly string _home;
    private readonly BackupService _backups;
    private readonly HermesAccountStore _store;

    public HermesPoolOrderTests()
    {
        _home = Path.Combine(_temp, "hermes");
        Directory.CreateDirectory(_home);
        _backups = new BackupService(Path.Combine(_temp, "backup"), SealBackup, OpenBackup);
        _store = new HermesAccountStore(_backups, _home, _home);
    }

    [Theory]
    [InlineData(Codex)]
    [InlineData("dsh-team-endpoint")]
    [InlineData("custom:team-gateway")]
    public void ReordersExactPoolKeyWithoutOverwritingLatestRowState(string provider)
    {
        var seeded = Row("seed", 4, provider == Codex ? "device_code" : "env:TEAM_API_KEY");
        seeded.Remove("access_token"); // Native borrowed rows may persist only a source reference.
        var first = Row("first", -2);
        var second = Row("second"); // Native default priority is zero, tied with the following row.
        var third = Row("third", 0);
        var store = Seed((provider, new JsonArray(seeded, first, second, third)),
            ("unowned", new JsonArray(Row("other", 82))));
        store["providers"]!["dsh-team-endpoint"] = new JsonObject { ["label"] = "Team Gateway" };
        store["suppressed_sources"] = new JsonObject { ["unowned"] = new JsonArray("env:OLD_KEY") };
        Save(_store, store);
        var original = Pool(provider);
        Assert.Equal(["first", "second", "third", "seed"], Ids(original));
        Assert.True(original.CanReorder);

        // Hermes refreshed another generation of the same IDs after the preview.
        first["access_token"] = "latest access value";
        first["refresh_token"] = "latest refresh value";
        first["last_status"] = "exhausted";
        first["last_error_reset_at"] = 4102444800L;
        first["request_count"] = 17;
        first["model_cooldowns"] = new JsonObject { ["model"] = 4102444800L };
        first["plugin_data"] = new JsonObject { ["kept"] = true };
        var latest = Save(_store, store);
        var configPath = Path.Combine(_home, "config.yaml");
        const string configText = "credential_pool_strategies:\n  unrelated: round_robin\n";
        File.WriteAllText(configPath, configText);
        var order = new[] { "seed", "third", "first", "second" };
        _store.WriteCredentialOrder(original, order);

        var written = JsonNode.Parse(File.ReadAllText(_store.AuthPath))!.AsObject();
        Assert.Equal(order, Ids(Pool(provider)));
        var expectedRows = new[] { seeded, third, first, second };
        var target = written["credential_pool"]![provider]!.AsArray();
        for (var i = 0; i < expectedRows.Length; i++)
        {
            var expected = expectedRows[i].DeepClone();
            expected["priority"] = i;
            Assert.True(JsonNode.DeepEquals(expected, target[i]));
        }
        Assert.True(written.Remove("updated_at"));
        written["credential_pool"]![provider] = store["credential_pool"]![provider]!.DeepClone();
        Assert.True(JsonNode.DeepEquals(store, written));
        Assert.Equal(configText, File.ReadAllText(configPath));
        var backup = Assert.Single(_backups.ListBackups());
        Assert.Equal(latest, _backups.Read(backup)!["configText"]!.GetValue<string>());
        Assert.DoesNotContain("latest refresh value", Encoding.UTF8.GetString(File.ReadAllBytes(backup)));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_store.AuthPath));
    }

    [Fact]
    public void DistinguishesProviderSlugsAndGivesSafeIdentityAndSeedLabels()
    {
        var account = Row("acct", 1, "manual:device_code");
        account["auth_type"] = "oauth";
        account["access_token"] = Token("seat@example.test", "team-workspace");
        account["label"] = "Work account";
        var env = Row("seed", 0, "env:TEAM_API_KEY");
        env["label"] = "TEAM_API_KEY";
        env.Remove("access_token");
        var store = Seed((Codex, new JsonArray(account)), ("dsh-team", new JsonArray(env)),
            ("custom:team-gateway", new JsonArray(Row("legacy"))));
        store["providers"]!["dsh-team"] = new JsonObject { ["label"] = "Team Gateway" };
        store["providers"]!["xai-oauth"] = new JsonObject { ["tokens"] = new JsonObject { ["access_token"] = "singleton only" } };
        Save(_store, store);

        var pools = _store.ReadCredentialPools().ToDictionary(pool => pool.Provider);
        Assert.Equal(3, pools.Count);
        var label = Assert.Single(pools[Codex].Members).Label;
        Assert.Contains("Work account", label);
        Assert.Contains("seat@example.test", label);
        Assert.Contains("team-workspace", label);
        Assert.Equal("TEAM_API_KEY", Assert.Single(pools["dsh-team"].Members).Label);
        Assert.Equal("legacy", Assert.Single(pools["custom:team-gateway"].Members).Id);
        Assert.False(File.Exists(Path.ChangeExtension(_store.AuthPath, ".lock")));
    }

    [Fact]
    public void HidesSecretsAndUntrustedPresentationWithoutBlockingValidOrder()
    {
        var rows = new JsonArray();
        var forged = Token("copied@example.test", "sk-hidden-workspace");
        var badLabels = new[]
        {
            "copied@example.test", "Contains hidden key here", "A header value", "HeaderOnlySecret", "sk-unrecorded-test-secret",
            "<script>Work</script>", "Work\u202e label", "Work\x1b[31m", "Authorization: Bearer anything", forged,
        };
        for (var i = 0; i < badLabels.Length; i++)
        {
            var row = Row($"row{i}", i);
            row["label"] = badLabels[i];
            rows.Add(row);
        }
        rows[0]!["auth_type"] = "oauth";
        rows[0]!["access_token"] = forged;
        rows[1]!["plugin"] = new JsonObject { ["customHeaders"] = new JsonObject { ["X-Test"] = "A header value" } };
        var store = Seed((Codex, rows), ("api", new JsonArray(new JsonObject { ["id"] = "unowned", ["apiKey"] = "hidden key" })));
        store["providers"]!["api"] = new JsonObject
        {
            ["token"] = "copied@example.test",
            ["headers"] = new JsonObject { ["Authorization"] = "Bearer HeaderOnlySecret" },
        };
        Save(_store, store);
        var pool = Pool(Codex);
        Assert.True(pool.CanReorder);
        for (var i = 0; i < badLabels.Length; i++) Assert.EndsWith($"#{i + 1}", pool.Members[i].Label);
        Assert.DoesNotContain("sk-hidden-workspace", pool.Members[0].Label);
        var error = Assert.Throws<DshException>(() => _store.WriteCredentialOrder(pool, [.. Ids(pool).SkipLast(1), forged]));
        Assert.DoesNotContain(forged, error.ToString());
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void AppliesAnthropicManualFirstAndNativeSeedRankWithLabelTieBreak()
    {
        var unknownA = Row("unknown-alpha", 0, "plugin-alpha");
        unknownA["label"] = "Alpha";
        var unknownZ = Row("unknown-zulu", 0, "plugin-zulu");
        unknownZ["label"] = "Zulu";
        var raw = Save(_store, Seed(("anthropic", new JsonArray(
            Row("api", -10, "env:ANTHROPIC_API_KEY"), Row("default-manual", 8, source: null),
            Row("pkce", -2, "hermes_pkce"), unknownZ, Row("cli", -3, "claude_code"),
            Row("shell", 50, "env:ANTHROPIC_TOKEN"), Row("oauth", 99, "env:CLAUDE_CODE_OAUTH_TOKEN"),
            Row("explicit-manual", 1, "Manual:device_code"), unknownA))));
        var pool = Pool("anthropic");
        Assert.True(pool.CanReorder);
        Assert.Equal(["explicit-manual", "default-manual", "shell", "oauth", "pkce", "cli", "api", "unknown-alpha", "unknown-zulu"], Ids(pool));
        Assert.Contains("来源", Assert.Throws<DshException>(() => _store.WriteCredentialOrder(pool, Ids(pool).Reverse().ToArray())).Message);
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());

        var allowed = new[] { "default-manual", "explicit-manual", "shell", "oauth", "pkce", "cli", "api", "unknown-zulu", "unknown-alpha" };
        _store.WriteCredentialOrder(pool, allowed);
        Assert.Equal(allowed, Ids(Pool("anthropic")));
    }

    [Fact]
    public void InheritsPerProviderButNeverWritesRootOrMaterializesAMissingProfile()
    {
        var rawRoot = Save(_store, Seed((Codex, new JsonArray(Row("root-a"), Row("root-b"))),
            ("dsh-api", new JsonArray(Row("root-1"), Row("root-2")))));
        var rootPool = Pool(Codex);
        var home = Path.Combine(_home, "profiles", "work");
        var profile = new HermesAccountStore(_backups, home, _home);
        var inherited = Assert.Single(profile.ReadCredentialPools(), pool => pool.Provider == Codex);
        Assert.Equal(Ids(rootPool), Ids(inherited));
        Assert.False(inherited.CanReorder);
        Assert.Contains("继承", inherited.Hint);
        Assert.Throws<DshException>(() => profile.WriteCredentialOrder(inherited, ["root-b", "root-a"]));
        Assert.Throws<DshException>(() => profile.WriteCredentialOrder(rootPool, ["root-b", "root-a"]));
        Assert.False(Directory.Exists(home));

        Directory.CreateDirectory(home);
        Save(profile, Seed((Codex, new JsonArray()), ("dsh-api", new JsonArray(Row("local-1"), Row("local-2")))));
        var pools = profile.ReadCredentialPools().ToDictionary(pool => pool.Provider);
        Assert.Equal(["root-a", "root-b"], Ids(pools[Codex]));
        Assert.False(pools[Codex].CanReorder);
        Assert.Equal(["local-1", "local-2"], Ids(pools["dsh-api"]));
        Assert.True(pools["dsh-api"].CanReorder);
        profile.WriteCredentialOrder(pools["dsh-api"], ["local-2", "local-1"]);
        Assert.Equal(["local-2", "local-1"], Ids(Assert.Single(profile.ReadCredentialPools(), pool => pool.Provider == "dsh-api")));
        Assert.Equal(rawRoot, File.ReadAllText(_store.AuthPath));
        Assert.False(File.Exists(Path.ChangeExtension(_store.AuthPath, ".lock")));
    }

    [Theory]
    [InlineData("[]", "没有")]
    [InlineData("[{\"id\":\"one\"}]", "一个")]
    [InlineData("[{\"id\":\"ok\"},{}]", "ID")]
    [InlineData("[{\"id\":\"ok\"},{\"id\":\" \"}]", "ID")]
    [InlineData("[{\"id\":\"same\"},{\"id\":\"same\"}]", "ID")]
    [InlineData("[{\"id\":\"ok\"},{\"id\":4}]", "ID")]
    [InlineData("[{\"id\":\"ok\"},{\"id\":\"bad\",\"priority\":null}]", "格式")]
    [InlineData("[{\"id\":\"ok\"},{\"id\":\"bad\",\"priority\":\"not a priority\"}]", "格式")]
    [InlineData("[null,{\"id\":\"ok\"}]", "格式")]
    [InlineData("false", "格式")]
    public void DiagnosesNonReorderableRowsWithoutTouchingOtherPools(string node, string hint)
    {
        var raw = Save(_store, Seed((Codex, JsonNode.Parse(node)), ("openrouter", new JsonArray(Row("first"), Row("second")))));
        var pool = Pool(Codex);
        Assert.False(pool.CanReorder);
        Assert.Contains(hint, pool.Hint);
        Assert.Equal(pool.Members.Count, Ids(pool).Distinct().Count());
        Assert.True(Pool("openrouter").CanReorder);
        Assert.Throws<DshException>(() => _store.WriteCredentialOrder(pool, Ids(pool)));
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void DiagnosesAnthropicPoolWhenAllPositionsAreFixedBySource()
    {
        var raw = Save(_store, Seed(("anthropic", new JsonArray(Row("manual"), Row("seed", -1, "env:ANTHROPIC_API_KEY")))));
        var pool = Pool("anthropic");
        Assert.Equal(["manual", "seed"], Ids(pool));
        Assert.False(pool.CanReorder);
        Assert.Contains("来源", pool.Hint);
        Assert.Throws<DshException>(() => _store.WriteCredentialOrder(pool, ["seed", "manual"]));
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
    }

    [Theory]
    [InlineData("[{\"id\":\"a\"},{\"id\":\"b\"},{\"id\":\"added\"}]")]
    [InlineData("[{\"id\":\"a\"}]")]
    [InlineData("[{\"id\":\"a\"},{\"id\":\"replacement\"}]")]
    [InlineData("[{\"id\":\"a\"},{\"id\":\"b\",\"priority\":-1}]")]
    [InlineData("[{\"id\":\"a\"},{\"id\":\"a\"}]")]
    [InlineData("[{\"id\":\"a\"},{}]")]
    [InlineData("[]")]
    public void RejectsAStaleSnapshotWhenMembershipOrEffectiveOrderChanges(string changed)
    {
        Save(_store, Seed((Codex, new JsonArray(Row("a"), Row("b")))));
        var original = Pool(Codex);
        var latest = Save(_store, Seed((Codex, JsonNode.Parse(changed))));
        Assert.Contains("刷新", Assert.Throws<DshException>(() => _store.WriteCredentialOrder(original, ["b", "a"])).Message);
        Assert.Equal(latest, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void LeavesTheStoreUntouchedForNoOpAndInvalidPermutations()
    {
        var raw = Save(_store, Seed((Codex, new JsonArray(Row("a", 10), Row("b", 2)))));
        var original = Pool(Codex);
        _store.WriteCredentialOrder(original, ["b", "a"]);
        Assert.Throws<DshException>(() => _store.WriteCredentialOrder(original, ["b"]));
        Assert.Throws<DshException>(() => _store.WriteCredentialOrder(original, ["a", "a"]));
        Assert.Throws<DshException>(() => _store.WriteCredentialOrder(original, ["a", "unknown"]));
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void RespectsAuthLockAndDoesNotWriteWithoutEncryptedBackup()
    {
        var raw = Save(_store, Seed((Codex, new JsonArray(Row("a"), Row("b")))));
        var original = Pool(Codex);
        using (var peer = new FileStream(Path.ChangeExtension(_store.AuthPath, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                   OperatingSystem.IsWindows() ? FileShare.ReadWrite : FileShare.None))
        {
            if (OperatingSystem.IsWindows()) peer.Lock(0, 1);
            Assert.Contains("锁定", Assert.Throws<DshException>(() => _store.WriteCredentialOrder(original, ["b", "a"])).Message);
            Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        }
        var broken = new BackupService(_backups.DirectoryPath, _ => throw new CryptographicException("sensitive error"), OpenBackup);
        var error = Assert.Throws<DshException>(() => new HermesAccountStore(broken, _home, _home).WriteCredentialOrder(original, ["b", "a"]));
        Assert.DoesNotContain("sensitive error", error.ToString());
        Assert.Contains("备份", error.Message);
        Assert.Equal(raw, File.ReadAllText(_store.AuthPath));
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void DoesNotRecreateAProfileRemovedDuringBackup()
    {
        Save(_store, Seed((Codex, new JsonArray(Row("a"), Row("b")))));
        var original = Pool(Codex);
        var moved = Path.Combine(_temp, "removed-home");
        var backups = new BackupService(_backups.DirectoryPath, bytes =>
        {
            Directory.Move(_home, moved);
            return SealBackup(bytes);
        }, OpenBackup);
        if (OperatingSystem.IsWindows()) return; // The native lock file handle also blocks renaming the directory.
        Assert.Throws<DshException>(() => new HermesAccountStore(backups, _home, _home).WriteCredentialOrder(original, ["b", "a"]));
        Assert.False(Directory.Exists(_home));
        Assert.True(File.Exists(Path.Combine(moved, "auth.json")));
    }

    private HermesCredentialPool Pool(string provider) => Assert.Single(_store.ReadCredentialPools(), pool => pool.Provider == provider);
    private static string[] Ids(HermesCredentialPool pool) => pool.Members.Select(member => member.Id).ToArray();

    private static JsonObject Seed(params (string Provider, JsonNode? Pool)[] pools) => new()
    {
        ["version"] = 1,
        ["active_provider"] = "unowned",
        ["providers"] = new JsonObject(),
        ["credential_pool"] = new JsonObject(pools.Select(pair => KeyValuePair.Create(pair.Provider, pair.Pool))),
    };

    private static JsonObject Row(string id, int? priority = null, string? source = "manual")
    {
        var row = new JsonObject { ["id"] = id, ["auth_type"] = "api_key", ["access_token"] = $"fixture key for {id}" };
        if (source is not null) row["source"] = source;
        if (priority.HasValue) row["priority"] = priority.Value;
        return row;
    }

    private static string Save(HermesAccountStore store, JsonObject json)
    {
        var raw = json.ToJsonString();
        File.WriteAllText(store.AuthPath, raw);
        return raw;
    }

    private static string Token(string email, string workspace)
    {
        var payload = new JsonObject
        {
            ["https://api.openai.com/profile"] = new JsonObject { ["email"] = email },
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = workspace },
        };
        return "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fixture";
    }

    private byte[] SealBackup(byte[] clear)
    {
        using var aes = new AesGcm(_backupKey, 16);
        var payload = new byte[28 + clear.Length];
        RandomNumberGenerator.Fill(payload.AsSpan(0, 12));
        aes.Encrypt(payload.AsSpan(0, 12), clear, payload.AsSpan(28), payload.AsSpan(12, 16));
        return payload;
    }

    private byte[] OpenBackup(byte[] payload)
    {
        using var aes = new AesGcm(_backupKey, 16);
        var clear = new byte[payload.Length - 28];
        aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), clear);
        return clear;
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);
}
