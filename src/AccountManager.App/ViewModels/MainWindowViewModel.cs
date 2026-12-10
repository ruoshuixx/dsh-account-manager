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
    private SwitchTarget? _importTarget;
    private string? _hermesImportPath;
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
        _ompPoolRow = new(services.Settings.OmpPoolCollapsed, collapsed =>
        {
            services.Settings.OmpPoolCollapsed = collapsed;
            PersistSettings();
            ApplyOmpRows();
            OnPropertyChanged(nameof(SelectAllVisibleChecked));
        });
        HermesPoolRow = new(services.Settings.HermesPoolCollapsed, collapsed =>
        {
            services.Settings.HermesPoolCollapsed = collapsed;
            PersistSettings();
            ApplyHermesRows();
            OnPropertyChanged(nameof(SelectAllVisibleChecked));
        });
        _ompRows.Add(_ompPoolRow);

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

        await ReloadAccountsAsync();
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
    [NotifyPropertyChangedFor(nameof(DisplayStatusText))]
    private string _statusText = "就绪";

    [ObservableProperty]
    private int _autoRefreshMinutes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogToggleText))]
    private bool _logExpanded;

    [ObservableProperty]
    private bool _importPanelVisible;

    [ObservableProperty]
    private string _importSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusWarning), nameof(DisplayStatusText))]
    private string _providerWarning = string.Empty;

    partial void OnAutoRefreshMinutesChanged(int value)
    {
        _autoRefreshTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, value));
        _services.Settings.AutoRefreshMinutes = value;
        PersistSettings();
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWorking));
        RefreshPoolCommands();
    }

    partial void OnIsQuotaBusyChanged(bool value) => OnPropertyChanged(nameof(IsWorking));

    partial void OnLogExpandedChanged(bool value)
    {
        _services.Settings.LogExpanded = value;
        PersistSettings();
    }

    private void PersistSettings() => _settingsStore.Save(_services.Settings);

    // ---- switch target -------------------------------------------------------
    // Exactly one account target is selected at a time.

    public SwitchTarget SelectedSwitchTarget => _services.Settings.SwitchTarget;

    public bool SupportsAccountSwitch => SelectedSwitchTarget.SupportsAccountSwitch();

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

    public bool SwitchTargetHermes
    {
        get => SelectedSwitchTarget == SwitchTarget.Hermes;
        set => SelectSwitchTarget(SwitchTarget.Hermes, value);
    }

    /// <summary>Test seam: select a target without a click (no read is started).</summary>
    internal void SelectSwitchTargetForTest(SwitchTarget target)
    {
        _services.Settings.SwitchTarget = target;
        NotifySwitchTargetChanged();
    }

    /// <summary>Ticking a box selects its target; un-ticking the selected one is refused (it stays ticked).</summary>
    private async void SelectSwitchTarget(SwitchTarget target, bool ticked)
    {
        if (ticked && SelectedSwitchTarget != target && !IsBusy
            && (SwitchTargetHermes ? !_confirmingDiscard : await ConfirmDiscardPoolAsync()))
        {
            if (SwitchTargetHermes && _hermes is not null) _suspendedHermes = _hermes;
            _services.Settings.SwitchTarget = target;
            ResetPoolState();
            _switchTargetAvailable = false;
            ProviderWarning = string.Empty;
            if (ImportPanelVisible) { CancelImport(); }
            PersistSettings();
            NotifySwitchTargetChanged();
            if (_backgroundWork) { await ReloadAccountsAsync(); }
            return;
        }

        // Restore the selected tile after an untick or a declined discard.
        Dispatcher.UIThread.Post(NotifySwitchTargetChanged);
    }

    private void NotifySwitchTargetChanged()
    {
        OnPropertyChanged(nameof(SelectedSwitchTarget));
        OnPropertyChanged(nameof(SupportsAccountSwitch));
        OnPropertyChanged(nameof(SwitchTargetCodex));
        OnPropertyChanged(nameof(SwitchTargetOpenCode));
        OnPropertyChanged(nameof(SwitchTargetPi));
        OnPropertyChanged(nameof(SwitchTargetOmp));
        OnPropertyChanged(nameof(SwitchTargetHermes));
        OnPropertyChanged(nameof(TableRows));
        OnPropertyChanged(nameof(PoolWriteTip));
        OnPropertyChanged(nameof(TargetAvailable));
        OnPropertyChanged(nameof(TargetStatusText));
        OnPropertyChanged(nameof(DisplayStatusText));
        OnPropertyChanged(nameof(HasStatusWarning));
        foreach (var row in Accounts) { row.NotifySwitchTargetChanged(); }
        OnPropertyChanged(nameof(SelectAllVisibleChecked));
    }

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
    private async Task ReloadAccountsAsync()
    {
        if (IsBusy) { return; }
        IsBusy = true;
        StatusText = "正在读取本地账号 …";
        try
        {
            var snapshot = await Task.Run(() => _services.LoadSnapshotAsync()).ConfigureAwait(true);
            ApplySnapshot(snapshot);
            StatusText = "已读取 " + snapshot.Accounts.Count + " 个账号。";
            if (SupportsAccountSwitch) { await ReadSwitchTargetAsync(); }
            else { await LoadPoolAsync(); }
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

    private async Task ReadSwitchTargetAsync()
    {
        var target = SelectedSwitchTarget;
        try
        {
            var (report, providers, available) = await Task.Run(() => _services.ReadTargetAsync(target));
            foreach (var row in Accounts) row.IsApiWritten = row.IsApi && providers.Contains(row.Row.Provider);
            _switchTargetAvailable = available;
            if (available) _services.Log.Info(report);
            else ReportTargetReadFailure(report);
        }
        catch (Exception ex)
        {
            _switchTargetAvailable = false;
            ReportTargetReadFailure(ex.Message);
        }
        OnPropertyChanged(nameof(TargetAvailable));
        OnPropertyChanged(nameof(TargetStatusText));

        void ReportTargetReadFailure(string detail)
        {
            var warning = target.Display() + " 读取失败：" + _services.Secrets.Redact(detail);
            _services.Log.Warn(warning);
            if (ProviderWarning.Length == 0) ProviderWarning = warning;
        }
    }

    private void ApplySnapshot(AccountSnapshot snapshot)
    {
        var selected = Accounts.Where(a => a.IsQuotaSelected).Select(a => a.Key).ToHashSet(StringComparer.Ordinal);

        // Stable pin: the saved current Codex account goes first; everything else keeps order.
        var ordered = snapshot.Accounts
            .OrderByDescending(a => a.Kind == AccountKind.Codex && a.TargetCurrent)
            .ToList();

        Accounts.Clear();
        foreach (var row in ordered)
        {
            var vm = new AccountRowViewModel(row, this);
            vm.IsQuotaSelected = selected.Contains(vm.Key);

            if (_quotaCache.TryGetValue(vm.Key, out var cached) && cached.IdentityKey == vm.IdentityKey)
            {
                ApplyQuota(vm, cached.Result, fromCache: true);
            }

            Accounts.Add(vm);
        }

        AccountRowViewModel.AssignTeamColors(Accounts);
        ProviderWarning = string.Join("；", new[] { _services.MigrationWarning, snapshot.Warning, snapshot.TargetNote }.Where(t => !string.IsNullOrEmpty(t)));
        NotifySelectionChanged();
        ApplyPoolRows();
    }

    // ---- quota -------------------------------------------------------------

    [RelayCommand]
    private async Task QuerySelectedAsync()
    {
        var onlySelected = HasSelection;
        var rows = Accounts.Where(a => a.IsCodex && (!onlySelected || a.IsQuotaSelected)).ToList();
        if (rows.Count == 0)
        {
            StatusText = onlySelected ? "勾选项中没有可查询额度的订阅账号。" : "没有可查询额度的订阅账号。";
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
        foreach (var row in rows) { row.IsRefreshing = true; }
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
            foreach (var row in rows) { row.IsRefreshing = false; }
            IsQuotaBusy = false;
        }
    }

    private void ApplyQuota(AccountRowViewModel row, AccountQuotaResult result, bool fromCache)
    {
        row.Quota5h = QuotaCellViewModel.FromResult(result, primary: true);
        row.QuotaWk = QuotaCellViewModel.FromResult(result, primary: false);
        row.SetState(QuotaCellViewModel.StateText(result.State.ToString()));
        if (result.State is QuotaResultState.Success or QuotaResultState.Partial or QuotaResultState.NoData
            && result.Usage is { } usage)
        {
            var wasTeam = row.IsTeamPlan;
            row.ApplyLivePlan(usage.Plan, result.CheckedAt);
            if (!fromCache && wasTeam != row.IsTeamPlan) { AccountRowViewModel.AssignTeamColors(Accounts); }
        }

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
        row.HasResetCredits = credits > 0;
        row.ResetCreditsText = credits is null ? string.Empty : $"×{credits}";
        row.ResetCreditsTooltip = credits is null ? string.Empty : $"额度重置：剩 {credits} 次（点击后会先确认再使用）";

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
            var any = false;
            foreach (var row in Accounts)
            {
                if (!IsTableAccountVisible(row)) { continue; }
                if (!row.IsQuotaSelected) { return false; }
                any = true;
            }
            return any;
        }
        set
        {
            foreach (var row in Accounts.Where(IsTableAccountVisible)) { row.IsQuotaSelected = value; }
        }
    }

    // ---- row actions -------------------------------------------------------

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
            : "将永久删除本地供应商 “" + row.Row.Provider + "” 及其 API Key（先做加密备份；删除后可在状态栏点“撤销”恢复）。";
        var confirmed = await _dialogs.ConfirmAsync("删除账号", row.Title + "\n\n" + detail + (row.IsCodex ? "\n\n此操作不可撤销，是否继续？" : "\n\n是否继续？"), dangerous: true);
        if (!confirmed) { return; }

        IsBusy = true;
        StatusText = "正在删除 …";
        try
        {
            var result = await Task.Run(() => _services.DeleteAsync(row.Row)).ConfigureAwait(true);
            if (result.Removed)
            {
                if (row.IsApi) { SetUndo(row.Row.Provider, row.Title, result.Backup); PersistSettings(); }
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

        await ReloadAccountsAsync();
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
        var rows = Accounts.Where(a => a.IsQuotaSelected && IsTableAccountVisible(a)).ToList();
        if (rows.Count == 0)
        {
            StatusText = "请先勾选要删除的账号或 API。";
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
        var warnings = new List<string>();
        var removedApi = false;
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                StatusText = "正在删除 " + (i + 1) + "/" + rows.Count + "：" + row.Title;
                try
                {
                    var result = await Task.Run(() => _services.DeleteAsync(row.Row)).ConfigureAwait(true);
                    if (result.Removed)
                    {
                        removed++;
                        if (row.IsApi) { SetUndo(row.Row.Provider, row.Title, result.Backup); removedApi = true; }
                        if (!string.IsNullOrWhiteSpace(result.Warning)) { warnings.Add(row.Title + "：" + result.Warning); }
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

        if (removedApi) PersistSettings();
        if (warnings.Count > 0) await _dialogs.ShowWarningAsync("删除完成但有提示", string.Join("\n", warnings));
        if (failures.Count > 0)
        {
            await _dialogs.ShowWarningAsync("部分删除未完成",
                "成功 " + removed + " 项，失败 " + failures.Count + " 项：\n\n" + string.Join("\n", failures));
        }

        await ReloadAccountsAsync();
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
            VisionModels = definition?.VisionModels ?? System.Collections.Frozen.FrozenSet<string>.Empty,
            UseResponses = OpenAiApiProtocol.UsesResponses(definition?.Package),
            HasCredential = !string.IsNullOrWhiteSpace(row.Row.CredentialId),
            HasFast = twins.Count > 0,
            QueryModelsAsync = (url, key, recommended, ct) => _services.QueryModelsAsync(row.Row, url, key, recommended, ct),
            ReadPlanGuideAsync = _services.ReadPlanGuideAsync,
        };

        IsBusy = true;
        string? outcome = null;
        try
        {
            var result = await _dialogs.ShowApiConfigAsync(input);
            if (result is null) { return; }
            StatusText = "正在保存供应商配置 …";
            var save = await Task.Run(() => _services.SaveApiAsync(row.Row, result.DisplayName, result.BaseUrl, result.Models, result.NewKey,
                result.UseResponses, result.Fast, visionModels: result.VisionModels, queriedLimits: result.QueriedLimits)).ConfigureAwait(true);
            StatusText = save.Updated && save.Complete ? "已保存供应商配置。" : "保存结果需要检查。";
            if (!string.IsNullOrWhiteSpace(save.Warning)) { StatusText += " " + save.Warning; }
            if (!string.IsNullOrWhiteSpace(save.FastNote)) { StatusText += " " + save.FastNote; }
            outcome = StatusText;
            if (!save.Updated || !save.Complete) { await _dialogs.ShowWarningAsync("保存需要检查", string.IsNullOrWhiteSpace(save.Warning) ? "未做任何修改。" : save.Warning); }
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

        await ReloadAccountsAsync();
        if (outcome is not null) { StatusText = outcome; }
    }

    [RelayCommand]
    private Task AddLoginAsync() => AddAccountAsync(api: false);

    [RelayCommand]
    private Task AddApiAsync() => AddAccountAsync(api: true);

    private async Task AddAccountAsync(bool api)
    {
        if (IsBusy) { return; }
        IsBusy = true;
        AccountAddResult? result = null;
        try { result = await _dialogs.ShowAddAccountAsync(_services, api); }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("添加账号失败", StatusText);
        }
        finally { IsBusy = false; }
        if (result is null) { return; }
        await ReloadAccountsAsync();
        StatusText = result.Complete ? "已保存：" + result.Label + "。" : "添加结果需要检查。";
        if (!string.IsNullOrWhiteSpace(result.Warning)) { StatusText += " " + result.Warning; }
        if (!string.IsNullOrWhiteSpace(result.FastNote)) { StatusText += " " + result.FastNote; }
        if (!result.Complete) { await _dialogs.ShowWarningAsync("添加结果需要检查", result.Warning); }
    }

    // ---- import / export ---------------------------------------------------

    [RelayCommand]
    private void ToggleImportSelection()
    {
        var select = ImportRows.Any(row => !row.IsImportSelected);
        foreach (var row in ImportRows) row.IsImportSelected = select;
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
            var hermesPath = target == SwitchTarget.Hermes ? _services.HermesAuthPath : null;
            var preview = await Task.Run(() => _services.PreviewAsync(path, directCodex: hermesPath is not null));
            _pendingImport = preview; _importTarget = target; _hermesImportPath = hermesPath;
            ImportRows.Clear();
            foreach (var item in preview.Rows) ImportRows.Add(PreviewToRow(item));
            if (hermesPath is null) LoadImportPlan(preview);
            else SetHermesImportNotes(hermesPath, preview.SkippedApiRows, preview.SkippedInvalidRows);
            ImportPanelVisible = true;
            ImportSummary = hermesPath is null
                ? "预览 " + ImportRows.Count + " 条；勾选账号和 API，导入到 " + target.Display() + "。"
                : "预览 " + ImportRows.Count + " 个 Codex 登录；勾选要加入 Hermes 账号池的登录。";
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

    private void SetHermesImportNotes(string path, int skippedApis = 0, int skippedInvalid = 0)
    {
        ImportNotes = "写入 " + path + "；保留已有账号，不改变 Hermes 当前模型和轮换顺序。"
            + (skippedApis > 0 ? " 文件中的 " + skippedApis + " 个 API 账号不导入。" : "")
            + (skippedInvalid > 0 ? " 文件中的 " + skippedInvalid + " 个无效登录已略过。" : "");
        HasImportNotes = true;
    }

    private AccountRowViewModel PreviewToRow(ImportPreviewRow item)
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
        return new AccountRowViewModel(row, this) { IsImportSelected = true };
    }

    [RelayCommand]
    private void CancelImport()
    {
        _pendingImport = null; _importTarget = null; _hermesImportPath = null;
        ImportRows.Clear();
        ClearImportPlan();
        ImportPanelVisible = false;
        StatusText = "已取消导入。";
    }

    [RelayCommand]
    private async Task CommitImportAsync()
    {
        if (IsBusy) { return; }
        if (_pendingImport is null) { return; }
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
        var hermesPath = target == SwitchTarget.Hermes ? _hermesImportPath : null;
        var single = target is SwitchTarget.Codex or SwitchTarget.Pi;
        var many = single && chosen.Count(r => r.IsCodex) > 1;
        preview.SelectedKeys = selectedKeys;
        var action = target == null ? "写入本地配置" : $"导入到 {target.Value.Display()}";
        var detail = many ? "多个登录仅保存到本地账号库，不改变目标当前登录。"
            : single && chosen.Any(r => r.IsCodex) ? "所选登录将成为目标的当前账号。" : "";
        var confirmation = hermesPath is null
            ? $"已勾选 {chosen.Count(r => r.IsCodex)} 个账号、{chosen.Count(r => r.IsApi)} 个 API。先增量更新本地配置。" + detail
            : $"把 {chosen.Count} 个登录合并到 {hermesPath}。不会改动原 JSON 或本地账号库。\n\n"
                + "如果 Hermes 和其他客户端同时续期同一份登录，可能导致其中一边掉线；建议只让一个客户端续期。";
        var confirmed = await _dialogs.ConfirmAsync(action, confirmation + "\n\n是否继续？");
        if (!confirmed) { return; }

        string? codexSwitchId = null;
        IsBusy = true;
        StatusText = "正在导入 …";
        try
        {
            if (hermesPath is not null)
            {
                var result = await Task.Run(() => _services.ImportHermes(hermesPath, preview, []));
                CancelImport();
                StatusText = $"Hermes：新增 {result.Added}，已存在 {result.Existing}，无效 {result.Invalid}，身份冲突 {result.Conflicts}。";
                var rootNote = result.InRoot == 0 ? "" : $"\n另有 {result.InRoot} 个登录已存于 Hermes 主目录，不复制到当前档案。";
                var expiredNote = result.ExpiredAccessTokens == 0 ? ""
                    : $"\n新增登录中有 {result.ExpiredAccessTokens} 个访问令牌已到期，Hermes 将尝试续期；续期是否可用未验证。";
                var conflictNote = result.Conflicts == 0 ? "" : "\n相同账号若选中了不同令牌，请重新预览并只勾选其中一份。";
                var backupNote = result.Backup is null ? "" : "\n加密备份：" + result.Backup;
                await _dialogs.ShowInfoAsync("Hermes 导入结果", StatusText + rootNote + expiredNote + conflictNote + backupNote
                    + (result.Added > 0 ? "\n在 Hermes 中选择 ChatGPT/Codex 订阅；用新会话查看新账号。" : ""));
                await LoadPoolAsync();
                return;
            }

            var imported = await Task.Run(() => _services.ImportAsync(preview));
            var messages = imported.Messages.ToList();
            var accounts = imported.AccountIds;
            var apis = imported.ApiIds;
            if (target.HasValue) {
                if (many) { accounts.Clear(); messages.Add("多个登录已按本地导入结果处理，未切换当前登录。"); }
                else if (target == SwitchTarget.Codex && accounts.Count == 1)
                {
                    // Use the same desktop/CLI/cancel choice as the row action, after the local import.
                    codexSwitchId = accounts[0];
                    accounts.Clear();
                }
                var report = await Task.Run(() => _services.ImportToTargetAsync(target.Value, accounts, apis));
                if (report.Length > 0) { messages.Add(target.Value.Display() + "：" + report); }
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

        await ReloadAccountsAsync();
        if (SelectedSwitchTarget == SwitchTarget.Codex && codexSwitchId is not null &&
            Accounts.FirstOrDefault(row => row.Row.CredentialId == codexSwitchId) is { } importedRow)
        {
            await SwitchAsync(importedRow);
        }
    }

    [RelayCommand]
    private Task ExportAsync() => ExportRowsAsync(Accounts.Where(a => a.IsQuotaSelected));

    public Task ExportRowAsync(AccountRowViewModel row) => ExportRowsAsync([row]);

    private async Task ExportRowsAsync(IEnumerable<AccountRowViewModel> rows)
    {
        if (IsBusy) { return; }
        var ids = rows.Select(a => a.Row.CredentialId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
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

    private async Task AutoRefreshTickAsync()
    {
        if (IsBusy || _quotaRunning) { return; }
        var current = Accounts.FirstOrDefault(a => a.IsCodex && a.IsCurrent);

        List<AccountRowViewModel> rows = current is not null ? [current] : Accounts.Where(a => a.IsCodex).ToList();

        if (rows.Count == 0)
        {
            StatusText = "自动刷新：没有可刷新的 Codex 账号，已跳过本次。";
            return;
        }

        _services.Log.Info("自动刷新：查询 " + rows.Count + " 个账号。");
        await RunQuotaAsync(rows);
    }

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
            Appearance = _services.Settings.Appearance,
            AutoRefreshMinutes = AutoRefreshMinutes,
            CheckUpdatesCommand = CheckUpdatesCommand,
            CodexHome = _services.Settings.CodexHome ?? string.Empty,
            OpenCodeCliPath = _services.Settings.OpenCodeCliPath ?? string.Empty,
            HermesHome = _services.Settings.HermesHome ?? string.Empty,
            WebDavUrl = _services.Settings.WebDavUrl ?? string.Empty,
            WebDavUsername = _services.Settings.WebDavUsername ?? string.Empty,
            WebDavPasswordStored = _services.HasWebDavPassword,
        });
        if (result is null) { return; }

        static string? Override(string path) => string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        var settings = _services.Settings;
        var codexHome = Override(result.CodexHome);
        var openCodePath = Override(result.OpenCodeCliPath);
        var hermesHome = Override(result.HermesHome);
        bool refreshTarget = SelectedSwitchTarget switch
        {
            SwitchTarget.Codex => settings.CodexHome != codexHome,
            SwitchTarget.OpenCode => settings.OpenCodeCliPath != openCodePath,
            SwitchTarget.Hermes => settings.HermesHome != hermesHome,
            _ => false,
        };
        if (refreshTarget && SelectedSwitchTarget == SwitchTarget.Hermes)
        {
            if (!await ConfirmDiscardPoolAsync()) { StatusText = "已保留原设置和未写入的改动。"; return; }
            ResetPoolState();
        }
        settings.Appearance = result.Appearance;
        App.ApplyAppearance(settings.Appearance);
        if (result.AutoRefreshMinutes > 0) { AutoRefreshMinutes = result.AutoRefreshMinutes; }
        settings.CodexHome = codexHome;
        settings.OpenCodeCliPath = openCodePath;
        settings.HermesHome = hermesHome;
        _services.ApplyOpenCodeCliPath();

        _services.Settings.WebDavUrl = string.IsNullOrWhiteSpace(result.WebDavUrl) ? null : result.WebDavUrl.Trim();
        _services.Settings.WebDavUsername = string.IsNullOrWhiteSpace(result.WebDavUsername) ? null : result.WebDavUsername.Trim();
        _services.SetWebDavPassword(result.WebDavPassword);

        PersistSettings();
        if (refreshTarget) { await ReloadAccountsAsync(); }
        StatusText = "设置已保存。";

        // Sync buttons in the settings dialog run once the settings are saved.
        if (result.Action == SettingsAction.Upload) { await SyncUploadAsync(); }
        else if (result.Action == SettingsAction.Download) { await SyncDownloadAsync(); }
    }

}
