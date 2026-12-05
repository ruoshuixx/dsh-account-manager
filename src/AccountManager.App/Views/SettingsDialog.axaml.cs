using AccountManager.App.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AccountManager.App.Views;

/// <summary>Appearance, client paths, quota refresh, WebDAV sync and updates.</summary>
public partial class SettingsDialog : Window
{
    private AppearancePreference _appearance;
    private Action<AppearancePreference>? _previewAppearance;

    public SettingsDialog()
    {
        InitializeComponent();
        VersionText.Text = "当前版本 v" + AppUpdateInfo.DisplayVersion;
        ScalingChanged += (_, _) => DialogWindowBounds.Fit(this);
        PositionChanged += (_, _) => DialogWindowBounds.Fit(this);
    }

    public SettingsResult? Result { get; private set; }

    public static async Task<SettingsResult?> ShowAsync(Window owner, SettingsInput input)
    {
        var dialog = new SettingsDialog();
        foreach (var child in dialog.AppearanceChoices.Children)
        {
            if (child is RadioButton { Tag: AppearancePreference choice } radio && choice == input.Appearance)
                radio.IsChecked = true;
        }
        dialog.IntervalBox.Value = input.AutoRefreshMinutes;
        dialog.CheckUpdatesButton.Command = input.CheckUpdatesCommand;
        dialog.CodexHomeBox.Text = input.CodexHome;
        dialog.OpenCodeCliBox.Text = input.OpenCodeCliPath;
        dialog.HermesHomeBox.Text = input.HermesHome;
        dialog.WebDavUrlBox.Text = input.WebDavUrl;
        dialog.WebDavUserBox.Text = input.WebDavUsername;
        dialog.WebDavPassBox.Watermark = input.WebDavPasswordStored ? "应用密码（已保存，留空保持不变）" : "应用密码";
        DialogWindowBounds.Fit(dialog, owner, center: true);
        var app = Application.Current!;
        var previous = app.RequestedThemeVariant;
        dialog._previewAppearance = App.ApplyAppearance;
        try
        {
            await dialog.ShowDialog(owner);
            return dialog.Result;
        }
        finally
        {
            // Only the caller commits an accepted result (it can still reject a path change).
            // Restore the request, not the resolved color, so a system change isn't lost.
            dialog._previewAppearance = null;
            app.RequestedThemeVariant = previous;
        }
    }

    private void OnAppearanceChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: AppearancePreference choice }) { return; }
        _appearance = choice;
        _previewAppearance?.Invoke(choice);
    }

    private void OnHelp(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control) { ToolTip.SetIsOpen(control, !ToolTip.GetIsOpen(control)); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { OnCancel(this, new RoutedEventArgs()); e.Handled = true; }
        base.OnKeyDown(e);
    }

    private async void OnBrowseHermes(object? sender, RoutedEventArgs e)
    {
        var storage = GetTopLevel(this)?.StorageProvider;
        if (storage is null) { return; }
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Hermes 主目录或档案目录",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path)) { HermesHomeBox.Text = path; }
    }

    private async void OnBrowseCodex(object? sender, RoutedEventArgs e)
    {
        var storage = GetTopLevel(this)?.StorageProvider;
        if (storage is null) { return; }
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Codex 主目录（含 auth.json）",
            AllowMultiple = false,
        });
        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path)) { CodexHomeBox.Text = path; }
    }

    private async void OnBrowseOpenCode(object? sender, RoutedEventArgs e)
    {
        var storage = GetTopLevel(this)?.StorageProvider;
        if (storage is null) { return; }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 OpenCode 命令行可执行文件（opencode 或 opencode-cli）",
            AllowMultiple = false,
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path)) { OpenCodeCliBox.Text = path; }
    }

    private void OnSave(object? sender, RoutedEventArgs e) => CloseWith(SettingsAction.None);

    private void OnUpload(object? sender, RoutedEventArgs e) => CloseWith(SettingsAction.Upload);

    private void OnDownload(object? sender, RoutedEventArgs e) => CloseWith(SettingsAction.Download);

    private void CloseWith(SettingsAction action)
    {
        Result = new SettingsResult
        {
            Appearance = _appearance,
            AutoRefreshMinutes = (int)Math.Max(1, IntervalBox.Value ?? 5),
            CodexHome = CodexHomeBox.Text?.Trim() ?? string.Empty,
            OpenCodeCliPath = OpenCodeCliBox.Text?.Trim() ?? string.Empty,
            HermesHome = HermesHomeBox.Text?.Trim() ?? string.Empty,
            WebDavUrl = WebDavUrlBox.Text?.Trim() ?? string.Empty,
            WebDavUsername = WebDavUserBox.Text?.Trim() ?? string.Empty,
            WebDavPassword = string.IsNullOrEmpty(WebDavPassBox.Text) ? null : WebDavPassBox.Text,
            Action = action,
        };
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }
}
