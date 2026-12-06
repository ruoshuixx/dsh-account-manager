using AccountManager.Core.Accounts;

namespace AccountManager.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _switchTargetAvailable;
    private bool _confirmingDiscard;

    public bool TargetAvailable => SupportsAccountSwitch ? _switchTargetAvailable : PoolAvailable;
    public string TargetStatusText => FormatTargetStatus(SelectedSwitchTarget, TargetAvailable, PoolMemberCount, PoolApiCount);

    internal static string FormatTargetStatus(SwitchTarget target, bool available, int members, int apis)
        => !available ? $"{target.Display()} 未连接" : target switch
        {
            SwitchTarget.Omp => $"OMP 已连接 · 池中 {members} 个号、{apis} 个 API",
            SwitchTarget.Hermes => $"Hermes 已找到 · 池中 {members} 个号、{apis} 个 API",
            _ => $"{target.Display()} 已找到",
        };

    private string StatusWarning => !SupportsAccountSwitch && !string.IsNullOrEmpty(PoolReadError) ? PoolReadError : ProviderWarning;
    public bool HasStatusWarning => !string.IsNullOrEmpty(StatusWarning);
    public string DisplayStatusText => HasStatusWarning ? StatusWarning + " · " + StatusText : StatusText;
    public string LogToggleText => LogExpanded ? "日志 ▾" : "日志 ▴";

    public int SelectedCount => Accounts.Count(a => a.IsQuotaSelected);
    public bool HasSelection => Accounts.Any(a => a.IsQuotaSelected);
    public string RefreshButtonText => SelectedCount switch { 0 => "⟳ 刷新全部", var n => $"⟳ 刷新 {n} 个" };

    internal void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectAllVisibleChecked));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(RefreshButtonText));
    }

    internal async Task<bool> ConfirmDiscardPoolAsync(bool ownsBusyState = false)
    {
        if (!HasPendingPoolChanges) { return true; }
        if (_confirmingDiscard || (IsBusy && !ownsBusyState)) { return false; }
        _confirmingDiscard = true;
        try
        {
            if (!await _dialogs.ConfirmAsync("放弃未写入的更改？", $"{SelectedSwitchTarget.Display()} 有 {PendingPoolCount} 项未写入。放弃这些更改吗？")) { return false; }
            DiscardPoolChanges();
            return true;
        }
        finally { _confirmingDiscard = false; }
    }

    public async Task WriteApiAsync(AccountRowViewModel row)
    {
        if (IsBusy || !row.CanWriteApi) { return; }
        if (SwitchTargetCodex) { await SwitchAsync(row); return; }

        var target = SelectedSwitchTarget;
        IsBusy = true;
        string outcome;
        try
        {
            if (target == SwitchTarget.Hermes)
            {
                var draft = _hermes;
                outcome = await Task.Run(async () =>
                {
                    var result = await _services.WriteHermesApiAsync(row.Row.Provider).ConfigureAwait(false);
                    PersistSettings();
                    return result;
                });
                if (draft is not null && HasPendingPoolChanges)
                {
                    var revision = await Task.Run(() => _services.ReadHermesAfterProviderSync(draft.Snapshot.Path, draft.Config));
                    draft.Snapshot = draft.Snapshot with { Hermes = draft.Snapshot.Hermes! with { Config = revision } };
                }
            }
            else
            {
                outcome = await Task.Run(() => _services.ImportToTargetAsync(target, [], [row.Row.Provider]));
            }
            if (target == SwitchTarget.Omp) PersistSettings();
        }
        catch (Exception ex) { outcome = _services.Secrets.Redact(ex.Message); }
        finally { IsBusy = false; }
        await ReloadAccountsAsync();
        StatusText = outcome;
        _services.Log.Info(outcome);
    }
}
