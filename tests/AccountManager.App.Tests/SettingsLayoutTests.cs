using AccountManager.App.Services;
using AccountManager.App.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Xunit;

namespace AccountManager.App.Tests;

public class SettingsLayoutTests
{
    [AvaloniaFact]
    public void MainWindowHasNoSystemProxySwitchOrProxyStatus()
    {
        var window = new MainWindow { Width = 1000, Height = 560 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.Null(window.FindControl<ToggleButton>("ProxySwitch"));
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToList();
            Assert.DoesNotContain(texts, text => text.Contains("系统代理"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString() == "重新应用");
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void SettingsCanBeResizedInsteadOfGrowingOffScreen()
    {
        var dialog = new SettingsDialog();
        Assert.True(dialog.CanResize);
        Assert.Equal(SizeToContent.Manual, dialog.SizeToContent);
        Assert.Equal(SystemDecorations.Full, dialog.SystemDecorations);
    }

    [AvaloniaTheory]
    [InlineData(480, 320)]
    [InlineData(560, 380)]
    public void SmallSettingsWindowKeepsSaveAndCancelVisibleWhileContentScrolls(double width, double height)
    {
        var dialog = new SettingsDialog { Width = width, Height = height, SizeToContent = SizeToContent.Manual };
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var scroll = Assert.Single(dialog.GetVisualDescendants().OfType<ScrollViewer>(), s => s.Content is StackPanel);
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
            foreach (var text in new[] { "保存", "取消" })
            {
                var button = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == text);
                Assert.DoesNotContain(scroll, button.GetVisualAncestors());
                var position = button.TranslatePoint(default, dialog);
                Assert.NotNull(position);
                Assert.InRange(position!.Value.Y, 0, dialog.ClientSize.Height - button.Bounds.Height);
            }
            scroll.Offset = new Vector(0, double.MaxValue);
            dialog.UpdateLayout();
            Assert.True(scroll.Offset.Y > 0);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void RefreshSyncLocationsAndUpdatesAreInOneScrollableForm()
    {
        var dialog = new SettingsDialog();
        var panel = (StackPanel)dialog.GetLogicalDescendants().OfType<ScrollViewer>().Single().Content!;
        var headings = panel.Children.Select(child => child switch
        {
            StackPanel heading => heading.Children.OfType<TextBlock>().FirstOrDefault()?.Text,
            TextBlock text when !text.Classes.Contains("subtitle") => text.Text,
            _ => null,
        }).OfType<string>().ToHashSet();
        Assert.Subset(headings, new HashSet<string> { "外观", "自动刷新（分钟）", "WebDAV 同步", "程序位置（留空自动检测）", "Codex 主目录", "OpenCode 命令", "Hermes 主目录", "更新" });
        Assert.DoesNotContain(dialog.GetLogicalDescendants().OfType<CheckBox>(), box => box.Content?.ToString() == "自动切换账号");
        Assert.Contains(AppUpdateInfo.DisplayVersion, dialog.FindControl<TextBlock>("VersionText")!.Text);
        Assert.Equal("检查更新", dialog.FindControl<Button>("CheckUpdatesButton")!.Content);
    }

    [AvaloniaFact]
    public async Task EscapeDiscardsLiveAppearanceAndUnsavedFields()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var app = Application.Current!;
            var previous = app.RequestedThemeVariant;
            var pending = SettingsDialog.ShowAsync(owner, new SettingsInput());
            var dialog = Assert.Single(owner.OwnedWindows.OfType<SettingsDialog>());
            var dark = owner.ActualThemeVariant != ThemeVariant.Dark;
            var option = dialog.GetLogicalDescendants().OfType<RadioButton>()
                .Single(r => Equals(r.Content, dark ? "深色" : "浅色"));
            option.IsChecked = true;
            Assert.Equal(dark ? ThemeVariant.Dark : ThemeVariant.Light, owner.ActualThemeVariant);
            dialog.FindControl<TextBox>("CodexHomeBox")!.Text = "unsaved-path";
            dialog.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.Null(await pending);
            Assert.Equal(previous, app.RequestedThemeVariant);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public void DetailedHelpIsAvailableAsTooltipInsteadOfFillingTheForm()
    {
        var dialog = new SettingsDialog();
        dialog.Show();
        try
        {
            var visibleText = dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty);
            Assert.DoesNotContain(visibleText, text => text.StartsWith("提示：桌面版"));
            Assert.DoesNotContain(visibleText, text => text.Contains("坚果云等需"));
            Assert.NotNull(ToolTip.GetTip(dialog.FindControl<TextBox>("CodexHomeBox")!));
            Assert.Null(dialog.FindControl<TextBox>("ProxyUrlBox"));
            Assert.Null(dialog.FindControl<TextBox>("DesktopPathBox"));
            Assert.NotNull(ToolTip.GetTip(dialog.FindControl<TextBox>("WebDavPassBox")!));
        }
        finally { dialog.Close(); }
    }

    private static void Click(Window dialog, string content)
        => dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == content)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
