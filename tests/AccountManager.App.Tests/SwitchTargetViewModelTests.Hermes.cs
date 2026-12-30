using System.Text.Json.Nodes;
using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using AccountManager.Core.Accounts;
using AccountManager.Core.Actions;
using AccountManager.Core.Hermes;
using AccountManager.Core.Pi;
using AccountManager.Tests;
using Avalonia.Headless.XUnit;
using Xunit;

namespace AccountManager.App.Tests;

public sealed partial class SwitchTargetViewModelTests
{
    [AvaloniaFact]
    public async Task HermesCodexChoicesUseOnlyTheSelectedProfilesCodexCatalogAndKeepConfiguredModel()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml"),
            "model: {provider: openai-codex, default: previous-model}");
        var cache = Path.Combine(Path.GetDirectoryName(auth)!, "provider_models_cache.json");
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));

        async Task<string[]> Choices()
        {
            await vm.ReloadAccountsCommand.ExecuteAsync(null);
            var row = vm.TableRows.OfType<HermesRouteRowViewModel>().Single(r => r.IsPool && r.IsActive);
            return row.Models.Select(choice => choice.Model).ToArray();
        }

        var fallback = await Choices();
        Assert.Contains("gpt-6.3-astra", fallback);
        File.WriteAllText(cache, """
            {"custom:other":{"models":["other"]},"openai-codex":{"models":["new-model","next","next"," ",null]}}
            """);
        Assert.Equal(new[] { "new-model", "next", "previous-model" }, await Choices());
        File.WriteAllText(cache, """{"custom:other":{"models":["other"]}}""");
        Assert.Equal(fallback, await Choices());
        File.WriteAllText(cache, "{");
        Assert.Equal(fallback, await Choices());
        File.WriteAllText(cache, """{"openai-codex":{"models":[]}}""");
        Assert.Equal(fallback, await Choices());
    }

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
        HermesRouteRowViewModel Route(string title, bool active = true) =>
            vm.TableRows.OfType<HermesRouteRowViewModel>().Single(r => r.Title == title && r.IsActive == active);
        string[] Titles() => vm.TableRows.Cast<object>().Select(r => r switch
        {
            HermesRouteRowViewModel route => route.Title,
            HermesSectionRowViewModel section => section.Title,
            HermesProvidersGroupRowViewModel group => group.Title,
            _ => ((AccountRowViewModel)r).Title,
        }).ToArray();
        Assert.Equal(new[] { "尝试顺序", "Codex 订阅池", "现有 API", "OpenRouter", "可选供应商", "Codex 订阅池",
            "b@example.test", "a@example.test", "c@example.test", "现有 API", "未用 API", "其他 Hermes 供应商（2）" }, Titles());
        Assert.Same(Row(vm, active.CredentialID), Route("现有 API").Api);
        Assert.Null(Route("OpenRouter").Api);
        Assert.Same(Row(vm, unused.CredentialID), Route("未用 API", false).Api);
        Assert.True(Route("未用 API", false).CanAdd);
        Assert.Equal("API", Route("未用 API", false).Tag);
        Assert.True(Route("现有 API").Api!.IsApiWritten);
        Assert.True(Route("现有 API").ShowMenu);
        Assert.True(Route("现有 API", false).ShowMenu);
        var routePool = Route("Codex 订阅池");
        var pool = Route("Codex 订阅池", false);
        Assert.Equal("unlisted-model", routePool.SelectedModel);
        Assert.Contains(routePool.Models, choice => choice.Model == "unlisted-model");
        Assert.True(pool.ShowStrategy);
        Assert.False(pool.ShowModel);
        Assert.Contains("unlisted-model", pool.PoolModelText);
        Assert.Equal("已设为主力", pool.AddLabel);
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
        routePool.SelectedModel = "gpt-6.2-sol";
        Assert.Equal(1, vm.PendingPoolCount);
        routePool.SelectedModel = "unlisted-model";

        var api = Route("现有 API");
        var external = Route("OpenRouter");
        external.MoveUpCommand.Execute(null);
        Assert.Equal("备用 1", external.Badge);
        external.MoveDownCommand.Execute(null);
        vm.MoveHermesRouteBefore(api, routePool);
        Assert.Equal(new[] { "尝试顺序", "现有 API", "Codex 订阅池", "OpenRouter", "可选供应商", "Codex 订阅池",
            "b@example.test", "a@example.test", "c@example.test", "现有 API", "未用 API", "其他 Hermes 供应商（2）" }, Titles());
        Assert.Equal("已设备用 1", pool.AddLabel);
        Assert.False(api.CanRemove);
        api.RemoveCommand.Execute(null);
        routePool.SetPrimaryCommand.Execute(null);
        external.RemoveCommand.Execute(null);
        var group = Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        Assert.Equal("其他 Hermes 供应商（2）", group.Title);
        group.ToggleCommand.Execute(null);
        var selectable = Route("OpenRouter", false);
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "first");
        selectable.AddCommand.Execute(null);
        Assert.Equal("其他 Hermes 供应商（2）", group.Title);
        Assert.Equal(0, vm.PendingPoolCount);
        Route("未用 API", false).AddCommand.Execute(null);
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
              OpenAI-Pool: {name: Pool, models: [pool-model]}
              second-pool: {name: Second}
              idle: {name: Idle}
            """);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        HermesProvidersGroupRowViewModel Group() => Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>());
        string[] Routes() => vm.TableRows.OfType<HermesRouteRowViewModel>().Select(r => r.Title).ToArray();
        Assert.Equal(["OpenRouter", "Codex 订阅池"], Routes());
        Assert.Equal("其他 Hermes 供应商（4）", Group().Title);
        Assert.Equal("其中 3 个在 Hermes 切换模型时使用", Group().Tip);
        Assert.Equal("▸", Group().Indicator);

        Group().ToggleCommand.Execute(null);
        Assert.Equal("▾", Group().Indicator);
        Assert.Equal(["OpenRouter", "Codex 订阅池", "OpenRouter", "Pool", "Second", "Idle"], Routes());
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
        Assert.Equal("可选供应商", Assert.Single(vm.TableRows.OfType<HermesSectionRowViewModel>()).Title);
        var selectable = routes.Single(r => r.Title == "OpenRouter");
        Assert.True(selectable.NeedsModelInput);
        Assert.False(selectable.CanAdd);
        Assert.False(selectable.AddCommand.CanExecute(null));
        selectable.AddCommand.Execute(null);
        Assert.DoesNotContain(routes, r => r.IsActive);
        selectable.SelectedModel = "example/model";
        Assert.True(selectable.AddCommand.CanExecute(null));
        selectable.AddCommand.Execute(null);
        Assert.Same(group, Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()));
        var first = Assert.Single(routes, r => r.IsActive);
        Assert.True(first.IsPrimary);
        Assert.Equal("example/model", first.SelectedModel);
        Assert.False(first.CanRemove);
        Assert.True(vm.CanWritePool);
        await vm.WritePoolCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Warnings);
        Assert.Equal(new HermesRoute("openrouter", "example/model"), new HermesRoutingStore(service.Backups, home).Read().Primary);
    }

    [AvaloniaFact]
    public async Task HermesApiCanAddConsecutiveModelsAndImmediatelyDisablesExhaustedChoices()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var config = Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml");
        var original = "model: {provider: openai-codex, default: gpt-6.2-sol}";
        File.WriteAllText(config, original);
        var api = await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "双模型 API", "https://api.example.test/v1",
            ["model-a", "model-b"], "fake-api-key", false, false);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        var selectable = routes.Single(r => !r.IsActive && r.Api == Row(vm, api.CredentialID));
        IEnumerable<HermesRouteRowViewModel> Active() => routes.Where(r => r.IsActive && r.Api == selectable.Api);

        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "model-a");
        selectable.AddCommand.Execute(null);
        var occupied = selectable.Models.Single(choice => choice.Model == "model-a");
        Assert.False(occupied.IsSelectable);
        Assert.Contains("备用 1", occupied.Label);
        selectable.SelectedChoice = occupied;
        Assert.NotEqual("model-a", selectable.SelectedChoice?.Model);
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "model-b");
        selectable.AddCommand.Execute(null);
        Assert.Equal(new[] { ("model-a", "备用 1"), ("model-b", "备用 2") },
            Active().Select(r => (r.SelectedModel, r.Badge)));
        Assert.All(selectable.Models, choice => Assert.False(choice.IsSelectable));
        Assert.False(selectable.CanAdd);
        Assert.Equal("已全部加入", selectable.AddLabel);
        Assert.False(selectable.AddCommand.CanExecute(null));
        selectable.AddCommand.Execute(null);
        Assert.Equal(2, Active().Count());

        Active().Single(r => r.SelectedModel == "model-a").RemoveCommand.Execute(null);
        Assert.True(selectable.Models.Single(choice => choice.Model == "model-a").IsSelectable);
        Assert.True(selectable.AddCommand.CanExecute(null));
        Assert.Equal(original, File.ReadAllText(config));
        Assert.False(File.Exists(auth));
    }

    [AvaloniaFact]
    public async Task HermesOccupiedModelKeysNormalizeProviderAndModelWithoutBlockingAnotherProvider()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml"), """
            model: {provider: openai-codex, default: gpt-6.2-sol}
            fallback_providers:
              - {provider: 'custom:VENDOR-A', model: '  SHARED-Model  '}
            providers:
              vendor-a: {name: Vendor A, models: [shared-model, other-model]}
              vendor-b: {name: Vendor B, models: [shared-model]}
            """);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()).ToggleCommand.Execute(null);
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        var first = routes.Single(r => !r.IsActive && r.Title == "Vendor A");
        var second = routes.Single(r => !r.IsActive && r.Title == "Vendor B");
        var duplicate = Assert.Single(first.Models, choice => choice.Model == "shared-model");
        Assert.False(duplicate.IsSelectable);
        Assert.Contains("备用 1", duplicate.Label);
        Assert.True(first.Models.Single(choice => choice.Model == "other-model").IsSelectable);
        second.SelectedChoice = Assert.Single(second.Models);
        Assert.True(second.AddCommand.CanExecute(null));
        second.AddCommand.Execute(null);
        var otherRoute = routes.Single(r => r.IsActive && r.Title == "Vendor B");
        Assert.Equal("shared-model", otherRoute.SelectedModel);
        Assert.Equal("备用 2", otherRoute.Badge);
    }

    [AvaloniaFact]
    public async Task HermesPoolRemembersAstraAcrossRemoveAndReaddWithoutMovingPoolAccounts()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var config = Path.Combine(Path.GetDirectoryName(auth)!, "config.yaml");
        File.WriteAllText(config, """
            model: {provider: openrouter, default: primary-model}
            fallback_providers:
              - {provider: openai-codex, model: gpt-6.2-sol}
              - {provider: vendor, model: backup-model}
            """);
        var a = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var b = await AddAsync(service, "b@example.test", "acct-b", "fake-b", false);
        service.ImportHermes(auth, null, [a, b]);
        var originalAuth = File.ReadAllText(auth);
        var originalConfig = File.ReadAllText(config);
        var vm = new MainWindowViewModel(service, new ScriptedDialogs(), false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        var selectable = routes.Single(r => !r.IsActive && r.IsPool);
        var active = routes.Single(r => r.IsActive && r.IsPool);
        int[] Ranks() => [Row(vm, a).PoolRank, Row(vm, b).PoolRank];
        Assert.Equal(new[] { 1, 2 }, Ranks());
        Assert.Equal("gpt-6.2-sol", active.SelectedModel);
        active.SelectedChoice = active.Models.Single(choice => choice.Model == "gpt-6.2-astra");
        Assert.Contains("gpt-6.2-astra", selectable.PoolModelText);
        active.MoveDownCommand.Execute(null);
        Assert.Equal("已设备用 2", selectable.AddLabel);
        Assert.Equal(new[] { 1, 2 }, Ranks());
        Row(vm, b).MovePoolUpCommand.Execute(null);
        Assert.Equal(new[] { 2, 1 }, Ranks());
        Assert.Equal("备用 2", active.Badge);
        selectable.PoolDisclosure.ToggleCommand.Execute(null);
        Assert.Empty(vm.TableRows.OfType<AccountRowViewModel>());
        active.RemoveCommand.Execute(null);
        Assert.DoesNotContain(routes, r => r.IsActive && r.IsPool);
        Assert.Empty(selectable.PoolModelText);
        Assert.True(selectable.ShowModel);
        Assert.True(selectable.ShowStrategy);
        Assert.Equal("gpt-6.2-astra", selectable.SelectedModel);
        selectable.SelectedStrategy = "轮流使用";
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "gpt-6.2-sol");
        Assert.Equal("gpt-6.2-sol", selectable.SelectedModel);
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "gpt-6.2-astra");
        Assert.Equal("加为备用", selectable.AddLabel);
        selectable.AddCommand.Execute(null);
        Assert.Equal("gpt-6.2-astra", routes.Single(r => r.IsActive && r.IsPool).SelectedModel);
        Assert.Equal("轮流使用", selectable.SelectedStrategy);
        Assert.Empty(vm.TableRows.OfType<AccountRowViewModel>());
        selectable.PoolDisclosure.ToggleCommand.Execute(null);
        Assert.Equal(new[] { b, a }, vm.TableRows.OfType<AccountRowViewModel>().Select(r => r.Row.CredentialId));
        Assert.Equal(new[] { 2, 1 }, Ranks());
        Assert.Equal(originalAuth, File.ReadAllText(auth));
        Assert.Equal(originalConfig, File.ReadAllText(config));
    }

    [AvaloniaFact]
    public async Task HermesDraftStaysWithItsTargetWhileOmpKeepsItsDiscardConfirmation()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var account = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var dialogs = new ScriptedDialogs { Confirm = false };
        var vm = new MainWindowViewModel(service, dialogs, false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Row(vm, account).JoinPoolCommand.Execute(null);
        Assert.Equal(1, vm.PendingPoolCount);
        Assert.Equal(1, vm.PoolMemberCount);

        vm.SwitchTargetOmp = true;
        Assert.True(vm.SwitchTargetOmp);
        Assert.Empty(dialogs.Confirms);
        Assert.Empty(vm.PendingPoolText);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.Equal(0, vm.PoolMemberCount);
        Assert.Equal("OMP 未连接", vm.TargetStatusText);
        Assert.Collection(vm.TableRows.Cast<object>(),
            row => Assert.Equal("0 个号在池 · openai-codex", Assert.IsType<SubscriptionPoolRowViewModel>(row).Detail),
            row => Assert.Same(Row(vm, account), row));
        vm.SwitchTargetHermes = true;
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.Confirms);
        Assert.Equal(1, vm.PendingPoolCount);
        Assert.Equal(1, Row(vm, account).PoolRank);

        vm.SwitchTargetOmp = true;
        vm.AcceptPoolRead(new(SwitchTarget.Omp, Path.Combine(_root, "synthetic-omp"), null, 0,
            new HashSet<PoolId>(), new HashSet<string>(), new OmpRotation([], 10, "confirm"), null));
        vm.ReservePolicyIndex = 1;
        Assert.Equal(1, vm.PendingPoolCount);
        vm.SwitchTargetHermes = true;
        Assert.True(vm.SwitchTargetOmp);
        Assert.Contains("OMP", Assert.Single(dialogs.Confirms));
        Assert.Equal(1, vm.ReservePolicyIndex);
        dialogs.Confirm = true;
        vm.SwitchTargetHermes = true;
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.True(vm.SwitchTargetHermes);
        Assert.Equal(2, dialogs.Confirms.Count);
        Assert.Equal(-1, vm.ReservePolicyIndex);
        Assert.Equal(1, vm.PendingPoolCount);
        Assert.Equal(1, Row(vm, account).PoolRank);
        Assert.False(File.Exists(auth));
    }

    [AvaloniaFact]
    public async Task HermesReloadDiscardsDraftWhenTheProfilePathChanges()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var account = await AddAsync(service, "a@example.test", "acct-a", "fake-a", false);
        var dialogs = new ScriptedDialogs();
        var vm = new MainWindowViewModel(service, dialogs, false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Row(vm, account).JoinPoolCommand.Execute(null);
        Assert.Equal(1, vm.PendingPoolCount);
        vm.SwitchTargetOmp = true;
        Assert.True(vm.SwitchTargetOmp);
        var other = Directory.CreateDirectory(Path.Combine(_root, "other-hermes")).FullName;
        File.WriteAllText(Path.Combine(other, "config.yaml"), "model: {provider: openai-codex, default: gpt-6.2-astra}");
        service.Settings.HermesHome = other;
        vm.SwitchTargetHermes = true;

        await vm.ReloadAccountsCommand.ExecuteAsync(null);

        Assert.Contains("档案", vm.DisplayStatusText);
        Assert.Contains("草稿", vm.DisplayStatusText);
        Assert.Empty(dialogs.Confirms);
        Assert.False(vm.CanWritePool);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.Equal(0, Row(vm, account).PoolRank);
        Assert.Equal("gpt-6.2-astra", Assert.Single(vm.TableRows.OfType<HermesRouteRowViewModel>(), r => r.IsActive).SelectedModel);
        service.Settings.HermesHome = Path.GetDirectoryName(auth);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.False(File.Exists(auth));
        Assert.False(File.Exists(Path.Combine(other, "auth.json")));
    }

    [AvaloniaFact]
    public async Task HermesSamePathReloadRefreshesCatalogAndWriteRevisionWithoutLosingStagedRoutes()
    {
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes });
        var auth = InitializeHermes(service);
        var home = Path.GetDirectoryName(auth)!;
        var config = Path.Combine(home, "config.yaml");
        var original = """
            model: {provider: openai-codex, default: gpt-6.2-sol}
            providers:
              vendor: {name: Vendor, models: [old-model]}
            """;
        File.WriteAllText(config, original);
        var dialogs = new ScriptedDialogs();
        var vm = new MainWindowViewModel(service, dialogs, false, new SettingsStore(_settingsPath));
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Single(vm.TableRows.OfType<HermesProvidersGroupRowViewModel>()).ToggleCommand.Execute(null);
        var routes = vm.TableRows.OfType<HermesRouteRowViewModel>();
        HermesRouteRowViewModel Vendor() => routes.Single(r => !r.IsActive && r.Title == "Vendor");
        Vendor().AddCommand.Execute(null);
        Assert.Equal(1, vm.PendingPoolCount);
        vm.SwitchTargetOmp = true;
        File.WriteAllText(config, original.Replace("[old-model]", "[old-model, new-model]", StringComparison.Ordinal)
            + "\n# preserved on same-path write\n");
        vm.SwitchTargetHermes = true;

        await vm.ReloadAccountsCommand.ExecuteAsync(null);

        Assert.Equal("old-model", routes.Single(r => r.IsActive && r.Title == "Vendor").SelectedModel);
        Assert.Equal(1, vm.PendingPoolCount);
        Vendor().SelectedChoice = Vendor().Models.Single(choice => choice.Model == "new-model");
        Vendor().AddCommand.Execute(null);
        await vm.WritePoolCommand.ExecuteAsync(null);

        Assert.Empty(dialogs.Warnings);
        Assert.Equal(0, vm.PendingPoolCount);
        Assert.Equal(new[] { "old-model", "new-model" }, new HermesRoutingStore(service.Backups, home).Read().Fallbacks.Select(r => r.Model));
        Assert.Contains("# preserved on same-path write", File.ReadAllText(config));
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
            ["api-model", "api-backup"], "fake-api-key", false, false);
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
        var selectable = routes.Single(r => !r.IsActive && r.Api == Row(vm, api.CredentialID));
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "api-model");
        selectable.AddCommand.Execute(null);
        selectable.SelectedChoice = selectable.Models.Single(choice => choice.Model == "api-backup");
        selectable.AddCommand.Execute(null);
        routes.Single(r => r.IsPool && !r.IsActive).SelectedStrategy = "随机";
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
            var provider = "custom:" + HermesApiSync.ProviderName(api.ProviderID);
            Assert.Equal(new[] { (provider, "api-model"), (provider, "api-backup") },
                persisted.Fallbacks.Select(r => (r.Provider, r.Model)));
            Assert.Equal("random", persisted.Strategies["openai-codex"]);
            Assert.Equal(new[] { b, null, a, d }, diskPool.Members.Select(m => m.LocalId));
            Assert.Equal("unknown", diskPool.Members[1].Id);
            Assert.False(Row(vm, c).InPool);
            var configBackups = backups.Where(bk => (string?)bk["configPath"] == config).ToArray();
            Assert.Equal(2, configBackups.Length); // one provider sync, one settings write for both fallbacks
            var settingsBackup = Assert.Single(configBackups, bk =>
                ((string)bk["configText"]!).Contains(HermesApiSync.ProviderName(api.ProviderID), StringComparison.Ordinal));
            Assert.DoesNotContain("fallback_providers", (string)settingsBackup["configText"]!);
            Assert.Contains(authBackups, tokens => tokens.Contains("fake-c") && tokens.Contains("fake-d"));
            Assert.Contains(authBackups, tokens => !tokens.Contains("fake-c") && tokens.First() == "fake-a" && tokens.Contains("fake-d"));
        }
        Assert.Equal(0, vm.PendingPoolCount);
    }
}
