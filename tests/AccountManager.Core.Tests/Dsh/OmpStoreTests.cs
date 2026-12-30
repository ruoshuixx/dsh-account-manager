using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Pi;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AccountManager.Core.Tests.Dsh;

public class OmpStoreTests
{
    [Fact]
    public void RotationReplacesManagedPoliciesAndKeepsOtherEntriesIntact()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        const string foreignProvider = """{"provider":"other","account":{"email":"A@example.test","orgId":"selected"},"extra":{"value":"quote \" and %PATH%! ^ & 零"}}""";
        const string foreignWorkspace = """{"provider":"openai-codex","account":{"email":"A@example.test","orgId":"Foreign"},"priority":1,"extra":[1,null,true]}""";
        const string missingOrg = """{"provider":"openai-codex","account":{"email":"A@example.test"},"priority":2}""";
        cli.Seed("auth.accountPolicies", $$"""
            [{{foreignProvider}},
             {"provider":"openai-codex","account":{"email":"A@example.test","orgId":"selected"},"priority":2},
             {"provider":"openai-codex","account":{"email":"A@example.test","orgId":"clear"},"priority":3},
             {"provider":"openai-codex","account":{"email":"A@example.test","orgId":"active"},"reservePct":8},
             {{foreignWorkspace}},{{missingOrg}}]
            """);
        cli.Seed("export.json", """
            {"credentials":[{"provider":"openai-codex","credential":{"type":"oauth","email":"a@example.test","orgId":"active"}}]}
            """);
        var store = cli.Store;
        var before = store.ReadRotation();
        Assert.Equal(10, before.DefaultReservePct);
        Assert.Equal("confirm", before.ReservePolicy);
        Assert.Equal(new OmpAccountPolicy("A@example.test", "selected", 2, null, null), before.Accounts[0]);
        Assert.Equal(new[] { "selected", "clear", "active", "Foreign" }, before.Accounts.Select(a => a.OrgId));

