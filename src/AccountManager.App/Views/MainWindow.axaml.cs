using System;
using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace AccountManager.App.Views;

public partial class MainWindow : Window
{
    // Designed minimum size; the same values as MinWidth/MinHeight in MainWindow.axaml. The live
    // minimum is lowered (together with a content zoom) when the work area cannot show it.
    internal const double DesignMinWidth = 860;
    internal const double DesignMinHeight = 480;

    private double _zoom = 1;
    private AccountColumns? _dragSource;
    private AccountColumns? _dropTarget;

    public MainWindow()
    {
        InitializeComponent();
        RowsScroller.AddHandler(DragDrop.DragOverEvent, OnRankDragOver);
        RowsScroller.AddHandler(DragDrop.DragLeaveEvent, (_, _) => MarkDropTarget(null));
        RowsScroller.AddHandler(DragDrop.DropEvent, OnRankDrop);
        ScalingChanged += (_, _) => FitToWorkArea(Width / _zoom, Height / _zoom);
        Title += " v" + AppUpdateInfo.DisplayVersion;

        // Show the build stamp in the window title so the running build can be
        // identified at a glance ("构建 yyyy-MM-dd HH:mm").
        var stamp = AppBuild.Stamp();
        if (!string.IsNullOrEmpty(stamp))
        {
            Title += "（" + stamp + "）";
        }
    }

