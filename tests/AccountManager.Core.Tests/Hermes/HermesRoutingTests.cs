using System.Security.Cryptography;
using System.Text.Json;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Security;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesRoutingTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("hermes-routing-").FullName;
    private string Config => Path.Combine(_home, "config.yaml");
    private string Read() => File.ReadAllText(Config);
    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public async Task LiveHermesCatalogSurvivesOfflineRefreshAndDoesNotLeakToAnotherProfile()
    {
        if (OperatingSystem.IsWindows()) return; // The fixture uses a POSIX shebang.
        var cli = AccountManager.Tests.FakeHermesCli.Create(_home);
        var catalog = new HermesModelCatalog(_home, cli);
        var cache = Path.Combine(_home, "provider_models_cache.json");
        var online = Path.Combine(_home, "online.json");
        File.WriteAllText(cache, """{"openai-codex":{"models":["cached"]}}""");
        File.WriteAllText(online, """["live","gpt-6.3-astra"]""");
        var expected = new[] { "live", "gpt-6.3-astra" };
        Assert.Equal(expected, (await catalog.ReadAsync(_home)).Models);

        File.WriteAllText(online, "[]");
        Assert.Equal(new[] { "cached" }, (await catalog.ReadAsync(_home)).Models);
        File.WriteAllText(cache, """{"openai-codex":{"fallback":true,"models":["placeholder"]}}""");
        var restarted = new HermesModelCatalog(_home, cli);
        Assert.Equal(expected, (await restarted.ReadAsync(_home)).Models);
        File.Delete(online);
        File.WriteAllText(cache, "{");
        Assert.Equal(expected, (await restarted.ReadAsync(_home)).Models);
        var other = Directory.CreateDirectory(Path.Combine(_home, "other profile")).FullName;
        Assert.Null((await restarted.ReadAsync(other)).Models);
    }

    private (HermesRoutingStore Store, BackupService Backups) Open(string? original)
    {
        if (original is not null) File.WriteAllText(Config, original);
        var key = RandomNumberGenerator.GetBytes(32);
        var backups = new BackupService(Path.Combine(_home, "backups"), Protect, Unprotect);
        return (new(backups, _home), backups);

        byte[] Protect(byte[] plaintext)
        {
            var encrypted = new byte[28 + plaintext.Length];
            RandomNumberGenerator.Fill(encrypted.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(encrypted.AsSpan(0, 12), plaintext, encrypted.AsSpan(28), encrypted.AsSpan(12, 16));
            return encrypted;
        }
        byte[] Unprotect(byte[] encrypted)
        {
            var plaintext = new byte[encrypted.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16), plaintext);
            return plaintext;
        }
    }

    private YamlMappingNode Parsed()
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Read()));
        return (YamlMappingNode)Assert.Single(yaml.Documents).RootNode;
    }

    private static YamlNode Key(string key) => new YamlScalarNode(key);
    private static string Get(YamlNode map, string key) => Assert.IsType<YamlScalarNode>(map[key]).Value!;

    [Fact]
    public void RoutesPreserveMovedOptionsAndUnrelatedBytesButDoNotCarryAnotherProvidersEndpoint()
    {
        const string unrelated = "# untouched\nagent: &agent\n  tags: [x, y]\n  token: SYNTHETIC-UNRELATED-KEY\nworker: {<<: *agent}\n";
        var original = unrelated + """
            model: # primary header
              provider: custom:old
              default: old-model
              base_url: https://old.invalid/v1
              api_key: SYNTHETIC-PRIMARY-KEY
              key_env: OLD_KEY
              api_mode: chat_completions
              extra_headers: {Authorization: SYNTHETIC-HEADER}
              reasoning: {effort: medium} # keep sibling
            providers:
              dsh-one:
                name: The Gateway
                api: https://one.invalid/v1
                key_env: GATEWAY_KEY
                default_model: vendor/a
                models:
                  vendor/a: {context_length: 9000}
                  vendor/b: {}
            fallback_providers: # the chain
            - provider: openai-codex
              model: gpt-5.4
              api_key: SYNTHETIC-FALLBACK-KEY
              base_url: https://codex-override.invalid
            # loose comment stays in the file
            - provider: dsh-one # moves with the route
              model: vendor/b
              retry: {attempts: 7}
              notes: |-
                keep these lines
                including their indent
              key_env: GATEWAY_KEY
            """ + "\n# trailing user comment\n";
        var (store, backups) = Open(original);
        File.WriteAllText(Path.Combine(_home, "auth.json"), "auth sentinel");
        File.WriteAllText(Path.Combine(_home, ".env"), "env sentinel");
        var snapshot = store.Read();
        var gateway = Assert.Single(snapshot.Providers, p => p.Provider == "dsh-one");
        Assert.Equal("The Gateway", gateway.Label);
        Assert.Equal(["vendor/a", "vendor/b"], gateway.Models);
        Assert.Contains("gpt-5.4", Assert.Single(snapshot.Providers, p => p.Provider == "openai-codex").Models);
        var publicText = JsonSerializer.Serialize(snapshot) + snapshot;
        Assert.DoesNotContain("SYNTHETIC", publicText);
        Assert.DoesNotContain(".invalid", publicText);
        Assert.DoesNotContain("GATEWAY_KEY", publicText);

        store.WriteRoutes(snapshot, new(gateway.Provider, "vendor/a"),
            [snapshot.Fallbacks[1], snapshot.Fallbacks[0] with { Provider = "manual-provider", Model = "manual:model@v2" }]);

        var actual = Read();
        Assert.StartsWith(unrelated, actual);
        Assert.Contains("# primary header", actual);
        Assert.Contains("# keep sibling", actual);
        Assert.Contains("# the chain", actual);
        Assert.Contains("# loose comment stays in the file", actual);
        Assert.Contains("# moves with the route", actual);
        Assert.Contains("# trailing user comment", actual);
        Assert.DoesNotContain("SYNTHETIC-PRIMARY-KEY", actual);
        Assert.DoesNotContain("SYNTHETIC-FALLBACK-KEY", actual);
        Assert.DoesNotContain("https://old.invalid", actual);
        Assert.DoesNotContain("https://codex-override.invalid", actual);
        var parsed = Parsed();
        var model = Assert.IsType<YamlMappingNode>(parsed["model"]);
        Assert.Equal("dsh-one", Get(model, "provider"));
        Assert.Equal("vendor/a", Get(model, "default"));
        Assert.Equal("medium", Get(model["reasoning"], "effort"));
        Assert.False(model.Children.ContainsKey(Key("key_env")));
        var fallbacks = Assert.IsType<YamlSequenceNode>(parsed["fallback_providers"]);
        Assert.Equal("7", Get(fallbacks[0]["retry"], "attempts"));
        Assert.Equal("keep these lines\nincluding their indent", Get(fallbacks[0], "notes"));
        Assert.Equal("GATEWAY_KEY", Get(fallbacks[0], "key_env"));
        Assert.Equal(2, ((YamlMappingNode)fallbacks[1]).Children.Count);
        Assert.Equal([new("dsh-one", "vendor/b", 0), new("manual-provider", "manual:model@v2", 1)], store.Read().Fallbacks);
        Assert.Equal("auth sentinel", File.ReadAllText(Path.Combine(_home, "auth.json")));
        Assert.Equal("env sentinel", File.ReadAllText(Path.Combine(_home, ".env")));
        var backup = Assert.Single(backups.ListBackups());
        Assert.Equal(original, backups.Read(backup)!["configText"]!.GetValue<string>());
        Assert.DoesNotContain("SYNTHETIC", File.ReadAllText(backup));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Config));
    }

    [Theory]
    [InlineData("fallback_model: # legacy note\n  provider: 'custom:old-gateway'\n  model: 'old/a'\n  api_key: SYNTHETIC-LEGACY-KEY\n")]
    [InlineData("fallback_model: # legacy note\n- {provider: 'custom:old-gateway', model: 'old/a', api_key: SYNTHETIC-LEGACY-KEY}\n")]
    public void MigratesLegacyOnlyWhenChainChangesAndCanRemoveEveryFallback(string legacy)
    {
        var original = "model: old/default # scalar primary\nfallback_providers: [{provider: openai-codex, model: gpt-5.4}]\n" + legacy +
            "custom_providers:\n- {name: Old Gateway, base_url: 'https://old.invalid', model: 'old/a', models: ['old/b', {id: 'old/c'}]}\n";
        var (store, backups) = Open(original);
        var snapshot = store.Read();
        Assert.Equal(new HermesRoute("", "old/default"), snapshot.Primary);
        Assert.Equal(["old/a", "old/b", "old/c"], Assert.Single(snapshot.Providers, p => p.Provider == "custom:old-gateway").Models);
        store.WriteRoutes(snapshot, snapshot.Primary, snapshot.Fallbacks);
        Assert.Equal(original, Read());
        Assert.Empty(backups.ListBackups());

        store.WriteRoutes(snapshot, snapshot.Primary, snapshot.Fallbacks.Reverse().ToArray());
        Assert.DoesNotContain("fallback_model:", Read());
        Assert.Contains("# legacy note", Read());
        var chain = Assert.IsType<YamlSequenceNode>(Parsed()["fallback_providers"]);
        Assert.Equal("SYNTHETIC-LEGACY-KEY", Get(chain[0], "api_key"));
        Assert.Equal("openai-codex", Get(chain[1], "provider"));
        snapshot = store.Read();
        store.WriteRoutes(snapshot, snapshot.Primary, []);
        Assert.Empty(Assert.IsType<YamlSequenceNode>(Parsed()["fallback_providers"]).Children);
        Assert.Empty(store.Read().Fallbacks);
        Assert.Contains("model: old/default # scalar primary", Read());
        Assert.Equal(2, backups.ListBackups().Count);
    }

    [Fact]
    public void UsesNativeFallbackDeduplicationWithoutConsumingDistinctEndpointOverrides()
    {
        var (store, backups) = Open("""
            model: {provider: openai-codex, default: gpt-5.4}
            fallback_providers:
            - {provider: opencode, model: Vendor/A, base_url: 'https://same.invalid/v1/'}
            fallback_model:
            - {provider: zen, model: vendor/a, base_url: 'https://same.invalid/v1'}
            - {provider: opencode, model: Vendor/A, base_url: 'https://different.invalid/v1'}
            """);
        var snapshot = store.Read();
        Assert.Equal([new("opencode", "Vendor/A", 0), new("opencode", "Vendor/A", 1)], snapshot.Fallbacks);
        store.WriteRoutes(snapshot, snapshot.Primary, snapshot.Fallbacks.Reverse().ToArray());
        var fallbacks = Assert.IsType<YamlSequenceNode>(Parsed()["fallback_providers"]);
        Assert.Equal("https://different.invalid/v1", Get(fallbacks[0], "base_url"));
        Assert.Equal("https://same.invalid/v1/", Get(fallbacks[1], "base_url"));
        Assert.False(Parsed().Children.ContainsKey(Key("fallback_model")));
        snapshot = store.Read();
        Assert.Throws<DshException>(() => store.WriteRoutes(snapshot, snapshot.Primary,
            [new("opencode", "new-model"), new("zen", "NEW-MODEL")]));
        Assert.Single(backups.ListBackups());
    }

    [Theory]
    [InlineData("fill_first")]
    [InlineData("round_robin")]
    [InlineData("least_used")]
    [InlineData("random")]
    public void WritesOnlyTheExactPoolStrategyKeyAndRepeatingItIsANoOp(string strategy)
    {
        const string original = "profile: &data {private: SYNTHETIC-KEY}\r\nreuse: *data\r\n" +
            "credential_pool_strategies: {openai-codex: random} # strategies\r\n" +
            "providers: {dsh-one: {name: Gateway, api: 'https://fixture.invalid', models: [vendor/a]}}\r\n";
        var (store, backups) = Open(original);
        var snapshot = store.Read();
        store.WriteStrategy(snapshot, "dsh-one", strategy);
        Assert.Equal("random", store.Read().Strategies["openai-codex"]);
        Assert.Equal(strategy, store.Read().Strategies["dsh-one"]);
        Assert.False(store.Read().Strategies.ContainsKey("custom:dsh-one"));
        Assert.Equal(original.Replace("random} #", "random, 'dsh-one': '" + strategy + "'} #", StringComparison.Ordinal), Read());
        store.WriteStrategy(store.Read(), "dsh-one", strategy);
        Assert.Single(backups.ListBackups());
        Assert.Throws<DshException>(() => store.WriteStrategy(store.Read(), "openai-codex", "SYNTHETIC-BAD-STRATEGY"));
    }

    [Fact]
    public void UpdatesAndAddsStrategyFieldsInBlockMapsWithoutChangingRouteFields()
    {
        var (store, backups) = Open("""
            credential_pool_strategies:
              openai-codex: round_robin # keeps annotation
            model: {provider: openai-codex, default: gpt-5.4}
            """);
        store.WriteStrategy(store.Read(), "openai-codex", "least_used");
        store.WriteStrategy(store.Read(), "other", "fill_first");
        Assert.Contains("# keeps annotation", Read());
        Assert.Equal(new HermesRoute("openai-codex", "gpt-5.4"), store.Read().Primary);
        Assert.Equal("least_used", store.Read().Strategies["openai-codex"]);
        Assert.Equal("fill_first", store.Read().Strategies["other"]);
        Assert.Equal(2, backups.ListBackups().Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("# not configured yet")]
    [InlineData("{}")]
    [InlineData("---\nnull\n...\n")]
    [InlineData("--- null # empty config\n...\n")]
    [InlineData("\uFEFF# comment with BOM\n")]
    public void CreatesRoutingInAnUnconfiguredProfile(string? original)
    {
        var (store, backups) = Open(original);
        var snapshot = store.Read();
        store.WriteRoutes(snapshot, snapshot.Primary, []);
        Assert.Equal(original, File.Exists(Config) ? System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Config)) : null);
        Assert.Empty(backups.ListBackups());
        store.WriteRoutes(snapshot, new("openai-codex", "gpt-5.4"), [new("future-provider", "true")]);
        var next = store.Read();
        Assert.Equal(new HermesRoute("openai-codex", "gpt-5.4"), next.Primary);
        Assert.Equal(new HermesRoute("future-provider", "true", 0), Assert.Single(next.Fallbacks));
        store.WriteStrategy(next, "openai-codex", "round_robin");
        Assert.Equal("round_robin", store.Read().Strategies["openai-codex"]);
        if (original?.StartsWith('\uFEFF') == true)
            Assert.True(File.ReadAllBytes(Config).AsSpan().StartsWith(System.Text.Encoding.UTF8.GetPreamble()));
    }

    [Fact]
    public void UsesADistinctNamedRouteWhenAKeyWouldInvokeABuiltInFallbackBranch()
    {
        var (store, _) = Open("""
            model: {provider: custom, default: old/a, base_url: 'https://old.invalid', api_key: SYNTHETIC-KEY}
            providers:
              openrouter: {name: Team Router, api: 'https://named.invalid', default_model: team/a}
              dsh-backup.one: {name: Backup, api: 'https://backup.invalid', default_model: backup/a}
            """);
        var snapshot = store.Read();
        var team = Assert.Single(snapshot.Providers, p => p.Label == "Team Router");
        Assert.Equal("custom:team-router", team.Provider);
        Assert.Equal("openrouter", team.PoolId);
        var backup = Assert.Single(snapshot.Providers, p => p.Label == "Backup");
        Assert.Equal("dsh-backup.one", backup.Provider);
        store.WriteRoutes(snapshot, new("custom", "old/b"), [new(team.Provider, "team/a"), new(backup.Provider, "backup/a")]);
        Assert.Equal("SYNTHETIC-KEY", Get(Parsed()["model"], "api_key"));
        Assert.Equal("custom:team-router", Get(Parsed()["fallback_providers"][0], "provider"));
        Assert.Equal("dsh-backup.one", Get(Parsed()["fallback_providers"][1], "provider"));
    }

    [Fact]
    public void ReadsNativeModelAliasesAndClearsLegacyRootEndpointOnProviderChange()
    {
        var (store, _) = Open("""
            {model: {default: {model: old, provider: custom:old}, api_base: 'https://old.invalid',
              api: SYNTHETIC-KEY, extra_body: {credential: SYNTHETIC-OTHER-KEY}, effort: high},
              base_url: 'https://old-root.invalid', note: unrelated}
            """);
        var snapshot = store.Read();
        Assert.Equal(new HermesRoute("custom:old", "old"), snapshot.Primary);
        store.WriteRoutes(snapshot, new("openai-codex", "gpt-5.4"), []);
        Assert.Equal("unrelated", Get(Parsed(), "note"));
        Assert.Equal("high", Get(Parsed()["model"], "effort"));
        Assert.DoesNotContain(".invalid", Read());
        Assert.DoesNotContain("SYNTHETIC", Read());
    }

    [Fact]
    public void SupportsCatalogAliasesMergesAndListsWithoutMovingTheirDefinitions()
    {
        const string original = """
            defaults: &defaults {api: 'https://does-not-leak.invalid', api_key: SYNTHETIC-KEY, models: [a, {id: b}, {name: c}]}
            team: &team {dsh-team: {<<: *defaults, name: Team, default_model: b}, disabled: {<<: *defaults, enabled: false}}
            providers: *team
            """;
        var (store, _) = Open(original);
        var snapshot = store.Read();
        var team = Assert.Single(snapshot.Providers, p => p.Provider == "dsh-team");
        Assert.Equal(["b", "a", "c"], team.Models);
        Assert.DoesNotContain(snapshot.Providers, p => p.Provider == "disabled");
        store.WriteRoutes(snapshot, new(team.Provider, "a"), []);
        Assert.EndsWith(original, Read());
    }

    [Fact]
    public void ReadsModelProviderReferencesByConfiguredKeyAndIgnoresUnsupportedEntries()
    {
        var (store, _) = Open("""
            refs: &refs
              gpt-6.1-sol: &entry {provider: &provider 'custom:openai-pool'}
              missing-provider: {model: other}
              not-a-map: [openai-pool]
              invalid-provider: {provider: [openai-pool]}
              tagged: !unsupported {provider: openai-pool}
              ? [not, a, model, name]
              : {provider: openai-pool}
              gpt-6-luna: *entry
              gpt-6-small: {provider: *provider}
              vendor/model: {provider: nAMED-gATEWAY}
              team/model: {provider: 'custom:OpenRouter'}
              missing-from-catalog: {provider: other}
            model:
              provider: openai-codex
              default: gpt-6.2-sol
              models: *refs
            providers:
              OpenAI-Pool: {models: [pool/default]}
              Named Gateway: {}
              openrouter: {name: Team Router, api: 'https://named.invalid'}
              idle: {}
            """);
        var original = Read();
        var snapshot = store.Read();
        Assert.Equal(new HermesRoute("openai-codex", "gpt-6.2-sol"), snapshot.Primary);
        var providers = snapshot.Providers.ToDictionary(p => p.Provider);
        Assert.Equal(["gpt-6.1-sol", "gpt-6-luna", "gpt-6-small"], providers["openai-pool"].UsedByModels);
        Assert.Equal(["pool/default"], providers["openai-pool"].Models);
        Assert.Equal(["vendor/model"], providers["named-gateway"].UsedByModels);
        Assert.Equal(["team/model"], providers["custom:team-router"].UsedByModels);
        Assert.Empty(providers["idle"].UsedByModels);
        Assert.DoesNotContain("other", providers.Keys);
        Assert.Equal(original, Read());

        store.WriteRoutes(snapshot, new("openai-codex", "another-model"), []);
        Assert.Equal(original.Replace("default: gpt-6.2-sol", "default: 'another-model'", StringComparison.Ordinal)
            .Replace("provider: openai-codex", "provider: 'openai-codex'", StringComparison.Ordinal), Read());
    }

    [Theory]
    [InlineData("")]
    [InlineData(", models: [openai-pool]")]
    [InlineData(", models: openai-pool")]
    public void NonMappingOrAbsentModelCatalogDoesNotMarkProvidersInUse(string models)
    {
        var (store, _) = Open("model: {provider: openai-codex, default: gpt-6.2-sol" + models + "}\n" +
            "providers: {openai-pool: {}}");
        var provider = Assert.Single(store.Read().Providers, p => p.Provider == "openai-pool");
        Assert.Empty(provider.UsedByModels);
    }

    [Fact]
    public void RefusesStaleConfigEvenIfOnlyACommentChangedAndDoesNotAcceptAnotherProfilesSnapshot()
    {
        var (store, backups) = Open("model: {provider: openai-codex, default: gpt-5.4}\n");
        var snapshot = store.Read();
        var other = new HermesRoutingStore(backups, Path.Combine(_home, "other-profile"));
        Assert.Throws<DshException>(() => other.WriteStrategy(snapshot, "openai-codex", "random"));
        File.AppendAllText(Config, "# native config change\n");
        var updated = Read();
        Assert.Throws<DshException>(() => store.WriteRoutes(snapshot, snapshot.Primary, snapshot.Fallbacks));
        Assert.Throws<DshException>(() => store.WriteStrategy(snapshot, "openai-codex", "random"));
        Assert.Equal(updated, Read());
        Assert.Empty(backups.ListBackups());
    }

    [Fact]
    public void RefusesToOverwriteAConcurrentChangeDuringBackup()
    {
        File.WriteAllText(Config, "model: old\n");
        var backup = new BackupService(Path.Combine(_home, "backups"), _ =>
        {
            File.WriteAllText(Config, "model: concurrent\n");
            return [0];
        }, _ => throw new InvalidOperationException());
        var store = new HermesRoutingStore(backup, _home);
        Assert.Throws<DshException>(() => store.WriteRoutes(store.Read(), new("openai-codex", "gpt-5.4"), []));
        Assert.Equal("model: concurrent\n", Read());
        Assert.Empty(Directory.GetFiles(_home, "*.tmp"));
    }

    [Theory]
    [InlineData("fallback_providers: [SYNTHETIC-BAD]")]
    [InlineData("fallback_model: {provider: openai-codex}")]
    [InlineData("model: [SYNTHETIC-BAD]")]
    [InlineData("model: {provider: openai-codex, default: true}")]
    [InlineData("model: {provider: '${SYNTHETIC-DYNAMIC}', default: a}")]
    [InlineData("model: {default: a, default: SYNTHETIC-BAD}")]
    [InlineData("model: [SYNTHETIC-BAD")]
    [InlineData("model: *undefined")]
    [InlineData("model: a\n---\nmodel: b")]
    [InlineData("credential_pool_strategies: [SYNTHETIC-BAD]")]
    [InlineData("credential_pool_strategies: {openai-codex: SYNTHETIC-BAD}")]
    [InlineData("defaults: &routing {provider: openai-codex, default: a}\nmodel: {<<: *routing}")]
    [InlineData("providers: [SYNTHETIC-BAD]")]
    public void RejectsMalformedOrUnsupportedRelevantShapesAndDoesNotEchoSource(string original)
    {
        var (store, backups) = Open(original);
        var error = Assert.Throws<DshFormatException>(() => store.Read());
        Assert.DoesNotContain("SYNTHETIC", error.ToString());
        Assert.Null(error.InnerException);
        Assert.Equal(original, Read());
        Assert.Empty(backups.ListBackups());
    }

    [Fact]
    public void RefusesEditsThatWouldChangeAnUnrelatedAliasTarget()
    {
        const string original = "model: &current {provider: openai-codex, default: a}\nexample: *current\n";
        var (store, backups) = Open(original);
        var snapshot = store.Read();
        Assert.Throws<DshFormatException>(() => store.WriteRoutes(snapshot, new("openai-codex", "b"), []));
        Assert.Equal(original, Read());
        Assert.Empty(backups.ListBackups());
    }
}
