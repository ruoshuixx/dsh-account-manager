using AccountManager.App.Services;
using AccountManager.App.ViewModels;
using AccountManager.App.Views;
using AccountManager.Core.Accounts;
using AccountManager.Core.Actions;
using AccountManager.Core.Hermes;
using AccountManager.Core.Logging;
using AccountManager.Core.Models;
using AccountManager.Core.Pi;
using AccountManager.Core.Quota;
using AccountManager.Core.Security;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AccountManager.App.Tests;

/// <summary>
/// The compact layout must never draw text over other text or cut it off: the main window at its design minimum
/// (also the way it is zoomed on a small, high-scale laptop screen) and every dialog inside a small work area.
/// Data is synthetic and never touches a real dsh home or vault.
/// </summary>
public sealed class CompactLayoutTests : IDisposable
{
    private const string LongEmail = "firstname.lastname.with.a.very.long.mailbox.address@example-company-domain.test";
    private const string LongTeamEmail = "team.member.number.two+workspace@big-enterprise-with-a-long-name.example.test";
    private const string LongProvider = "火山引擎 Coding Plan（企业版超长供应商名称用于测试布局，还要更长一些）";
    private const string LongGateway = "Another Gateway With A Very Long Display Name For Layout Testing";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dshL-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private AppServices Services()
        => new(new AppSettings(), Path.Combine(_root, "app"),
            new AppLog(new SecretRegistry(), Path.Combine(_root, "logs")), Path.Combine(_root, "backups"));

    [AvaloniaFact]
    public void AddMenuOffersLoginApiAndBothImportSources()
    {
        var (window, _) = OpenMain(MainWindow.DesignMinWidth, MainWindow.DesignMinHeight, 1);
        try {
            var button = window.FindControl<Button>("AddMenuButton")!;
            var flyout = (MenuFlyout)button.Flyout!;
            flyout.ShowAt(button); Dispatcher.UIThread.RunJobs();
            var items = flyout.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(new[] { "登录订阅账号", "添加 API 供应商", "从文件导入…", "从 WebDAV 下载" }, items.Select(x => x.Header));
            Assert.All(items, item => Assert.NotNull(item.Command));
            flyout.Hide();
        } finally {window.Close();}
    }

