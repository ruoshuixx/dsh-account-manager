using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;
using AccountManager.Tests;
using Xunit;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesApiSyncTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hermes-api-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private static SharedApi Api(string id = "Gateway.One", bool responses = false, string key = "fake-secret") =>
        new(id, "测试 API & 合作方", "https://fake.example.test/v1", responses,
            [new("vendor/a.b", "A", null), new("second", "B", null)], key);

    private (HermesApiSync Sync, BackupService Backups) Setup(string config = "{}", string env = "OTHER_KEY=keep\n")
    {
        File.WriteAllText(PathOf("config.yaml"), config);
        File.WriteAllText(PathOf(".env"), env);
        var backups = new BackupService(PathOf("backups"), bytes => bytes.ToArray(), bytes => bytes.ToArray());
        return (new HermesApiSync(backups, _root, FakeHermesCli.Create(_root)), backups);
    }

    private string PathOf(string name) => Path.Combine(_root, name);
    private string Read(string name) => File.ReadAllText(PathOf(name));
    private JsonNode Config => JsonNode.Parse(Read("config.yaml"))!;
    private JsonNode Provider(string id) => Config["providers"]![HermesApiSync.ProviderName(id)]!;
    private string[] Writes => File.Exists(PathOf("writes")) ? File.ReadAllLines(PathOf("writes")) : [];

    [Fact]
    public void CreatesAndBacksUpBothFilesThenUpdatesOnlyChangedDataAndRemovesOnlyOwnedProviders()
    {
        if (OperatingSystem.IsWindows()) return;
        const string original = """{"model":{"default":"leave-alone"},"providers":{"dsh-external":{"api":"https://user.example.test/v1"}}}""";
        const string originalEnv = "OTHER_KEY=keep\n";
        var (sync, backups) = Setup(original, originalEnv);
        var chat = Api();
        var responses = Api("responses", true, "00123");
        var (ids, changed) = sync.Sync([chat, responses], []);
        Assert.True(changed);
        Assert.Equal(new[] { chat.Id, responses.Id }, ids.OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(new[] { chat.Id, responses.Id }, sync.ReadManaged().OrderBy(id => id, StringComparer.Ordinal));
        var first = Provider(chat.Id);
        Assert.Equal(chat.Name, (string?)first["name"]);
        Assert.Equal(chat.BaseUrl, (string?)first["api"]);
        Assert.Equal("chat_completions", (string?)first["transport"]);
        Assert.Equal("vendor/a.b", (string?)first["default_model"]);
        Assert.Collection(first["models"]!.AsObject(), a => { Assert.Equal("vendor/a.b", a.Key); Assert.Empty(a.Value!.AsObject()); },
            b => { Assert.Equal("second", b.Key); Assert.Empty(b.Value!.AsObject()); });
        Assert.Equal("codex_responses", (string?)Provider(responses.Id)["transport"]);
        Assert.DoesNotContain(chat.Key, Read("config.yaml"));
        Assert.DoesNotContain(responses.Key, Read("config.yaml"));
        Assert.Contains("=" + chat.Key + "\n", Read(".env"));
        Assert.Contains("=" + responses.Key + "\n", Read(".env"));
        var saved = backups.ListBackups().Select(path => backups.Read(path)!).ToDictionary(b => (string)b["configPath"]!, b => (string)b["configText"]!);
        Assert.Equal(original, saved[PathOf("config.yaml")]);
        Assert.Equal(originalEnv, saved[PathOf(".env")]);

        Assert.Equal(new[] { @"set providers.dsh-gateway\.one", @"set providers.dsh-gateway\.one.api_key" }, Writes.Take(2));
        var writeCount = Writes.Length;
        Assert.False(sync.Sync([chat, responses], ids).Changed);
        Assert.Equal(writeCount, Writes.Length);
        Assert.Equal(2, backups.ListBackups().Count);

        chat = chat with { Name = "改名 API", Models = [new("latest", "Latest", null)] };
        Assert.True(sync.Sync([chat, responses], ids).Changed);
        Assert.Equal(@"set providers.dsh-gateway\.one", Assert.Single(Writes.Skip(writeCount)));
        Assert.Equal("latest", (string?)Provider(chat.Id)["default_model"]);
        Assert.Null(Provider(chat.Id)["models"]!["vendor/a.b"]);
        writeCount = Writes.Length;
        chat = chat with { Key = "fake-rotated" };
        Assert.True(sync.Sync([chat, responses], ids).Changed);
        Assert.Equal(@"set providers.dsh-gateway\.one.api_key", Assert.Single(Writes.Skip(writeCount)));
        Assert.DoesNotContain("fake-secret", Read(".env"));

        Assert.True(sync.Sync([responses], [chat.Id, responses.Id, "external"]).Changed);
        Assert.Null(Config["providers"]!["dsh-gateway.one"]);
        Assert.NotNull(Config["providers"]!["dsh-external"]);
        Assert.Equal(responses.Id, Assert.Single(sync.ReadManaged()));
        Assert.Equal("leave-alone", (string?)Config["model"]!["default"]);
        Assert.DoesNotContain("fake-rotated", Read(".env"));
        Assert.Contains(originalEnv, Read(".env"));
    }

    [Theory]
    [InlineData("""{"providers":{"dsh-gateway.one":null}}""")]
    [InlineData("""{"providers":{"DSH-GATEWAY.ONE":{"enabled":false}}}""")]
    [InlineData("""{"custom_providers":[{"name":"DSH Gateway.One","base_url":"https://user.example.test"}]}""")]
    [InlineData("saved: &saved {dsh-gateway.one: {name: !!str original}}\nproviders: {<<: *saved}")]
    [InlineData("old: &old {name: !!str 'DSH Gateway.One'}\ncustom_providers: [*old]")]
    public void RefusesForeignCollisionsEvenIfTheNameWasPreviouslyTracked(string original)
    {
        if (OperatingSystem.IsWindows()) return;
        var (sync, backups) = Setup(original);
        Assert.Equal("Hermes 已有同名供应商，未覆盖", Assert.Throws<DshException>(() => sync.Sync([Api()], [Api().Id])).Message);
        Assert.Equal(original, Read("config.yaml"));
        Assert.Empty(Writes);
        Assert.Empty(backups.ListBackups());
    }

    [Fact]
    public void RecognizesManagedProviderThroughAliasesAndExplicitOverrides()
    {
        var (sync, _) = Setup("""
            template: &base {x-dsh-managed: !!str 'dsh:original'}
            providers:
              dsh-original: *base
              dsh-second: {x-dsh-managed: 'dsh:second', <<: *base}
              dsh-foreign: {<<: *base}
            """);
        Assert.Equal(new[] { "original", "second" }, sync.ReadManaged().OrderBy(x => x));
    }

    [Theory]
    [InlineData("providers: *missing")]
    [InlineData("providers: []\n---\nproviders: {}")]
    public void MalformedYamlIsNotTreatedAsAnEmptyProfile(string original)
    {
        var (sync, backups) = Setup(original);
        Assert.Throws<DshException>(() => sync.Sync([Api()], []));
        Assert.Equal(original, Read("config.yaml"));
        Assert.Empty(Writes);
        Assert.Empty(backups.ListBackups());
    }

    [Fact]
    public void DoesNotReplaceAKeyReferencedThroughAnAlias()
    {
        if (OperatingSystem.IsWindows()) return;
        var (sync, _) = Setup();
        var api = Api();
        sync.Sync([api], []);
        var reference = (string)Provider(api.Id)["api_key"]!;
        File.WriteAllText(PathOf("config.yaml"), $$"""
            providers:
              dsh-gateway.one:
                x-dsh-managed: dsh:Gateway.One
                api_key: &key '{{reference}}'
            other: *key
            """);
        File.WriteAllText(PathOf(".env"), ""); // Recreating the missing key would affect both settings.
        var before = Writes;
        Assert.Contains("其他设置也使用", Assert.Throws<DshException>(() => sync.Sync([api], [])).Message);
        Assert.Equal(before, Writes);
        Assert.Empty(Read(".env"));
    }

    [Fact]
    public void LeavesAnEnvVariableUsedByAnotherSettingAndPreventsItsRotation()
    {
        if (OperatingSystem.IsWindows()) return;
        var (sync, _) = Setup();
        var api = Api();
        var (ids, _) = sync.Sync([api], []);
        var config = Config;
        config["user_config"] = (string?)Provider(api.Id)["api_key"];
        File.WriteAllText(PathOf("config.yaml"), config.ToJsonString());
        Assert.Throws<DshException>(() => sync.Sync([api with { Key = "fake-rotated" }], ids));
        sync.Sync([], ids);
        Assert.Empty(sync.ReadManaged());
        Assert.Contains("=fake-secret\n", Read(".env"));
    }

    [Fact]
    public void ChecksPathsBeforeWritingAndRejectsSuccessfulCommandsThatDidNotPersist()
    {
        if (OperatingSystem.IsWindows()) return;
        var (sync, backups) = Setup();
        File.WriteAllText(PathOf("wrong-path"), "");
        Assert.Contains("未使用所选主目录", Assert.Throws<DshException>(() => sync.Sync([Api()], [])).Message);
        Assert.Empty(Writes);
        Assert.Empty(backups.ListBackups());
        File.Delete(PathOf("wrong-path"));
        File.WriteAllText(PathOf("ignore-writes"), "");
        Assert.Contains("回读不一致", Assert.Throws<DshException>(() => sync.Sync([Api()], [])).Message);
        Assert.Empty(sync.ReadManaged());
        Assert.Equal(2, backups.ListBackups().Count);
    }
}
