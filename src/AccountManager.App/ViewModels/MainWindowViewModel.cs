using System.Collections.ObjectModel;
using System.Windows.Input;
using AccountManager.App.Services;
using AccountManager.Core.Accounts;
using AccountManager.Core.Import;
using AccountManager.Core.Models;
using AccountManager.Core.Dsh;
using AccountManager.Core.Quota;
using AccountManager.Core.Sharing;
using AccountManager.Core.Updates;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

/// <summary>
/// Main window view model. Owns the account list, toolbar state, auto-refresh and the
/// import/export/quota workflows. All heavy core calls are dispatched to the thread pool.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IRowActions
{
    private readonly AppServices _services;
    private readonly IDialogService _dialogs;
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly Dictionary<string, (string IdentityKey, AccountQuotaResult Result)> _quotaCache = new(StringComparer.Ordinal);
    private ImportPreview? _pendingImport;
    private bool _localImport;
    private SwitchTarget? _importTarget;
    private bool _quotaRunning;
    private readonly bool _backgroundWork;
    private readonly SettingsStore _settingsStore;

    // Stateless opener shared across invocations (keeps the instance API used by tests).
    private static readonly ShellLauncher SharedLauncher = new();

    /// <param name="startBackgroundWork">
    /// False (layout tests) skips the auto-refresh timer and the startup read + quota pass, so nothing runs until a
    /// command is invoked and no quota request is ever made.
    /// </param>
    /// <param name="settingsStore">Test seam: where the settings are saved (default: the app's own settings file).</param>
    /// <param name="updates">Test seam: the release lookup (default: the public GitHub releases).</param>
    public MainWindowViewModel(AppServices services, IDialogService dialogs, bool startBackgroundWork = true, SettingsStore? settingsStore = null, GitHubUpdateService? updates = null)
    {
        _updates = updates ?? new GitHubUpdateService(UpdateHttp, AppUpdateInfo.Owner, AppUpdateInfo.Repository, CurrentUpdatePlatform());
        _settingsStore = settingsStore ?? new SettingsStore();
        _services = services;
        _dialogs = dialogs;
        _backgroundWork = startBackgroundWork;
        _services.Log.EntryWritten += (_, entry) => OnLog(entry);
        _autoRefreshMinutes = Math.Max(1, services.Settings.AutoRefreshMinutes);
        _logExpanded = services.Settings.LogExpanded;

        _autoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(AutoRefreshMinutes) };
        _autoRefreshTimer.Tick += async (_, _) => await AutoRefreshTickAsync();
        if (!startBackgroundWork) { return; }
        _autoRefreshTimer.Start();

        _ = StartupAsync();
    }

    /// <summary>Read accounts right away, then run one quota pass so the list is usable immediately.</summary>
    private async Task StartupAsync()
    {
        var failedUpdate = DebInstallUpdater.TakeFailureNote(PortablePaths.Data);
        if (failedUpdate is not null) { _services.Log.Warn("上次升级未完成：" + failedUpdate); }

        var migrated = LegacyDataMigration.TakePending();
        if (migrated is not null) { _services.Log.Info("设置和日志已从 " + migrated.From + " 迁移到 " + migrated.To + "（设置：" + (migrated.SettingsMoved ? "是" : "否") + "，日志 " + migrated.LogsMoved + " 个，清除过期 " + migrated.LogsExpired + " 个，未处理 " + migrated.Problems.Count + " 项）"); }

        await ReadDshAsync();
        if (Accounts.Any(a => a.IsCodex))
        {
            await AutoRefreshTickAsync();
        }

        if (migrated is not null)
        {
            if (migrated.Problems.Count > 0) { await _dialogs.ShowWarningAsync("设置和日志已迁移", migrated.Describe()); }
            else { await _dialogs.ShowInfoAsync("设置和日志已迁移", migrated.Describe()); }
        }

        if (failedUpdate is not null) { await _dialogs.ShowWarningAsync("上次升级未完成", failedUpdate); }

        await RemindUpdateAsync();
    }

    public ObservableCollection<AccountRowViewModel> Accounts { get; } = new();

    public void StopBackgroundMonitoring()
    {
        _autoRefreshTimer.Stop();
    }

    public ObservableCollection<string> LogLines { get; } = new();

    public ObservableCollection<AccountRowViewModel> ImportRows { get; } = new();

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>
    /// True only while a quota pass is running. Kept separate from <see cref="IsBusy"/> so an
    /// automatic (or manual) quota refresh never disables the rest of the UI.
    /// </summary>
    [ObservableProperty]
    private bool _isQuotaBusy;

    /// <summary>Any busy state that should show the toolbar progress bar.</summary>
    public bool IsWorking => IsBusy || IsQuotaBusy;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private string _summaryText = string.Empty;

    [ObservableProperty]
    private string _currentText = "当前账号：—";

    [ObservableProperty]
    private int _autoRefreshMinutes;

    [ObservableProperty]
    private bool _logExpanded;

    [ObservableProperty]
    private bool _importPanelVisible;

    [ObservableProperty]
    private string _importSummary = string.Empty;

    [ObservableProperty]
    private string _providerWarning = string.Empty;

    [ObservableProperty]
    private string _dshStatus = string.Empty;

    partial void OnAutoRefreshMinutesChanged(int value)
    {
        _autoRefreshTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, value));
        _services.Settings.AutoRefreshMinutes = value;
        PersistSettings();
    }

    private bool _pendingTargetRead;
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWorking));
        if (!value && _pendingTargetRead) { _pendingTargetRead = false; Dispatcher.UIThread.Post(() => _ = ReadDshAsync()); }
    }

    partial void OnIsQuotaBusyChanged(bool value) => OnPropertyChanged(nameof(IsWorking));

    partial void OnLogExpandedChanged(bool value)
    {
        _services.Settings.LogExpanded = value;
        PersistSettings();
    }

    private void PersistSettings() => _settingsStore.Save(_services.Settings);

    // ---- switch target -------------------------------------------------------
    // Four radio boxes ("Codex", "dsh", "OpenCode", "Pi") of which exactly one is ticked at all times: a refresh token that
    // several programs share is rejected (refresh_token_reused) as soon as one of them refreshes it.

    public SwitchTarget SelectedSwitchTarget => _services.Settings.SwitchTarget;

    public bool SwitchTargetDsh
    {
        get => SelectedSwitchTarget == SwitchTarget.Dsh;
        set => SelectSwitchTarget(SwitchTarget.Dsh, value);
    }

    public bool SwitchTargetCodex
    {
        get => SelectedSwitchTarget == SwitchTarget.Codex;
        set => SelectSwitchTarget(SwitchTarget.Codex, value);
    }

    public bool SwitchTargetOpenCode
    {
        get => SelectedSwitchTarget == SwitchTarget.OpenCode;
        set => SelectSwitchTarget(SwitchTarget.OpenCode, value);
    }

    public bool SwitchTargetOmp { get => SelectedSwitchTarget == SwitchTarget.Omp; set => SelectSwitchTarget(SwitchTarget.Omp,value); }

    public bool SwitchTargetPi
    {
        get => SelectedSwitchTarget == SwitchTarget.Pi;
        set => SelectSwitchTarget(SwitchTarget.Pi, value);
    }

    /// <summary>Test seam: select a target without a click (no read is started).</summary>
    internal void SelectSwitchTargetForTest(SwitchTarget target)
    {
        _services.Settings.SwitchTarget = target;
        NotifySwitchTargetChanged();
    }

    /// <summary>Ticking a box selects its target; un-ticking the selected one is refused (it stays ticked).</summary>
    private void SelectSwitchTarget(SwitchTarget target, bool ticked)
    {
        var changed = ticked && SelectedSwitchTarget != target;
        if (changed)
        {
            _services.Settings.SwitchTarget = target;
            TargetReadReport = string.Empty;
            PersistSettings();
        }

        NotifySwitchTargetChanged();
        // An un-tick that was refused: the box must show the tick again once the binding has finished its update.
        if (!ticked) { Dispatcher.UIThread.Post(NotifySwitchTargetChanged); }
        if (changed && _backgroundWork) { if (IsBusy) _pendingTargetRead = true; else _ = ReadDshAsync(); }
    }

    private void NotifySwitchTargetChanged()
    {
        OnPropertyChanged(nameof(SelectedSwitchTarget));
        OnPropertyChanged(nameof(SwitchTargetDsh));
        OnPropertyChanged(nameof(SwitchTargetCodex));
        OnPropertyChanged(nameof(SwitchTargetOpenCode));
        OnPropertyChanged(nameof(SwitchTargetPi));
        OnPropertyChanged(nameof(SwitchTargetOmp));
        OnPropertyChanged(nameof(TargetHint));
        foreach (var row in Accounts) { row.NotifySwitchTargetChanged(); }
    }

    /// <summary>Shown beside the toolbar while Codex or OpenCode is the target: the API provider list below is still dsh's.</summary>
    public string TargetHint => ProviderWarning.Length > 0 ? string.Empty : SelectedSwitchTarget switch
    {
        SwitchTarget.Codex => "Codex：导入 Responses API 后可切换",
        SwitchTarget.OpenCode => "OpenCode：导入勾选的账号和 API",
        SwitchTarget.Omp => "OMP：在模型列表中选择同步的 API",
        SwitchTarget.Pi => "Pi：导入一个登录或多个 API",
        _ => string.Empty,
    };

    partial void OnProviderWarningChanged(string value) => OnPropertyChanged(nameof(TargetHint));

    private void OnLog(Core.Logging.LogEntry entry)
    {
        var line = entry.Time.ToString("HH:mm:ss") + "  " + entry.Message;
        void Append()
        {
            LogLines.Add(line);
            while (LogLines.Count > 500) { LogLines.RemoveAt(0); }
        }

        if (Dispatcher.UIThread.CheckAccess()) { Append(); }
        else { Dispatcher.UIThread.Post(Append); }
    }

    // ---- snapshot ----------------------------------------------------------

    [RelayCommand]
    private async Task ReadDshAsync()
    {
        if (IsBusy) { return; }
        IsBusy = true;
        StatusText = "正在读取 DSH …";
        try
        {
            var snapshot = await Task.Run(() => _services.LoadSnapshotAsync()).ConfigureAwait(true);
            ApplySnapshot(snapshot);
            StatusText = "已读取 " + snapshot.Accounts.Count + " 个账号。";
            if (SelectedSwitchTarget == SwitchTarget.Dsh) _ = CheckReferencesAsync();
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("读取失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTargetReadReport))]
    private string _targetReadReport = string.Empty;

    public bool HasTargetReadReport => TargetReadReport.Length > 0;

    [RelayCommand]
    private async Task ReadTargetAsync()
    {
        if (IsBusy) return;
        var target = SelectedSwitchTarget;
        IsBusy = true;
        try
        {
            var report = await Task.Run(() => _services.ReadTargetAsync(target));
            if (target != SelectedSwitchTarget) return;
            TargetReadReport = report.TrimEnd();
            StatusText = report.Split(Environment.NewLine)[0];
        }
        catch (Exception ex)
        {
            if (target != SelectedSwitchTarget) return;
            TargetReadReport = StatusText = target.Display() + " 读取失败：" + _services.Secrets.Redact(ex.Message);
        }
        finally { IsBusy = false; }
    }

    private void ApplySnapshot(AccountSnapshot snapshot)
    {
        var previous = Accounts.ToDictionary(a => a.Key, a => (a.IsQuotaSelected, a.IsImportSelected), StringComparer.Ordinal);

        // Stable pin: the saved current Codex account goes first; everything else keeps order.
        var ordered = snapshot.Accounts
            .OrderByDescending(a => a.Kind == AccountKind.Codex && a.TargetCurrent)
            .ToList();

        Accounts.Clear();
        foreach (var row in ordered)
        {
            var vm = new AccountRowViewModel(row, this);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AccountRowViewModel.IsQuotaSelected))
                {
                    OnPropertyChanged(nameof(SelectAllVisibleChecked));
                }
            };
            if (previous.TryGetValue(vm.Key, out var state))
            {
                vm.IsQuotaSelected = state.IsQuotaSelected;
                vm.IsImportSelected = state.IsImportSelected;
            }

            if (_quotaCache.TryGetValue(vm.Key, out var cached) && cached.IdentityKey == vm.IdentityKey)
            {
                ApplyQuota(vm, cached.Result, fromCache: true);
            }

            Accounts.Add(vm);
        }

        var codex = Accounts.Count(a => a.IsCodex);
        var api = Accounts.Count(a => a.IsApi);
        var current = Accounts.FirstOrDefault(a => a.IsCurrent);
        SummaryText = "共 " + Accounts.Count + " 项（Codex " + codex + " · API " + api + "） · 供应商 " + snapshot.ProviderCount;
        CurrentText = current is null ? "当前账号：—" : "当前账号（" + SelectedSwitchTarget.Display() + "）：" + current.Title;
        ProviderWarning = string.Join("；", new[] { snapshot.Warning, snapshot.TargetNote }.Where(t => !string.IsNullOrEmpty(t)));
        UpdateDshStatus();
        OnPropertyChanged(nameof(SelectAllVisibleChecked));
    }

    private void UpdateDshStatus() => DshStatus = _services.DshStatus;

    // ---- quota -------------------------------------------------------------

    public bool CanQuerySelected => Accounts.Any(a => a.IsQuotaSelected && a.IsCodex);

    [RelayCommand]
    private async Task QuerySelectedAsync()
    {
        var rows = Accounts.Where(a => a.IsQuotaSelected && a.IsCodex).ToList();
        if (rows.Count == 0)
        {
            StatusText = "请先勾选要查询额度的 Codex 账号（左侧“选择”列）。";
            return;
        }

        await RunQuotaAsync(rows, forceSubscription: true);
    }

    private async Task RunQuotaAsync(IReadOnlyList<AccountRowViewModel> rows, bool forceSubscription = false)
    {
        // Quota is a read-only background pass. It intentionally does NOT take the global
        // IsBusy gate, otherwise every other toolbar/row action silently no-ops while the
        // accounts are queried. A dedicated flag still prevents overlapping passes.
        if (_quotaRunning) { return; }
        _quotaRunning = true;
        IsQuotaBusy = true;
        var done = 0;
        StatusText = "正在查询额度 0/" + rows.Count + " …";
        var progress = new Progress<AccountQuotaResult>(result =>
        {
            done++;
            StatusText = "正在查询额度 " + done + "/" + rows.Count + " …";
            var target = Accounts.FirstOrDefault(a => a.Key == result.Key);
            if (target is not null)
            {
                ApplyQuota(target, result, fromCache: false);
                _quotaCache[target.Key] = (target.IdentityKey, result);
                _burn.Record(target.Key, AutoSwitchPolicy.Remaining(ToCandidate(target, result)), result.CheckedAt);
            }
        });

        try
        {
            var core = rows.Select(r => r.Row).ToList();
            var results = await Task.Run(() => _services.QueryAsync(core, progress, forceSubscription: forceSubscription)).ConfigureAwait(true);
            var ok = results.Count(r => r.State == QuotaResultState.Success);
            StatusText = "额度查询完成：" + ok + "/" + results.Count + " 成功。";
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
        }
        finally
        {
            _quotaRunning = false;
            IsQuotaBusy = false;
        }
    }

    private void ApplyQuota(AccountRowViewModel row, AccountQuotaResult result, bool fromCache)
    {
        row.Quota5h = QuotaCellViewModel.FromResult(result, primary: true);
        row.QuotaWk = QuotaCellViewModel.FromResult(result, primary: false);
        row.SetState(QuotaCellViewModel.StateText(result.State.ToString()));
        if (result.State is QuotaResultState.Success or QuotaResultState.Partial or QuotaResultState.NoData
            && result.Usage is { } usage) { row.ApplyLivePlan(usage.Plan, result.CheckedAt); }

        // A live subscription refresh rides along with the quota query. A value is moved and persisted
        // into the local mirror so it survives a list rebuild or restart; an authoritative "no expiry"
        // clears the shown value (rendered as "—"), so a stale date is never left on screen.
        if (result.SubscriptionRefresh == SubscriptionRefreshState.Refreshed && result.SubscriptionActiveUntil is { } until)
        {
            if (row.Row.SubscriptionExpires != until)
            {
                row.Row.SubscriptionExpires = until;
                _ = PersistSubscriptionAsync(row.Row.AccountId, row.Row.Email, until);
            }
        }
        else if (result.SubscriptionRefresh == SubscriptionRefreshState.RefreshedEmpty && row.Row.SubscriptionExpires is not null)
        {
            row.Row.SubscriptionExpires = null;
            _ = ClearSubscriptionAsync(row.Row.AccountId, row.Row.Email);
        }

        row.RefreshSubscriptionClock();

        var credits = row.IsCodex ? result.Usage?.ResetCreditsAvailable : null;
        row.HasResetCredits = credits is not null;
        row.ResetCreditsText = !row.IsCodex
            ? string.Empty
            : (credits is null ? "重置" : "重置×" + credits);
        row.ResetCreditsTooltip = !row.IsCodex
            ? string.Empty
            : (credits is null
                ? "点击查询并使用一张 Codex 重置券（会先弹出到期明细并确认）。"
                : "可用重置次数：" + credits + "（来自服务器实时额度响应）；点击查看明细并重置。");

        if (!string.IsNullOrWhiteSpace(result.Message) && result.State is QuotaResultState.Error or QuotaResultState.Expired or QuotaResultState.MissingToken)
        {
            StatusText = row.Title + "：" + result.Message;
        }
    }

    /// <summary>Fire-and-forget mirror write for a freshly refreshed subscription expiry.</summary>
    private async Task PersistSubscriptionAsync(string accountId, string email, DateTimeOffset until)
    {
        try
        {
            await _services.SaveSubscriptionAsync(accountId, email, until).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _services.Log.Warn("写回订阅缓存失败（不影响账号）：" + _services.Secrets.Redact(ex.Message));
        }
    }

    /// <summary>Fire-and-forget mirror write that clears a subscription expiry a live lookup proved absent.</summary>
    private async Task ClearSubscriptionAsync(string accountId, string email)
    {
        try
        {
            await _services.ClearSubscriptionAsync(accountId, email).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _services.Log.Warn("清除订阅缓存失败（不影响账号）：" + _services.Secrets.Redact(ex.Message));
        }
    }

    /// <summary>
    /// Header "全选" checkbox. Reading returns true when every visible row is selected; writing
    /// selects or clears every visible row (Codex and API). Query and auto-refresh still only act
    /// on Codex rows, so selecting an API row never triggers a query — it only makes the account
    /// available to export.
    /// </summary>
    public bool SelectAllVisibleChecked
    {
        get
        {
            var visible = Accounts.Where(a => a.IsVisible).ToList();
            return visible.Count > 0 && visible.All(a => a.IsQuotaSelected);
        }
        set
        {
            foreach (var row in Accounts.Where(a => a.IsVisible)) { row.IsQuotaSelected = value; }
        }
    }

    // ---- row actions -------------------------------------------------------

    public Task SwitchAsync(AccountRowViewModel row) => SwitchCoreAsync(row, interactive: true);

    /// <summary>
    /// Switches the selected target to this account. When another program currently uses the same account both would
    /// share one refresh token and may invalidate each other: a manual switch asks first, the automatic one never gets here.
    /// </summary>
    private async Task SwitchCoreAsync(AccountRowViewModel row, bool interactive)
    {
        if (IsBusy) { return; }
        var target = _services.Settings.SwitchTarget;
        var name = target.Display();
        if (row.IsCurrent)
        {
            StatusText = row.Title + " 已经是 " + name + " 的当前账号。";
            // A manual click also opens Codex, or offers a restart if it still has an older login.
            if (target == SwitchTarget.Codex && interactive)
            {
                IsBusy = true;
                try
                {
                    var (launch, _) = await PrepareCodexSwitchAsync();
                    await OfferCodexRestartAsync(launch, "需要重启后才会用上“" + row.Title + "”（如果它还在用之前的登录）。");
                }
                catch (Exception ex)
                {
                    StatusText = _services.Secrets.Redact(ex.Message);
                    await _dialogs.ShowWarningAsync("切换失败", StatusText);
                }
                finally { IsBusy = false; }
            }
            return;
        }

        IsBusy = true;
        StatusText = "正在切换 " + name + " 账号 …";
        CodexLaunchPlan? codexLaunch = null;
        var stopDeclined = false;
        try
        {
            IReadOnlyList<SwitchTarget> others;
            try { others = await Task.Run(() => _services.GetOtherTargetUsersAsync(row.Row.CredentialId)).ConfigureAwait(true); }
            catch (Exception ex) when (ex is not OperationCanceledException) { others = Array.Empty<SwitchTarget>(); _services.Log.Warn("无法确认其它程序是否在用该账号：" + _services.Secrets.Redact(ex.Message)); }
            if (others.Count > 0)
            {
                if (!interactive)
                {
                    StatusText = "自动切换：" + row.Title + " 正被 " + OtherNames(others) + " 使用，已跳过。";
                    return;
                }

                var confirmed = await _dialogs.ConfirmAsync("账号正被其它程序使用",
                    row.Title + " 当前正被 " + OtherNames(others) + " 使用。\n\n切换后 " + name + " 和 " + OtherNames(others)
                    + " 会共用同一个刷新令牌：其中一个刷新令牌后，另一个的登录会失效（refresh_token_reused），之后需要重新登录。\n\n仍要切换到 " + name + " 吗？");
                if (!confirmed) { StatusText = "已取消切换。"; return; }
            }

            if (target == SwitchTarget.Codex && interactive) { (codexLaunch, stopDeclined) = await PrepareCodexSwitchAsync(); }
            var result = await Task.Run(() => _services.SwitchAsync(row.Row.CredentialId)).ConfigureAwait(true);
            if (target == SwitchTarget.Codex && result.Changed && !(OperatingSystem.IsWindows() && stopDeclined))
            {
                await Task.Run(() => RetagCodexThreads(row.IsApi ? CodexApiConfig.ProviderId : "openai")).ConfigureAwait(true);
            }
            StatusText = result.Changed ? "已切换 " + name + " 账号：" + result.Label : result.Label + " 已是 " + name + " 的当前账号。";
            if (result.Changed && result.Note.Length > 0) { StatusText += " · " + result.Note; }
            if (codexLaunch is not null)
            {
                await OfferCodexRestartAsync(codexLaunch, "重启后才会使用新的" + (row.IsApi ? " API" : "账号") + "。");
                codexLaunch = null;
            }
            if (result.ReauthRequired)
            {
                await _dialogs.ShowWarningAsync("需要重新登录", "该账号的访问令牌已过期：切号只把它写给 " + name + "，不会自动刷新登录。请先重新授权该账号。");
            }
        }
        catch (Exception ex)
        {
            // A failed write should not leave an app we closed stranded. No sidebar edit is needed for recovery.
            if (codexLaunch is { ConfirmRestart: false })
            {
                try { _services.Log.Info(await Task.Run(() => _services.CodexDesktop.StartAsync()).ConfigureAwait(true)); }
                catch (Exception startError) { _services.Log.Warn("重新打开 Codex 失败：" + _services.Secrets.Redact(startError.Message)); }
            }
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("切换失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        var status = StatusText;
        await ReadDshAsync();
        if (!string.IsNullOrEmpty(status) && StatusText.StartsWith("已读取", StringComparison.Ordinal)) { StatusText = status; }
    }

    private sealed record CodexLaunchPlan(string Name, bool ConfirmRestart, bool Restart, bool ShareProjects);

    /// <summary>On Windows a running desktop must never have its thread databases edited.</summary>
    private void RetagCodexThreads(string provider)
    {
        try
        {
            if (OperatingSystem.IsWindows() && _services.CodexDesktop.IsDesktopRunning()) { return; }
            var ours = _services.Settings.SharedCodexApis.Concat(_services.CodexApi.LegacyProviderIds)
                .Concat(new[] { "openai", CodexApiConfig.ProviderId }).Distinct(StringComparer.Ordinal).ToArray();
            CodexThreadProviders.Retag(_services.CodexCli.Home, provider, ours, out var note);
            if (!string.IsNullOrEmpty(note)) { _services.Log.Info(note); }
        }
        catch (Exception ex) { _services.Log.Warn("共享 Codex 对话失败（不影响切换）：" + _services.Secrets.Redact(ex.Message)); }
    }

    /// <summary>Asks and stops the desktop before any account write. Managed daemons still restart after the switch.</summary>
    private async Task<(CodexLaunchPlan? Launch, bool StopDeclined)> PrepareCodexSwitchAsync()
    {
        var desktop = _services.CodexDesktop;
        string name;
        bool running;
        bool desktopRunning;
        bool installed;
        try
        {
            (name, running, desktopRunning, installed) = await Task.Run(() =>
            {
                var foundDesktop = desktop.IsDesktopRunning();
                return (desktop.Name, foundDesktop || desktop.IsRunning(), foundDesktop, !foundDesktop && desktop.IsInstalled());
            }).ConfigureAwait(true);
        }
        catch (Exception ex) { _services.Log.Warn("无法检测 Codex：" + _services.Secrets.Redact(ex.Message)); return (null, false); }
        if (!running && !installed)
        {
            // Not found: say what was seen, so a renamed app can be recognised next time.
            var seen = await Task.Run(desktop.Describe).ConfigureAwait(true);
            if (seen.Length > 0) { _services.Log.Info("没有检测到运行中的" + name + "，未提示重启。看到的进程：" + seen); }
            return (null, false);
        }

        if (running && !desktopRunning) { return (new(name, ConfirmRestart: true, Restart: true, ShareProjects: installed), false); }
        if (desktopRunning)
        {
            if (!await _dialogs.ConfirmAsync("关闭 " + name,
                "切换需要先关闭 " + name + "，再写入新账号并重新打开。现在关闭吗？正在进行的对话或任务会被中断。")) { return (null, true); }
            var status = StatusText;
            StatusText = "正在关闭" + name + " …";
            var daemonRunning = await Task.Run(async () =>
            {
                _services.Log.Info(await desktop.StopAsync().ConfigureAwait(false));
                if (desktop.IsDesktopRunning()) { throw new InvalidOperationException("没能关闭" + name + "，已取消切换，请完全退出后重试。"); }
                return desktop.IsRunning();
            }).ConfigureAwait(true);
            StatusText = status;
            return (new(name, ConfirmRestart: false, Restart: daemonRunning, ShareProjects: true), false);
        }
        return (new(name, ConfirmRestart: false, Restart: false, ShareProjects: true), false);
    }

    /// <summary>After a manual switch: shares local projects while stopped, then starts the app or restarts its daemon.</summary>
    private async Task OfferCodexRestartAsync(CodexLaunchPlan? launch, string why)
    {
        if (launch is null) { return; }
        var desktop = _services.CodexDesktop;
        var name = launch.Name;
        if (launch.ConfirmRestart && !await _dialogs.ConfirmAsync("重启 " + name,
            name + why + "\n\n现在重启" + name + "吗？正在进行的对话或任务会被中断。")) { return; }

        var status = StatusText;
        StatusText = (launch.Restart ? "正在重启" + name : "正在启动 Codex 桌面版") + "，窗口出现前请稍候 …";
        try
        {
            var result = await Task.Run(async () =>
            {
                if (launch.ShareProjects) { ShareCodexLocalProjects(); }
                return await (launch.Restart ? desktop.RestartAsync() : desktop.StartAsync()).ConfigureAwait(false);
            }).ConfigureAwait(true);
            _services.Log.Info(result);
            // Replace the "restart needed" hint with the actual launch result.
            StatusText = status.Split(" · ")[0].TrimEnd('。') + " · " + result;
        }
        catch (Exception ex)
        {
            StatusText = status + " · " + (launch.Restart ? "重启" + name : "启动 Codex 桌面版") + "失败：" + _services.Secrets.Redact(ex.Message);
        }
    }

    /// <summary>Best effort only; a sidebar issue must never fail an account switch or desktop launch.</summary>
    private void ShareCodexLocalProjects()
    {
        try
        {
            if (_services.CodexDesktop.IsDesktopRunning()) { return; }
            if (CodexProjectState.ShareLocalProjects(Path.Combine(_services.CodexCli.Home, ".codex-global-state.json"), out var note)
                && !string.IsNullOrEmpty(note)) { _services.Log.Info(note); }
        }
        catch (Exception ex) { _services.Log.Warn("共享 Codex 本地项目失败（不影响切换）：" + _services.Secrets.Redact(ex.Message)); }
    }

    private static string OtherNames(IEnumerable<SwitchTarget> targets) => string.Join("、", targets.Select(t => t.Display()));

    public async Task RefreshAsync(AccountRowViewModel row)
    {
        if (!row.IsCodex) { return; }
        // A single-row query is read-only and must leave the row's checkbox as the user set it.
        await RunQuotaAsync(new[] { row }, forceSubscription: true);
    }

    public async Task ResetAsync(AccountRowViewModel row)
    {
        if (IsBusy || !row.IsCodex) { return; }

        IsBusy = true;
        StatusText = "正在查询 " + row.Title + " 的重置次数 …";
        ResetCreditList list;
        try
        {
            list = await Task.Run(() => _services.GetResetCreditsAsync(row.Row)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            IsBusy = false;
            await _dialogs.ShowWarningAsync("查询重置次数失败", StatusText);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        var target = list.AvailableByExpiry.FirstOrDefault();
        var confirmed = await _dialogs.ShowResetCreditsAsync(new ResetCreditsInput
        {
            AccountTitle = row.Title,
            List = list,
            Target = target,
        });
        if (!confirmed || target is null) { return; }

        IsBusy = true;
        StatusText = "正在重置 " + row.Title + " 的用量 …";
        try
        {
            var result = await Task.Run(() => _services.ConsumeResetCreditAsync(row.Row, target.Id)).ConfigureAwait(true);
            if (result.Succeeded)
            {
                var reset = result.WindowsReset > 0 ? "，已重置 " + result.WindowsReset + " 个窗口" : string.Empty;
                StatusText = row.Title + "：已使用一张重置券" + reset + "。";
            }
            else
            {
                StatusText = "重置返回了未知结果（code=" + result.Code + "）。";
                await _dialogs.ShowWarningAsync("重置未确认", StatusText);
            }
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("重置失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        // Re-read the usage endpoint so the row reflects the reset immediately.
        await RunQuotaAsync(new[] { row });
    }

    public async Task DeleteAsync(AccountRowViewModel row)
    {
        if (IsBusy) { return; }
        var detail = row.IsCodex
            ? "将永久删除该 Codex 账号在本工具账号库中的凭据（凭据 " + row.Row.CredentialId + "），并先做加密备份。"
                + (row.Row.Active ? "\n\n这是 dsh 当前使用的账号：删除后 dsh 将没有可用的 Codex 账号，直到你切换到另一个账号。" : string.Empty)
            : "将永久删除供应商 “" + row.Row.Provider + "” 在 dsh 配置中的定义，并删除其 API Key 引用（先做加密备份；删除后可在状态栏点“撤销”从备份恢复）。";
        var confirmed = await _dialogs.ConfirmAsync("删除账号", row.Title + "\n\n" + detail + (row.IsCodex ? "\n\n此操作不可撤销，是否继续？" : "\n\n是否继续？"), dangerous: true);
        if (!confirmed) { return; }

        IsBusy = true;
        StatusText = "正在删除 …";
        try
        {
            ReferenceResolution? resolution = null;
            if (row.IsApi)
            {
                var guard = await GuardReferencesAsync(row.Row.Provider, row.Title, null).ConfigureAwait(true);
                if (!guard.Proceed) { StatusText = "已取消删除。"; return; }
                resolution = guard.Resolution;
            }

            var result = await Task.Run(() => _services.DeleteAsync(row.Row, resolution)).ConfigureAwait(true);
            if (result.Removed)
            {
                if (row.IsApi) { SetUndo(row.Row.Provider, row.Title, result.Backup); }
                StatusText = "删除成功" + (string.IsNullOrWhiteSpace(result.Backup) ? "" : "；备份：" + result.Backup);
                if (!string.IsNullOrWhiteSpace(result.Warning)) { await _dialogs.ShowWarningAsync("删除完成但有提示", result.Warning); }
            }
            else
            {
                var message = string.IsNullOrWhiteSpace(result.Warning) ? "删除未完成。" : result.Warning;
                StatusText = message;
                await _dialogs.ShowWarningAsync("删除未完成", message);
            }
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("删除失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        await ReadDshAsync();
    }

    /// <summary>
    /// Toolbar delete: removes every checked (visible) row in one confirmed pass. Reuses the
    /// same core delete as the per-row button, so each Codex credential / API provider is
    /// still backed up before removal. Nothing is deleted unless the user confirms the list.
    /// </summary>
    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (IsBusy) { return; }
        var rows = Accounts.Where(a => a.IsQuotaSelected && a.IsVisible).ToList();
        if (rows.Count == 0)
        {
            StatusText = "请先勾选要删除的账号或 API（左侧“选择”列，或顶部“全选”）。";
            return;
        }

        var codex = rows.Count(r => r.IsCodex);
        var api = rows.Count - codex;
        var listed = string.Join("\n", rows.Take(12).Select(r => "· " + r.Title));
        if (rows.Count > 12) { listed += "\n… 其余 " + (rows.Count - 12) + " 项"; }
        var confirmed = await _dialogs.ConfirmAsync("删除勾选账号",
            "将永久删除勾选的 " + rows.Count + " 项（Codex " + codex + " · API " + api + "）：\n\n" + listed +
            "\n\nCodex 删除本地凭据，API 删除供应商定义与密钥；每项删除前均做加密备份。此操作不可撤销，是否继续？",
            dangerous: true);
        if (!confirmed) { return; }

        IsBusy = true;
        var removed = 0;
        var failures = new List<string>();
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                StatusText = "正在删除 " + (i + 1) + "/" + rows.Count + "：" + row.Title;
                try
                {
                    ReferenceResolution? resolution = null;
                    if (row.IsApi)
                    {
                        var guard = await GuardReferencesAsync(row.Row.Provider, row.Title, null).ConfigureAwait(true);
                        if (!guard.Proceed) { failures.Add(row.Title + "：已取消（仍有设置引用它）。"); continue; }
                        resolution = guard.Resolution;
                    }

                    var result = await Task.Run(() => _services.DeleteAsync(row.Row, resolution)).ConfigureAwait(true);
                    if (result.Removed)
                    {
                        removed++;
                        if (row.IsApi) { SetUndo(row.Row.Provider, row.Title, result.Backup); }
                    }
                    else { failures.Add(row.Title + "：" + (string.IsNullOrWhiteSpace(result.Warning) ? "未删除。" : result.Warning)); }
                }
                catch (Exception ex)
                {
                    failures.Add(row.Title + "：" + _services.Secrets.Redact(ex.Message));
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (failures.Count > 0)
        {
            await _dialogs.ShowWarningAsync("部分删除未完成",
                "成功 " + removed + " 项，失败 " + failures.Count + " 项：\n\n" + string.Join("\n", failures));
        }

        await ReadDshAsync();
        StatusText = "已删除 " + removed + "/" + rows.Count + " 项。" + (failures.Count > 0 ? " " + failures.Count + " 项失败。" : "");
    }

    public async Task ConfigureAsync(AccountRowViewModel row)
    {
        if (IsBusy || !row.IsApi) { return; }
        // The dialog is filled from the stored address, not from the masked display text (which can read "[REDACTED]").
        var definition = row.Row.Definition;
        var twins = definition?.FastTwinIds ?? new List<string>();
        var input = new ApiConfigInput
        {
            ProviderId = row.Row.Provider,
            Title = row.Title,
            DisplayName = row.Row.ProviderName,
            BaseUrl = string.IsNullOrEmpty(definition?.EditableBaseUrl) ? row.Row.BaseUrl : definition.EditableBaseUrl,
            Models = (row.Row.ModelIds.Count > 0 ? row.Row.ModelIds : row.Row.Models).Where(m => !twins.Contains(m, StringComparer.Ordinal)).ToList(),
            UseResponses = OpenAiApiProtocol.UsesResponses(definition?.Package),
            HasCredential = !string.IsNullOrWhiteSpace(row.Row.CredentialId),
            HasFast = twins.Count > 0,
            QueryModelsAsync = (url, key, recommended, ct) => _services.QueryModelsAsync(row.Row, url, key, recommended, ct),
            FastTwinIds = twins,
        };

        IsBusy = true;
        string? outcome = null;
        try
        {
            var result = await _dialogs.ShowApiConfigAsync(input);
            if (result is null) { return; }
            ReferenceResolution? resolution = null;
            // The hidden Fast twins go with a switched-off tick (or an address / protocol that no longer qualifies).
            var keptTwins = result.Fast && ApiFastTwins.Qualifies(result.BaseUrl, result.UseResponses)
                ? result.Models.Where(ApiFastTwins.CanAddTwin).Select(ApiFastTwins.TwinId).ToHashSet(StringComparer.Ordinal) : new HashSet<string>();
            var removedModels = input.Models.Concat(input.FastTwinIds)
                .Where(m => !result.Models.Contains(m, StringComparer.Ordinal) && !keptTwins.Contains(m, StringComparer.Ordinal)).ToList();
            if (removedModels.Count > 0)
            {
                var guard = await GuardReferencesAsync(row.Row.Provider, row.Title, removedModels).ConfigureAwait(true);
                if (!guard.Proceed) { StatusText = "已取消保存。"; return; }
                resolution = guard.Resolution;
            }

            StatusText = "正在保存供应商配置 …";
            var save = await Task.Run(() => _services.SaveApiAsync(row.Row, result.DisplayName, result.BaseUrl, result.Models, result.NewKey, result.UseResponses, resolution, result.Fast)).ConfigureAwait(true);
            StatusText = save.Updated && save.Complete ? "已保存供应商配置。" : "保存结果需要检查。";
            if (!string.IsNullOrWhiteSpace(save.Warning)) { StatusText += " " + save.Warning; }
            if (!string.IsNullOrWhiteSpace(save.FastNote)) { StatusText += " " + save.FastNote; }
            outcome = StatusText;
            if (!save.Updated || !save.Complete) { await _dialogs.ShowWarningAsync("保存需要检查", string.IsNullOrWhiteSpace(save.Warning) ? "未做任何修改。" : save.Warning); }
            else if (save.RuntimeVerified == false) { await _dialogs.ShowWarningAsync("已保存，未能确认 dsh 已生效", save.Warning); }
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("保存失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        await ReadDshAsync();
        if (outcome is not null) { StatusText = outcome; }
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        if (IsBusy) { return; }
        IsBusy = true; // Pause quota/auto-switch for the entire modal, not only the final write.
        AccountAddResult? result = null;
        try { result = await _dialogs.ShowAddAccountAsync(_services); }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("添加账号失败", StatusText);
        }
        finally { IsBusy = false; }
        if (result is null) { return; }
        await ReadDshAsync();
        StatusText = result.Complete ? "已保存：" + result.Label + "。" : "添加结果需要检查。";
        if (!string.IsNullOrWhiteSpace(result.Warning)) { StatusText += " " + result.Warning; }
        if (!string.IsNullOrWhiteSpace(result.FastNote)) { StatusText += " " + result.FastNote; }
        if (!result.Complete) { await _dialogs.ShowWarningAsync("添加结果需要检查", result.Warning); }
        else if (result.RuntimeVerified == false) { await _dialogs.ShowWarningAsync("已保存，未能确认 dsh 已生效", result.Warning); }
    }

    // ---- import / export ---------------------------------------------------

    [RelayCommand]
    private void ToggleImportSelection()
    {
        var select = ImportRows.Any(row => !row.IsImportSelected);
        foreach (var row in ImportRows) row.IsImportSelected = select;
    }

    [RelayCommand]
    private void ImportExisting()
    {
        if (IsBusy) return;
        _pendingImport = null; _localImport = true; _importTarget = SelectedSwitchTarget;
        ImportRows.Clear(); ClearImportPlan();
        foreach (var entry in Accounts.Where(r => (r.IsCodex || r.IsApi) && r.Row.CredentialId.Length > 0))
            ImportRows.Add(new AccountRowViewModel(entry.Row, new NoopRowActions()) { IsImportSelected = false });
        ImportSummary = "从已有配置导入到 " + SelectedSwitchTarget.Display() + "：勾选账号和 API，再确认导入。";
        ImportPanelVisible = true;
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (IsBusy) { return; }
        var target = SelectedSwitchTarget;
        var path = await _dialogs.PickOpenFileAsync("选择 Cockpit 导出文件", "cockpit.json");
        if (string.IsNullOrWhiteSpace(path)) { return; }

        IsBusy = true;
        StatusText = "正在解析导入文件 …";
        try
        {
            var preview = await Task.Run(() => _services.PreviewAsync(path));
            _pendingImport = preview; _localImport = false; _importTarget = target;
            ImportRows.Clear();
            foreach (var item in preview.Rows)
            {
                ImportRows.Add(PreviewToRow(item));
            }

            LoadImportPlan(preview);
            ImportPanelVisible = true;
            ImportSummary = "预览 " + preview.Rows.Count + " 条；勾选账号和 API，导入到 " + target.Display() + "。";
            StatusText = ImportSummary;
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("解析失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static AccountRowViewModel PreviewToRow(ImportPreviewRow item)
    {
        var row = new AccountRow
        {
            Key = item.Key,
            Kind = item.Kind,
            Label = item.Label,
            Provider = item.Provider,
            Identity = item.Identity,
            Workspace = item.Workspace,
            Plan = item.Plan,
            Expires = item.Expires,
            Status = item.Status,
            StatusCode = "Import",
        };
        return new AccountRowViewModel(row, new NoopRowActions()) { IsImportSelected = true };
    }

    [RelayCommand]
    private void CancelImport()
    {
        _pendingImport = null; _localImport = false; _importTarget = null;
        ImportRows.Clear();
        ClearImportPlan();
        ImportPanelVisible = false;
        StatusText = "已取消导入。";
    }

    [RelayCommand]
    private async Task CommitImportAsync()
    {
        if (IsBusy) { return; }
        if (_pendingImport is null && !_localImport) { return; }
        if (_importTarget.HasValue && _importTarget != SelectedSwitchTarget) { await _dialogs.ShowWarningAsync("目标已改变", "请重新选择导入来源并预览。"); return; }
        var preview = _pendingImport;
        var selectedKeys = ImportRows
            .Where(r => r.IsImportSelected)
            .Select(r => r.Row.Key)
            .ToHashSet(StringComparer.Ordinal);
        var selected = selectedKeys.Count;
        if (selected == 0)
        {
            await _dialogs.ShowWarningAsync("未选择账号", "请至少勾选一个要导入的账号。");
            return;
        }

        var chosen = ImportRows.Where(r => r.IsImportSelected).ToList();
        var target = _importTarget;
        var single = target is SwitchTarget.Dsh or SwitchTarget.Codex or SwitchTarget.Pi;
        var many = single && chosen.Count(r => r.IsCodex) > 1;
        if (_localImport && many) { await _dialogs.ShowWarningAsync("只能选择一个登录账号", "该目标只有一个当前登录。请保留一个账号，API 可多选。"); return; }
        if (preview != null) {
            preview.SelectedKeys = selectedKeys;
            preview.SelectedRepairKeys = ImportRepairs.Where(r => r.IsSelected).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        }
        var action = target == null ? "写入本地配置" : $"导入到 {target.Value.Display()}";
        var detail = many ? "多个登录仅保存到本地账号库，不改变目标当前登录。" : single && chosen.Any(r => r.IsCodex) ? "所选登录将成为目标的当前账号。" : "";
        var confirmed = await _dialogs.ConfirmAsync(action, $"已勾选 {chosen.Count(r => r.IsCodex)} 个账号、{chosen.Count(r => r.IsApi)} 个 API。" + (preview != null ? "先增量更新本地配置。" : "") + detail + "是否继续？");
        if (!confirmed) { return; }

        IsBusy = true;
        StatusText = "正在导入 …";
        try
        {
            var messages = new List<string>();
            List<string> accounts, apis;
            if (preview != null) {
                var result = await Task.Run(() => _services.ImportAsync(preview));
                messages.AddRange(result.Messages);
                accounts = result.AccountIds; apis = result.ApiIds;
            } else {
                accounts = chosen.Where(r => r.IsCodex).Select(r => r.Row.CredentialId).ToList();
                apis = chosen.Where(r => r.IsApi).Select(r => r.Row.Provider).ToList();
            }
            if (target.HasValue) {
                if (many) { accounts.Clear(); messages.Add("多个登录已按本地导入结果处理，未切换当前登录。"); }
                messages.Add(target.Value.Display() + "：" + await Task.Run(() => _services.ImportToTargetAsync(target.Value, accounts, apis)));
                PersistSettings();
            }
            CancelImport();
            StatusText = "导入处理完成，请查看逐项结果。";
            await _dialogs.ShowInfoAsync("导入结果", string.Join(Environment.NewLine, messages));
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("导入失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        await ReadDshAsync();
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (IsBusy) { return; }
        var ids = Accounts.Where(a => a.IsQuotaSelected && !string.IsNullOrWhiteSpace(a.Row.CredentialId))
            .Select(a => a.Row.CredentialId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0)
        {
            await _dialogs.ShowWarningAsync("无可导出的账号", "请先在「选择」列勾选要导出的已保存账号。");
            return;
        }

        var target = await _dialogs.PickSaveFileAsync("导出账号（明文）", AccountManager.Core.Export.ExportService.GetExportFileName(DateTime.Now));
        if (string.IsNullOrWhiteSpace(target)) { return; }

        var confirmed = await _dialogs.ConfirmAsync("确认导出", "导出文件是明文凭据，请妥善保管。\n\n是否继续？");
        if (!confirmed) { return; }

        IsBusy = true;
        StatusText = "正在导出 …";
        try
        {
            var result = await Task.Run(() => _services.ExportAsync(ids, target)).ConfigureAwait(true);
            StatusText = "已导出 " + result.Count + " 个账号到 " + result.Path;
            await _dialogs.ShowInfoAsync("导出完成", StatusText + (string.IsNullOrWhiteSpace(result.Warning) ? "" : "\n\n" + result.Warning));
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("导出失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- auto refresh ------------------------------------------------------

    private readonly QuotaBurnEstimator _burn = new();
    private DateTime _lastFullQuotaSweep = DateTime.MinValue;
    private DateTime? _lastAutoSwitch;
    private bool _allExhausted;

    /// <summary>Minimum time between two automatic switches, unless the active window is spent.</summary>
    private static readonly TimeSpan AutoSwitchCooldown = TimeSpan.FromMinutes(3);

    private async Task AutoRefreshTickAsync()
    {
        if (IsBusy || _quotaRunning) { return; }
        var autoSwitch = _services.Settings.AutoSwitchAccount;
        var current = Accounts.FirstOrDefault(a => a.IsCurrent);

        List<AccountRowViewModel> rows;
        if (autoSwitch)
        {
            // While a window is burning the active account is re-polled on the short cadence; every
            // Codex account is still swept on the configured cadence so switch targets stay fresh.
            var normal = TimeSpan.FromMinutes(Math.Max(1, _services.Settings.AutoRefreshMinutes));
            var fullSweepDue = DateTime.UtcNow - _lastFullQuotaSweep >= normal;
            if (!fullSweepDue && current is not null)
            {
                rows = new List<AccountRowViewModel> { current };
            }
            else
            {
                rows = Accounts.Where(a => a.IsCodex).ToList();
                _lastFullQuotaSweep = DateTime.UtcNow;
            }
        }
        else
        {
            rows = current is not null
                ? new List<AccountRowViewModel> { current }
                : Accounts.Where(a => a.IsCodex && a.IsQuotaSelected && a.IsVisible).ToList();
        }

        if (rows.Count == 0)
        {
            StatusText = "自动刷新：没有可刷新的 Codex 账号，已跳过本次。";
            return;
        }

        _services.Log.Info("自动刷新：查询 " + rows.Count + " 个账号。");
        await RunQuotaAsync(rows);

        if (autoSwitch && current is not null)
        {
            await EvaluateAutoSwitchAsync();
        }

        UpdateAutoRefreshInterval();
    }

    /// <summary>
    /// Switches away from the active account as either window reaches its reserve (5h 5%, weekly 2%),
    /// so a long task keeps going instead of dying mid-stream. The trigger is predictive: at the
    /// measured burn rate it fires one poll interval plus the switch latency early, so the account
    /// drains down to the buffer exactly as the new one goes live rather than past it. A spent window
    /// bypasses the cooldown; otherwise the switcher waits out <see cref="AutoSwitchCooldown"/>.
    /// </summary>
    private async Task EvaluateAutoSwitchAsync()
    {
        if (IsBusy) { return; }
        _allExhausted = false;
        var current = Accounts.FirstOrDefault(a => a.IsCurrent);
        if (current is null
            || !_quotaCache.TryGetValue(current.Key, out var curCache)
            || curCache.Result.Usage is null)
        {
            return; // No usable data for the current account — do not switch blindly.
        }

        var cur = ToCandidate(current, curCache.Result);
        var burn = _burn.BurnPerMinute(current.Key);
        var lead = AutoPollScheduler.SwitchLead(AdaptiveInterval(cur));
        if (!AutoSwitchPolicy.ShouldSwitch(cur, burn, lead)) { return; }

        if (!AutoSwitchPolicy.IsExhausted(cur)
            && _lastAutoSwitch is not null
            && DateTime.UtcNow - _lastAutoSwitch.Value < AutoSwitchCooldown)
        {
            StatusText = "自动切换：刚切换过，稍后再判断。";
            return;
        }

        // An account that another program (not the selected target) currently uses is never picked automatically:
        // both programs would share one refresh token. Only a manual switch may ask the user about that.
        IReadOnlySet<string> usedElsewhere;
        try { usedElsewhere = await Task.Run(() => _services.GetIdsUsedByOtherTargetsAsync()).ConfigureAwait(true); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Log.Warn("自动切换：无法确认其它程序在用哪些账号，已不切换：" + _services.Secrets.Redact(ex.Message));
            return;
        }

        var others = Accounts
            .Where(a => a.IsCodex && !a.IsCurrent && !usedElsewhere.Contains(a.Row.CredentialId) && _quotaCache.TryGetValue(a.Key, out var c) && c.Result.Usage is not null)
            .Select(a => ToCandidate(a, _quotaCache[a.Key].Result))
            .ToList();

        var target = AutoSwitchSelector.Select(others, cur.Team);
        if (target is null)
        {
            _allExhausted = true;
            _services.Log.Info("自动切换：其它账号也没有可用额度，保持当前账号，恢复按设置间隔查询。");
            StatusText = "自动切换：其它账号也没有可用额度，保持当前账号。";
            return;
        }

        var targetRow = Accounts.FirstOrDefault(a => a.Key == target.Key);
        if (targetRow is null) { return; }

        _lastAutoSwitch = DateTime.UtcNow;
        _services.Log.Info("自动切换：当前账号即将触及预留线（5h " + Fmt(cur.FiveHourRemaining) + "% / 周 " + Fmt(cur.WeeklyRemaining) + "%），切到 " + targetRow.Title + "。");
        await SwitchCoreAsync(targetRow, interactive: false);
    }

    /// <summary>
    /// Poll the active account on an adaptive cadence: an idle account keeps the configured
    /// interval, a fast-burning one is polled more often so the reserve is noticed in time.
    /// </summary>
    private void UpdateAutoRefreshInterval()
    {
        var normal = TimeSpan.FromMinutes(Math.Max(1, _services.Settings.AutoRefreshMinutes));
        var interval = normal;

        var current = Accounts.FirstOrDefault(a => a.IsCurrent);
        if (_services.Settings.AutoSwitchAccount
            && !_allExhausted
            && current is not null
            && _quotaCache.TryGetValue(current.Key, out var cache)
            && cache.Result.Usage is not null)
        {
            var cur = ToCandidate(current, cache.Result);
            interval = AdaptiveInterval(cur);
        }

        if (_autoRefreshTimer.Interval != interval) { _autoRefreshTimer.Interval = interval; }
    }

    /// <summary>Poll interval for the active account at its current burn rate.</summary>
    private TimeSpan AdaptiveInterval(AutoSwitchCandidate current)
    {
        var normal = TimeSpan.FromMinutes(Math.Max(1, _services.Settings.AutoRefreshMinutes));
        return AutoPollScheduler.NextInterval(
            AutoSwitchPolicy.Remaining(current),
            AutoSwitchPolicy.Reserve(current),
            _burn.BurnPerMinute(current.Key),
            normal);
    }

    private static AutoSwitchCandidate ToCandidate(AccountRowViewModel row, AccountQuotaResult result)
        => new(row.Key, row.Title, result.Usage ?? new QuotaUsage(), row.TeamKey);

    private static string Fmt(double? value) => value?.ToString("0") ?? "—";

    // ---- log / settings ----------------------------------------------------

    [RelayCommand]
    private void ClearLog() => LogLines.Clear();

    [RelayCommand]
    private async Task RevealLogsAsync()
    {
        try
        {
            await SharedLauncher.OpenAsync(_services.LogDirectory);
        }
        catch (Exception)
        {
            StatusText = "无法自动打开日志目录，请手动打开：" + _services.LogDirectory;
        }
    }

    [RelayCommand]
    private async Task OpenSettingsAsync()
    {
        if (IsBusy) { return; }

        var result = await _dialogs.ShowSettingsAsync(new SettingsInput
        {
            DshHome = _services.Settings.DshHome ?? string.Empty,
            DshProfile = _services.Settings.DshProfile ?? string.Empty,
            DetectedProfiles = DshHome.ListProfiles(_services.Home.Root),
            AutoRefreshMinutes = AutoRefreshMinutes,
            AutoSwitchAccount = _services.Settings.AutoSwitchAccount,
            CodexHome = _services.Settings.CodexHome ?? string.Empty,
            OpenCodeCliPath = _services.Settings.OpenCodeCliPath ?? string.Empty,
            WebDavUrl = _services.Settings.WebDavUrl ?? string.Empty,
            WebDavUsername = _services.Settings.WebDavUsername ?? string.Empty,
            WebDavPasswordStored = _services.HasWebDavPassword,
        });
        if (result is null) { return; }

        _services.Settings.DshHome = string.IsNullOrWhiteSpace(result.DshHome) ? null : result.DshHome.Trim();
        _services.Settings.DshProfile = string.IsNullOrWhiteSpace(result.DshProfile) ? null : result.DshProfile.Trim();
        try { _services.ApplyDshLocation(); }
        catch (ArgumentException)
        {
            _services.Settings.DshProfile = null;
            _services.ApplyDshLocation();
            await _dialogs.ShowWarningAsync("配置档案无效", "配置档案名称不能包含路径分隔符，已改为自动检测。");
        }

        UpdateDshStatus();
        if (result.AutoRefreshMinutes > 0) { AutoRefreshMinutes = result.AutoRefreshMinutes; }
        _services.Settings.AutoSwitchAccount = result.AutoSwitchAccount;
        _services.Settings.CodexHome = string.IsNullOrWhiteSpace(result.CodexHome) ? null : result.CodexHome.Trim();
        _services.Settings.OpenCodeCliPath = string.IsNullOrWhiteSpace(result.OpenCodeCliPath) ? null : result.OpenCodeCliPath.Trim();
        _services.ApplyOpenCodeCliPath();

        _services.Settings.WebDavUrl = string.IsNullOrWhiteSpace(result.WebDavUrl) ? null : result.WebDavUrl.Trim();
        _services.Settings.WebDavUsername = string.IsNullOrWhiteSpace(result.WebDavUsername) ? null : result.WebDavUsername.Trim();
        _services.SetWebDavPassword(result.WebDavPassword);

        PersistSettings();
        StatusText = "设置已保存。";

        // Sync buttons in the settings dialog run once the settings are saved.
        if (result.Action == SettingsAction.Upload) { await SyncUploadAsync(); }
        else if (result.Action == SettingsAction.Download) { await SyncDownloadAsync(); }
    }

    private sealed class NoopRowActions : IRowActions
    {
        public Task SwitchAsync(AccountRowViewModel row) => Task.CompletedTask;

        public Task RefreshAsync(AccountRowViewModel row) => Task.CompletedTask;

        public Task ResetAsync(AccountRowViewModel row) => Task.CompletedTask;

        public Task DeleteAsync(AccountRowViewModel row) => Task.CompletedTask;

        public Task ConfigureAsync(AccountRowViewModel row) => Task.CompletedTask;
    }
}
