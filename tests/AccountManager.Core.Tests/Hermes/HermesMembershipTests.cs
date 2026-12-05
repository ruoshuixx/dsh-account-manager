using System.Text;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using Xunit;

namespace AccountManager.Core.Tests.Hermes;

public sealed class HermesMembershipTests
{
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