        var rotation = new OmpRotation([
            new("a@example.test", "selected", 7, null, 40), new("a@example.test", "clear", null, null, null),
            new("b@example.test", "new", null, 15, null), new("b@example.test", "empty", null, null, null),
        ], 10, "auto");
        store.WriteRotation(rotation);
        var expected = JsonNode.Parse($$"""
            [{{foreignProvider}},
             {"provider":"openai-codex","account":{"email":"A@example.test","orgId":"selected"},"priority":7,"reclaimAbovePct":40},
             {"provider":"openai-codex","account":{"email":"A@example.test","orgId":"active"},"reservePct":8},
             {{foreignWorkspace}},{{missingOrg}},
             {"provider":"openai-codex","account":{"email":"b@example.test","orgId":"new"},"reservePct":15}]
            """);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(cli.Read("auth.accountPolicies"))));
        Assert.Equal(new[] { "auth.accountPolicies", "retry.usageReservePolicy" }, cli.Writes);
        var backup = cli.Backups.Read(Assert.Single(cli.Backups.ListBackups()))!;
        Assert.Equal(cli.PathOf("config.yml"), (string?)backup["configPath"]);
        Assert.Equal("# original comment\n", (string?)backup["configText"]);

        store.WriteRotation(rotation);
        Assert.Equal(new[] { "auth.accountPolicies", "retry.usageReservePolicy" }, cli.Writes);
        Assert.Single(cli.Backups.ListBackups());
        cli.Seed("retry.usageReservePct", "30");
        store.WriteRotation(rotation with { ReservePolicy = "confirm" });
        Assert.Equal(30, store.ReadRotation().DefaultReservePct);
        cli.Seed("retry.usageReservePct", "45");
        Assert.Contains("回切", Assert.Throws<DshException>(() => store.WriteRotation(rotation)).Message);
        Assert.Equal("confirm", store.ReadRotation().ReservePolicy);
    }

    [Theory]
    [InlineData(-1, "confirm", null, null, "默认保留")]
    [InlineData(101, "confirm", null, null, "默认保留")]
    [InlineData(10, "invalid", null, null, "策略")]
    [InlineData(10, "auto", -1, null, "账号保留")]
    [InlineData(10, "auto", 101, null, "账号保留")]
    [InlineData(60, "fail-closed", null, 59, "回收比例")]
    [InlineData(60, "fail-closed", null, 60, "回收比例")]
    [InlineData(10, "fail-closed", 80, 80, "回收比例")]
    [InlineData(10, "fail-closed", 80, 101, "回收比例")]
    public void RotationRejectsInvalidSettingsBeforeCallingOmp(int reserve, string policy, int? own, int? reclaim, string error)
    {
        using var f = new DshFixture();
        var store = new OmpStore(f.Backups, Path.Combine(f.Root, "not-installed"));
        Assert.Contains(error, Assert.Throws<DshException>(() => store.WriteRotation(new([new("a@example.test", "org", null, own, reclaim)], reserve, policy))).Message);
        Assert.Empty(f.Backups.ListBackups());
    }

    [Fact]
    public void RotationFailsIfTheCliDoesNotPersistAChangedValue()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("ignore-writes", "");
        Assert.Contains("回读", Assert.Throws<DshException>(() => cli.Store.WriteRotation(new([], 10, "auto"))).Message);
        Assert.Equal("retry.usageReservePolicy", Assert.Single(cli.Writes));
        Assert.Single(cli.Backups.ListBackups());
    }

    [Fact]
    public void ExtrasReadDefaultsAndPreserveCustomContextWhenTogglingImages()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        Assert.Equal(new OmpExtras(false, false, -1), cli.Store.ReadExtras());
        cli.Seed("extendedContext", "true");
        cli.Seed("compaction.thresholdTokens", "700");

        Assert.Equal(new OmpExtras(true, true, 700), cli.Store.WriteExtras(true));
        Assert.Equal("generate_image.enabled", Assert.Single(cli.Writes));
    }

    [Fact]
    public void ExtrasWriteOnlyChangedKeysAndBackUpOnceBeforeWriting()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("extendedContext", "true");
        cli.Seed("compaction.thresholdTokens", "800000");
        cli.Seed("touch-config", "");
        var extras = new OmpExtras(false, false, -1);
        cli.Store.WriteExtras(extras);
        cli.Store.WriteExtras(extras);

        Assert.Equal(new[] { "extendedContext", "compaction.thresholdTokens" }, cli.Writes);
        Assert.Equal(extras, cli.Store.ReadExtras());
        var backup = cli.Backups.Read(Assert.Single(cli.Backups.ListBackups()))!;
        Assert.Equal(cli.PathOf("config.yml"), (string?)backup["configPath"]);
        Assert.Equal("# original comment\n", (string?)backup["configText"]);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(0)]
    [InlineData(999)]
    [InlineData(2_000_001)]
    public void ExtrasRejectInvalidThresholdBeforeCallingOmp(int threshold)
    {
        using var f = new DshFixture();
        var store = new OmpStore(f.Backups, Path.Combine(f.Root, "not-installed"));
        Assert.Contains("阈值", Assert.Throws<DshException>(() => store.WriteExtras(new OmpExtras(true, true, threshold))).Message);
        Assert.Empty(f.Backups.ListBackups());
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2_000_000)]
    public void ExtrasAcceptThresholdBoundaries(int threshold)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        var extras = new OmpExtras(false, false, threshold);
        cli.Store.WriteExtras(extras);
        Assert.Equal(extras, cli.Store.ReadExtras());
    }

    [Fact]
    public void ExtrasFailIfTheCliDoesNotPersistAChange()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("ignore-writes", "");
        Assert.Contains("回读", Assert.Throws<DshException>(() => cli.Store.WriteExtras(true)).Message);
        Assert.False(cli.Store.ReadExtras().ImageGeneration);
    }

    [Theory]
    [InlineData(false, -1, "标准（Sol 500K / Astra 272K）")]
    [InlineData(true, 500_000, "500K")]
    [InlineData(true, 800_000, "800K")]
    [InlineData(true, 921_999, "最大（约 1M）")]
    [InlineData(true, -1, null)]
    [InlineData(false, 800_000, null)]
    [InlineData(true, 922_000, null)]
    public void PresetsMatchBothContextKeysRegardlessOfImageGeneration(bool extended, int threshold, string? name)
    {
        Assert.Equal(name, OmpContextPreset.Match(new(false, extended, threshold))?.Name);
        Assert.Equal(name, OmpContextPreset.Match(new(true, extended, threshold))?.Name);
    }

    [Theory]
    [InlineData("[]", "\"[]\"")]
    [InlineData("""[{"x":"a b"}]""", """
        "[{\"x\":\"a b\"}]"
        """)]
    [InlineData("""["a\"b\\"]""", """
        "[\"a\\\"b\\\\\"]"
        """)]
    [InlineData("""["!(%A% ^&|<>);"]""", """
        "[\"\u0021\u0028\u0025A\u0025 \u005e\u0026\u007c\u003c\u003e\u0029;\"]"
        """)]
    public void QuotesJsonForTheCmdShimWithoutExposingShellMetacharacters(string value, string expected)
        => Assert.Equal(expected, OmpStore.QuoteCmdShimJson(value));

    [Fact]
    public void TokenPlanModelsKeepTheirOwnInputAndTokenLimitsAcrossSyncs()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("export.json", """{"credentials":[{"provider":"dsh-managed-plan","credential":{"type":"api_key","key":"fake-key"}}]}""");
        var api = new SharedApi("plan", "Token Plan", AliTokenPlan.BaseUrl, true,
        [
            new SharedModel("auto", "Auto", null, Limits: new JsonObject { ["input"] = new JsonArray("text") }),
            new SharedModel("qwen4-max", "Qwen", ModelVariantBuilder.BuildEffortVariants(["high", "none", "low", "high"]), Limits: new JsonObject
            {
                ["input"] = new JsonArray("text", "image"), ["contextWindow"] = 1000000, ["maxTokens"] = 262144,
            }),
        ], "fake-key");

        var (ids, _) = cli.Store.Sync([api], ["dsh-managed-plan"]);
        var text = cli.Read("models.yml");
        Assert.DoesNotContain(api.Key, text);
        var provider = JsonNode.Parse(text)!["providers"]!["dsh-managed-plan"]!;
        Assert.Equal("openai-responses", (string?)provider["api"]);
        var models = provider["models"]!;
        Assert.Equal("text", (string?)Assert.Single(models[0]!["input"]!.AsArray()));
        Assert.Null(models[0]!["contextWindow"]);
        Assert.Null(models[0]!["thinking"]);
        Assert.True((bool)models[1]!["reasoning"]!);
        Assert.Equal(new[] { "low", "high" }, models[1]!["thinking"]!["efforts"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("image", (string?)models[1]!["input"]![1]);
        Assert.Equal(1000000, (int)models[1]!["contextWindow"]!);
        Assert.Equal(262144, (int)models[1]!["maxTokens"]!);
        Assert.False(cli.Store.Sync([api], ids).Item2);
    }

    [Fact]
    public void PoolApiPresenceUsesTheModelListNotAnOrphanKey()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("models.yml", """{"providers":{"dsh-managed-written":{"models":[]}}}""");
        cli.Seed("export.json", """{"credentials":[{"provider":"dsh-managed-orphan","credential":{"type":"api_key","key":"fake"}}]}""");
        Assert.Equal("dsh-managed-written", Assert.Single(cli.Store.ReadPool().ModelProviders));
    }

    [Fact]
    public void LoginsOnlyReturnsCodexOAuthFromTheActiveExport()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("export.json", LoginExport);
        Assert.Equal(new[] { "Team", "other", "legacy" }, cli.Store.Logins().Select(g => (string?)g["orgId"] ?? (string?)g["accountId"]));
    }

    [Fact]
    public void RemoveDisablesOnlyTheExactActiveCodexWorkspaceAndRefusesAnUnscopedRow()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var cli = new FakeCli();
        cli.Seed("export.json", LoginExport);
        using var db = new SqliteConnection($"Data Source={cli.PathOf("agent.db")};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE auth_credentials (id INTEGER PRIMARY KEY, provider TEXT, credential_type TEXT, identity_key TEXT, disabled_cause TEXT, updated_at INTEGER);
            INSERT INTO auth_credentials VALUES
              (1, 'openai-codex', 'oauth',   'email:a@example.test|org:Team', NULL, 0),
              (2, 'openai-codex', 'oauth',   'email:a@example.test|org:team', NULL, 0),
              (3, 'openai-codex', 'oauth',   'email:a@example.test|org:other', NULL, 0),
              (4, 'openai-codex', 'oauth',   'email:a@example.test|org:Team', 'disabled already', 0),
              (5, 'openai-codex', 'api_key', 'email:a@example.test|org:Team', NULL, 0),
              (6, 'other',        'oauth',   'email:a@example.test|org:Team', NULL, 0),
              (7, 'openai-codex', 'oauth',   'email:a@example.test', NULL, 0);
            """;
        cmd.ExecuteNonQuery();

        cli.Store.RemoveLogin("A@EXAMPLE.TEST", "Team");
        Assert.Contains("无法安全移除", Assert.Throws<DshException>(() => cli.Store.RemoveLogin("a@example.test", "legacy")).Message);
        cli.Store.RemoveLogin("nobody@example.test", "Team");
        var backup = cli.Backups.Read(Assert.Single(cli.Backups.ListBackups()))!;
        Assert.Equal(cli.PathOf("agent.db"), (string?)backup["configPath"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(LoginExport)!["credentials"], backup["credentials"]));
        cmd.CommandText = "SELECT id, disabled_cause FROM auth_credentials WHERE disabled_cause IS NOT NULL ORDER BY id";
        var disabled = new List<(long, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) disabled.Add((reader.GetInt64(0), reader.GetString(1)));
        Assert.Equal(new[] { (1L, "removed by account manager"), (4L, "disabled already") }, disabled);
    }

    private const string LoginExport = """
        {"credentials":[
          {"provider":"openai-codex","credential":{"type":"oauth","email":"A@example.test","orgId":"Team"}},
          {"provider":"openai-codex","credential":{"type":"oauth","email":"a@example.test","orgId":"other"}},
          {"provider":"openai-codex","credential":{"type":"oauth","email":"a@example.test","accountId":"legacy"}},
          {"provider":"openai-codex","credential":{"type":"api_key","key":"fake"}},
          {"provider":"other","credential":{"type":"oauth","email":"a@example.test","orgId":"Team"}}
        ]}
        """;

    private sealed class FakeCli : IDisposable
    {
        private readonly DshFixture _fixture = new();
        public FakeCli()
        {
            Seed("agent.db", "");
            Seed("config.yml", "# original comment\n");
            Seed("auth.accountPolicies", "[]");
            Seed("retry.usageReservePct", "10");
            Seed("retry.usageReservePolicy", "\"confirm\"");
            Seed("generate_image.enabled", "false");
            Seed("extendedContext", "false");
            Seed("compaction.thresholdTokens", "-1");
            Seed("export.json", "{\"credentials\":[]}");
            Seed("writes", "");
            Seed("omp", """
                #!/bin/sh
                cd "$(dirname "$0")" || exit 1
                case "$1:$2" in
                  config:path) pwd ;;
                  config:get)
                    [ "$#" -eq 4 ] && [ "$4" = --json ] || exit 2
                    printf '{"key":"%s","value":%s}' "$3" "$(cat "$3")" ;;
                  config:set)
                    if [ "$3" = compaction.thresholdTokens ]; then
                      [ "$#" -eq 5 ] && [ "$4" = -- ] || exit 2
                      value=$5
                    else
                      [ "$#" -eq 4 ] || exit 2
                      value=$4
                    fi
                    printf '%s\n' "$3" >> writes
                    if [ ! -f ignore-writes ]; then
                      if [ "$3" = retry.usageReservePolicy ]; then printf '"%s"' "$value" > "$3"; else printf '%s' "$value" > "$3"; fi
                      if [ -f touch-config ]; then printf '# saved\n' > config.yml; fi
                    fi ;;
                  auth:export) cat export.json ;;
                  *) exit 2 ;;
                esac
                """);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(PathOf("omp"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Store = new(Backups, PathOf("omp"));
        }
        public OmpStore Store { get; }
        public BackupService Backups => _fixture.Backups;
        public string PathOf(string name) => Path.Combine(_fixture.Root, name);
        public void Seed(string name, string value) => File.WriteAllText(PathOf(name), value);
        public string Read(string name) => File.ReadAllText(PathOf(name));
        public string[] Writes => File.ReadAllLines(PathOf("writes"));
        public void Dispose() => _fixture.Dispose();
    }
}