    /// <summary>
    /// Fits the window to the monitor's work area. <paramref name="designWidth"/> and
    /// <paramref name="designHeight"/> are the unzoomed size to aim for.
    /// </summary>
    public void FitToWorkArea(double designWidth, double designHeight)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) { return; }
        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        if (area.Width <= 0 || area.Height <= 0 || scaling <= 0) { return; }

        var fitted = DialogWindowBounds.FitMainBounds(
            area.Width, area.Height, scaling, DesignMinWidth, DesignMinHeight, designWidth, designHeight);
        _zoom = fitted.Zoom;
        MinWidth = fitted.MinWidth;
        MinHeight = fitted.MinHeight;
        Width = fitted.Width;
        Height = fitted.Height;
        ZoomHost.LayoutTransform = fitted.Zoom < 1 ? new ScaleTransform(fitted.Zoom, fitted.Zoom) : null;
    }

    /// <summary>
    /// The switch-target boxes are exclusive and one is always ticked. When a click un-ticks the ticked box (or ticks
    /// another one) the view model decides; afterwards the boxes are set to what it says, so a refused un-tick shows the tick
    /// again even though the bound value never changed.
    /// </summary>
    private void OnTargetBoxChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => Avalonia.Threading.Dispatcher.UIThread.Post(SyncTargetBoxes);

    private void SyncTargetBoxes()
    {
        if (DataContext is not MainWindowViewModel vm) { return; }
        TargetCodexBox.SetCurrentValue(RadioButton.IsCheckedProperty, vm.SwitchTargetCodex);
        TargetOmpBox.SetCurrentValue(RadioButton.IsCheckedProperty, vm.SwitchTargetOmp);
        TargetOpenCodeBox.SetCurrentValue(RadioButton.IsCheckedProperty, vm.SwitchTargetOpenCode);
        TargetPiBox.SetCurrentValue(RadioButton.IsCheckedProperty, vm.SwitchTargetPi);
        TargetHermesBox.SetCurrentValue(RadioButton.IsCheckedProperty, vm.SwitchTargetHermes);
    }

    private void OnCollapseLog(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) { vm.LogExpanded = false; }
    }

    private async void OnOmpImageGenerationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: MainWindowViewModel vm } box)
            await vm.SetOmpImageGenerationAsync(box.IsChecked == true);
    }

    private async void OnOmpContextSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: MainWindowViewModel vm, SelectedItem: OmpContextChoice choice })
            await vm.SetOmpContextAsync(choice);
    }

    private async void OnRankPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control handle
            || handle.DataContext is not (AccountRowViewModel { CanDragPoolRank: true } or HermesRouteRowViewModel { CanDrag: true })
            || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed
            || handle.FindAncestorOfType<AccountColumns>() is not { } source
            || DataContext is not MainWindowViewModel { IsBusy: false }) { return; }

        _dragSource = source;
        source.Classes.Add("dragging");
        e.Handled = true;
        try
        {
            // Never put an account identifier or credential on the native drag clipboard.
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("调整顺序"));
            await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move);
        }
        finally
        {
            source.Classes.Remove("dragging");
            _dragSource = null;
            MarkDropTarget(null);
        }
    }

    private AccountColumns? RankDestination(DragEventArgs e)
    {
        if (_dragSource is null || DataContext is not MainWindowViewModel { IsBusy: false } vm) { return null; }
        var row = (e.Source as Visual)?.FindAncestorOfType<AccountColumns>(includeSelf: true);
        if (row is null || row == _dragSource) { return null; }
        return (_dragSource.DataContext, row.DataContext) switch
        {
            (AccountRowViewModel source, AccountRowViewModel destination) when vm.CanMovePoolBefore(source, destination) => row,
            (HermesRouteRowViewModel { CanDrag: true }, HermesRouteRowViewModel { CanDrag: true }) => row,
            _ => null,
        };
    }

    private void MarkDropTarget(AccountColumns? row)
    {
        if (ReferenceEquals(_dropTarget, row)) { return; }
        _dropTarget?.Classes.Remove("dropAbove");
        _dropTarget = row;
        row?.Classes.Add("dropAbove");
    }

    private void OnRankDragOver(object? sender, DragEventArgs e)
    {
        MarkDropTarget(RankDestination(e));
        e.DragEffects = _dropTarget is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnRankDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && RankDestination(e) is { } row)
        {
            switch (_dragSource?.DataContext, row.DataContext)
            {
                case (AccountRowViewModel source, AccountRowViewModel destination):
                    vm.MovePoolBefore(source, destination);
                    break;
                case (HermesRouteRowViewModel source, HermesRouteRowViewModel destination):
                    vm.MoveHermesRouteBefore(source, destination);
                    break;
            }
            e.Handled = true;
        }
        MarkDropTarget(null);
    }

    private void OnEditRule(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AccountRowViewModel row } button
            || DataContext is not MainWindowViewModel { IsBusy: false } vm) { return; }

        var reserve = RuleInput(row.PoolReserveText, vm.DefaultReserveText);
        var reclaim = RuleInput(row.PoolReclaimText, "不切回");
        var error = new TextBlock { Classes = { "error" }, FontSize = 12 };
        var confirm = new Button { Content = "确定", Classes = { "primary" } };
        var cancel = new Button { Content = "取消", Classes = { "mini" } };
        var editor = new Flyout
        {
            Content = new StackPanel
            {
                Width = 270, Spacing = 6, Children =
                {
                    new TextBlock { Text = row.Title + " · " + row.WorkspaceText, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeight.SemiBold },
                    Field("保留：剩余低于", reserve, "% 就换走"),
                    Hint($"空着用默认值 {vm.DefaultReserveText}%。没有别的号在保留线以上时不会换走。"),
                    Field("回切：恢复到", reclaim, "% 就切回"),
                    Hint("只对排在它后面的号生效。空着时，只有新会话优先用这个号。"),
                    error,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6, Children = { cancel, confirm } },
                },
            },
        };
        cancel.Click += (_, _) => editor.Hide();
        confirm.Click += (_, _) =>
        {
            var message = row.TrySetPoolRule(reserve.Text ?? "", reclaim.Text ?? "");
            if (message.Length == 0) { editor.Hide(); }
            else { error.Text = message; }
        };
        editor.ShowAt(button);
    }

    private static TextBox RuleInput(string value, string watermark) => new()
    {
        Text = value, Watermark = watermark, Width = 58, MinHeight = 25, Padding = new Thickness(4, 2),
        HorizontalContentAlignment = HorizontalAlignment.Center,
    };

    private static TextBlock Hint(string text) => new() { Text = text, Classes = { "detail" }, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Field(string label, TextBox input, string suffix) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children =
        {
            new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center },
            input, new TextBlock { Text = suffix, VerticalAlignment = VerticalAlignment.Center },
        },
    };

    /// <summary>Set by the composition root so the window can persist its size on close.</summary>
    public AppServices? Services { get; set; }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) { vm.StopBackgroundMonitoring(); }
        if (Services is not null)
        {
            Services.Settings.WindowWidth = Width / _zoom;
            Services.Settings.WindowHeight = Height / _zoom;
            new SettingsStore().Save(Services.Settings);
        }

        base.OnClosed(e);
    }
}

/// <summary>The header and every row share the same column constraints as the window grows.</summary>
public sealed class AccountColumns : Grid
{
    public AccountColumns()
    {
        ColumnDefinitions = new ColumnDefinitions("30,1.7*,150,*,*,Auto");
        ColumnDefinitions[1].MinWidth = 140;
        ColumnDefinitions[1].MaxWidth = 240;
        ColumnDefinitions[3].MinWidth = 88;
        ColumnDefinitions[4].MinWidth = 108;
        Margin = new Thickness(0, 0, 6, 0);
    }
}
