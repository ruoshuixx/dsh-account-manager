using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using AccountManager.App.Views;
using AccountManager.Core.Accounts;
using AccountManager.Core.Actions;
using AccountManager.Core.Models;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;
using AccountManager.Core.Logging;
using AccountManager.Core.OpenCode;
using AccountManager.Core.Security;
using AccountManager.Core.Quota;
using AccountManager.Core.Sharing;
using AccountManager.Tests;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AccountManager.App.Tests;

/// <summary>
/// Account selection and switching with an isolated local vault, a temporary Codex home and an in-memory OpenCode.
/// </summary>
public sealed partial class SwitchTargetViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dshT-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeOpenCode _openCode = new();
    private readonly FakeCodexDesktop _desktop = new();
    private readonly string _settingsPath;

    public SwitchTargetViewModelTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "dsh", "profiles", "desktop"));
        File.WriteAllText(Path.Combine(_root, "dsh", "profiles", "desktop", "cordis.patch.yml"), "[]\n");
        _settingsPath = Path.Combine(_root, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private static byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).Reverse().ToArray();

    private static byte[] Unprotect(byte[] data) => data.Reverse().Select(b => (byte)(b ^ 0x5A)).ToArray();

    private string CodexHome => Path.Combine(_root, "codex");

    private string CodexAuth => Path.Combine(CodexHome, "auth.json");

    private string CodexState => Path.Combine(CodexHome, ".codex-global-state.json");

    private string DshCredentials => Path.Combine(_root, "dsh", ".credentials.yaml");

    private AppServices NewServices(AppSettings settings, string? hermesExecutable = null)
    {
        CredentialsDocument.Update(DshCredentials, doc => doc.SetRef("UNRELATED_KEY", "legacy-test-key"));
        settings.CodexHome = CodexHome;
        var secrets = new SecretRegistry(false);
        return new AppServices(settings, Path.Combine(_root, "app"), new AppLog(secrets, Path.Combine(_root, "logs")), null, _openCode,
            new AccountVault(Path.Combine(_root, "app"), Protect, Unprotect), new BackupService(Path.Combine(_root, "backups"), Protect, Unprotect), openCodeConfig: _openCode, codexDesktop: _desktop, hermesExecutable: hermesExecutable);
    }

    /// <summary>Start on Codex; tests may select a different client after seeding the vault.</summary>
    private (AppServices Services, MainWindowViewModel Vm, ScriptedDialogs Dialogs) NewVm(bool confirm = true, AccountManager.Core.Updates.GitHubUpdateService? updates = null)
    {
        var services = NewServices(new AppSettings());
        var dialogs = new ScriptedDialogs { Confirm = confirm };
        return (services, new MainWindowViewModel(services, dialogs, startBackgroundWork: false, settingsStore: new SettingsStore(_settingsPath), updates: updates), dialogs);
    }

    [AvaloniaFact]
    public async Task CheckingForUpdatesFromSettingsShowsTheManualCheckResult()
    {
        var (_, vm, dialogs) = NewVm(updates: UpdatesReturning(() => ReleaseResponse("0.0.1")));
        await vm.OpenSettingsCommand.ExecuteAsync(null);
        var settings = Assert.IsType<SettingsInput>(dialogs.LastSettingsInput);
        var check = Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(settings.CheckUpdatesCommand);
        await check.ExecuteAsync(null);
        Assert.Contains("暂无更新", Assert.Single(dialogs.Infos));
    }

    // ---- the reminder at every start ----------------------------------------------------------

    private static AccountManager.Core.Updates.GitHubUpdateService UpdatesReturning(Func<System.Net.Http.HttpResponseMessage> response)
        => new(new System.Net.Http.HttpClient(new FakeReleaseHandler(response)), AppUpdateInfo.Owner, AppUpdateInfo.Repository, AccountManager.Core.Updates.UpdatePlatform.WindowsX64);

    private static System.Net.Http.HttpResponseMessage ReleaseResponse(string version)
    {
        var tag = "v" + version;
        var exe = "AIAccountManager-" + version + "-win-x64.exe";
        var baseUrl = $"https://github.com/{AppUpdateInfo.Owner}/{AppUpdateInfo.Repository}/releases/download/{tag}/";
        var json = new JsonObject
        {
            ["tag_name"] = tag,
            ["draft"] = false,
            ["prerelease"] = false,
            ["html_url"] = $"https://github.com/{AppUpdateInfo.Owner}/{AppUpdateInfo.Repository}/releases/tag/{tag}",
            ["body"] = "notes",
            ["assets"] = new JsonArray
            {
                new JsonObject { ["name"] = exe, ["size"] = 9, ["browser_download_url"] = baseUrl + exe },
                new JsonObject { ["name"] = exe + ".sha256", ["size"] = 80, ["browser_download_url"] = baseUrl + exe + ".sha256" },
            },
        };
        return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private sealed class FakeReleaseHandler(Func<System.Net.Http.HttpResponseMessage> response) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response());
    }

    [Fact]
    public async Task ANewerReleaseIsAskedAboutAtStart()
    {
        var (_, vm, dialogs) = NewVm(confirm: false, updates: UpdatesReturning(() => ReleaseResponse("99.0.0")));

        await vm.RemindUpdateAsync();

        Assert.True(vm.HasUpdate);
        // Where this build can update itself the same question as the "检查更新" button is asked; elsewhere the download page is shown.
        if (DebInstallUpdater.IsSupported || SelfUpdater.IsSupported)
        {
            Assert.Contains("v99.0.0", Assert.Single(dialogs.Confirms));
        }
        else
        {
            Assert.Contains(AppUpdateInfo.ReleaseUrl, Assert.Single(dialogs.Infos));
        }
    }

    [Fact]
    public async Task NoNewerReleaseOrAFailedCheckAsksNothingAtStart()
    {
        var (_, upToDate, upToDateDialogs) = NewVm(updates: UpdatesReturning(() => ReleaseResponse("0.0.1")));
        await upToDate.RemindUpdateAsync();
        Assert.False(upToDate.HasUpdate);
        Assert.Empty(upToDateDialogs.Confirms);
        Assert.Empty(upToDateDialogs.Infos);
        Assert.Empty(upToDateDialogs.Warnings);

        var (_, failed, failedDialogs) = NewVm(updates: UpdatesReturning(() => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)));
        await failed.RemindUpdateAsync();
        Assert.False(failed.HasUpdate);
        Assert.Empty(failedDialogs.Confirms);
        Assert.Empty(failedDialogs.Infos);
        Assert.Empty(failedDialogs.Warnings);
    }

    private static string Jwt(string email, string accountId, long exp = 4102444800L, string plan = "plus", long? iat = null)
    {
        var claims = new JsonObject
        {
            ["exp"] = exp,
            ["sub"] = email,
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = accountId, ["chatgpt_plan_type"] = plan },
            ["https://api.openai.com/profile"] = new JsonObject { ["email"] = email },
        };
        if (iat is not null) { claims["iat"] = iat; }
        return "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";
    }

    private static JsonObject Value(string email, string accountId, string refresh) => new()
    {
        ["type"] = "oauth",
        ["methodID"] = "chatgpt-browser",
        ["access"] = Jwt(email, accountId),
        ["refresh"] = refresh,
        ["expires"] = 4102444800000L,
        ["metadata"] = new JsonObject { ["accountID"] = accountId, ["cockpitEmail"] = email, ["id_token"] = "fake-id-token" },
    };

    private static async Task<string> AddAsync(AppServices services, string email, string accountId, string refresh, bool activate)
        => await services.Backend.CreateCredentialAsync("openai", email + " [" + accountId + "]", Value(email, accountId, refresh), activate);

    private void WriteCodexLogin(string email, string accountId, string refresh)
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(CodexAuth, new JsonObject
        {
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject { ["id_token"] = "fake-id-token", ["access_token"] = Jwt(email, accountId), ["refresh_token"] = refresh, ["account_id"] = accountId },
            ["last_refresh"] = "2026-10-01T10:00:00Z",
        }.ToJsonString() + "\n");
    }

    private string InitializeHermes(AppServices services)
    {
        var home = Path.Combine(_root, "hermes");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "config.yaml"), "model: {}");
        services.Settings.HermesHome = home;
        return Path.Combine(home, "auth.json");
    }

    [AvaloniaFact]
    public async Task HermesCanImportSeveralCheckedCodexLoginsFromOneExportWithoutWritingTheVault()
    {
        var (services, vm, dialogs) = NewVm();
        var authPath = InitializeHermes(services);
        vm.SwitchTargetHermes = true;
        Assert.Equal(SwitchTarget.Hermes, new SettingsStore(_settingsPath).Load().SwitchTarget);
        var file = Path.Combine(_root, "accounts.json");
        var export = new JsonArray(CockpitLogin("one", "team-a"), CockpitLogin("two", "team-b"),
            CockpitLogin("three", "team-c"), CockpitLogin("one", "team-a"),
            new JsonObject { ["auth_mode"] = "apikey", ["id"] = "api-demo", ["openai_api_key"] = "test-key", ["api_base_url"] = "https://example.test/v1" },
            new JsonObject { ["auth_mode"] = "oauth", ["email"] = "missing-token@example.test" });
        var source = export.ToJsonString();
        File.WriteAllText(file, source);
        dialogs.OpenFile = file;

        await vm.ImportCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.ImportRows.Count);
        Assert.All(vm.ImportRows, row => Assert.True(row.IsCodex));
        Assert.Contains(authPath, vm.ImportNotes);
        Assert.Contains("1 个 API", vm.ImportNotes);
        Assert.Contains("1 个无效登录", vm.ImportNotes);
        Assert.True(vm.HasImportNotes);
        vm.ImportRows[2].IsImportSelected = false;
        await vm.CommitImportCommand.ExecuteAsync(null);

        Assert.Empty(dialogs.Warnings);
        Assert.Contains("同时续期", Assert.Single(dialogs.Confirms));
        Assert.Contains("新增 2，已存在 1", Assert.Single(dialogs.Infos));
        Assert.Equal(source, File.ReadAllText(file));
        Assert.Empty(services.Vault.Load());
        Assert.Empty(services.Backups.ListBackups());
        var pool = JsonNode.Parse(File.ReadAllText(authPath))!["credential_pool"]!["openai-codex"]!.AsArray();
        Assert.Equal(new[] { "refresh-one", "refresh-two" }, pool.Select(r => r!["refresh_token"]!.GetValue<string>()));
        Assert.Equal("Hermes 已找到 · 池中 2 个号、0 个 API", vm.TargetStatusText);
        Assert.DoesNotContain("refresh-one", File.ReadAllText(services.Log.RunLogPath));
    }

    [AvaloniaFact]
    public async Task StagedHermesAdditionsDoNotFollowAChangedDestination()
    {
        var (services, vm, dialogs) = NewVm();
        var original = InitializeHermes(services);
        vm.SwitchTargetHermes = true;
        await AddAsync(services, "one@example.test", "team-a", "one-token", activate: false);
        await AddAsync(services, "two@example.test", "team-b", "two-token", activate: false);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Accounts.Count);
        foreach (var row in vm.Accounts.ToArray()) { row.JoinPoolCommand.Execute(null); }
        Assert.Equal(2, vm.PendingPoolCount);
        Assert.False(File.Exists(original));

        var changed = Path.Combine(_root, "changed-hermes");
        Directory.CreateDirectory(changed);
        File.WriteAllText(Path.Combine(changed, "config.yaml"), "model: {}");
        services.Settings.HermesHome = changed;
        await vm.WritePoolCommand.ExecuteAsync(null);
        Assert.False(vm.HasPendingPoolChanges);
        Assert.Contains("核对目标档案未确认", Assert.Single(dialogs.Warnings));
        Assert.False(File.Exists(original));
        Assert.False(File.Exists(Path.Combine(changed, "auth.json")));

        services.Settings.HermesHome = Path.GetDirectoryName(original);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        foreach (var row in vm.Accounts.Where(row => row.CanJoinPool).ToArray()) { row.JoinPoolCommand.Execute(null); }
        await vm.WritePoolCommand.ExecuteAsync(null);
        var pool = JsonNode.Parse(File.ReadAllText(original))!["credential_pool"]!["openai-codex"]!.AsArray();
        Assert.Equal(new[] { "one-token", "two-token" }, pool.Select(row => (string)row!["refresh_token"]!).Order());
        Assert.False(vm.HasPendingPoolChanges);
    }

    [AvaloniaFact]
    public async Task LeavingAHermesDraftRetainsItButExplicitDiscardStillAsksFirst()
    {
        var (services, vm, dialogs) = NewVm(confirm: false);
        var auth = InitializeHermes(services);
        vm.SwitchTargetHermes = true;
        await AddAsync(services, "one@example.test", "team-a", "one-token", activate: false);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Single(vm.Accounts).JoinPoolCommand.Execute(null);
        vm.SwitchTargetPi = true;
        Assert.True(vm.SwitchTargetPi);
        Assert.Empty(dialogs.Confirms);
        Assert.False(vm.HasPendingPoolChanges);
        vm.SwitchTargetHermes = true;
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.PendingPoolCount);
        Assert.False(await vm.ConfirmDiscardPoolAsync());
        Assert.Equal(1, vm.PendingPoolCount);
        Assert.Contains("Hermes", Assert.Single(dialogs.Confirms));
        dialogs.Confirm = true;
        Assert.True(await vm.ConfirmDiscardPoolAsync());
        Assert.False(vm.HasPendingPoolChanges);
        Assert.False(File.Exists(auth));
    }

    private static JsonObject CockpitLogin(string name, string workspace) => new()
    {
        ["auth_mode"] = "oauth", ["email"] = name + "@example.test", ["account_id"] = workspace,
        ["tokens"] = new JsonObject { ["access_token"] = Jwt(name + "@example.test", workspace), ["refresh_token"] = "refresh-" + name },
    };

    private byte[] WriteProjectState()
    {
        Directory.CreateDirectory(CodexHome);
        File.WriteAllText(CodexState, """
            {"local-projects":{"p-active":{}},"project-order":["p-active"],
             "electron-account-renderer-state-v1":{"owner":"scope-a","inactive":{
               "scope-b":{"atoms":{},"globals":{"local-projects":{"p-inactive":{}},"project-order":["p-inactive"]}}
             }}}
            """);
        return File.ReadAllBytes(CodexState);
    }

    private void AssertProjectsShared()
    {
        Assert.False(_desktop.Running);
        var root = JsonNode.Parse(File.ReadAllText(CodexState))!;
        Assert.Equal(2, root["local-projects"]!.AsObject().Count);
        Assert.True(JsonNode.DeepEquals(root["local-projects"], root["electron-account-renderer-state-v1"]!["inactive"]!["scope-b"]!["globals"]!["local-projects"]));
    }

    private void TrackCodexOrder(AppServices services)
    {
        services.Log.EntryWritten += (_, entry) =>
        {
            if (entry.Message.StartsWith("Codex：已把该账号写入 ", StringComparison.Ordinal)
                || entry.Message.StartsWith("Codex：已改用 API ", StringComparison.Ordinal)) { _desktop.Order.Add("Write"); }
            if (entry.Message.StartsWith("已让各账号共用 ", StringComparison.Ordinal)) { _desktop.Order.Add("Share"); }
        };
    }

    private static AccountRowViewModel Row(MainWindowViewModel vm, string id) => vm.Accounts.Single(a => a.Row.CredentialId == id);

    private static async Task<string> AddSwitchRowAsync(AppServices services, bool api)
    {
        if (!api) { return await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false); }
        var added = await services.Actions.CreateManagedApiProviderAsync(AccountActions.NewApiProviderId(), "测试 API",
            "https://api.example.test/v1", new[] { "test-model" }, "fake-api-key", useResponses: true);
        Assert.True(added.Saved && added.Complete, added.Warning);
        var report = await services.ImportToTargetAsync(SwitchTarget.Codex, [], [added.ProviderID]);
        Assert.Contains("API 已同步", report);
        return added.CredentialID;
    }

    // ---- the tick boxes -------------------------------------------------------

    [AvaloniaFact]
    public void ExactlyOneBoxIsTickedAndUntickingTheSelectedOneIsRefused()
    {
        var (_, vm, _) = NewVm();
        Assert.True(vm.SwitchTargetCodex);

        vm.SwitchTargetOpenCode = true;
        Assert.False(vm.SwitchTargetCodex);
        Assert.True(vm.SwitchTargetOpenCode);

        vm.SwitchTargetOpenCode = false;
        Assert.True(vm.SwitchTargetOpenCode);

        vm.SwitchTargetOmp = true;
        Assert.False(vm.SwitchTargetOpenCode);
        Assert.Equal(SwitchTarget.Omp, vm.SelectedSwitchTarget);
    }

    [AvaloniaFact]
    public void TheChoiceIsPersistedAndSurvivesAReload()
    {
        var (services, vm, _) = NewVm();
        vm.SwitchTargetPi = true;

        Assert.Equal(SwitchTarget.Pi, new SettingsStore(_settingsPath).Load().SwitchTarget);
        Assert.Contains("\"SwitchTarget\": \"Pi\"", File.ReadAllText(_settingsPath));

        var reloaded = NewServices(new SettingsStore(_settingsPath).Load());
        var vm2 = new MainWindowViewModel(reloaded, new ScriptedDialogs(), startBackgroundWork: false, settingsStore: new SettingsStore(_settingsPath));
        Assert.True(vm2.SwitchTargetPi);
        Assert.False(vm2.SwitchTargetCodex || vm2.SwitchTargetOmp || vm2.SwitchTargetOpenCode);
        _ = services;
    }

    [AvaloniaFact]
    public void ProviderWarningsAppearInTheStatusBar()
    {
        var (_, vm, _) = NewVm();
        vm.ProviderWarning = "供应商缺少 Key";
        Assert.True(vm.HasStatusWarning);
        Assert.Contains("供应商缺少 Key", vm.DisplayStatusText);

        vm.ProviderWarning = string.Empty;
        vm.SwitchTargetOmp = true;
        Assert.False(vm.HasStatusWarning);
    }

    // ---- the "当前" marker -------------------------------------------------------

    [AvaloniaTheory]
    [InlineData(SwitchTarget.Codex, "B")]
    [InlineData(SwitchTarget.OpenCode, "C")]
    public async Task TheCurrentMarkerFollowsTheSelectedTarget(SwitchTarget target, string expected)
    {
        var (services, vm, _) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: false);
        var b = await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        var c = await AddAsync(services, "c@example.test", "acct-3", "refresh-c", activate: false);
        WriteCodexLogin("b@example.test", "acct-2", "refresh-b");
        _openCode.AddLogin("c@example.test", "acct-3", "refresh-c", active: true);
        var ids = new Dictionary<string, string> { ["B"] = b, ["C"] = c };

        vm.SelectSwitchTargetForTest(target);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);

        var current = Assert.Single(vm.Accounts, r => r.IsCurrent);
        Assert.True(current.CanSwitch);
        Assert.Equal(ids[expected], current.Row.CredentialId);
        Assert.Equal(target.Display() + " 已找到", vm.TargetStatusText);
        Assert.Equal(ids[expected], vm.Accounts[0].Row.CredentialId); // the current account is pinned first
    }

    // ---- switching ---------------------------------------------------------------

    [AvaloniaTheory]
    [InlineData(SwitchTarget.OpenCode)]
    [InlineData(SwitchTarget.Pi)]
    public async Task SwitchingTheDisplayedCurrentLoginRechecksTheActualTarget(SwitchTarget target)
    {
        var (services, vm, _) = NewVm();
        Directory.CreateDirectory(services.Pi.AgentDir);
        _openCode.Available = true;
        var first = await AddAsync(services, "first@example.test", "acct-1", "refresh-first", false);
        var second = await AddAsync(services, "second@example.test", "acct-2", "refresh-second", false);
        vm.SelectSwitchTargetForTest(target);
        await services.SwitchAsync(first);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var row = Row(vm, first);
        Assert.True(row.IsCurrent && row.CanSwitch);

        await services.SwitchAsync(second); // External change since the snapshot was displayed.
        await row.SwitchCommand.ExecuteAsync(null);
        Assert.Equal(first, (await services.Targets.GetCurrentAsync(target)).Id);
    }

    [AvaloniaFact]
    public async Task ASharedAccountAsksFirstAndDecliningChangesNothing()
    {
        var (services, vm, dialogs) = NewVm(confirm: false);
        var a = await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: false);
        _openCode.AddLogin("a@example.test", "acct-1", "refresh-a", active: true);
        await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        WriteCodexLogin("b@example.test", "acct-2", "refresh-b");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var codexBefore = File.ReadAllBytes(CodexAuth);
        var dshBefore = File.ReadAllBytes(DshCredentials);

        await vm.SwitchAsync(Row(vm, a));

        Assert.Single(dialogs.Confirms);
        Assert.Contains("OpenCode", dialogs.Confirms[0]);
        Assert.Contains("refresh_token_reused", dialogs.Confirms[0]);
        Assert.Equal(codexBefore, File.ReadAllBytes(CodexAuth));
        Assert.Equal(dshBefore, File.ReadAllBytes(DshCredentials));
        Assert.Contains("已取消", vm.StatusText);
    }

    [AvaloniaFact]
    public async Task ConfirmingTheSharedSwitchWritesOnlyTheSelectedTargetAndSaysWhich()
    {
        var (services, vm, dialogs) = NewVm(confirm: true);
        var a = await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: false);
        _openCode.AddLogin("a@example.test", "acct-1", "refresh-a", active: true);
        await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        WriteCodexLogin("b@example.test", "acct-2", "refresh-b");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var dshBefore = File.ReadAllBytes(DshCredentials);

        await vm.SwitchAsync(Row(vm, a));

        Assert.Single(dialogs.Confirms);
        Assert.StartsWith("已切换 Codex 账号：", vm.StatusText);
        Assert.Contains("refresh-a", File.ReadAllText(CodexAuth));
        Assert.Equal(dshBefore, File.ReadAllBytes(DshCredentials));
        Assert.True(Row(vm, a).IsCurrent);
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ARunningDesktopIsStoppedBeforeWritingAndStartedAfterSharingOnlyWhenConfirmed(bool api, bool restart)
    {
        var (services, vm, dialogs) = NewVm();
        dialogs.Choice = restart ? CodexSwitchChoice.Desktop : CodexSwitchChoice.CliOnly;
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var b = await AddSwitchRowAsync(services, api);
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var authBefore = File.ReadAllBytes(CodexAuth);
        var configBefore = services.CodexApi.ReadText();
        var stateBefore = WriteProjectState();
        TrackCodexOrder(services);
        dialogs.OnChoose = () =>
        {
            Assert.Equal(authBefore, File.ReadAllBytes(CodexAuth));
            Assert.Equal(configBefore, services.CodexApi.ReadText());
            Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        };
        _desktop.OnStop = () =>
        {
            Assert.Equal(authBefore, File.ReadAllBytes(CodexAuth));
            Assert.Equal(configBefore, services.CodexApi.ReadText());
            Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        };
        _desktop.OnStart = () =>
        {
            if (api) { Assert.NotEqual(configBefore, services.CodexApi.ReadText()); }
            else { Assert.NotEqual(authBefore, File.ReadAllBytes(CodexAuth)); }
            AssertProjectsShared();
        };
        _desktop.Running = true;

        await vm.SwitchAsync(Row(vm, b));

        var prompt = Assert.Single(dialogs.SwitchPrompts);
        Assert.Equal(CodexClientState.DesktopRunning, prompt.Client);
        Assert.Equal(api, prompt.IsApi);
        Assert.Empty(dialogs.Confirms);
        if (api) { Assert.NotEqual(configBefore, services.CodexApi.ReadText()); }
        else { Assert.Contains("refresh-b", File.ReadAllText(CodexAuth)); }
        Assert.Equal(restart ? 1 : 0, _desktop.Stops);
        Assert.Equal(restart ? 1 : 0, _desktop.Starts);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(restart ? new[] { "Stop", "Write", "Share", "Start" } : new[] { "Write" }, _desktop.Order);
        Assert.Empty(dialogs.Warnings);
        Assert.Contains(restart ? "已启动 Codex 桌面版" : "桌面版未改动", vm.StatusText);
        if (!restart)
        {
            Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
            Assert.False(File.Exists(CodexState + ".ai-account-manager.bak"));
        }
    }

    [AvaloniaFact]
    public async Task ClickingTheCurrentCodexAccountStillOffersTheRestart()
    {
        var (services, vm, dialogs) = NewVm(confirm: true);
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        WriteCodexLogin("b@example.test", "acct-2", "refresh-b");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.True(Row(vm, b).IsCurrent);
        var authBefore = File.ReadAllBytes(CodexAuth);
        WriteProjectState();
        TrackCodexOrder(services);
        _desktop.OnStart = AssertProjectsShared;
        _desktop.Running = true;

        await vm.SwitchAsync(Row(vm, b));

        Assert.Equal(CodexClientState.DesktopRunning, Assert.Single(dialogs.SwitchPrompts).Client);
        Assert.Equal(1, _desktop.Stops);
        Assert.Equal(1, _desktop.Starts);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(new[] { "Stop", "Share", "Start" }, _desktop.Order);
        Assert.Equal(authBefore, File.ReadAllBytes(CodexAuth)); // nothing switched
        Assert.Contains("已启动 Codex 桌面版", vm.StatusText);

        _desktop.Running = false; // not running: just says it is current
        await vm.SwitchAsync(Row(vm, b));
        Assert.Single(dialogs.SwitchPrompts);
        Assert.Contains("已经是 Codex 的当前账号", vm.StatusText);
        Assert.Equal(1, _desktop.Starts);
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task CurrentCodexRowOffersLaunchOnlyForAnInstalledDesktop(bool api, bool installed)
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var b = await AddSwitchRowAsync(services, api);
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await services.SwitchAsync(b);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var row = Row(vm, b);
        Assert.True(row.IsCurrent);
        var authBefore = File.ReadAllBytes(CodexAuth);
        var configBefore = services.CodexApi.ReadText();
        var stateBefore = WriteProjectState();
        TrackCodexOrder(services);
        _desktop.OnStart = AssertProjectsShared;
        _desktop.Installed = installed;

        await vm.SwitchAsync(row);

        Assert.Empty(dialogs.Confirms);
        Assert.Equal(installed ? 1 : 0, dialogs.SwitchPrompts.Count);
        Assert.Equal(installed ? 1 : 0, _desktop.Starts);
        Assert.Equal(0, _desktop.Stops);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(installed ? new[] { "Share", "Start" } : Array.Empty<string>(), _desktop.Order);
        if (!installed) { Assert.Equal(stateBefore, File.ReadAllBytes(CodexState)); }
        Assert.Equal(authBefore, File.ReadAllBytes(CodexAuth));
        Assert.Equal(configBefore, services.CodexApi.ReadText());
        Assert.Equal(row.Title + " 已经是 Codex 的当前账号" + (installed ? " · 已启动 Codex 桌面版" : "。"), vm.StatusText);
    }

    [AvaloniaTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task AnotherCodexRowOffersLaunchOnlyForAnInstalledDesktop(bool api, bool installed)
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var b = await AddSwitchRowAsync(services, api);
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.False(Row(vm, b).IsCurrent);
        var stateBefore = WriteProjectState();
        TrackCodexOrder(services);
        _desktop.OnStart = AssertProjectsShared;
        _desktop.Installed = installed;

        await vm.SwitchAsync(Row(vm, b));

        Assert.Empty(dialogs.Confirms);
        Assert.Equal(installed ? 1 : 0, dialogs.SwitchPrompts.Count);
        Assert.Equal(installed ? 1 : 0, _desktop.Starts);
        Assert.Equal(0, _desktop.Stops);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(installed ? new[] { "Write", "Share", "Start" } : new[] { "Write" }, _desktop.Order);
        if (!installed) { Assert.Equal(stateBefore, File.ReadAllBytes(CodexState)); }
        Assert.True(Row(vm, b).IsCurrent);
        Assert.StartsWith("已切换 Codex 账号：", vm.StatusText);
        if (installed)
        {
            Assert.EndsWith(" · 已启动 Codex 桌面版", vm.StatusText);
            Assert.DoesNotContain("重启后才生效", vm.StatusText);
        }
        else { Assert.Contains("重启后才生效", vm.StatusText); }
    }

    [AvaloniaFact]
    public async Task WithoutARunningDesktopAppTheCodexSwitchDoesNotAsk()
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);

        await vm.SwitchAsync(Row(vm, b));

        Assert.Empty(dialogs.Confirms);
        Assert.Empty(dialogs.SwitchPrompts);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(0, _desktop.Starts);
    }

    [AvaloniaFact]
    public async Task AnAccountNobodyElseUsesIsSwitchedWithoutAsking()
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        _openCode.Available = true;
        vm.SelectSwitchTargetForTest(SwitchTarget.OpenCode);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);

        await vm.SwitchAsync(Row(vm, b));

        Assert.Empty(dialogs.Confirms);
        Assert.StartsWith("已切换 OpenCode 账号：", vm.StatusText);
        Assert.Equal("refresh-b", _openCode.Credentials.Single(c => c["active"]!.GetValue<bool>())["value"]!["refresh"]!.GetValue<string>());
        Assert.True(Row(vm, b).IsCurrent);
    }

    [AvaloniaFact]
    public async Task AMissingOpenCodeStopsTheSwitchWithAClearMessage()
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        vm.SelectSwitchTargetForTest(SwitchTarget.OpenCode);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.Contains("OpenCode", vm.ProviderWarning); // the list already says why there is no current account
        var dshBefore = File.ReadAllBytes(DshCredentials);

        await vm.SwitchAsync(Row(vm, b));

        Assert.Contains("找不到 OpenCode", vm.StatusText);
        Assert.Contains(dialogs.Warnings, w => w.Contains("找不到 OpenCode"));
        Assert.Equal(dshBefore, File.ReadAllBytes(DshCredentials));
        Assert.False(File.Exists(CodexAuth));
        Assert.Empty(_openCode.Credentials);
    }

    [AvaloniaFact]
    public async Task OneCodexPromptIncludesTheSharedTokenWarningAndCancelLeavesTheLoginUntouched()
    {
        var (services, vm, dialogs) = NewVm();
        var a = await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: false);
        _openCode.AddLogin("a@example.test", "acct-1", "refresh-a", active: true);
        await AddAsync(services, "b@example.test", "acct-2", "refresh-b", activate: false);
        WriteCodexLogin("b@example.test", "acct-2", "refresh-b");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var codexBefore = File.ReadAllBytes(CodexAuth);

        _desktop.Running = true;
        dialogs.Choice = CodexSwitchChoice.Cancel;
        await vm.SwitchAsync(Row(vm, a));

        Assert.Empty(dialogs.Confirms);
        Assert.Contains("OpenCode", Assert.Single(dialogs.SwitchPrompts).SharedWarning);
        Assert.Equal(codexBefore, File.ReadAllBytes(CodexAuth));
        Assert.Empty(_desktop.Order);
        Assert.Contains("已取消", vm.StatusText);
    }

    [AvaloniaTheory]
    [InlineData(CodexSwitchChoice.Cancel)]
    [InlineData(CodexSwitchChoice.CliOnly)]
    public async Task FirstUseOfAnApiIsImportedAndSelectedOnlyAfterConsent(CodexSwitchChoice choice)
    {
        var (services, vm, dialogs) = NewVm();
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var added = await services.Actions.CreateManagedApiProviderAsync(AccountActions.NewApiProviderId(), "本地 API",
            "https://first.example.test/v1", ["first-model"], "fake-first-key", useResponses: true);
        Assert.True(added.Saved && added.Complete);
        var stored = await AddSwitchRowAsync(services, api: true);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.True(Row(vm, stored).IsApiWritten);
        Assert.False(Row(vm, stored).IsCurrent);
        Assert.False(Row(vm, added.CredentialID).IsApiWritten);
        _desktop.Installed = true;
        var stateBefore = WriteProjectState();

        var before = services.CodexApi.ReadText();
        dialogs.Choice = choice;
        await vm.WriteApiAsync(Row(vm, added.CredentialID));

        Assert.Empty(dialogs.Confirms);
        Assert.Equal(0, _desktop.Starts);
        Assert.Equal(0, _desktop.Stops);
        Assert.Equal(0, _desktop.Restarts);
        Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        Assert.False(File.Exists(CodexState + ".ai-account-manager.bak"));
        Assert.True(Assert.Single(dialogs.SwitchPrompts).IsApi);
        Assert.Contains("refresh-c", File.ReadAllText(CodexAuth));
        Assert.Equal(choice != CodexSwitchChoice.Cancel, Row(vm, added.CredentialID).IsApiWritten);
        Assert.True(Row(vm, stored).IsApiWritten);
        if (choice == CodexSwitchChoice.Cancel)
        {
            Assert.Equal(before, services.CodexApi.ReadText());
            Assert.DoesNotContain(added.ProviderID, services.CodexApi.LegacyProviderIds);
            Assert.False(Row(vm, added.CredentialID).IsCurrent);
        }
        else
        {
            Assert.Equal(added.ProviderID, services.CodexApi.CurrentApi());
            Assert.Contains("first-model", services.CodexApi.ReadText());
            Assert.True(Row(vm, added.CredentialID).IsCurrent);
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManagedDaemonIsOnlyRestartedAfterConsentAndWriting(bool restart)
    {
        var (services, vm, dialogs) = NewVm();
        dialogs.Choice = restart ? CodexSwitchChoice.Desktop : CodexSwitchChoice.CliOnly;
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddSwitchRowAsync(services, api: false);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var stateBefore = WriteProjectState();
        TrackCodexOrder(services);
        _desktop.DaemonRunning = true;
        dialogs.OnChoose = () => Assert.Contains("refresh-c", File.ReadAllText(CodexAuth));

        await vm.SwitchAsync(Row(vm, b));

        Assert.Equal(CodexClientState.ServiceOnly, Assert.Single(dialogs.SwitchPrompts).Client);
        Assert.Equal(0, _desktop.Stops);
        Assert.Equal(0, _desktop.Starts);
        Assert.Equal(restart ? 1 : 0, _desktop.Restarts);
        Assert.Equal(restart ? new[] { "Write", "Restart" } : new[] { "Write" }, _desktop.Order);
        Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        Assert.True(Row(vm, b).IsCurrent);
    }

    [AvaloniaFact]
    public async Task ADesktopAndManagedDaemonStopOnlyTheDesktopBeforeWritingAndRestartTheDaemonAfterSharing()
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddSwitchRowAsync(services, api: false);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        WriteProjectState();
        TrackCodexOrder(services);
        _desktop.Running = true;
        _desktop.Installed = true;
        _desktop.DaemonRunning = true;
        _desktop.OnStop = () => Assert.True(_desktop.DaemonRunning);
        _desktop.OnRestart = () =>
        {
            Assert.Contains("refresh-b", File.ReadAllText(CodexAuth));
            AssertProjectsShared();
        };

        await vm.SwitchAsync(Row(vm, b));

        Assert.Equal(CodexClientState.DesktopRunning, Assert.Single(dialogs.SwitchPrompts).Client);
        Assert.Equal(new[] { "Stop", "Write", "Share", "Restart" }, _desktop.Order);
        Assert.Empty(dialogs.Warnings);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADesktopThatWillNotStopPreventsTheAuthWrite(bool stopThrows)
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddSwitchRowAsync(services, api: false);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var authBefore = File.ReadAllBytes(CodexAuth);
        var stateBefore = WriteProjectState();
        TrackCodexOrder(services);
        _desktop.Running = true;
        _desktop.RefusesStop = true;
        if (stopThrows) { _desktop.OnStop = () => throw new InvalidOperationException("程序仍未退出，已取消切换"); }

        await vm.SwitchAsync(Row(vm, b));

        Assert.Single(dialogs.SwitchPrompts);
        Assert.Contains("已取消切换", Assert.Single(dialogs.Warnings));
        Assert.Equal(new[] { "Stop" }, _desktop.Order);
        Assert.Equal(authBefore, File.ReadAllBytes(CodexAuth));
        Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        Assert.False(vm.IsBusy);
    }

    [AvaloniaFact]
    public async Task ASharingFailureIsLoggedAndDoesNotPreventSwitchingOrStarting()
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        var b = await AddSwitchRowAsync(services, api: false);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        var stateBefore = WriteProjectState();
        Directory.CreateDirectory(CodexState + ".ai-account-manager.bak");
        TrackCodexOrder(services);
        _desktop.Installed = true;

        await vm.SwitchAsync(Row(vm, b));

        Assert.Empty(dialogs.Confirms);
        Assert.Empty(dialogs.Warnings);
        Assert.Equal(new[] { "Write", "Start" }, _desktop.Order);
        Assert.True(Row(vm, b).IsCurrent);
        Assert.Equal(stateBefore, File.ReadAllBytes(CodexState));
        Assert.Empty(Directory.GetFiles(CodexHome, "*.tmp"));
        Assert.Contains("共享 Codex 本地项目失败（不影响切换）", File.ReadAllText(services.Log.RunLogPath));
        Assert.Contains("已启动 Codex 桌面版", vm.StatusText);
    }

    // ---- fakes ------------------------------------------------------------------

    private void WriteThreads()
    {
        using var connection = OpenThreads();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE threads (model_provider TEXT); INSERT INTO threads VALUES ('openai'), ('ai-account-manager'), ('api-legacy'), ('foreign')";
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenThreads()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(CodexHome, "state_5.sqlite"), Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private string[] ThreadProviders()
    {
        using var connection = OpenThreads();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT model_provider FROM threads ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var providers = new List<string>();
        while (reader.Read()) { providers.Add(reader.GetString(0)); }
        return providers.ToArray();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CodexProviderSwitchRetagsThreadsAfterStoppingAndBeforeStarting(bool api)
    {
        var (services, vm, dialogs) = NewVm();
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var apiId = await AddSwitchRowAsync(services, api: true);
        var targetId = api ? apiId : await AddSwitchRowAsync(services, api: false);
        if (!api)
        {
            var provider = (await services.Backend.GetCredentialsAsync()).Single(c => c!["id"]!.GetValue<string>() == apiId)!["integrationID"]!.GetValue<string>();
            services.CodexApi.Use(provider);
        }
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        services.Settings.SharedCodexApis.Add("api-legacy");
        WriteThreads();
        _desktop.Installed = true;
        _desktop.Running = true;
        var target = api ? CodexApiConfig.ProviderId : "openai";
        _desktop.OnStop = () => Assert.Equal(new[] { "openai", CodexApiConfig.ProviderId, "api-legacy", "foreign" }, ThreadProviders());
        _desktop.OnStart = () => Assert.Equal(new[] { target, target, target, "foreign" }, ThreadProviders());

        await vm.SwitchAsync(Row(vm, targetId));

        Assert.Empty(dialogs.Warnings);
        Assert.Equal(1, _desktop.Stops);
        Assert.Equal(1, _desktop.Starts);
        Assert.Equal(new[] { target, target, target, "foreign" }, ThreadProviders());
        Assert.True(File.Exists(Path.Combine(CodexHome, "state_5.sqlite.ai-account-manager.bak")));
        Assert.Contains("已让 2 条 Codex 对话在当前账号/API 下可见", File.ReadAllText(services.Log.RunLogPath));
    }

    [AvaloniaFact]
    public async Task CliOnlyLeavesDesktopThreadProvidersUnchangedOnAllPlatforms()
    {
        var (services, vm, dialogs) = NewVm();
        dialogs.Choice = CodexSwitchChoice.CliOnly;
        await AddAsync(services, "a@example.test", "acct-1", "refresh-a", activate: true);
        WriteCodexLogin("c@example.test", "acct-3", "refresh-c");
        var apiId = await AddSwitchRowAsync(services, api: true);
        vm.SelectSwitchTargetForTest(SwitchTarget.Codex);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        services.Settings.SharedCodexApis.Add("api-legacy");
        WriteThreads();
        _desktop.Running = true;
        _desktop.Installed = true;

        await vm.SwitchAsync(Row(vm, apiId));

        Assert.Single(dialogs.SwitchPrompts);
        Assert.Equal(0, _desktop.Stops);
        Assert.Equal(0, _desktop.Starts);
        Assert.Equal(new[] { "openai", CodexApiConfig.ProviderId, "api-legacy", "foreign" }, ThreadProviders());
        Assert.False(File.Exists(Path.Combine(CodexHome, "state_5.sqlite.ai-account-manager.bak")));
    }

    [AvaloniaFact]
    public async Task AutoRefreshDoesNotQueryTheCurrentApiAsACodexLogin()
    {
        var (services, vm, _) = NewVm();
        Directory.CreateDirectory(CodexHome);
        var id = await AddSwitchRowAsync(services, api: true);
        await services.SwitchAsync(id);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.True(Row(vm, id).IsCurrent);

        var tick = typeof(MainWindowViewModel).GetMethod("AutoRefreshTickAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)tick.Invoke(vm, null)!;

        Assert.Contains("没有可刷新的 Codex 账号", vm.StatusText);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuotaResultsUpdatePlanLabelsAndCachedResultsRespectNewerTokens(bool newerToken)
    {
        var (_, vm, _) = NewVm();
        var observed = DateTimeOffset.Parse("2026-10-08T12:00:00Z");
        var value = Value("a@example.test", "acct-1", "synthetic-refresh");
        value["access"] = Jwt("a@example.test", "acct-1", plan: "self_serve_business_prolite", iat: observed.AddSeconds(newerToken ? 1 : -1).ToUnixTimeSeconds());
        var row = new AccountRowViewModel(new AccountRow
        {
            Kind = AccountKind.Codex, AccountId = "acct-1", Workspace = "研究组", Plan = "self_serve_business_prolite", Value = value,
        }, vm);
        AccountRowViewModel.AssignTeamColors([row]);
        var tone = row.PlanTone;
        var changed = new List<string>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName!);
        var result = new AccountQuotaResult
        {
            State = QuotaResultState.Success, CheckedAt = observed, Usage = new QuotaUsage { Plan = "team" },
        };

        var apply = typeof(MainWindowViewModel).GetMethod("ApplyQuota", BindingFlags.Instance | BindingFlags.NonPublic)!;
        apply.Invoke(vm, new object[] { row, result, newerToken });

        Assert.Equal(newerToken ? "self_serve_business_prolite" : "team", row.Row.Plan);
        Assert.Equal(newerToken ? "TeamPro α" : "Team α", row.PlanText);
        Assert.Equal($"ChatGPT Business（原 Team）{(newerToken ? "高级" : "标准")}席位 · 团队 α：研究组", row.PlanTooltip);
        if (!newerToken)
        {
            Assert.Contains(nameof(AccountRowViewModel.PlanText), changed);
            Assert.Contains(nameof(AccountRowViewModel.PlanTooltip), changed);
        }
        Assert.Equal(tone, row.PlanTone);
    }

    [AvaloniaFact]
    public void WorkspaceColorUsesTheStableIdentityNotItsLabelOrSeat()
    {
        var (_, vm, _) = NewVm();
        AccountRowViewModel Seat(string id, string label, string plan) => new(new AccountRow
            { Kind = AccountKind.Codex, AccountId = id, Workspace = label, Plan = plan }, vm);
        var seats = Enumerable.Range(0, 5).Select(i => Seat($"team-{i}", "研究组", "team")).ToList();
        var upgraded = Seat("team-0", "改名", "self_serve_business_pro");
        seats.Add(upgraded);
        AccountRowViewModel.AssignTeamColors(seats);
        var colors = seats.Select(row => row.PlanTone).ToArray();
        Assert.Equal(5, colors.Distinct().Count());
        Assert.Equal(colors[0], upgraded.PlanTone);
        AccountRowViewModel.AssignTeamColors(seats.AsEnumerable().Reverse());
        Assert.Equal(colors, seats.Select(row => row.PlanTone));
        Assert.Equal(Seat("a", "甲", "plus").PlanTone, Seat("b", "乙", "pro").PlanTone);
    }

    [Theory]
    [InlineData(SwitchTarget.Codex, "Codex 已找到")]
    [InlineData(SwitchTarget.OpenCode, "OpenCode 已找到")]
    [InlineData(SwitchTarget.Pi, "Pi 已找到")]
    [InlineData(SwitchTarget.Omp, "OMP 已连接 · 池中 3 个号、2 个 API")]
    [InlineData(SwitchTarget.Hermes, "Hermes 已找到 · 池中 3 个号、2 个 API")]
    public void StatusDistinguishesSwitchAndPoolTargets(SwitchTarget target, string expected)
    {
        Assert.Equal(expected, MainWindowViewModel.FormatTargetStatus(target, true, 3, 2));
        Assert.Equal(target.Display() + " 未连接", MainWindowViewModel.FormatTargetStatus(target, false, 3, 2));
    }

    [AvaloniaFact]
    public async Task RefreshUsesTheSelectionOrAllSubscriptionsButNeverQueriesApiRows()
    {
        var (_, vm, _) = NewVm();
        AccountRowViewModel AddRow(string key, AccountKind kind)
        {
            // No matching stored credentials: a local MissingToken result, never an HTTP request.
            var row = new AccountRowViewModel(new AccountRow { Key = key, Kind = kind, CredentialId = key }, vm);
            vm.Accounts.Add(row);
            return row;
        }
        var a = AddRow("a", AccountKind.Codex);
        var b = AddRow("b", AccountKind.Codex);
        var api = AddRow("api", AccountKind.Api);
        api.IsQuotaSelected = true;
        await vm.QuerySelectedCommand.ExecuteAsync(null);
        Assert.Equal("未查询", a.Quota5h.Text);
        Assert.Equal("未查询", b.Quota5h.Text);
        a.IsQuotaSelected = true;
        await vm.QuerySelectedCommand.ExecuteAsync(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal("缺少令牌", a.StateText);
        Assert.Equal("未查询", b.Quota5h.Text);
        vm.SelectAllVisibleChecked = false;
        await vm.QuerySelectedCommand.ExecuteAsync(null);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Equal("缺少令牌", b.StateText);
        Assert.Equal("未查询", api.Quota5h.Text);
    }

    [Fact]
    public void QuotaResetLineAndTooltipUseBeijingTimeAcrossMidnight()
    {
        var reset = new DateTimeOffset(2090, 12, 5, 16, 49, 0, TimeSpan.Zero);
        var cell = QuotaCellViewModel.FromResult(new AccountQuotaResult
        {
            CheckedAt = reset.AddHours(-2),
            Usage = new QuotaUsage { PrimaryPercent = 82, PrimaryReset = reset },
        }, primary: true);
        Assert.Equal("18%", cell.Text);
        Assert.EndsWith(" · 12-06 00:49", cell.ResetText);
        Assert.Contains("北京时间", cell.Tooltip);
        Assert.Contains("2090-12-06 00:49", cell.Tooltip);
    }

    [AvaloniaFact]
    public async Task RowExportIgnoresOtherCheckedRowsWithoutClearingThem()
    {
        var (services, vm, dialogs) = NewVm();
        var first = await AddAsync(services, "a@example.test", "acct-a", "refresh-a", false);
        var second = await AddAsync(services, "b@example.test", "acct-b", "refresh-b", false);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Row(vm, first).IsQuotaSelected = true;
        dialogs.SaveDirectory = _root;
        await Row(vm, second).ExportRowCommand.ExecuteAsync(null);
        var saved = Assert.Single(Directory.GetFiles(_root, "aimg_*.json"));
        var exported = Assert.Single(JsonNode.Parse(File.ReadAllText(saved))!.AsArray());
        Assert.Equal("b@example.test", (string?)exported!["email"]);
        Assert.True(Row(vm, first).IsQuotaSelected);
        Assert.False(Row(vm, second).IsQuotaSelected);
        Assert.Equal("⟳ 刷新 1 个", vm.RefreshButtonText);
    }

    [AvaloniaTheory]
    [InlineData(SwitchTarget.OpenCode)]
    [InlineData(SwitchTarget.Pi)]
    public async Task RowWriteCopiesOnlyThatApiAndReflectsTheActualProviderList(SwitchTarget target)
    {
        var (services, vm, _) = NewVm();
        Directory.CreateDirectory(services.Pi.AgentDir);
        _openCode.Available = true;
        vm.SelectSwitchTargetForTest(target);
        var added = await services.Actions.CreateManagedApiProviderAsync(AccountActions.NewApiProviderId(), "测试 API",
            "https://api.example.test/v1", ["test-model"], "test-key", useResponses: false);
        var other = await services.Actions.CreateManagedApiProviderAsync(AccountActions.NewApiProviderId(), "其他 API",
            "https://other.example.test/v1", ["other-model"], "other-key", useResponses: false);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.False(Row(vm, added.CredentialID).IsApiWritten);
        Assert.Equal($"写入 {target.Display()}", Row(vm, added.CredentialID).WriteApiTip);
        Row(vm, other.CredentialID).IsQuotaSelected = true;
        await Row(vm, added.CredentialID).WriteApiCommand.ExecuteAsync(null);
        var modelsPath = Path.Combine(services.Pi.AgentDir, "models.json");
        var models = target == SwitchTarget.Pi
            ? JsonNode.Parse(File.ReadAllText(modelsPath))!["providers"]! : _openCode.Config["providers"]!;
        if (target == SwitchTarget.Pi) Assert.Equal("test-model", (string?)models[added.ProviderID]!["models"]![0]!["id"]);
        else Assert.NotNull(models[added.ProviderID]!["models"]!["test-model"]);
        Assert.Null(models[other.ProviderID]);
        Assert.False(File.Exists(CodexAuth));
        Assert.True(Row(vm, added.CredentialID).IsApiWritten);
        Assert.Equal($"已写入 {target.Display()}，点击重新同步", Row(vm, added.CredentialID).WriteApiTip);
        Assert.False(Row(vm, other.CredentialID).IsApiWritten);
        // A key remains in auth storage; it alone must not keep the write button lit.
        if (target == SwitchTarget.Pi) File.Delete(modelsPath);
        else _openCode.Config.Remove("providers");
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Assert.False(Row(vm, added.CredentialID).IsApiWritten);
    }

    [AvaloniaFact]
    public async Task HermesRowWritesOnlyTheSelectedProviderShowsItAndRemovesItOnLocalDelete()
    {
        if (OperatingSystem.IsWindows()) return;
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin"));
        var service = NewServices(new AppSettings { SwitchTarget = SwitchTarget.Hermes }, FakeHermesCli.Create(bin.FullName));
        var authPath = InitializeHermes(service);
        var home = Path.GetDirectoryName(authPath)!;
        var config = Path.Combine(home, "config.yaml");
        File.WriteAllText(config, "{}");
        var vm = new MainWindowViewModel(service, new ScriptedDialogs { Confirm = true }, false, new SettingsStore(_settingsPath));
        var added = await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "测试 API", "https://fake.example.test/v1",
            ["test-model"], "fake-row-key", useResponses: false, fast: false);
        await service.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "其他 API", "https://other.example.test/v1",
            ["other-model"], "fake-other-key", useResponses: true, fast: false);
        var login = await AddAsync(service, "staged@example.test", "staged", "fake-staged-refresh", activate: false);
        await vm.ReloadAccountsCommand.ExecuteAsync(null);
        Row(vm, login).JoinPoolCommand.Execute(null);
        Assert.Equal(1, vm.PendingPoolCount);

        var window = new MainWindow { DataContext = vm, Width = 860, Height = 480 };
        window.Show();
        try
        {
            (bool Visible, System.Windows.Input.ICommand? Command) WriteMenu()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var more = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.IsEffectivelyVisible &&
                    Equals(button.Content, "⋯") && button.DataContext is HermesRouteRowViewModel route && route.Api == Row(vm, added.CredentialID));
                var flyout = Assert.IsType<MenuFlyout>(more.Flyout);
                flyout.ShowAt(more);
                Dispatcher.UIThread.RunJobs();
                var item = Assert.Single(flyout.Items.OfType<MenuItem>(), item => Equals(item.Header, "只写入 Hermes，不设备用"));
                var result = (item.IsVisible, item.Command);
                flyout.Hide();
                return result;
            }

            Assert.False(Row(vm, added.CredentialID).IsApiWritten);
            var item = WriteMenu();
            Assert.True(item.Visible);
            await Assert.IsAssignableFrom<CommunityToolkit.Mvvm.Input.IAsyncRelayCommand>(item.Command).ExecuteAsync(null);

            var provider = HermesApiSync.ProviderName(added.ProviderID);
            var entry = Assert.Single(JsonNode.Parse(File.ReadAllText(config))!["providers"]!.AsObject());
            Assert.Equal(provider, entry.Key);
            Assert.Equal("test-model", (string?)entry.Value!["default_model"]);
            Assert.Equal(added.ProviderID, Assert.Single(new SettingsStore(_settingsPath).Load().SharedHermesApis[home]));
            Assert.Equal($"已写入 Hermes：测试 API（在 Hermes 中用 /model custom:{provider}:test-model 选择）", vm.StatusText);
            Assert.True(Row(vm, added.CredentialID).IsApiWritten);
            Assert.False(WriteMenu().Visible);
            Assert.Equal("Hermes 已找到 · 池中 1 个号、1 个 API", vm.TargetStatusText);
            Assert.Equal(1, vm.PendingPoolCount);
            Assert.False(File.Exists(authPath));

            await Row(vm, added.CredentialID).DeleteCommand.ExecuteAsync(null);
            Assert.Null(JsonNode.Parse(File.ReadAllText(config))!["providers"]?[provider]);
            Assert.Empty(new SettingsStore(_settingsPath).Load().SharedHermesApis);
            Assert.DoesNotContain("fake-row-key", File.ReadAllText(Path.Combine(home, ".env")));
            Assert.Equal(0, vm.PoolApiCount);
            Assert.False(File.Exists(CodexAuth));
        }
        finally { window.Close(); }
    }

    private sealed class FakeCodexDesktop : ICodexDesktopApp
    {
        public string Name => "Codex 测试版";
        public bool Running { get; set; }
        public bool Installed { get; set; }
        public bool DaemonRunning { get; set; }
        public bool RefusesStop { get; set; }
        public Action? OnStop { get; set; }
        public Action? OnStart { get; set; }
        public Action? OnRestart { get; set; }
        public List<string> Order { get; } = new();
        public int Stops { get; private set; }
        public int Starts { get; private set; }
        public int Restarts { get; private set; }
        public bool IsRunning() => Running || DaemonRunning;
        public bool IsDesktopRunning() => Running;
        public bool IsInstalled() => Installed;
        public Task<string> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            Order.Add("Stop");
            OnStop?.Invoke();
            if (!RefusesStop) { Running = false; }
            return Task.FromResult("已关闭 Codex 桌面版");
        }
        public Task<string> StartAsync(CancellationToken cancellationToken = default)
        {
            Starts++;
            Order.Add("Start");
            OnStart?.Invoke();
            Running = true;
            return Task.FromResult("已启动 Codex 桌面版");
        }
        public Task<string> RestartAsync(CancellationToken cancellationToken = default)
        {
            Restarts++;
            Order.Add("Restart");
            OnRestart?.Invoke();
            return Task.FromResult("已重启 Codex 桌面版");
        }
    }

    private sealed class ScriptedDialogs : IDialogService
    {
        public bool Confirm { get; set; } = true;
        public Action? OnConfirm { get; set; }
        public List<string> Confirms { get; } = new();
        public List<string> Warnings { get; } = new();
        public List<string> Infos { get; } = new();
        public Task<bool> ConfirmAsync(string title, string message, bool dangerous = false) { Confirms.Add(title + "\n" + message); OnConfirm?.Invoke(); return Task.FromResult(Confirm); }
        public CodexSwitchChoice Choice { get; set; } = CodexSwitchChoice.Desktop;
        public Action? OnChoose { get; set; }
        public List<CodexSwitchInput> SwitchPrompts { get; } = new();
        public Task<CodexSwitchChoice> ChooseCodexSwitchAsync(CodexSwitchInput input)
        {
            SwitchPrompts.Add(input);
            OnChoose?.Invoke();
            return Task.FromResult(Choice);
        }
        public Task ShowInfoAsync(string title, string message) { Infos.Add(title + "\n" + message); return Task.CompletedTask; }
        public Task ShowWarningAsync(string title, string message) { Warnings.Add(message); return Task.CompletedTask; }
        public string? OpenFile { get; set; }
        public string? SaveDirectory { get; set; }
        public Task<string?> PickOpenFileAsync(string title, string suggestedName) => Task.FromResult(OpenFile);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName) =>
            Task.FromResult(SaveDirectory is null ? null : Path.Combine(SaveDirectory, suggestedName));
        public Task<ApiConfigResult?> ShowApiConfigAsync(ApiConfigInput input) => Task.FromResult<ApiConfigResult?>(null);
        public Task<AccountAddResult?> ShowAddAccountAsync(AppServices services, bool api) => Task.FromResult<AccountAddResult?>(null);
        public Task<bool> ShowResetCreditsAsync(ResetCreditsInput input) => Task.FromResult(false);
        public SettingsInput? LastSettingsInput { get; private set; }
        public Task<SettingsResult?> ShowSettingsAsync(SettingsInput input)
        {
            LastSettingsInput = input;
            return Task.FromResult<SettingsResult?>(null);
        }
    }

    /// <summary>An in-memory OpenCode; unavailable (like a missing CLI) until a test says otherwise.</summary>
    private sealed class FakeOpenCode : IOpenCodeCredentialApi, IOpenCodeConfigFile
    {
        public bool Available { get; set; }
        public List<JsonObject> Credentials { get; } = new();
        public JsonObject Config { get; private set; } = new();

        private void Check()
        {
            if (!Available) { throw new OpenCodeException("找不到 OpenCode CLI。请先启动桌面版一次，或在设置中手动选择 CLI 文件。"); }
        }

        public Task<OpenCodeConfigDocument> ReadAsync(CancellationToken cancellationToken = default)
        {
            Check();
            return Task.FromResult(new OpenCodeConfigDocument { Path = "test-opencode.json", Config = Config });
        }

        public Task WriteAsync(OpenCodeConfigDocument document, CancellationToken cancellationToken = default)
        {
            Check();
            Config = document.Config;
            return Task.CompletedTask;
        }

        public void AddLogin(string email, string accountId, string refresh, bool active)
        {
            Available = true;
            Credentials.Add(new JsonObject
            {
                ["id"] = "oc_" + Credentials.Count, ["integrationID"] = "openai", ["label"] = email, ["active"] = active,
                ["value"] = Value(email, accountId, refresh),
            });
        }

        public Task<JsonArray> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            Check();
            return Task.FromResult(new JsonArray(Credentials.Select(c => (JsonNode?)c.DeepClone()).ToArray()));
        }

        public Task<string> CreateCredentialAsync(string integrationId, string label, JsonObject value, bool activate, CancellationToken cancellationToken = default, string? requestedId = null)
        {
            Check();
            var id = requestedId ?? "oc_" + Credentials.Count;
            if (activate) { foreach (var c in Credentials) { c["active"] = false; } }
            Credentials.Add(new JsonObject { ["id"] = id, ["integrationID"] = integrationId, ["label"] = label, ["active"] = activate, ["value"] = value.DeepClone() });
            return Task.FromResult(id);
        }

        public Task ActivateCredentialAsync(string credentialId, CancellationToken cancellationToken = default)
        {
            Check();
            foreach (var c in Credentials) { c["active"] = c["id"]!.GetValue<string>() == credentialId; }
            return Task.CompletedTask;
        }

        public Task DeleteCredentialAsync(string credentialId, CancellationToken cancellationToken = default)
        {
            Check();
            Credentials.RemoveAll(c => c["id"]!.GetValue<string>() == credentialId);
            return Task.CompletedTask;
        }
    }
}
