using AccountManager.App.Services;
using AccountManager.Core.Accounts;
using AccountManager.Core.Sharing;

namespace AccountManager.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public async Task SwitchAsync(AccountRowViewModel row)
    {
        if (IsBusy || !SupportsAccountSwitch) { return; }
        var target = SelectedSwitchTarget;
        var name = target.Display();
        IsBusy = true;
        StatusText = "正在切换 " + name + " 账号 …";
        var desktop = _services.CodexDesktop;
        var stoppedDesktop = false;
        try
        {
            var sharedWarning = row.IsCurrent || row.IsApi ? string.Empty : await SharedTokenWarningAsync(row, name);
            var client = target == SwitchTarget.Codex ? await Task.Run(DetectCodexClient) : null;
            var choice = CodexSwitchChoice.CliOnly;
            if (client is { } detected)
            {
                choice = await _dialogs.ChooseCodexSwitchAsync(new CodexSwitchInput(
                    $"{row.Title}（{row.WorkspaceText}）", row.IsApi, detected, sharedWarning));
                if (choice == CodexSwitchChoice.Cancel) { StatusText = "已取消切换。"; return; }
            }
            else if (sharedWarning.Length > 0 && !await _dialogs.ConfirmAsync("账号正被其它程序使用", sharedWarning + "\n\n仍要切换到 " + name + " 吗？"))
            {
                StatusText = "已取消切换。";
                return;
            }

            if (choice == CodexSwitchChoice.Desktop && await Task.Run(desktop.IsDesktopRunning))
            {
                if (client != CodexClientState.DesktopRunning) { throw new InvalidOperationException("Codex 桌面版刚刚启动，已取消切换，请重试。"); }
                StatusText = "正在关闭 Codex 桌面版 …";
                await Task.Run(async () =>
                {
                    _services.Log.Info(await desktop.StopAsync().ConfigureAwait(false));
                    if (desktop.IsDesktopRunning()) { throw new InvalidOperationException("没能关闭 Codex 桌面版，已取消切换，请完全退出后重试。"); }
                });
                stoppedDesktop = true;
            }

            var result = await Task.Run(async () =>
            {
                if (target == SwitchTarget.Codex && row.IsApi)
                {
                    // Stage the current local definition (including a first use or a changed key) only after consent.
                    // Import merges just this provider and skips writes to unchanged config/state.
                    await _services.Share.ImportSelectedAsync(target, [row.Row.Provider], [], CancellationToken.None).ConfigureAwait(false);
                }
                return await _services.SwitchAsync(row.Row.CredentialId).ConfigureAwait(false);
            });
            if (target == SwitchTarget.Codex && result.Changed && (client is null || choice == CodexSwitchChoice.Desktop))
            {
                await Task.Run(() => RetagCodexThreads(row.IsApi ? CodexApiConfig.ProviderId : "openai"));
            }
            StatusText = result.Changed ? "已切换 " + name + " 账号：" + result.Label : row.Title + " 已经是 " + name + " 的当前账号。";
            if (choice == CodexSwitchChoice.Desktop && client is { } launch)
            {
                stoppedDesktop = false; // The launch is handled below now that the write succeeded.
                await FinishCodexSwitchAsync(launch, StatusText.TrimEnd('。'));
            }
            else if (client is not null && result.Changed)
            {
                StatusText = "已切换 Codex CLI（" + (client == CodexClientState.ServiceOnly ? "后台服务" : "桌面版") + "未改动）：" + row.Title;
            }
            else if (result.Changed && result.Note.Length > 0) { StatusText += " · " + result.Note; }
            if (result.ReauthRequired)
            {
                await _dialogs.ShowWarningAsync("需要重新登录", "该账号的访问令牌已过期：切号只把它写给 " + name + "，不会自动刷新登录。请先重新授权该账号。");
            }
        }
        catch (Exception ex)
        {
            if (stoppedDesktop)
            {
                try { _services.Log.Info(await Task.Run(() => desktop.StartAsync())); }
                catch (Exception startError) { _services.Log.Warn("重新打开 Codex 失败：" + _services.Secrets.Redact(startError.Message)); }
            }
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("切换失败", StatusText);
        }
        finally { IsBusy = false; }

        var status = StatusText;
        await ReloadAccountsAsync();
        if (StatusText.StartsWith("已读取", StringComparison.Ordinal)) { StatusText = status; }
    }

    private async Task<string> SharedTokenWarningAsync(AccountRowViewModel row, string targetName)
    {
        IReadOnlyList<SwitchTarget> others;
        try { others = await Task.Run(() => _services.GetOtherTargetUsersAsync(row.Row.CredentialId)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _services.Log.Warn("无法确认其它程序是否在用该账号：" + _services.Secrets.Redact(ex.Message));
            return string.Empty;
        }
        if (others.Count == 0) { return string.Empty; }
        var names = OtherNames(others);
        return $"{row.Title} 当前正被 {names} 使用。切换后 {targetName} 和 {names} 会共用同一个刷新令牌：其中一个刷新后，另一个的登录会失效（refresh_token_reused），需要重新登录。";
    }

    private CodexClientState? DetectCodexClient()
    {
        var desktop = _services.CodexDesktop;
        if (desktop.IsDesktopRunning()) { return CodexClientState.DesktopRunning; }
        var service = desktop.IsRunning();
        if (desktop.IsInstalled()) { return service ? CodexClientState.DesktopInstalledWithService : CodexClientState.DesktopInstalled; }
        if (service) { return CodexClientState.ServiceOnly; }
        var seen = desktop.Describe();
        if (seen.Length > 0) { _services.Log.Info("未检测到 Codex 桌面版或后台服务，看到的进程：" + seen); }
        return null;
    }

    private async Task FinishCodexSwitchAsync(CodexClientState client, string status)
    {
        var desktop = _services.CodexDesktop;
        StatusText = client == CodexClientState.ServiceOnly ? "正在重启 Codex 后台服务 …" : "正在打开 Codex 桌面版 …";
        try
        {
            var result = await Task.Run(async () =>
            {
                if (desktop.IsDesktopRunning()) { return "桌面版已被重新打开，若仍使用旧登录请手动重启"; }
                if (client != CodexClientState.ServiceOnly) { ShareCodexLocalProjects(); }
                // StopAsync leaves Linux's managed daemon running; RestartAsync refreshes it and opens an installed GUI.
                var restart = client == CodexClientState.ServiceOnly || (client != CodexClientState.DesktopInstalled && desktop.IsRunning());
                return await (restart ? desktop.RestartAsync() : desktop.StartAsync()).ConfigureAwait(false);
            });
            _services.Log.Info(result);
            StatusText = status + " · " + result;
        }
        catch (Exception ex) { StatusText = status + " · 无法打开 Codex：" + _services.Secrets.Redact(ex.Message); }
    }
}
