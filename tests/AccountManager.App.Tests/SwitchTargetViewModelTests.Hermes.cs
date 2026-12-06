using System.Text.Json.Nodes;
using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using AccountManager.Core.Accounts;
using AccountManager.Core.Actions;
using AccountManager.Core.Hermes;
using AccountManager.Tests;
using Avalonia.Headless.XUnit;
using Xunit;

namespace AccountManager.App.Tests;

public sealed partial class SwitchTargetViewModelTests
{
    [AvaloniaFact]
    public async Task HermesInheritedPoolShowsRanksButRejectsMembershipAndOrderEdits()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var a = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var b = await AddAsync(service, "b@example.test", "acct-b", "fake-b", false);
        var c = await AddAsync(service, "c@example.test", "acct-c", "fake-c", false);
        service.ImportHermes(auth, null, [b, a]);
        var profile = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(auth)!, "profiles", "child")).FullName;
        File.WriteAllText(Path.Combine(profile, "config.yaml"), "model: {provider: openai-codex, default: gpt-6.2-sol}");
        service.Settings.HermesHome = profile;
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var first = Row(vm, b);
        var second = Row(vm, a);
        var outside = Row(vm, c);
        Assert.Equal(new[] { 1, 2, 0 }, new[] { first.PoolRank, second.PoolRank, outside.PoolRank });
        Assert.False(first.CanLeavePool);
        Assert.False(second.CanDragPoolRank);
        Assert.Contains("继承", second.PoolRankTip);
        Assert.True(outside.ShowJoinPool);
        Assert.False(outside.CanJoinPool);
        first.LeavePoolCommand.Execute(null);
        vm.MovePoolBefore(second, first);
        outside.JoinPoolCommand.Execute(null);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.False(File.Exists(Path.Combine(profile, "auth.json")));
    }

    [AvaloniaFact]
    public async Task HermesInlineRoutesAndAccountsMoveIndependentlyAndUndoToZero()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var active = await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "现有 API", "https://api.example.test/v1",
            ["api-model"], "fake-test-key", false, false);
        var unused = await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "未用 API", "https://other.example.test/v1",
            ["unused-model"], "fake-unused-key", false, false);
        var provider = HermesApiSync.ProviderName(active.ProviderID);
        var config = Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml");
        File.WriteAllText(config, $$"""
            model: {provider: openai-codex, default: unlisted-model}
            fallback_providers:
              - {provider: 'custom:{{provider}}', model: api-model}
              - {provider: openrouter, model: first}
            credential_pool_strategies: {openai-codex: round_robin}
            providers:
              {{provider}}: {name: Managed, x-dsh-managed: 'dsh:{{active.ProviderID}}', models: [api-model]}
              openrouter: {name: OpenRouter, models: [first, second]}
              unused-provider: {name: External, models: [external-model]}
            """);
        var a = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var b = await AddAsync(service, "b@example.test", "acct-b", "fake-b", false);
        var c = await AddAsync(service, "c@example.test", "acct-c", "fake-c", false);
        service.ImportHermes(auth, null, [b, a]);
        var originalAuth = File.ReadAllText(auth);
        var originalConfig = File.ReadAllText(config);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        HermesRouteRowViewModel Route(string title) => vm.TableRows.OfType<HermesRouteRowViewModel>().Single(r => r.Title == title);
        string[] Titles() => vm.TableRows.Cast<object>().Select(r => r switch
        {
            HermesRouteRowViewModel route => route.Title,
            HermesProvidersGroupRowViewModel group => group.Title,
            _ => ((AccountRowViewModel)r).Title,
        }).ToArray();
        Assert.Equal(new[] { "Codex 订阅池", "b@example.test", "a@example.test", "c@example.test", "现有 API", "OpenRouter", "未用 API", "其他 Hermes 供应商（1）" }, Titles());
        Assert.Same(Row(vm, active.CredentialID), Route("现有 API").Api);
        Assert.Null(Route("OpenRouter").Api);
        Assert.Same(Row(vm, unused.CredentialID), Route("未用 API").Api);
        Assert.True(Route("未用 API").CanAdd);
        Assert.Equal("API", Route("未用 API").Tag);
        Assert.True(Route("现有 API").Api!.IsApiWritten);
        var pool = Route("Codex 订阅池");
        Assert.Equal("unlisted-model", pool.SelectedModel);
        Assert.Contains("unlisted-model", pool.Models);
        var first = Row(vm, b);
        var second = Row(vm, a);
        var outside = Row(vm, c);
        Assert.Equal(1, first.PoolRank);
        Assert.False(first.CanDragPoolRank);
        second.MovePoolUpCommand.Execute(null);
        vm.MovePoolBefore(second, first);
        Assert.Equal(0, vm.PendingPoolCount);

        pool.SelectedStrategy = "按优先顺序";
        vm.MovePoolBefore(second, first);
        Assert.Equal(1, second.PoolRank);
        Assert.Equal(2, vm.PendingPoolCount);
        second.MovePoolDownCommand.Execute(null);
        Assert.Equal(1, vm.PendingPoolCount);
        second.MovePoolUpCommand.Execute(null);
        second.MovePoolDownCommand.Execute(null);
        pool.SelectedStrategy = "轮流使用";
        outside.JoinPoolCommand.Execute(null);
        Assert.Equal(3, outside.PoolRank);
        outside.LeavePoolCommand.Execute(null);
        first.LeavePoolCommand.Execute(null);
        first.JoinPoolCommand.Execute(null);
        Assert.Equal(1, first.PoolRank);
        pool.SelectedModel = "gpt-6.2-sol";
        Assert.Equal(1, vm.PendingPoolCount);
        pool.SelectedModel = "unlisted-model";

        var api = Route("现有 API");
        var external = Route("OpenRouter");
        external.MoveUpCommand.Execute(null);
        Assert.Equal("备用 1", external.Badge);
        external.MoveDownCommand.Execute(null);
        vm.MoveHermesRouteBefore(api, pool);
        Assert.Equal(new[] { "现有 API", "Codex 订阅池", "b@example.test", "a@example.test", "c@example.test", "OpenRouter", "未用 API", "其他 Hermes 供应商（1）" }, Titles());
        Assert.False(api.CanRemove);
        api.RemoveCommand.Execute(null);
        pool.SetPrimaryCommand.Execute(null);
        external.RemoveCommand.Execute(null);
        Assert.Equal("其他 Hermes 供应商（2）", Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()).Title);
        Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()).ToggleCommand.Execute(null);
        Route("OpenRouter").AddCommand.Execute(null);
        Assert.Equal("其他 Hermes 供应商（1）", Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()).Title);
        Assert.Equal(0, vm.PendingPoolCount);
        Route("未用 API").AddCommand.Execute(null);
        Assert.Equal("备用 3", Route("未用 API").Badge);
        Route("未用 API").RemoveCommand.Execute(null);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.Equal(originalAuth, File.ReadAllText(auth));
        Assert.Equal(originalConfig, File.ReadAllText(config));
    }

    [AvaloniaFact]
    public async Task HermesExternalProvidersRememberExpansionAndShowOnlyTheirOwnModelReferences()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml"), """
            model:
              provider: openrouter
              default: first
              models:
                first: {provider: openrouter}
                gpt-6.1-sol: {provider: 'custom:OpenAI-Pool'}
                gpt-6-luna: {provider: openai-pool}
                other-model: {provider: second-pool}
            providers:
              openrouter: {name: OpenRouter}
              OpenAI-Pool: {name: Pool}
              second-pool: {name: Second}
              idle: {name: Idle}
            """);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        HermesProvidersGroupRowViewModel Group() => Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        string[] Routes() => vm.TableRows.OfType<HermesRouteRowViewModel>().Select(r => r.Title).ToArray();
        Assert.Equal(["OpenRouter", "Codex 订阅池"], Routes());
        Assert.Equal("其他 Hermes 供应商（3）", Group().Title);
        Assert.Equal("其中 2 个在 Hermes 切换模型时使用", Group().Tip);
        Assert.Equal("▸", Group().Indicator);

        Group().ToggleCommand.Execute(null);
        Assert.Equal("▾", Group().Indicator);
        Assert.Equal(["OpenRouter", "Pool", "Second", "Idle", "Codex 订阅池"], Routes());
        var pool = Assert.Single(vm.TableRows.OfType<HermesRouteRowViewModel>(), r => r.Title == "Pool");
        Assert.Equal("在用", pool.Tag);
        Assert.Equal("Hermes 切换到这些模型时使用：gpt-6.1-sol、gpt-6-luna", pool.TagTip);
        Assert.True(pool.CanAdd);
        Assert.False(pool.ShowMenu);
        var idle = Assert.Single(vm.TableRows.OfType<HermesRouteRowViewModel>(), r => r.Title == "Idle");
        Assert.Equal("Hermes", idle.Tag);
        Assert.Null(idle.TagTip);

        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Contains("Pool", Routes());
        vm.SwitchTargetCodex = true;
        Assert.Empty(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        vm.SwitchTargetHermes = true;
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Contains("Pool", Routes());
        Group().ToggleCommand.Execute(null);
        Assert.Equal("▸", Group().Indicator);
        Assert.Equal(["OpenRouter", "Codex 订阅池"], Routes());
        Assert.Equal(0, vm.PendingPoolCount);
    }

    [AvaloniaFact]
    public async Task HermesFirstRouteBecomesPrimaryAndExternalModelCanBeEntered()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var home = Path.GetDirectoryName(auth)!;
        File.WriteAllText(Path.Combine(home, "config.yaml"), "providers: {openrouter: {name: OpenRouter}}");
        var dialogs = new ScriptedDialogs();
        var vm = new MainWindowViewModel(service, dialogs, false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var group = Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        group.ToggleCommand.Execute(null);
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        routes.Single(r => r.Title == "OpenRouter").AddCommand.Execute(null);
        Assert.Empty(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        var first = routes.First();
        Assert.True(first.IsPrimary);
        Assert.True(first.NeedsModelInput);
        Assert.False(first.CanRemove);
        Assert.False(vm.CanWritePool);
        first.SelectedModel = "example/model";
        Assert.True(vm.CanWritePool);
        await vm.WritePoolCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Warnings);
        Assert.Equal(new HermesRoute("openrouter", "example/model"), new HermesRoutingStore(service.Backups, home).Read().Primary);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HermesCombinedWriteUsesDiskOrderAndReloadsPartialSuccess(bool failRemove)
    {
        if (OperatingSystem.IsWindows()) return;
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin"));
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes }, FakeHermesCli.Create(bin.FullName));
        var auth = InitializeHermes(service);
        var home = Path.GetDirectoryName(auth)!;
        var config = Path.Combine(home, "config.yaml");
        File.WriteAllText(config, """{"model":{"provider":"openai-codex","default":"gpt-6.2-sol"}}""");
        var a = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var b = await AddAsync(service, "b@example.test", "acct-b", "fake-b", false);
        var c = await AddAsync(service, "c@example.test", "acct-c", "fake-c", false);
        var d = await AddAsync(service, "d@example.test", "acct-d", "fake-d", false);
        var api = await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "备用 API", "https://api.example.test/v1",
            ["api-model"], "fake-api-key", false, false);
        service.ImportHermes(auth, null, [a, b, c]);
        var raw = JsonNode.Parse(File.ReadAllText(auth))!;
        var entries = raw["credential_pool"]!["openai-codex"]!.AsArray();
        entries[1]!["priority"] = 2;
        entries[2]!["priority"] = 3;
        entries.Add(new JsonObject { ["id"] = "unknown", ["priority"] = 1, ["source"] = "manual:start", ["auth_type"] = "oauth",
            ["access_token"] = Jwt("unknown@example.test", "acct-unknown"), ["refresh_token"] = "fake-unknown" });
        File.WriteAllText(auth, raw.ToJsonString());
        var dialogs = new ScriptedDialogs();
        var vm = new MainWindowViewModel(service, dialogs, false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Row(vm, d).JoinPoolCommand.Execute(null);
        Row(vm, c).LeavePoolCommand.Execute(null);
        vm.MovePoolBefore(Row(vm, b), Row(vm, a));
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        routes.Single(r => r.Api == Row(vm, api.CredentialID)).AddCommand.Execute(null);
        routes.Single(r => r.IsPool).SelectedStrategy = "随机";
        Assert.Equal(5, vm.PendingPoolCount);

        if (failRemove)
        {
            entries[2]!["source"] = "automatic";
            File.WriteAllText(auth, raw.ToJsonString());
        }
        var authBeforeWrite = File.ReadAllText(auth);
        string? authWhenApiWasSynced = null;
        service.Log.EntryWritten += (_, entry) =>
        {
            if (entry.Message.StartsWith("已同步 Hermes 供应商", StringComparison.Ordinal))
                authWhenApiWasSynced = File.ReadAllText(auth);
        };

        await vm.WritePoolCommand.ExecuteAsync(null);

        Assert.Equal(authBeforeWrite, authWhenApiWasSynced);
        Assert.Equal(api.ProviderID, Assert.Single(new SettingsStore(_settingsPath).Load().SharedHermesApis[home]));
        var persisted = new HermesRoutingStore(service.Backups, home).Read();
        var diskPool = new HermesAccountStore(service.Backups, home).ReadCodexPool(service.Vault.Load());
        var backups = service.Backups.ListBackups().Select(p => service.Backups.Read(p)!).ToList();
        var authBackups = backups.Where(bk => (string?)bk["configPath"] == auth).Select(bk =>
            JsonNode.Parse((string)bk["configText"]!)!["credential_pool"]!["openai-codex"]!.AsArray()
                .Select(e => (string?)e!["refresh_token"]).ToArray()).ToArray();
        if (failRemove)
        {
            Assert.Contains("移出订阅账号未确认", Assert.Single(dialogs.Warnings));
            Assert.Empty(persisted.Fallbacks);
            Assert.Equal(new[] { a, null, b, c, d }, diskPool.Members.Select(m => m.LocalId));
            Assert.True(Row(vm, c).InPool);
            Assert.True(Row(vm, d).InPool);
            Assert.Single(backups, bk => (string?)bk["configPath"] == config);
        }
        else
        {
            Assert.Empty(dialogs.Warnings);
            Assert.Equal("custom:" + HermesApiSync.ProviderName(api.ProviderID), Assert.Single(persisted.Fallbacks).Provider);
            Assert.Equal("random", persisted.Strategies["openai-codex"]);
            Assert.Equal(new[] { b, null, a, d }, diskPool.Members.Select(m => m.LocalId));
            Assert.Equal("unknown", diskPool.Members[1].Id);
            Assert.False(Row(vm, c).InPool);
            Assert.Equal(2, backups.Count(bk => (string?)bk["configPath"] == config));
            Assert.Contains(authBackups, tokens => tokens.Contains("fake-c") && tokens.Contains("fake-d"));
            Assert.Contains(authBackups, tokens => !tokens.Contains("fake-c") && tokens.First() == "fake-a" && tokens.Contains("fake-d"));
        }
        Assert.Equal(0, vm.PendingPoolCount);
    }
}
