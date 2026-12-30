using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using AccountManager.App.Views;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Logging;
using AccountManager.Core.Models;
using AccountManager.Core.Pi;
using AccountManager.Core.Security;
using Avalonia.Headless.XUnit;
using Xunit;

namespace AccountManager.App.Tests;

public sealed class PoolViewModelTests
{
    private static readonly PoolId A = new("member@example.test", "Team");
    private static readonly PoolId B = new("member@example.test", "Personal");
    private static readonly PoolId C = new("other@example.test", "Team");
    private static readonly PoolId D = new("new@example.test", "Org");
    private static PoolSnapshot Snapshot(params PoolId[] members) => new(SwitchTarget.Omp, "synthetic/config.yml", null,
        members.Length, members.ToHashSet(), new HashSet<string> { "dsh-managed-example" }, new OmpRotation([
            new(A.Email.ToUpperInvariant(), A.OrgId, -10, 15, 35), new(B.Email, B.OrgId, 200, null, null),
        ], 10, "confirm"), new OmpExtras(false, false, -1));

    [Fact]
    public void MatchesEmailIgnoringCaseButNeverWorkspaceOrEmailAlone()
    {
        var unknown = new PoolId(A.Email, "team");
        var wrongMember = new PoolId("stranger@example.test", A.OrgId);
        var foreign = new PoolId("foreign@example.test", "Unknown");
        var a = new PoolId(A.Email.ToUpperInvariant(), A.OrgId);
        var draft = new PoolDraft(Snapshot(A, B, C, foreign), [C, unknown, wrongMember, a, B]);
        // Even negative explicit priority sorts before an unspecified priority.
        Assert.Equal(new[] { B, a, C }, draft.Order);
        Assert.Equal(4, draft.MemberCount);
        Assert.Equal(new PoolRule(15, 35), draft.Rule(a));
        Assert.DoesNotContain(draft.ToWrite().Rotation!.Accounts, p => p.OrgId == foreign.OrgId);
        Assert.Null(PoolId.Omp(A.Email, ""));
        Assert.Null(PoolId.Omp("", A.OrgId));
    }

    [Fact]
    public void WritesDenseDescendingPrioritiesOnlySyncsAdditionsAndExplicitlyClearsRemovedPolicies()
    {
        var draft = new PoolDraft(Snapshot(A, B, C), [A, B, C, D]);
        draft.Leave(A);
        draft.Join(D, "new-vault-id");
        var added = draft.ToWrite().Rotation!.Accounts.Single(p => p.OrgId == D.OrgId);
        Assert.Equal(10, added.ReservePct);
        Assert.Equal(90, added.ReclaimAbovePct);
        draft.Move(C, 0);
        Assert.Equal("", draft.SetRule(D, "20", "60"));
        draft.PolicyIndex = 2;
        Assert.Equal(4, draft.PendingCount); // two memberships, one order, one policy
        var changes = draft.ToWrite();
        Assert.Equal(new PoolAddition(D, "new-vault-id"), Assert.Single(changes.Added));
        Assert.Equal(A, Assert.Single(changes.Removed));
        Assert.Equal(10, changes.Rotation!.DefaultReservePct);
        Assert.Equal("fail-closed", changes.Rotation.ReservePolicy);
        Assert.Equal(new OmpAccountPolicy[] {
            new(C.Email, C.OrgId, 300, null, null), new(B.Email, B.OrgId, 200, null, null),
            new(D.Email, D.OrgId, 100, 20, 60), new(A.Email, A.OrgId, null, null, null),
        }, changes.Rotation.Accounts);
    }

    [Fact]
    public void RevertingEditsClearsDirtyStateAndSingleDefaultLoginNeedsNoPolicy()
    {
        var draft = new PoolDraft(Snapshot(C), [C, D]);
        draft.Join(D, "new");
        draft.Move(D, 0);
        Assert.Equal(2, draft.PendingCount);
        draft.Leave(D);
        draft.PolicyIndex = 1;
        draft.SetRule(C, "2", "15");
        Assert.Equal(2, draft.PendingCount);
        draft.PolicyIndex = 0;
        draft.SetRule(C, "", "");
        draft.Leave(C);
        draft.Join(C, "existing");
        Assert.Equal(0, draft.PendingCount);
        var write = draft.ToWrite();
        Assert.Empty(write.Added);
        Assert.Empty(write.Removed);
        Assert.Equal(new OmpAccountPolicy(C.Email, C.OrgId, null, null, null), Assert.Single(write.Rotation!.Accounts));
    }

