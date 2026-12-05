using AccountManager.App.Services;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace AccountManager.App.Views;

public partial class CodexSwitchDialog : Window
{
    public CodexSwitchDialog()
    {
        InitializeComponent();
        DialogWindowBounds.KeepOnScreen(this, minWidth: 300, minHeight: 0);
    }

    public static async Task<CodexSwitchChoice> ShowAsync(Window owner, CodexSwitchInput input)
    {
        var dialog = new CodexSwitchDialog();
        dialog.AccountText.Text = "切换到 " + input.Account;
        var serviceOnly = input.Client == CodexClientState.ServiceOnly;
        var running = input.Client == CodexClientState.DesktopRunning;
        dialog.DesktopLabel.Text = serviceOnly ? "切换并重启 Codex 后台服务" : running ? "切换并重启桌面版" : "切换并启动桌面版";
        var what = input.IsApi ? "新 API" : "新账号";
        dialog.DesktopHint.Text = serviceOnly ? $"写入{what}后重启后台服务"
            : running ? $"先关闭桌面版，写入{what}后重新打开" : $"写入{what}后打开 Codex 桌面版";
        var untouched = serviceOnly ? "不动后台服务" : "不动桌面版";
        dialog.CliHint.Text = (input.IsApi ? "只写入 Codex 的 API 配置，" : "只切换 CLI 登录（默认 ~/.codex/auth.json），") + untouched;
        var warning = input.Client switch
        {
            CodexClientState.DesktopRunning => "Codex 桌面版正在运行，重启会中断正在进行的对话或任务。",
            CodexClientState.ServiceOnly => "重启 Codex 后台服务会中断正在进行的任务。",
            CodexClientState.DesktopInstalledWithService => "打开桌面版时也会重启正在运行的 Codex 后台服务，并中断服务中的任务。",
            _ => string.Empty,
        };
        dialog.WarningText.Text = warning.Length == 0 || input.SharedWarning.Length == 0
            ? warning + input.SharedWarning : warning + "\n" + input.SharedWarning;
        dialog.WarningText.IsVisible = !string.IsNullOrEmpty(dialog.WarningText.Text);
        DialogWindowBounds.Fit(dialog, owner, minWidth: 300, minHeight: 0);
        return await dialog.ShowDialog<CodexSwitchChoice?>(owner) ?? CodexSwitchChoice.Cancel;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(CodexSwitchChoice.Cancel); }
        else { base.OnKeyDown(e); }
    }

    private void OnDesktop(object? sender, RoutedEventArgs e) => Close(CodexSwitchChoice.Desktop);
    private void OnCli(object? sender, RoutedEventArgs e) => Close(CodexSwitchChoice.CliOnly);
    private void OnCancel(object? sender, RoutedEventArgs e) => Close(CodexSwitchChoice.Cancel);
}
