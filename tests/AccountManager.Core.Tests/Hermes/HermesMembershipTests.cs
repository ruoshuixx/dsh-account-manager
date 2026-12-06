using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Security;
using Xunit;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesMembershipTests
{
    private const string Codex = "openai-codex";

    [Fact]
    public void MembershipUsesInheritedEffectivePoolAndPrincipalRatherThanWorkspaceOrEmailAlone()
    {
        using var fixture = new DshFixture();
        var root = Path.Combine(fixture.Root, "target");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "config.yaml"), "model: {}\n");
        var store = new HermesAccountStore(fixture.Backups, root);
        Assert.Equal(2, store.Import([Record("one", "team", "one", "old"), Record("two", "team", "two", "other")]).Added);
        var bytes = File.ReadAllBytes(store.AuthPath);

        var home = Path.Combine(root, "profiles", "child");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.yaml"), "model: {}\n");
        var profile = new HermesAccountStore(fixture.Backups, home);
        var (count, ids) = profile.ReadMembership([
            Record("local-stale", "team", "one", "different"),
            Record("also-team", "team", "three", "new"),
            Record("different-workspace", "other-team", "one", "other-new"),
        ]);
        Assert.Equal(2, count); // includes the root's second login absent from the local vault
        Assert.Equal("local-stale", Assert.Single(ids));
        Assert.False(File.Exists(profile.AuthPath));
        Assert.Equal(bytes, File.ReadAllBytes(store.AuthPath));
    }

    [Fact]
    public void UnconfiguredHomeIsNotReportedAsAnEmptyAvailablePool()
    {
        using var fixture = new DshFixture();
        var store = new HermesAccountStore(fixture.Backups, Path.Combine(fixture.Root, "unconfigured"));
        Assert.Contains("未找到 Hermes 配置", Assert.Throws<DshException>(() => store.ReadMembership([])).Message);
        Assert.False(Directory.Exists(Path.GetDirectoryName(store.AuthPath)));
    }

    [Fact]
    public void OrderedPoolMapsPrincipalsAndUnknownRowsFromRootWithoutWriting()
    {
        using var fixture = new DshFixture();
        var root = CreateStore(fixture);
        var profile = CreateStore(fixture, "work");
        var state = Seed(
            Row("late", 9, "two", "saved-two"),
            Row("unknown", 3, "unknown", "saved-unknown"),
            Row("first", -2, "one", "saved-one"));
        state["providers"]![Codex] = Singleton("legacy", "saved-legacy");
        var raw = state.ToJsonString();
        File.WriteAllText(root.AuthPath, raw);
        var records = new[]
        {
            Record("local-two", "team", "two", "different-two"),
            Record("same-email", "team", "absent", "different"),
            Record("local-legacy", "team", "legacy", "different-legacy"),
            Record("local-one", "team", "one", "different-one"),
            Record("wrong-team", "different-team", "unknown", "wrong"),
        };

        var owned = root.ReadCodexPool(records);
        Assert.True(owned.Order.CanReorder);
        Assert.True(owned.CanJoin);
        Assert.Equal("local-legacy", owned.SingletonLocalId);
        Assert.Equal(["first", "unknown", "late"], owned.Order.Members.Select(x => x.Id));
        Assert.Equal(
            [new("first", "local-one", true), new("unknown", null, true), new("late", "local-two", true)],
            owned.Members);

        var inherited = profile.ReadCodexPool(records);
        Assert.False(inherited.Order.CanReorder);
        Assert.Contains("继承", inherited.Order.Hint);
        Assert.False(inherited.CanJoin);
        Assert.Equal("local-legacy", inherited.SingletonLocalId);
        Assert.Equal(owned.Members.Select(x => x with { CanRemove = false }), inherited.Members);
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("first"));
        Assert.False(File.Exists(profile.AuthPath));
        Assert.False(File.Exists(Path.ChangeExtension(profile.AuthPath, ".lock")));
        Assert.False(File.Exists(Path.ChangeExtension(root.AuthPath, ".lock")));
        Assert.Equal(raw, File.ReadAllText(root.AuthPath));
        Assert.Empty(fixture.Backups.ListBackups());
    }

    [Fact]
    public void SingletonOnlyReadsAsLegacyAndBlocksJoiningFromAnInheritingProfile()
    {
        using var fixture = new DshFixture();
        var root = CreateStore(fixture);
        var profile = CreateStore(fixture, "work");
        var state = Seed();
        state["providers"]![Codex] = Singleton("legacy", "saved-legacy");
        File.WriteAllText(root.AuthPath, state.ToJsonString());
        var records = new[] { Record("local-legacy", "team", "legacy", "different-legacy") };

        var owned = root.ReadCodexPool(records);
        Assert.False(owned.Order.CanReorder);
        Assert.Empty(owned.Members);
        Assert.True(owned.CanJoin);
        Assert.Equal("local-legacy", owned.SingletonLocalId);

        var inherited = profile.ReadCodexPool(records);
        Assert.False(inherited.Order.CanReorder);
        Assert.Contains("继承", inherited.Order.Hint);
        Assert.Empty(inherited.Members);
        Assert.False(inherited.CanJoin);
        Assert.Equal("local-legacy", inherited.SingletonLocalId);
    }

    [Fact]
    public void RemovalChecksCurrentManualSourceAndSingletonAndBacksUpExactProfileBytes()
    {
        using var fixture = new DshFixture();
        var root = CreateStore(fixture);
        var profile = CreateStore(fixture, "work");
        var rootRaw = Seed(Row("root", 0, "root", "root-token")).ToJsonString();
        File.WriteAllText(root.AuthPath, rootRaw);
        var manual = Row("manual", 9, "one", "saved-one", "MaNuAl:device_code");
        var automatic = Row("automatic", 3, "two", "saved-two", "device_code");
        var singleton = Row("singleton", 6, "legacy", "saved-legacy");
        var state = Seed(manual, automatic, singleton);
        state["providers"]![Codex] = Singleton("legacy", "earlier-legacy");
        state["credential_pool"]!["openrouter"] = new JsonArray(new JsonObject { ["id"] = "unrelated" });
        var raw = state.ToJsonString();
        File.WriteAllText(profile.AuthPath, raw);
        var snapshot = profile.ReadCodexPool([Record("local-legacy", "team", "legacy", "different-legacy")]);
        Assert.Equal("manual", Assert.Single(snapshot.Members, x => x.CanRemove).Id);
        Assert.Null(snapshot.SingletonLocalId);

        // Even with a successful preview, a duplicate ID or a changed source must not remove a row.
        var target = state["credential_pool"]![Codex]!.AsArray();
        target.Add(manual.DeepClone());
        File.WriteAllText(profile.AuthPath, state.ToJsonString());
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("manual"));
        target.RemoveAt(target.Count - 1);
        manual["source"] = "device_code";
        File.WriteAllText(profile.AuthPath, state.ToJsonString());
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("manual"));
        manual["source"] = "MaNuAl:device_code";
        File.WriteAllText(profile.AuthPath, raw);
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("automatic"));
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("singleton"));
        Assert.Throws<DshException>(() => profile.RemoveCodexMember("root"));
        Assert.Equal(raw, File.ReadAllText(profile.AuthPath));
        Assert.Empty(fixture.Backups.ListBackups());

        var broken = new BackupService(fixture.Backups.DirectoryPath,
            _ => throw new CryptographicException("private error"), _ => throw new InvalidOperationException());
        var removal = new HermesAccountStore(broken, Path.GetDirectoryName(profile.AuthPath)!, Path.GetDirectoryName(root.AuthPath)!);
        var error = Assert.Throws<DshException>(() => removal.RemoveCodexMember("manual"));
        Assert.Contains("备份", error.Message);
        Assert.DoesNotContain("private error", error.ToString());
        Assert.Equal(raw, File.ReadAllText(profile.AuthPath));

        profile.RemoveCodexMember("manual");
        var backup = fixture.Backups.Read(Assert.Single(fixture.Backups.ListBackups()))!;
        Assert.Equal(profile.AuthPath, backup["configPath"]!.GetValue<string>());
        Assert.Equal(raw, backup["configText"]!.GetValue<string>());
        target.RemoveAt(0);
        var written = JsonNode.Parse(File.ReadAllText(profile.AuthPath))!.AsObject();
        Assert.True(written.Remove("updated_at"));
        Assert.True(JsonNode.DeepEquals(state, written));
        Assert.Equal(rootRaw, File.ReadAllText(root.AuthPath));
        Assert.False(File.Exists(Path.ChangeExtension(root.AuthPath, ".lock")));
    }

    [Fact]
    public void MapsCompleteOrderKeepingUnknownAndUnstagedSlotsAndAppendingImports()
    {
        using var fixture = new DshFixture();
        var store = CreateStore(fixture);
        var state = Seed(Row("a", 0, "alpha", "a-token"), Row("new-a", 1, "import-a", "new-a-token"),
            Row("unknown", 2, "unknown", "unknown-token"), Row("keep", 3, "keep", "keep-token"),
            Row("b", 4, "beta", "b-token"), Row("new-b", 5, "import-b", "new-b-token"));
        File.WriteAllText(store.AuthPath, state.ToJsonString());
        var pool = store.ReadCodexPool(
            [
                Record("alpha", "team", "alpha", "fresh-a"), Record("beta", "team", "beta", "fresh-b"),
                Record("keep", "team", "keep", "fresh-k"), Record("import-a", "team", "import-a", "fresh-na"),
                Record("import-b", "team", "import-b", "fresh-nb"),
            ]);
        var added = new HashSet<string>(["import-a", "import-b"], StringComparer.Ordinal);
        Assert.Equal(["b", "unknown", "keep", "a", "new-b", "new-a"],
            pool.MapOrder(["import-b", "beta", "import-a", "alpha"], added));
        Assert.Throws<DshException>(() => pool.MapOrder(["import-a", "import-b", "missing"], added));
        Assert.Throws<DshException>(() => pool.MapOrder(["import-a", "import-b", "alpha", "alpha"], added));

        var ambiguous = pool with { Members = [..pool.Members, new("duplicate-entry", "alpha", false)] };
        Assert.Throws<DshException>(() => ambiguous.MapOrder(["alpha"], new HashSet<string>()));
    }

    [Fact]
    public void RepeatedPersistedLoginMapsOnceAndCannotBeRemovedThroughThatAccount()
    {
        using var fixture = new DshFixture();
        var store = CreateStore(fixture);
        var state = Seed(Row("second", 10, "one", "saved-new"), Row("first", 0, "one", "saved-old"));
        File.WriteAllText(store.AuthPath, state.ToJsonString());
        var pool = store.ReadCodexPool([Record("local", "team", "one", "vault-generation")]);
        Assert.Equal([new("first", "local", false), new("second", null, true)], pool.Members);
    }

    private static HermesAccountStore CreateStore(DshFixture fixture, string? profile = null)
    {
        var root = Path.Combine(fixture.Root, "hermes");
        var home = profile is null ? root : Path.Combine(root, "profiles", profile);
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.yaml"), "model: {}\n");
        return new(fixture.Backups, home, root);
    }

    private static JsonObject Seed(params JsonObject[] rows) => new()
    {
        ["version"] = 1,
        ["providers"] = new JsonObject(),
        ["credential_pool"] = new JsonObject { [Codex] = new JsonArray(rows) },
    };

    private static JsonObject Row(string id, long priority, string subject, string refresh, string source = "manual")
    {
        var tokens = Record(id, "team", subject, refresh)["tokens"]!.AsObject();
        return new JsonObject
        {
            ["id"] = id, ["priority"] = priority, ["source"] = source, ["auth_type"] = "oauth",
            ["access_token"] = tokens["access_token"]!.DeepClone(), ["refresh_token"] = refresh,
        };
    }

    private static JsonObject Singleton(string subject, string refresh)
        => new() { ["tokens"] = Record("singleton", "team", subject, refresh)["tokens"]!.DeepClone() };

    private static JsonObject Record(string id, string org, string subject, string refresh)
    {
        var claims = new JsonObject
        {
            ["sub"] = subject, ["email"] = "shared@example.test", ["exp"] = 4102444800L, ["jti"] = refresh,
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = org },
        };
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new JsonObject
        {
            ["id"] = id, ["email"] = "shared@example.test", ["account_id"] = org,
            ["tokens"] = new JsonObject { ["access_token"] = "eyJhbGciOiJub25lIn0." + payload + ".sig", ["refresh_token"] = refresh },
        };
    }
}