    [Theory]
    [InlineData("-1", "")]
    [InlineData("1.5", "")]
    [InlineData("101", "")]
    [InlineData("", "10")]
    [InlineData("15", "15")]
    [InlineData("0", "101")]
    [InlineData("", "非数字")]
    public void RejectsInvalidRuleWithoutMutatingTheDraft(string reserve, string reclaim)
    {
        var draft = new PoolDraft(Snapshot(C), [C]);
        Assert.NotEmpty(draft.SetRule(C, reserve, reclaim));
        Assert.Equal(0, draft.PendingCount);
        Assert.Equal(default(PoolRule), draft.Rule(C));
    }

    [Fact]
    public void InheritedReserveUsesTheOmpSettingUnlessOverriddenPerAccount()
    {
        var draft = new PoolDraft(Snapshot(C) with { Rotation = new OmpRotation([], 30, "confirm") }, [C]);
        Assert.Contains("30%", draft.SetRule(C, "", "30"));
        Assert.Empty(draft.SetRule(C, "0", "30"));
        Assert.Empty(draft.ValidationError);
        Assert.Equal(30, draft.ToWrite().Rotation!.DefaultReservePct);
    }

    [AvaloniaFact]
    public async Task RebuiltRowsRetainEditsAndSelectionSortWhileUnavailableTargetsDoNotOfferWrites()
    {
        var root = Directory.CreateTempSubdirectory("pool-ui-").FullName;
        try
        {
            var services = new AppServices(new AppSettings { SwitchTarget = SwitchTarget.Omp }, root,
                new AppLog(new SecretRegistry(false), Path.Combine(root, "log")), Path.Combine(root, "backups"),
                vault: new AccountVault(root, bytes => bytes, bytes => bytes));
            var vm = new MainWindowViewModel(services, new DialogService(() => null), false, new SettingsStore(Path.Combine(root, "settings.json")));
            AccountRowViewModel Row(PoolId id) => new(new AccountRow { Key = id.OrgId + id.Email, CredentialId = id.OrgId + id.Email,
                Kind = AccountKind.Codex, AccountId = id.OrgId, Email = id.Email }, vm);
            AccountRowViewModel Api() => new(new AccountRow { Key = "api", Provider = "example", CredentialId = "api-credential", Kind = AccountKind.Api }, vm);
            vm.Accounts.Add(Api());
            vm.Accounts.Add(Row(C));
            vm.Accounts.Add(Row(B));
            vm.Accounts.Add(Row(D));
            await vm.LoadPoolAsync(); // Test-scoped services have no OMP store; never searches PATH or the real home.
            Assert.False(vm.PoolAvailable);
            Assert.All(vm.Accounts, r => Assert.False(r.CanJoinPool));
            var api = Assert.Single(vm.Accounts, row => row.IsApi);
            Assert.True(api.ShowWriteApi && api.CanWriteApi);
            Assert.False(api.IsApiWritten);
            vm.AcceptPoolRead(Snapshot(B, C, new PoolId("not-in-vault@example.test", "Other")));
            var header = Assert.IsType<SubscriptionPoolRowViewModel>(vm.TableRows.Cast<object>().First());
            Assert.Equal("3 个号在池 · openai-codex", header.Detail);
            Assert.Equal(new[] { B.OrgId, C.OrgId, D.OrgId, "" }, TableAccounts().Select(r => r.Row.AccountId));
            IEnumerable<AccountRowViewModel> TableAccounts() => vm.TableRows.OfType<AccountRowViewModel>();
            var b = vm.Accounts[0];
            var c = vm.Accounts[1];
            vm.MovePoolBefore(c, b);
            Assert.Empty(c.TrySetPoolRule("12", "44"));
            var d = vm.Accounts.Single(r => r.Row.AccountId == D.OrgId);
            d.JoinPoolCommand.Execute(null);
            Assert.Equal("4 个号在池 · openai-codex", header.Detail);
            d.LeavePoolCommand.Execute(null);
            Assert.Equal("3 个号在池 · openai-codex", header.Detail);
            d.JoinPoolCommand.Execute(null);
            header.ToggleCommand.Execute(null);
            Assert.Same(api, Assert.Single(TableAccounts()));
            Assert.False(vm.SelectAllVisibleChecked);
            vm.SelectAllVisibleChecked = true;
            Assert.True(vm.SelectAllVisibleChecked); // Both members and non-members are excluded while hidden.
            Assert.True(api.IsQuotaSelected);
            Assert.All(vm.Accounts.Where(r => r.IsCodex), r => Assert.False(r.IsQuotaSelected));
            await vm.QuerySelectedCommand.ExecuteAsync(null);
            Assert.Equal("勾选项中没有可查询额度的订阅账号。", vm.StatusText);
            header.ToggleCommand.Execute(null);
            Assert.False(vm.SelectAllVisibleChecked);
            Assert.Equal(new[] { c, b, d, api }, TableAccounts());
            Assert.Equal(3, vm.PendingPoolCount);
            vm.Accounts.Clear();
            vm.Accounts.Add(Row(B));
            vm.Accounts.Add(Api());
            vm.Accounts.Add(Row(D));
            vm.Accounts.Add(Row(C));
            vm.ApplyPoolRows();
            await vm.LoadPoolAsync(); // Ordinary reload must not discard an in-progress edit.
            Assert.Equal(new[] { C.OrgId, B.OrgId, D.OrgId, "" }, vm.Accounts.Select(r => r.Row.AccountId));
            Assert.Equal("留12% 回44%", vm.Accounts[0].PoolRuleText);
            Assert.Equal("留10% 回90%", vm.Accounts[2].PoolRuleText);
            Assert.True(vm.Accounts[3].IsApiWritten);
            Assert.Equal("已写入 OMP，点击重新同步", vm.Accounts[3].WriteApiTip);
            Assert.Equal(3, vm.PendingPoolCount);
            Assert.True(vm.CanWritePool);
            vm.DiscardPoolChanges();
            Assert.Equal(B.OrgId, vm.Accounts[0].Row.AccountId);
            Assert.False(vm.CanWritePool);
            Assert.True(vm.Accounts[2].CanJoinPool);
            Assert.Equal("3 个号在池 · openai-codex", header.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public void LegacySettingsOpenBothPoolsAndNewViewModelsRestoreEachStateIndependently()
    {
        var root = Directory.CreateTempSubdirectory("pool-disclosure-").FullName;
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "{}");
            var store = new SettingsStore(path);
            MainWindowViewModel Open()
            {
                var services = new AppServices(store.Load(), root,
                    new AppLog(new SecretRegistry(false), Path.Combine(root, "log")), Path.Combine(root, "backups"));
                var vm = new MainWindowViewModel(services, new DialogService(() => null), false, store);
                vm.Accounts.Add(new(new AccountRow { Kind = AccountKind.Codex, Key = "subscription" }, vm));
                vm.ApplyPoolRows();
                return vm;
            }
            static SubscriptionPoolRowViewModel Omp(MainWindowViewModel vm) =>
                Assert.Single(vm.TableRows.OfType<SubscriptionPoolRowViewModel>());
            static SubscriptionPoolRowViewModel Hermes(MainWindowViewModel vm) =>
                Assert.Single(vm.TableRows.OfType<HermesRouteRowViewModel>(), r => r.IsPool && !r.IsActive).PoolDisclosure;
            static IEnumerable<AccountRowViewModel> Subscriptions(MainWindowViewModel vm) =>
                vm.TableRows.OfType<AccountRowViewModel>().Where(r => r.IsCodex);

            var first = Open();
            first.SwitchTargetOmp = true;
            Assert.Single(Subscriptions(first));
            Omp(first).ToggleCommand.Execute(null);
            Assert.Empty(Subscriptions(first));
            first.SelectAllVisibleChecked = true;
            Assert.False(first.SelectAllVisibleChecked); // The header alone cannot be selected.
            first.SwitchTargetHermes = true;
            Assert.Single(Subscriptions(first)); // OMP's disclosure did not change Hermes.
            Hermes(first).ToggleCommand.Execute(null);
            Assert.Empty(Subscriptions(first));

            var reopened = Open();
            Assert.Empty(Subscriptions(reopened));
            Hermes(reopened).ToggleCommand.Execute(null);
            Assert.Single(Subscriptions(reopened));
            reopened.SwitchTargetOmp = true;
            Assert.Empty(Subscriptions(reopened));
            Omp(reopened).ToggleCommand.Execute(null);
            Assert.Single(Subscriptions(reopened));

            var expanded = Open();
            Assert.Single(Subscriptions(expanded));
            expanded.SwitchTargetHermes = true;
            Assert.Single(Subscriptions(expanded));
        }
        finally { Directory.Delete(root, true); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static (AppServices Services, MainWindowViewModel Vm, OmpStore Omp) CreateOmpClient(string root)
    {
        string PathOf(string name) => Path.Combine(root, name);
        void Seed(string name, string value) => File.WriteAllText(PathOf(name), value);
        Seed("agent.db", "");
        Seed("auth.accountPolicies", "[]");
        Seed("retry.usageReservePct", "10");
        Seed("retry.usageReservePolicy", "\"confirm\"");
        Seed("generate_image.enabled", "true");
        Seed("extendedContext", "false");
        Seed("compaction.thresholdTokens", "456789");
        Seed("auth.json", """{"credentials":[]}""");
        Seed("omp", """
            #!/bin/sh
            cd "$(dirname "$0")" || exit 1
            case "$1:$2" in
              --version:) printf 'omp/19.4.4\n' ;;
              auth:export) cat auth.json ;;
              auth:import) cat > auth.json ;;
              config:path) pwd ;;
              config:get) printf '{"value":%s}' "$(cat "$3")" ;;
              config:set)
                if [ "$3" = retry.usageReservePolicy ]; then printf '"%s"' "$4" > "$3"; else printf '%s' "${5:-$4}" > "$3"; fi
                printf '%s\n' "$3" >> writes ;;
              *) exit 2 ;;
            esac
            """);
        File.SetUnixFileMode(PathOf("omp"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var backups = new BackupService(PathOf("backups"), bytes => bytes, bytes => bytes);
        var omp = new OmpStore(backups, PathOf("omp"));
        var settings = new AppSettings { SwitchTarget = SwitchTarget.Omp, CodexHome = PathOf("codex") };
        var services = new AppServices(settings, root, new AppLog(new SecretRegistry(false), PathOf("log")), backups: backups,
            vault: new AccountVault(root, bytes => bytes, bytes => bytes), ompStore: omp);
        return (services, new MainWindowViewModel(services, new DialogService(() => null), false, new SettingsStore(PathOf("settings.json"))), omp);
    }

    [AvaloniaFact]
    public async Task OmpRowWriteRefreshesModelPresenceWithoutSavingThePoolDraft()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("omp-api-ui-").FullName;
        try
        {
            var (services, vm, _) = CreateOmpClient(root);
            var id = Core.Actions.AccountActions.NewApiProviderId();
            await services.CreateApiProviderAsync(id, "本地 API", "https://api.example.test/v1", ["m"], "fake-key", true, false);
            await vm.ReloadAccountsCommand.ExecuteAsync(null);
            vm.ReservePolicyIndex = 1;
            var row = Assert.Single(vm.Accounts);
            Assert.True(row.ShowWriteApi && row.CanWriteApi);
            Assert.False(row.IsApiWritten);
            Assert.Single(vm.TableRows.OfType<SubscriptionPoolRowViewModel>()).ToggleCommand.Execute(null);
            Assert.Same(row, Assert.Single(vm.TableRows.OfType<AccountRowViewModel>()));
            await row.WriteApiCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(vm.Accounts).IsApiWritten);
            Assert.Equal("dsh-managed-" + id, Assert.Single(new SettingsStore(Path.Combine(root, "settings.json")).Load().SharedOmpApis));
            Assert.Equal(1, vm.PendingPoolCount);
            Assert.Equal(1, vm.ReservePolicyIndex);
            Assert.Equal("\"confirm\"", File.ReadAllText(Path.Combine(root, "retry.usageReservePolicy")));
            await vm.WritePoolCommand.ExecuteAsync(null);
            Assert.Equal("\"auto\"", File.ReadAllText(Path.Combine(root, "retry.usageReservePolicy")));
            Assert.Equal("10", File.ReadAllText(Path.Combine(root, "retry.usageReservePct")));
            Assert.False(vm.HasPendingPoolChanges);
            Assert.Equal("▸", Assert.Single(vm.TableRows.OfType<SubscriptionPoolRowViewModel>()).Indicator);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task SelectingAContextPresetWritesItImmediatelyWithoutSavingThePoolDraft()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("omp-extras-ui-").FullName;
        try
        {
            string PathOf(string name) => Path.Combine(root, name);
            var (_, vm, omp) = CreateOmpClient(root);

            await vm.LoadPoolAsync();
            Assert.True(vm.CanEditOmpExtras);
            Assert.True(vm.OmpImageGeneration);
            Assert.Equal("自定义（false, 456789）", vm.SelectedOmpContext?.Name);
            Assert.False(vm.SelectedOmpContext!.IsSelectable);
            await vm.SetOmpContextAsync(vm.SelectedOmpContext);
            Assert.False(File.Exists(PathOf("writes")));

            vm.ReservePolicyIndex = 1;
            var applying = vm.SetOmpContextAsync(vm.OmpContextChoices.Single(c => c.Name == "800K"));
            Assert.False(vm.CanEditOmpExtras);
            await applying;
            Assert.True(vm.CanEditOmpExtras);
            Assert.Equal(new[] { "extendedContext", "compaction.thresholdTokens" }, File.ReadAllLines(PathOf("writes")));
            Assert.Equal(new OmpExtras(true, true, 800_000), omp.ReadExtras());
            Assert.Equal("800K", vm.SelectedOmpContext?.Name);
            Assert.DoesNotContain(vm.OmpContextChoices, c => !c.IsSelectable);
            Assert.Equal("OMP 上下文已设为 800K", vm.StatusText);
            Assert.Contains(vm.LogLines, line => line.EndsWith(vm.StatusText, StringComparison.Ordinal));
            Assert.Equal(1, vm.PendingPoolCount);
            Assert.Equal("10", File.ReadAllText(PathOf("retry.usageReservePct")));
        }
        finally { Directory.Delete(root, true); }
    }
}