    [AvaloniaFact]
    public void HeaderSelectionShowsBatchActionsAndUpdatesRefreshScope()
    {
        var (window, vm) = OpenMain(MainWindow.DesignMinWidth, MainWindow.DesignMinHeight, 1);
        try
        {
            var button = window.FindControl<Button>("ExportButton")!;
            Assert.False(button.IsEffectivelyVisible);
            var all = window.GetVisualDescendants().OfType<CheckBox>().Single(c => AutomationProperties.GetName(c) == "全选");
            all.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.All(vm.Accounts, row => Assert.True(row.IsQuotaSelected));
            Assert.True(button.IsEffectivelyVisible);
            Assert.Same(vm.ExportCommand, button.Command);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, $"⟳ 刷新 {vm.Accounts.Count} 个"));
            all.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "⟳ 刷新全部"));
        }
        finally
        {
            window.Close();
        }
    }

    // ---- synthetic rows -------------------------------------------------------------------

    private static QuotaCellViewModel Bar(double remaining, string reset)
        => new() { HasBar = true, Percent = remaining, Text = Math.Round(remaining) + "%", Level = QuotaCellViewModel.LevelForRemaining(remaining), Tooltip = "t", ResetText = reset };

    private static AccountRowViewModel Codex(MainWindowViewModel vm, string id, string email, string plan, double fiveHour, double week, bool active = false)
        => new(new AccountRow
        {
            Key = id, CredentialId = id, Kind = AccountKind.Codex, Label = email, Identity = email, Email = email, Plan = plan,
            AccountId = "acct-" + id, Active = active, TargetCurrent = active, Status = "就绪", StatusCode = "Ready", SubscriptionExpires = DateTimeOffset.UtcNow.AddDays(28),
        }, vm)
        {
            Quota5h = Bar(fiveHour, "1h8m · 18:57"),
            QuotaWk = Bar(week, "3d4h · 10-23 09:30"),
            ResetCreditsText = "×2", HasResetCredits = true,
        };

    private static AccountRowViewModel ApiRow(MainWindowViewModel vm, string id, string name)
        => new(new AccountRow
        {
            Key = id, Kind = AccountKind.Api, Label = name, Provider = "cockpit-" + id, Plan = "API Key", Status = "仅配置", StatusCode = "ConfiguredOnly",
            BaseUrl = "https://gw.example.test/v1", Models = ["a", "b"], ModelIds = ["a", "b"], CredentialId = id,
        }, vm);

    private static void Fill(MainWindowViewModel vm)
    {
        vm.Accounts.Add(Codex(vm, "c1", LongEmail, "plus", 86, 62, active: true));
        vm.Accounts.Add(Codex(vm, "c2", LongTeamEmail, "team", 34, 12));
        vm.Accounts.Add(Codex(vm, "c3", "pro@example.test", "pro", 8, 41));
        vm.Accounts.Add(Codex(vm, "c4", "free.user@example.test", "free", 100, 100));
        vm.Accounts.Add(Codex(vm, "c5", "another.quite.long.address.for.layout.testing@subdomain.example.test", "enterprise-business", 55, 3));
        vm.Accounts.Add(ApiRow(vm, "a1", LongProvider));
        vm.Accounts.Add(ApiRow(vm, "a2", LongGateway));
        vm.Accounts.Add(ApiRow(vm, "a3", "短名"));
        vm.StatusText = "额度查询完成：5/5 成功。";
        vm.ProviderWarning = "有 2 个供应商缺少可用的 Key，已在列表中标出，请检查后再使用。";
    }

    private (MainWindow Window, MainWindowViewModel Vm) OpenMain(double width, double height, double zoom)
    {
        var vm = new MainWindowViewModel(Services(), new NoDialogs(), startBackgroundWork: false, settingsStore: new SettingsStore(Path.Combine(_root, "settings.json")));
        Fill(vm);
        var window = new MainWindow { Width = width, Height = height, MinWidth = 100, MinHeight = 100 };
        window.FindControl<LayoutTransformControl>("ZoomHost")!.LayoutTransform = zoom < 1 ? new ScaleTransform(zoom, zoom) : null;
        window.DataContext = vm;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        return (window, vm);
    }

    [AvaloniaFact]
    public void BothThemesSupplyTheCompletePaletteAndExpectedSurfaceColors()
    {
        var resources = Application.Current!.Resources;
        var dark = Assert.IsAssignableFrom<IResourceDictionary>(resources.ThemeDictionaries[ThemeVariant.Dark]);
        var light = Assert.IsAssignableFrom<IResourceDictionary>(resources.ThemeDictionaries[ThemeVariant.Light]);
        Assert.Equal(dark.Keys.Cast<string>().Order(), light.Keys.Cast<string>().Order());
        foreach (var (key, darkHex, lightHex) in new[]
        {
            ("AppBackgroundBrush", "#0E1116", "#F4F6FA"),
            ("SidebarBrush", "#0B0E13", "#E9EDF4"),
            ("TargetTileBorderBrush", "#2A3040", "#D5DBE6"),
            ("ScrollBarPanningThumbBackground", "#3A4256", "#C3CAD7"),
        })
        {
            Assert.True(resources.TryGetResource(key, ThemeVariant.Dark, out var darkBrush));
            Assert.Equal(Color.Parse(darkHex), Assert.IsAssignableFrom<ISolidColorBrush>(darkBrush).Color);
            Assert.True(resources.TryGetResource(key, ThemeVariant.Light, out var lightBrush));
            Assert.Equal(Color.Parse(lightHex), Assert.IsAssignableFrom<ISolidColorBrush>(lightBrush).Color);
        }
    }

    [AvaloniaFact]
    public void SwitchingTheOpenWindowThemeRecolorsExistingRowsAndTargetLogos()
    {
        var (window, vm) = OpenMain(860, 480, 1);
        try
        {
            var row = vm.Accounts.Single(r => r.Key == "c2");
            var visuals = window.GetVisualDescendants();
            var plan = visuals.OfType<TextBlock>().Single(t => t.DataContext == row && t.Text == row.PlanText && t.Parent is Border);
            var quota = visuals.OfType<AccountManager.App.Controls.QuotaBar>().Single(b => b.DataContext == row.Quota5h);
            var codex = (Image)window.FindControl<RadioButton>("TargetCodexBox")!.Content!;
            var omp = (Image)window.FindControl<RadioButton>("TargetOmpBox")!.Content!;
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.RequestedThemeVariant = variant;
                Dispatcher.UIThread.RunJobs();
                object Resource(string key)
                {
                    Assert.True(Application.Current!.Resources.TryGetResource(key, variant, out var value), key);
                    Assert.NotNull(value);
                    return value;
                }
                Assert.Equal(((ISolidColorBrush)Resource($"Team{row.PlanTone}Brush")).Color, ((ISolidColorBrush)plan.Foreground!).Color);
                Assert.Equal(Color.Parse(variant == ThemeVariant.Dark ? "#E0902B" : "#C07A10"), ((ISolidColorBrush)quota.Fill!).Color);
                Assert.Same(Resource("CodexLogo"), codex.Source);
                Assert.Same(Resource("OmpLogo"), omp.Source);
            }
        }
        finally { window.Close(); }
    }

    // ---- main window -------------------------------------------------------------------------

    [AvaloniaFact]
    public void MainWindowAtItsDesignMinimumHasNoOverlappingOrCutOffText()
    {
        var (window, _) = OpenMain(MainWindow.DesignMinWidth, MainWindow.DesignMinHeight, 1.0);
        try { LayoutProbe.AssertClean(window); }
        finally { window.Close(); }
    }

    public static IEnumerable<object[]> TargetThemes =>
        from target in new[] { SwitchTarget.Codex, SwitchTarget.OpenCode, SwitchTarget.Pi, SwitchTarget.Omp, SwitchTarget.Hermes }
        from dark in new[] { false, true }
        select new object[] { target, dark };

    [AvaloniaTheory]
    [MemberData(nameof(TargetThemes))]
    public void FullToolbarAndAccountRowsAt860By480NeedNoHorizontalScrolling(SwitchTarget target, bool dark)
    {
        var (window, vm) = OpenMain(860, 480, 1);
        try
        {
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            vm.SelectSwitchTargetForTest(target);
            if (target == SwitchTarget.Omp)
            {
                vm.AcceptPoolRead(new PoolSnapshot(target, Path.Combine(_root, "pool"), null, 1,
                    new HashSet<PoolId> { new(LongEmail, "acct-c1") }, new HashSet<string> { "cockpit-a1" },
                    new OmpRotation([new(LongEmail, "acct-c1", 100, 15, 100)], 10, "auto"),
                    new OmpExtras(false, false, -1)));
                vm.ReservePolicyIndex = 2;
            }
            else if (target == SwitchTarget.Hermes)
            {
                const string codex = "openai-codex";
                var order = new HermesCredentialPool(codex, [new("h2", LongTeamEmail), new("h1", LongEmail)], true, "");
                var pool = new HermesCodexPool(order, [new("h2", "c2", true), new("h1", "c1", true)], true, null);
                var routes = new HermesRoutingConfig(new(codex, "gpt-5.5"),
                    [new("openrouter", "example/model", 0), new("custom:dsh-cockpit-a1", "a", 1)],
                    new Dictionary<string, string> { [codex] = "fill_first" },
                    [new(codex, "Codex 订阅池", ["gpt-5.5", "gpt-5.4"]),
                        new("openrouter", "OpenRouter", ["example/model", "example/other"]),
                        new("external", "External Gateway", []) { UsedByModels = ["alias/model"] }]);
                vm.AcceptPoolRead(new PoolSnapshot(target, Path.Combine(_root, "pool"), null, 2,
                    new HashSet<PoolId> { new("", "c2"), new("", "c1") }, new HashSet<string>(), null, null)
                    { Hermes = new HermesPoolSnapshot(pool, routes) });
            }
            vm.SelectAllVisibleChecked = true;
            vm.LogExpanded = true;
            vm.LogLines.Add(new string('x', 250));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            if (target == SwitchTarget.Omp)
            {
                var labels = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text);
                Assert.DoesNotContain("默认保留", labels);
                Assert.Contains("全进保留区", labels);
            }
            var scroller = window.FindControl<ScrollViewer>("RowsScroller")!;
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
            Assert.True(scroller.Extent.Width <= scroller.Viewport.Width + 0.5);
            void ClickPoolToggle(Button button, double x)
            {
                var point = button.TranslatePoint(new Point(x, button.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(scroller.Extent.Width <= scroller.Viewport.Width + 0.5);
                LayoutProbe.AssertClean(window);
            }

            List<AccountColumns> GetRows() => scroller.GetVisualDescendants().OfType<AccountColumns>().ToList();
            static IEnumerable<T> Visible<T>(AccountColumns row) where T : Control =>
                row.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);

            if (target == SwitchTarget.Omp)
            {
                var rows = GetRows();
                var header = rows[0];
                Assert.IsType<SubscriptionPoolRowViewModel>(header.DataContext);
                var toggle = Assert.Single(Visible<Button>(header));
                Assert.Equal(new[] { "▾", "Codex 订阅池", "1 个号在池 · openai-codex" }, Visible<TextBlock>(header).Select(t => t.Text));
                Assert.Empty(Visible<CheckBox>(header));
                Assert.All(rows.Skip(1), r =>
                {
                    var account = Assert.IsType<AccountRowViewModel>(r.DataContext);
                    var name = Assert.Single(Visible<Grid>(r), g => g.Classes.Contains("accountName"));
                    Assert.Equal(account.IsCodex ? 26 : 0, name.Margin.Left);
                });
                var join = Assert.Single(Visible<Button>(rows[2]), b => b.Classes.Contains("joinRoute"));
                Assert.Equal("加入", join.Content);
                Assert.Equal(0.5, join.Opacity);
                var expanded = rows.Select(r => r.DataContext).ToArray();
                ClickPoolToggle(toggle, toggle.Bounds.Width - 12); // The far edge of the title row, not the arrow.
                Assert.Equal("展开订阅账号", ToolTip.GetTip(toggle));
                Assert.Contains(Visible<TextBlock>(header), t => t.Text == "▸");
                Assert.Equal(new[] { "a1", "a2", "a3" }, GetRows().Skip(1).Select(r => Assert.IsType<AccountRowViewModel>(r.DataContext).Key));
                ClickPoolToggle(toggle, toggle.Bounds.Width - 12);
                Assert.Equal(expanded, GetRows().Select(r => r.DataContext));
            }
            else
            {
                Assert.DoesNotContain(GetRows(), r => r.DataContext is SubscriptionPoolRowViewModel);
            }
            var add = window.FindControl<Button>("AddMenuButton")!;
            var export = window.FindControl<Button>("ExportButton")!;
            Assert.True(export.IsEffectivelyVisible);
            var addRect = LayoutProbe.ToWindow(add, window, new Rect(add.Bounds.Size));
            var exportRect = LayoutProbe.ToWindow(export, window, new Rect(export.Bounds.Size));
            Assert.InRange(exportRect.Center.Y, addRect.Top, addRect.Bottom);
            Assert.True(addRect.Right <= 860);
            var ompSettings = window.FindControl<Button>("OmpSettingsButton")!;
            Assert.Equal(target == SwitchTarget.Omp, ompSettings.IsEffectivelyVisible);
            if (target == SwitchTarget.Omp)
            {
                Assert.True(ompSettings.IsEffectivelyEnabled);
                var write = window.FindControl<Button>("WritePoolButton")!;
                Assert.True(LayoutProbe.ToWindow(write, window, new Rect(write.Bounds.Size)).Right
                            <= addRect.Left);
            }

            var area = LayoutProbe.ToWindow(scroller, window, new Rect(scroller.Bounds.Size));
            var menus = scroller.GetVisualDescendants().OfType<Button>().Where(b => AutomationProperties.GetName(b) == "更多操作").ToList();
            Assert.All(menus.Where(m => m.IsEffectivelyVisible),
                more => Assert.True(LayoutProbe.ToWindow(more, window, new Rect(more.Bounds.Size)).Right <= area.Right + 0.5));
            var accountMenus = menus.Where(b => b.DataContext is AccountRowViewModel).ToList();
            Assert.Equal(vm.Accounts.Count(r => target != SwitchTarget.Hermes || r.IsCodex), accountMenus.Count);
            foreach (var more in accountMenus)
            {
                var actions = more.GetVisualParent<StackPanel>()!.Children.OfType<Button>().Where(b => b.IsVisible).ToList();
                var row = Assert.IsType<AccountRowViewModel>(more.DataContext);
                if (row.IsApi) { Assert.Same(row.WriteApiCommand, actions[0].Command); }
                else { Assert.Same(row.RefreshCommand, actions[0].Command); }
            }
            if (target == SwitchTarget.Hermes)
            {
                const string collapseTip = "收起订阅账号";
                static Button AddButton(AccountColumns row) => Assert.Single(Visible<Button>(row), b => b.Classes.Contains("joinRoute"));
                static ComboBox ModelBox(AccountColumns row) => Assert.Single(Visible<ComboBox>(row), c => AutomationProperties.GetName(c) == "模型");
                static HermesModelChoice ModelChoice(AccountColumns row) => Assert.IsType<HermesModelChoice>(ModelBox(row).SelectedItem);

                var rows = GetRows();
                Assert.Equal("尝试顺序", Assert.Single(Visible<TextBlock>(rows[0])).Text);
                Assert.IsType<HermesSectionRowViewModel>(rows[0].DataContext);
                var primary = rows[1];
                Assert.True(Assert.IsType<HermesRouteRowViewModel>(primary.DataContext) is { IsPool: true, IsActive: true, IsPrimary: true });
                Assert.Equal("gpt-5.5", ModelChoice(primary).Model);
                Assert.DoesNotContain(Visible<Button>(primary), b => Equals(ToolTip.GetTip(b), collapseTip));
                Assert.DoesNotContain(Visible<ComboBox>(primary), c => AutomationProperties.GetName(c) == "策略");
                var backup = rows[2];
                Assert.True(Assert.IsType<HermesRouteRowViewModel>(backup.DataContext) is { IsActive: true, Title: "OpenRouter" });
                Assert.Equal("example/model", ModelChoice(backup).Model);
                var activeApi = rows[3];
                Assert.True(Assert.IsType<HermesRouteRowViewModel>(activeApi.DataContext) is { IsActive: true, IsApi: true });
                Assert.Empty(Visible<CheckBox>(activeApi));
                Assert.DoesNotContain(Visible<Button>(activeApi), b => AutomationProperties.GetName(b) == "配置 API");

                Assert.Equal("可选供应商", Assert.Single(Visible<TextBlock>(rows[4])).Text);
                Assert.IsType<HermesSectionRowViewModel>(rows[4].DataContext);
                var poolHeader = rows[5];
                Assert.True(Assert.IsType<HermesRouteRowViewModel>(poolHeader.DataContext) is { IsPool: true, IsActive: false });
                Assert.Contains(Visible<TextBlock>(poolHeader), t => t.Text == "gpt-5.5");
                var strategy = Assert.Single(Visible<ComboBox>(poolHeader), c => AutomationProperties.GetName(c) == "策略");
                Assert.NotNull(strategy.SelectedItem);
                Assert.Contains("只有按优先顺序时才能调整账号顺序", Assert.IsType<string>(ToolTip.GetTip(strategy)));
                Assert.DoesNotContain(Visible<ComboBox>(poolHeader), c => AutomationProperties.GetName(c) == "模型");
                Assert.Equal("已设为主力", AddButton(poolHeader).Content);
                Assert.False(AddButton(poolHeader).IsEffectivelyEnabled);
                Assert.Equal(new[] { "c2", "c1", "c3", "c4", "c5" },
                    rows.Skip(6).Take(5).Select(r => Assert.IsType<AccountRowViewModel>(r.DataContext).Key));

                Assert.Empty(Visible<CheckBox>(poolHeader));
                var disclosure = Assert.Single(Visible<Button>(poolHeader), b => Equals(ToolTip.GetTip(b), collapseTip));
                ClickPoolToggle(disclosure, disclosure.Bounds.Width / 2);
                Assert.Equal("▸", disclosure.Content);
                Assert.True(strategy.IsEffectivelyEnabled);
                Assert.Equal("已设为主力", AddButton(poolHeader).Content);
                Assert.DoesNotContain(GetRows(), r => r.DataContext is AccountRowViewModel { IsCodex: true });
                Assert.Contains(GetRows(), r => r.DataContext is HermesRouteRowViewModel { IsApi: true, IsActive: false });
                ClickPoolToggle(disclosure, disclosure.Bounds.Width / 2);
                Assert.Equal("▾", disclosure.Content);
                rows = GetRows();

                var localApi = rows[11];
                Assert.True(Assert.IsType<HermesRouteRowViewModel>(localApi.DataContext) is { IsActive: false, IsApi: true, Api.Key: "a1" });
                Assert.Single(Visible<CheckBox>(localApi));
                Assert.Single(Visible<Button>(localApi), b => AutomationProperties.GetName(b) == "配置 API");
                var picker = ModelBox(localApi);
                Assert.Equal("b", ModelChoice(localApi).Model);
                var occupied = Assert.Single(picker.Items.OfType<HermesModelChoice>(), c => c.Model == "a");
                Assert.False(occupied.IsSelectable);
                Assert.Equal("a · 备用 2", occupied.Label);
                picker.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                picker.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
                Assert.False(Assert.IsType<ComboBoxItem>(picker.ContainerFromIndex(picker.Items.IndexOf(occupied))).IsEffectivelyEnabled);
                picker.IsDropDownOpen = false;
                Dispatcher.UIThread.RunJobs();
                var localAdd = AddButton(localApi);
                Assert.Equal("加为备用", localAdd.Content);
                Assert.True(localAdd.IsEffectivelyEnabled);
                Assert.DoesNotContain(rows, r => r.DataContext is HermesRouteRowViewModel { Title: "External Gateway" });
                var group = Assert.Single(rows, r => r.DataContext is HermesProvidersGroupRowViewModel);
                var toggle = Assert.Single(Visible<Button>(group));
                Assert.Equal("其他 Hermes 供应商（2）", AutomationProperties.GetName(toggle));
                Assert.Equal("其中 1 个在 Hermes 切换模型时使用", ToolTip.GetTip(toggle));
                LayoutProbe.AssertClean(window);

                Assert.True(toggle.Focus());
                window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                rows = GetRows();
                var expanded = rows.Skip(rows.IndexOf(group) + 1).ToList();
                Assert.Equal(2, expanded.Count);
                var availableBackup = Assert.Single(expanded, r => r.DataContext is HermesRouteRowViewModel { Title: "OpenRouter", IsActive: false });
                Assert.Equal("example/other", ModelChoice(availableBackup).Model);
                Assert.True(AddButton(availableBackup).IsEffectivelyEnabled);
                var external = Assert.Single(expanded, r => r.DataContext is HermesRouteRowViewModel { Title: "External Gateway", IsActive: false });
                var inUse = Assert.Single(Visible<TextBlock>(external), t => t.Text == "在用");
                Assert.Equal("Hermes 切换到这些模型时使用：alias/model", ToolTip.GetTip(inUse.GetVisualParent<Border>()!));
                Assert.False(AddButton(external).IsEffectivelyEnabled);
                var input = Assert.Single(Visible<TextBox>(external), t => AutomationProperties.GetName(t) == "模型");
                input.Text = "fixture/model";
                Dispatcher.UIThread.RunJobs();
                Assert.True(AddButton(external).IsEffectivelyEnabled);

                localAdd.Command!.Execute(localAdd.CommandParameter);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                localApi = Assert.Single(GetRows(),
                    r => r.DataContext is HermesRouteRowViewModel { IsActive: false, Api.Key: "a1" });
                Assert.Equal("已全部加入", AddButton(localApi).Content);
                Assert.False(AddButton(localApi).IsEffectivelyEnabled);
                Assert.DoesNotContain(Visible<ComboBox>(localApi), c => AutomationProperties.GetName(c) == "模型");
                Assert.Single(Visible<TextBlock>(localApi), t => t.Text?.StartsWith("a · 备用 2、b · 备用", StringComparison.Ordinal) == true);

                var badge = Assert.Single(Visible<TextBlock>(primary), t => t.Text == "主力");
                Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(badge.Foreground).Color);
            }
            LayoutProbe.AssertClean(window);
            if ((target is SwitchTarget.Omp or SwitchTarget.Hermes)
                && Environment.GetEnvironmentVariable("ACCOUNT_MANAGER_UI_PREVIEW_DIR") is { Length: > 0 })
            {
                vm.SelectAllVisibleChecked = false;
                vm.LogExpanded = false;
                if (target == SwitchTarget.Hermes) window.Height = 850;
                scroller.Offset = default;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                if (target == SwitchTarget.Omp)
                {
                    DialogTests.CapturePreview(window, dark ? "omp-pool-dark.png" : "omp-pool-light.png");
                    return;
                }
                DialogTests.CapturePreview(window, dark ? "hermes-inline-dark.png" : "hermes-inline-light.png");
                window.Height = 480;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                DialogTests.CapturePreview(window, dark ? "hermes-480-dark.png" : "hermes-480-light.png");
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.75)]
    public void MainWindowZoomedForASmallHighScaleScreenHasNoOverlappingOrCutOffText(double scaling)
    {
        // The user's laptop: a 1368x768 work area. The window is the fitted size and the content is zoomed.
        var fitted = DialogWindowBounds.FitMainBounds(1368, 768, scaling, MainWindow.DesignMinWidth, MainWindow.DesignMinHeight,
            new AppSettings().WindowWidth, new AppSettings().WindowHeight);
        var (window, _) = OpenMain(fitted.MinWidth, fitted.MinHeight, fitted.Zoom);
        try
        {
            LayoutProbe.AssertClean(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void MainWindowWithEveryPanelOpenAtTheDefaultSizeHasNoOverlappingOrCutOffText()
    {
        var settings = new AppSettings();
        var (window, vm) = OpenMain(settings.WindowWidth, settings.WindowHeight, 1.0);
        try
        {
            vm.HasUpdate = true;
            vm.UpdateStatusText = "发现新版本 v0.1.4";
            vm.ImportPanelVisible = true;
            vm.ImportSummary = "预览 3 条；选择要导入的账号后点击“确认导入”。";
            foreach (var (id, email) in new[] { ("i1", LongEmail), ("i2", "brand.new@example.test") })
            {
                var row = Codex(vm, id, email, "plus", 50, 50);
                vm.ImportRows.Add(new AccountRowViewModel(new AccountRow { Key = id, Kind = AccountKind.Codex, Label = email, Plan = "plus", Status = "可导入（未联网验证，需要核对一下）", StatusCode = "Import" }, vm) { IsImportSelected = true });
                _ = row;
            }

            for (var i = 0; i < 12; i++) { vm.LogLines.Add("2026-10-20 18:0" + (i % 10) + ":00 [INFO] 示例日志行 " + i + "：已读取 dsh 账号并更新列表"); }
            vm.LogExpanded = true;
            vm.HasUndo = true;
            vm.UndoText = "已删除供应商“" + LongProvider + "”";
            Dispatcher.UIThread.RunJobs();

            LayoutProbe.AssertClean(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public void FiveTargetTilesAndTargetSpecificHelpFitTheSidebar(double scaling)
    {
        var fitted = DialogWindowBounds.FitMainBounds(1368, 768, scaling, MainWindow.DesignMinWidth, MainWindow.DesignMinHeight,
            MainWindow.DesignMinWidth, MainWindow.DesignMinHeight);
        var (window, vm) = OpenMain(fitted.MinWidth, fitted.MinHeight, fitted.Zoom);
        try
        {
            vm.SwitchTargetOpenCode = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var boxes = window.GetVisualDescendants().OfType<RadioButton>().Where(c => c.IsEffectivelyVisible && c.GroupName == "SwitchTarget")
                .OrderBy(c => c.TranslatePoint(default, window)!.Value.Y).ToArray();
            Assert.Equal(new[] { "Codex", "OpenCode", "Pi", "OMP", "Hermes" }, boxes.Select(c => AutomationProperties.GetName(c)));
            Assert.Same(boxes[1], Assert.Single(boxes, c => c.IsChecked == true));
            Assert.All(boxes, box =>
            {
                Assert.NotNull(Assert.IsType<Image>(box.Content).Source);
                Assert.True(box.Bounds.Height >= 30 && box.Bounds.Width >= 30);
                var tip = Assert.IsType<StackPanel>(ToolTip.GetTip(box));
                var title = Assert.IsType<TextBlock>(tip.Children[0]);
                Assert.StartsWith(AutomationProperties.GetName(box), title.Text);
                Assert.Equal(FontWeight.Bold, title.FontWeight);
                Assert.Contains(tip.Children.Skip(1), c => c is TextBlock { Text.Length: > 0 });
            });
            var settings = Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Command, vm.OpenSettingsCommand));
            Assert.Equal(boxes[^1].Bounds.Size, settings.Bounds.Size);
            Assert.Equal(boxes[^1].TranslatePoint(default, window)!.Value.X, settings.TranslatePoint(default, window)!.Value.X, 2);
            Assert.True(settings.TranslatePoint(default, window)!.Value.Y > boxes[^1].TranslatePoint(default, window)!.Value.Y);
            var add = window.FindControl<Button>("AddMenuButton")!;
            Assert.Same(add, Assert.Single(add.GetVisualParent<StackPanel>()!.Children));
            LayoutProbe.AssertClean(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public void PlanTimeAndResetStayOnOneLineAndTheResetButtonsLineUp(double scaling)
    {
        var fitted = DialogWindowBounds.FitMainBounds(1368, 768, scaling, MainWindow.DesignMinWidth, MainWindow.DesignMinHeight,
            MainWindow.DesignMinWidth, MainWindow.DesignMinHeight);
        var (window, vm) = OpenMain(fitted.MinWidth, fitted.MinHeight, fitted.Zoom);
        try
        {
            vm.Accounts.Clear();
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, plan, expires) in new[]
            {
                ("d", "team", now.AddDays(9).AddHours(-1)),
                ("h", "self_serve_business_prolite", now.AddHours(22).AddMinutes(30)),
                ("m", "self_serve_business_prolite", now.AddMinutes(44)),
            })
            {
                vm.Accounts.Add(new AccountRowViewModel(new AccountRow
                {
                    Key = id, CredentialId = id, Kind = AccountKind.Codex, Label = id + "@example.test", Plan = plan,
                    Status = "就绪", StatusCode = "Ready", SubscriptionExpires = expires,
                }, vm) { HasResetCredits = true, ResetCreditsText = "×1" });
            }
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(new[] { "9天", "23小时", "44分" }, vm.Accounts.Select(a => a.SubscriptionDaysText).ToArray());
            var resets = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && Equals(b.Content, "×1")).ToList();
            Assert.Equal(3, resets.Count);
            double Mid(Visual v) => v.TranslatePoint(new Point(0, v.Bounds.Height / 2), window)!.Value.Y;
            foreach (var reset in resets)
            {
                var cell = reset.GetVisualParent<StackPanel>()!;
                var badge = cell.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text is "Team" or "TeamPro" || t.Text?.StartsWith("Team") == true);
                Assert.InRange(Math.Abs(Mid(reset) - Mid(badge)), 0, 1.5); // same line
            }
            var lefts = resets.Select(b => b.TranslatePoint(new Point(0, 0), window)!.Value.X).ToList();
            Assert.InRange(lefts.Max() - lefts.Min(), 0, 0.5); // "9天" and "23小时" do not move the button
            LayoutProbe.AssertClean(window);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void OnlyOneTargetCanBeSelectedAndMultiAccountTargetsDoNotOfferSwitching()
    {
        var (window, vm) = OpenMain(MainWindow.DesignMinWidth, MainWindow.DesignMinHeight, 1.0);
        try
        {
            RadioButton Box(string name) => window.GetVisualDescendants().OfType<RadioButton>().Single(c => AutomationProperties.GetName(c) == name);
            Assert.True(Box("Codex").IsChecked); // a first run starts on Codex

            Box("Codex").IsChecked = false; // The target group cannot be left empty.
            Dispatcher.UIThread.RunJobs();
            Assert.True(Box("Codex").IsChecked);
            Assert.True(vm.SwitchTargetCodex);

            foreach (var (label, target) in new[] { ("Pi", SwitchTarget.Pi), ("OpenCode", SwitchTarget.OpenCode), ("OMP", SwitchTarget.Omp), ("Hermes", SwitchTarget.Hermes) })
            {
                Box(label).IsChecked = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(target, vm.SelectedSwitchTarget);
                Assert.Same(Box(label), Assert.Single(window.GetVisualDescendants().OfType<RadioButton>(),
                    box => box.GroupName == "SwitchTarget" && box.IsChecked == true));
            }
            Assert.All(vm.Accounts, row => Assert.False(row.CanSwitch));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && Equals(b.Content, "切换"));

            Box("Codex").IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.All(vm.Accounts.Where(row => row.IsCodex), row => Assert.True(row.CanSwitch));
            Assert.All(vm.Accounts.Where(row => row.IsApi), row => Assert.False(row.CanSwitch));
            var current = Assert.Single(vm.Accounts, r => r.IsCurrent);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.DataContext == current && b.IsEffectivelyVisible && Equals(b.Content, "切换"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public void LongEmailsAndProviderNamesAreTrimmedInsideTheirOwnColumn(double scaling)
    {
        var fitted = DialogWindowBounds.FitMainBounds(1368, 768, scaling, MainWindow.DesignMinWidth, MainWindow.DesignMinHeight,
            MainWindow.DesignMinWidth, MainWindow.DesignMinHeight);
        var (window, vm) = OpenMain(fitted.MinWidth, fitted.MinHeight, fitted.Zoom);
        try
        {
            window.UpdateLayout();
            var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            foreach (var title in new[] { LongEmail, LongTeamEmail, LongProvider, LongGateway })
            {
                var block = Assert.Single(texts, t => t.Text == title);
                // It is genuinely longer than its column, so the ellipsis and the tooltip are what keep it tidy.
                Assert.Equal(TextTrimming.CharacterEllipsis, block.TextTrimming);
                Assert.Equal(title, ToolTip.GetTip(block));
                var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
                var full = new FormattedText(title, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, block.FontSize, Brushes.White).Width;
                Assert.True(full > block.Bounds.Width, "the test data must be longer than its column: " + title);

                // Nothing else of the same row starts before the end of the title.
                var rect = LayoutProbe.ToWindow(block, window, new Rect(block.Bounds.Size));
                var row = block.FindAncestorOfType<Grid>(includeSelf: false)!.FindAncestorOfType<Grid>()!;
                foreach (var other in row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !ReferenceEquals(t, block) && !string.IsNullOrEmpty(t.Text)))
                {
                    var otherRect = LayoutProbe.ToWindow(other, window, new Rect(other.Bounds.Size));
                    if (otherRect.Y < rect.Bottom && otherRect.Bottom > rect.Y && otherRect.X >= rect.X - 0.5 && !otherRect.Intersects(rect))
                    {
                        Assert.True(otherRect.X >= rect.Right - 0.5, $"\"{other.Text}\" starts inside the title \"{title}\"");
                    }
                }
            }

            LayoutProbe.AssertClean(window);
            Assert.Equal(8, vm.Accounts.Count);
            // The old "CLI" chip is gone: only the selected target's current account is marked, once.
            Assert.DoesNotContain(texts, t => t.Text == "CLI");
            Assert.Single(texts, t => t.Text == "当前");
        }
        finally { window.Close(); }
    }

    // ---- dialogs -------------------------------------------------------------------------------

    /// <summary>The limits <see cref="DialogWindowBounds.Fit"/> applies on a 1368x768 work area at the given display scale.</summary>
    private static void ApplyLimits(Window dialog, double scaling, double minWidth = DialogWindowBounds.DefaultMinWidth, double minHeight = DialogWindowBounds.DefaultMinHeight)
    {
        var fit = DialogWindowBounds.ComputeDialogBounds(1368, 768, scaling, dialog.Width, dialog.Height, minWidth, minHeight);
        dialog.MinWidth = fit.MinWidth;
        dialog.MinHeight = fit.MinHeight;
        dialog.MaxWidth = fit.MaxWidth;
        dialog.MaxHeight = fit.MaxHeight;
        dialog.Width = fit.Width;
        dialog.Height = fit.Height;
    }

    private static async Task CheckDialog<T>(Window owner, double scaling, Func<Task> start, double minWidth = DialogWindowBounds.DefaultMinWidth,
        double minHeight = DialogWindowBounds.DefaultMinHeight) where T : Window
    {
        var pending = start();
        var dialog = owner.OwnedWindows.OfType<T>().Single();
        ApplyLimits(dialog, scaling, minWidth, minHeight);
        dialog.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        dialog.UpdateLayout();

        var limits = DialogWindowBounds.ComputeDialogBounds(1368, 768, scaling, double.NaN, double.NaN);
        Assert.True(dialog.Bounds.Width <= limits.MaxWidth + 0.5, typeof(T).Name + " is wider than the work area");
        Assert.True(dialog.Bounds.Height <= limits.MaxHeight + 0.5, typeof(T).Name + " is taller than the work area");
        LayoutProbe.AssertClean(dialog);
        // The action buttons stay inside the window.
        foreach (var button in dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Content is string && !b.GetVisualAncestors().OfType<ScrollViewer>().Any()))
        {
            var rect = LayoutProbe.ToWindow(button, dialog, new Rect(button.Bounds.Size));
            Assert.True(rect.Bottom <= dialog.Bounds.Height + 0.5 && rect.Right <= dialog.Bounds.Width + 0.5, typeof(T).Name + ": button " + button.Content + " is outside the window");
        }

        dialog.Close();
        await Task.WhenAny(pending, Task.Delay(500));
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(1.75)]
    public async Task EveryDialogFitsTheWorkAreaWithoutOverlappingOrCutOffText(double scaling)
    {
        var owner = new Window { Width = 1368, Height = 768 };
        owner.Show();
        try
        {
            await CheckDialog<ApiConfigDialog>(owner, scaling, () => ApiConfigDialog.ShowAsync(owner, new ApiConfigInput
            {
                ProviderId = "api-1", DisplayName = LongProvider, Title = LongProvider,
                BaseUrl = "https://ark.cn-beijing.volces.example.test/api/coding/v3", Models = new[] { "deepseek-v4.1-flash", "deepseek-v4-pro", "doubao-seed-1.6", "kimi-k2", "glm-4.6", "qwen3-coder" },
                HasCredential = true, UseResponses = true,
            }));

            await CheckDialog<SettingsDialog>(owner, scaling, () => SettingsDialog.ShowAsync(owner, new SettingsInput
            {
                CodexHome = "/home/some.very.long.user.name/work/projects/another-long-directory/.codex-home-for-layout", OpenCodeCliPath = "/home/some.very.long.user.name/.local/share/ai.opencode.desktop/cli/1.2.3/opencode-cli", WebDavUrl = "https://dav.example.test/dav/", WebDavUsername = "user", WebDavPasswordStored = true,
            }));

            await CheckDialog<ResetCreditsDialog>(owner, scaling, () => ResetCreditsDialog.ShowAsync(owner, new ResetCreditsInput
            {
                AccountTitle = LongEmail,
                List = new ResetCreditList
                {
                    AvailableCount = 3,
                    Credits = Enumerable.Range(1, 5).Select(i => new ResetCredit
                    {
                        Id = "c" + i, Status = i <= 3 ? "available" : "redeemed", Title = i == 1 ? "Codex 周限额重置券（活动赠送，有效期较短请尽快使用，说明文字比较长）" : "",
                        GrantedAt = DateTimeOffset.UtcNow.AddDays(-i), ExpiresAt = DateTimeOffset.UtcNow.AddDays(10 - i),
                    }).ToList(),
                },
                Target = new ResetCredit { Id = "c1", Status = "available", ExpiresAt = DateTimeOffset.UtcNow.AddDays(9) },
            }), minHeight: 0);

            await CheckDialog<MessageDialog>(owner, scaling, () => MessageDialog.ShowAsync(owner, "导入完成",
                "导入完成：新增 2 个账号、1 个 API 供应商，跳过 1 个已存在。\n已把 7 条路由加入 dsh 的子代理可用模型（并启用了子代理模型选择），主代理可以把任务委派给这些供应商 / 模型。\n改动只对 dsh 里的新对话生效：请在 dsh 中新建对话后，再让主代理调用子代理。\n已生成加密备份：/home/user/.config/DshAccountManager/backups/backup-20261020-180000.enc",
                confirm: false, dangerous: false), minWidth: 300, minHeight: 0);
        }
        finally { owner.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(1.0, 0)]
    [InlineData(1.0, 1)]
    [InlineData(1.75, 0)]
    [InlineData(1.75, 1)]
    public void AddAccountDialogFitsTheWorkAreaOnBothTabs(double scaling, int tab)
    {
        var dialog = new AddAccountDialog();
        var vm = new AddAccountViewModel(new FakeAddServices(), new NoDialogs()) { SelectedTabIndex = tab };
        dialog.DataContext = vm;
        if (tab == 0)
        {
            vm.AuthorizationUrl = "https://auth.example.test/oauth/authorize?response_type=code&client_id=fake&redirect_uri=http%3A%2F%2Flocalhost%3A1455%2Fauth%2Fcallback&state=fake-state";
            vm.StatusText = "等待浏览器授权完成（10 分钟内有效）。无法自动回调时，请粘贴完整回调地址。";
        }
        else
        {
            vm.DisplayName = LongProvider;
            vm.BaseUrl = "https://ark.cn-beijing.volces.example.test/api/coding/v3";
            vm.ModelsText = "deepseek-v4.1-flash\ndeepseek-v4-pro";
            vm.ErrorText = "URL 必须使用 HTTPS，且不要追加接口路径。";
        }

        var owner = new Window { Width = 1368, Height = 768 };
        owner.Show();
        dialog.Show(owner);
        try
        {
            ApplyLimits(dialog, scaling);
            dialog.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();
            Assert.True(dialog.Bounds.Height <= DialogWindowBounds.ComputeDialogBounds(1368, 768, scaling, double.NaN, double.NaN).MaxHeight + 0.5);
            LayoutProbe.AssertClean(dialog);
        }
        finally { dialog.Close(); owner.Close(); }
    }

    // ---- the fitting maths ------------------------------------------------------------------

    [AvaloniaFact]
    public void TheSmallerDesignMinimumZoomsLessOnASmallHighScaleScreen()
    {
        var old = DialogWindowBounds.FitMainBounds(1368, 768, 1.75, 1000, 560, 1140, 720);
        var now = DialogWindowBounds.FitMainBounds(1368, 768, 1.75, MainWindow.DesignMinWidth, MainWindow.DesignMinHeight, 860, 480);

        Assert.True(now.Zoom > old.Zoom + 0.1, $"zoom {old.Zoom:0.000} -> {now.Zoom:0.000}");
        Assert.Equal(860, MainWindow.DesignMinWidth);
        Assert.Equal(480, MainWindow.DesignMinHeight);
        Assert.Equal(MainWindow.DesignMinWidth, new AppSettings().WindowWidth);
        Assert.Equal(MainWindow.DesignMinHeight, new AppSettings().WindowHeight);
    }

    [Fact]
    public void DialogBoundsNeverExceedTheWorkAreaAndKeepSelfSizedDialogsUnclamped()
    {
        var fit = DialogWindowBounds.ComputeDialogBounds(1368, 768, 1.75, 580, 560);
        Assert.Equal(1368 / 1.75 - 32, fit.MaxWidth, 6);
        Assert.Equal(768 / 1.75 - 64, fit.MaxHeight, 6);
        Assert.Equal(fit.MaxHeight, fit.Height, 6);
        Assert.Equal(580, fit.Width);

        var selfSized = DialogWindowBounds.ComputeDialogBounds(1368, 768, 1.0, 440, double.NaN, minHeight: 0);
        Assert.True(double.IsNaN(selfSized.Height));
        Assert.Equal(0, selfSized.MinHeight);
    }

    // ---- fakes ----------------------------------------------------------------------------------

    private sealed class NoDialogs : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, bool dangerous = false) => Task.FromResult(false);
        public Task ShowInfoAsync(string title, string message) => Task.CompletedTask;
        public Task ShowWarningAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> PickOpenFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<ApiConfigResult?> ShowApiConfigAsync(ApiConfigInput input) => Task.FromResult<ApiConfigResult?>(null);
        public Task<AccountAddResult?> ShowAddAccountAsync(AppServices services, bool api) => Task.FromResult<AccountAddResult?>(null);
        public Task<CodexSwitchChoice> ChooseCodexSwitchAsync(CodexSwitchInput input) => Task.FromResult(CodexSwitchChoice.Cancel);
        public Task<bool> ShowResetCreditsAsync(ResetCreditsInput input) => Task.FromResult(false);
        public Task<SettingsResult?> ShowSettingsAsync(SettingsInput input) => Task.FromResult<SettingsResult?>(null);
    }

    private sealed class FakeAddServices : IAddAccountServices
    {
        public Task<ModelQueryResult> QueryModelsAsync(string url, string key, bool recommended, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModelQueryResult?> ReadPlanGuideAsync(string? baseUrl, CancellationToken ct) => throw new NotSupportedException();
        public SecretRegistry Secrets { get; } = new(false);
        public CodexOAuthService CreateOAuthService() => throw new InvalidOperationException();
        public IBrowserOAuthSession StartBrowserOAuthSession() => throw new InvalidOperationException();
        public Task<CodexAddPreview> PreviewCodexAuthorizationAsync(System.Text.Json.Nodes.JsonObject account) => throw new InvalidOperationException();
        public Task<AccountAddResult> SaveCodexAuthorizationAsync(CodexAddPreview preview, bool replaceExisting) => throw new InvalidOperationException();
        public Task<AccountAddResult> CreateApiProviderAsync(string id, string name, string url, IReadOnlyList<string> models, string key, bool useResponses, bool fast,
            IReadOnlySet<string>? visionModels, IReadOnlyDictionary<string, ModelQueryProperties>? queriedLimits)
            => Task.FromResult(new AccountAddResult { Saved = true, ProviderID = id, Label = name });
    }
}
