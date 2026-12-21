using AccountManager.App.Services;
using AccountManager.App.Views;
using AccountManager.App.ViewModels;
using AccountManager.Core.Accounts;
using AccountManager.Core.Actions;
using AccountManager.Core.Models;
using AccountManager.Core.Security;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(AccountManager.App.Tests.TestAppBuilder))]

namespace AccountManager.App.Tests;

public static class TestAppBuilder
{
    // Headless setup has no desktop lifetime: App never creates services, reads credentials,
    // starts auto-refresh, or launches the user's real main window.
    public static AppBuilder BuildAvaloniaApp() => WithProductionFonts(AppBuilder.Configure<AccountManager.App.App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont());

    /// <summary>
    /// The same face selection as the Linux app (Program.WithLinuxSystemFont): Inter for Latin text and an installed
    /// CJK face for Chinese glyphs, so layout tests measure text as the real window does. Best effort.
    /// </summary>
    private static AppBuilder WithProductionFonts(AppBuilder builder)
    {
        try
        {
            var installed = SkiaSharp.SKFontManager.Default.GetFontFamilies();
            var fallbacks = AccountManager.App.Services.UiFontSelector.Fallbacks(installed);
            if (fallbacks.Count > 0)
            {
                return builder.With(new Avalonia.Media.FontManagerOptions
                {
                    DefaultFamilyName = "fonts:Inter#Inter",
                    FontFallbacks = fallbacks.Select(name => new Avalonia.Media.FontFallback { FontFamily = new Avalonia.Media.FontFamily(name) }).ToArray(),
                });
            }
        }
        catch
        {
            // Keep the bundled face.
        }

        return builder;
    }
}

public class DialogTests
{
    private const string FakeAuthorizationUrl =
        "https://auth.example.test/oauth/authorize?state=fake-state&code_challenge=fake-challenge";

    [AvaloniaFact]
    public void AddAccountWindowContainsExactlyTheTwoRequestedTabs()
    {
        var dialog = new AddAccountDialog();
        dialog.Show();
        try
        {
            var tabs = dialog.GetVisualDescendants().OfType<TabControl>().Single();
            Assert.Equal(new[] { "OpenAI OAuth", "添加 API" }, tabs.Items.OfType<TabItem>().Select(t => t.Header?.ToString()));
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "回调地址（没有自动回调时使用）");
            tabs.SelectedIndex = 1;
            dialog.UpdateLayout();
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "供应商名称");
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "API Key");
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task QueryInEditorUsesBlankKeyAndOnlyChangesDraft()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = ApiConfigDialog.ShowAsync(owner, new ApiConfigInput
            {
                BaseUrl = "https://api.openai.com/v1", Models = new[] { "old-fast-fast" }, HasCredential = true,
                QueryModelsAsync = (url, key, recommended, ct) =>
                {
                    Assert.Equal("https://api.openai.com/v1", url);
                    Assert.Empty(key);
                    return Task.FromResult(new ModelQueryResult(recommended ? new[] { "gpt-6.2-sol" } : new[] { "tts-1", "gpt-6.2-sol" }, "test"));
                },
            });
            var dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
            Click(dialog, "查询官方模型并替换列表");
            Assert.Equal("gpt-6.2-sol", dialog.FindControl<TextBox>("ModelsBox")!.Text);
            dialog.FindControl<CheckBox>("LatestGptBox")!.IsChecked = false;
            Click(dialog, "查询官方模型并替换列表");
            Assert.Equal($"tts-1{Environment.NewLine}gpt-6.2-sol", dialog.FindControl<TextBox>("ModelsBox")!.Text);
            Click(dialog, "取消");
            Assert.Null(await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EditorKeepsVisionChoicesByIdAndAppliesOnlyKnownQueryModalities()
    {
        const string url = "https://ark.cn-beijing.volces.com/api/plan/v3";
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            Title = "Example", BaseUrl = url, Models = ["keep", "now-text", "forget"],
            VisionModels = new HashSet<string> { "keep", "now-text", "forget" }, HasCredential = true,
            QueryModelsAsync = (_, _, recommended, _) =>
            {
                Assert.True(recommended);
                return Task.FromResult(new ModelQueryResult(["now-text", "keep", "found", "query-removed"], "test",
                    new Dictionary<string, ModelQueryProperties>
                    {
                        ["keep"] = new(null, null, null),
                        ["now-text"] = new(128000, null, false),
                        ["found"] = new(1024000, 128000, true),
                        ["query-removed"] = new(64000, null, true),
                    }));
            },
        });
        try
        {
            var recommendation = dialog.FindControl<CheckBox>("LatestGptBox")!;
            Assert.True(recommendation.IsVisible);
            Assert.True(recommendation.IsChecked);
            Assert.Equal("仅推荐模型（火山限时优惠）", recommendation.Content);
            var editor = dialog.FindControl<TextBox>("ModelsBox")!;
            var panel = dialog.FindControl<WrapPanel>("VisionModelsPanel")!;
            CheckBox Box(string id) => panel.Children.OfType<CheckBox>().Single(b => (string?)b.Content == id);
            Assert.True(Box("keep").IsChecked);
            editor.Text = "fresh，keep\nnow-text,fresh";
            Assert.Equal(new[] { "fresh", "keep", "now-text" }, panel.Children.OfType<CheckBox>().Select(b => (string?)b.Content));
            Box("fresh").IsChecked = true;

            Click(dialog, "查询官方模型并替换列表");
            Assert.True(Box("keep").IsChecked);
            Assert.False(Box("now-text").IsChecked);
            Assert.True(Box("found").IsChecked);
            Assert.True(Box("query-removed").IsChecked);

            var longId = new string('m', 512);
            editor.Text = string.Join(',', new[] { "keep", "found", "now-text", "fresh", longId }
                .Concat(Enumerable.Range(0, 12).Select(i => $"example-model-{i}")));
            Assert.True(Box("fresh").IsChecked);
            Box("found").IsChecked = false;
            dialog.UpdateLayout();
            Assert.True(Box(longId).Bounds.Right <= panel.Bounds.Width);
            Assert.True(Box("example-model-11").Bounds.Top > Box("keep").Bounds.Top);

            Click(dialog, "保存");
            var result = Assert.IsType<ApiConfigResult>(await pending);
            Assert.True(result.VisionModels.SetEquals(["keep", "fresh"]));
            Assert.Equal(128000, result.QueriedLimits!["found"].MaxTokens);
            Assert.False(result.QueriedLimits.ContainsKey("query-removed"));
        }
        finally { dialog.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ConfigOnlyEditorAllowsNameAndFirstKeyAndParsesCommaSeparatedModels()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = ApiConfigDialog.ShowAsync(owner, new ApiConfigInput
            {
                ProviderId = "stable-id", DisplayName = "Original", Title = "Original",
                BaseUrl = "https://example.test", Models = new[] { "m" }, HasCredential = false,
            });
            var dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
            Assert.True(dialog.FindControl<TextBox>("KeyBox")!.IsEnabled);
            Assert.Equal("Original", dialog.FindControl<ComboBox>("NameBox")!.Text);
            dialog.FindControl<ComboBox>("NameBox")!.Text = "Renamed";
            dialog.FindControl<TextBox>("ModelsBox")!.Text = "a,b\nc,a";
            dialog.FindControl<TextBox>("KeyBox")!.Text = "fake-key";
            Click(dialog, "保存");
            var result = await pending;
            Assert.NotNull(result);
            Assert.Equal("Renamed", result.DisplayName);
            Assert.Equal(new[] { "a", "b", "c" }, result.Models);
            Assert.Equal("fake-key", result.NewKey);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task InvalidApiInputDoesNotCloseEditorOrLoseForm()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = ApiConfigDialog.ShowAsync(owner, new ApiConfigInput
            {
                ProviderId = "id", DisplayName = "Name", BaseUrl = "https://example.test", Models = new[] { "m" }, HasCredential = true,
            });
            var dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
            dialog.FindControl<TextBox>("BaseUrlBox")!.Text = "http://example.test";
            Click(dialog, "保存");
            Assert.False(pending.IsCompleted);
            Assert.Contains("HTTPS", dialog.FindControl<TextBlock>("ErrorText")!.Text);
            Assert.Equal("http://example.test", dialog.FindControl<TextBox>("BaseUrlBox")!.Text);
            Click(dialog, "取消");
            Assert.Null(await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ApiEditorDisplaysAndPreservesBothExistingProtocolsWithBlankKey()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            foreach (var useResponses in new[] { false, true })
            {
                var pending = ApiConfigDialog.ShowAsync(owner, new ApiConfigInput
                {
                    ProviderId = "stable-id", DisplayName = "示例供应商", Title = "示例供应商",
                    BaseUrl = "https://example.test/v1", Models = new[] { "model-a", "model-b" },
                    HasCredential = true, UseResponses = useResponses,
                });
                var dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
                Assert.Equal(useResponses, dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked);
                Assert.Equal(!useResponses, dialog.FindControl<RadioButton>("ChatRadio")!.IsChecked);
                Assert.True(string.IsNullOrEmpty(dialog.FindControl<TextBox>("KeyBox")!.Text));
                dialog.UpdateLayout();
                CapturePreview(dialog, useResponses ? "api-config-responses.png" : "api-config-chat.png");
                Click(dialog, "保存");
                var result = await pending;
                Assert.NotNull(result);
                Assert.Equal(useResponses, result.UseResponses);
                Assert.True(string.IsNullOrEmpty(result.NewKey));
                Assert.Equal("示例供应商", result.DisplayName);
                Assert.Equal("https://example.test/v1", result.BaseUrl);
                Assert.Equal(new[] { "model-a", "model-b" }, result.Models);
            }
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ApiEditorCanSwitchProtocolInEitherDirectionAndCancelDiscardsSelection()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            foreach (var useResponses in new[] { false, true })
            {
                var input = new ApiConfigInput
                {
                    ProviderId = "stable-id", DisplayName = "Name", BaseUrl = "https://example.test", Models = new[] { "m" },
                    HasCredential = true, UseResponses = useResponses,
                };
                var pending = ApiConfigDialog.ShowAsync(owner, input);
                var dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
                dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked = !useResponses;
                Click(dialog, "保存");
                var result = await pending;
                Assert.NotNull(result);
                Assert.Equal(!useResponses, result.UseResponses);
                Assert.True(string.IsNullOrEmpty(result.NewKey));

                pending = ApiConfigDialog.ShowAsync(owner, input);
                dialog = owner.OwnedWindows.OfType<ApiConfigDialog>().Single();
                dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked = !useResponses;
                Click(dialog, "取消");
                Assert.Null(await pending);
            }
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task AddApiViewModelValidatesAndPreventsDoubleSubmitAndUsesStableId()
    {
        var services = new FakeAddServices();
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null));
        vm.SelectedTabIndex = 1;
        await vm.SaveApiCommand.ExecuteAsync(null);
        Assert.Contains("供应商名称", vm.ErrorText);
        Assert.Equal(0, services.Writes);
        vm.DisplayName = "Test API";
        vm.BaseUrl = "https://example.test/v1";
        vm.ModelsText = "a,b\na";
        vm.ApiKey = "fake-secret";
        vm.UseResponses = true;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.WaitBeforeSave = release.Task;
        var first = vm.SaveApiCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaving);
        Assert.False(vm.CanOperate);
        await vm.SaveApiCommand.ExecuteAsync(null);
        Assert.Equal(1, services.Writes);
        release.SetResult();
        await first;
        Assert.NotNull(vm.Result);
        Assert.StartsWith("api-", vm.Result.ProviderID);
        Assert.True(services.UseResponses);
        Assert.Equal(new[] { "a", "b" }, services.Models);
    }

    [AvaloniaFact]
    public async Task AddApiRecommendationFollowsTheOfficialEndpointAndCheckBox()
    {
        var services = new FakeAddServices();
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null))
        {
            SelectedTabIndex = 1, ApiKey = "fake-key", BaseUrl = "https://ark.cn-beijing.volces.com/api/coding/v3",
        };
        var dialog = new AddAccountDialog { DataContext = vm };
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            var filter = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                c => c.Content is string label && label.StartsWith("仅推荐模型"));
            Assert.True(filter.IsVisible);
            Assert.Equal("仅推荐模型（火山限时优惠）", filter.Content);
            await vm.QueryModelsCommand.ExecuteAsync(null);

            vm.BaseUrl = "https://ark.cn-beijing.volces.com/api/plan/v3/";
            Assert.True(filter.IsVisible);
            Assert.Equal("仅推荐模型（火山限时优惠）", filter.Content);
            filter.IsChecked = false;
            await vm.QueryModelsCommand.ExecuteAsync(null);

            vm.BaseUrl = "https://api.openai.com/v1";
            Assert.True(filter.IsVisible);
            Assert.Equal("仅推荐模型（按 OpenAI 官方选型指南）", filter.Content);
            filter.IsChecked = true;
            await vm.QueryModelsCommand.ExecuteAsync(null);

            vm.BaseUrl = "https://ark.cn-beijing.volces.com/api/v3";
            Assert.False(filter.IsVisible);
            await vm.QueryModelsCommand.ExecuteAsync(null);
            Assert.Equal(new[] { true, false, true, false }, services.Recommendations);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task AddApiUsesQueryModalitiesButSavesTheUsersTicksAndOnlyRetainedLimits()
    {
        var limits = new Dictionary<string, ModelQueryProperties>
        {
            ["on"] = new(256000, 32000, true),
            ["off"] = new(null, 16000, false),
            ["unknown"] = new(128000, null, null),
            ["drop"] = new(64000, null, true),
        };
        var services = new FakeAddServices { QueryResult = new(["on", "off", "unknown", "drop"], "test", limits) };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null))
        {
            SelectedTabIndex = 1, DisplayName = "Ark", ApiKey = "fake-key",
            BaseUrl = "https://ark.cn-beijing.volces.com/api/coding/v3", ModelsText = "off,unknown",
        };
        var dialog = new AddAccountDialog { DataContext = vm };
        dialog.Show();
        try
        {
            CheckBox Box(string id) => Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                c => c.Content is TextBlock { Text: var text } && text == id);
            dialog.UpdateLayout();
            Assert.False(Box("off").IsChecked);
            Box("off").IsChecked = true;
            Box("unknown").IsChecked = true;

            await vm.QueryModelsCommand.ExecuteAsync(null);
            dialog.UpdateLayout();
            Assert.True(Box("on").IsChecked);
            Assert.False(Box("off").IsChecked);
            Assert.True(Box("unknown").IsChecked);

            Box("off").IsChecked = true;
            await vm.QueryModelsCommand.ExecuteAsync(null); // Same model text must still apply Image=false.
            Assert.False(Box("off").IsChecked);
            Box("on").IsChecked = false;

            vm.ModelsText = string.Empty;
            vm.ModelsText = "unknown,off,on,manual";
            dialog.UpdateLayout();
            Assert.True(Box("unknown").IsChecked);
            Assert.False(Box("on").IsChecked);
            Box("manual").IsChecked = true;

            await vm.SaveApiCommand.ExecuteAsync(null);
            Assert.True(services.VisionModels!.SetEquals(["unknown", "manual"]));
            Assert.Equal(3, services.QueriedLimits!.Count);
            foreach (var id in new[] { "unknown", "off", "on" }) { Assert.Equal(limits[id], services.QueriedLimits[id]); }
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task AddApiRefreshesOfficialVisionDefaultsWithoutOverwritingManualSelections()
    {
        await using var vm = new AddAccountViewModel(new FakeAddServices(), new DialogService(() => null))
        {
            BaseUrl = "https://api.openai.com/v1", ModelsText = "gpt-6-astra,gpt-6.1-sol",
        };
        var astra = vm.VisionModels[0];
        var sol = vm.VisionModels[1];
        Assert.False(astra.IsChecked);
        vm.UseResponses = true;
        Assert.True(astra.IsChecked);
        Assert.True(sol.IsChecked);
        astra.IsChecked = false;
        vm.BaseUrl = "https://gw.example.test/v1";
        Assert.False(sol.IsChecked);
        vm.BaseUrl = "https://api.openai.com/v1";
        Assert.True(sol.IsChecked);
        Assert.False(astra.IsChecked);
    }

    [AvaloniaFact]
    public async Task RenderAddAccountBothTabsWithoutAnyRealAccountsOrBrowser()
    {
        await using var vm = new AddAccountViewModel(new FakeAddServices(), new DialogService(() => null), _ => throw new InvalidOperationException("No browser in tests"))
        {
            DisplayName = "示例供应商", BaseUrl = "https://api.example.com/v1", ModelsText = "model-a\nmodel-b", ApiKey = "fake-preview-key",
        };
        var dialog = new AddAccountDialog { DataContext = vm };
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            CapturePreview(dialog, "add-account-oauth.png");
            vm.SelectedTabIndex = 1;
            dialog.UpdateLayout();
            CapturePreview(dialog, "add-account-api.png");
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains("fake-preview-key") == true);
        }
        finally { dialog.Close(); }
    }

    // ── Task 5: the browser opener is awaitable, keeps the pending OAuth session, and never
    //    leaks the authorization URL. These use a synthetic session seam and never touch a real
    //    loopback listener, token endpoint, or browser. ──────────────────────────────────────

    [AvaloniaFact]
    public async Task FailedBrowserOpenKeepsThePendingAuthorizationAndNeverLeaksTheUrl()
    {
        var session = new FakeBrowserOAuthSession(FakeAuthorizationUrl);
        var services = new FakeAddServices { OAuthAvailable = true, PendingSession = session };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null),
            openAsync: (_, _) => throw new InvalidOperationException("xdg-open failed: " + FakeAuthorizationUrl));

        await vm.OpenBrowserCommand.ExecuteAsync(null);

        Assert.Equal(FakeAuthorizationUrl, vm.AuthorizationUrl);
        Assert.True(vm.WaitingForAuthorization);
        Assert.False(session.Disposed);
        Assert.DoesNotContain(FakeAuthorizationUrl, vm.ErrorText);
        Assert.DoesNotContain("state=fake-state", vm.ErrorText);
        Assert.DoesNotContain("xdg-open failed", vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task UserCancellingTheBrowserOpenDoesNotClearTheAuthorizationSession()
    {
        var session = new FakeBrowserOAuthSession(FakeAuthorizationUrl);
        var services = new FakeAddServices { OAuthAvailable = true, PendingSession = session };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null),
            openAsync: (_, _) => throw new OperationCanceledException());

        await vm.OpenBrowserCommand.ExecuteAsync(null);

        Assert.Equal(FakeAuthorizationUrl, vm.AuthorizationUrl);
        Assert.True(vm.WaitingForAuthorization);
        Assert.False(session.Disposed);
    }

    [AvaloniaFact]
    public async Task TheExistingOpenBrowserActionIsStillInvokedThroughTheAsyncWrapper()
    {
        string? opened = null;
        var session = new FakeBrowserOAuthSession(FakeAuthorizationUrl);
        var services = new FakeAddServices { OAuthAvailable = true, PendingSession = session };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null),
            openBrowser: url => opened = url);

        await vm.OpenBrowserCommand.ExecuteAsync(null);

        Assert.Equal(FakeAuthorizationUrl, opened);
        Assert.Equal(FakeAuthorizationUrl, vm.AuthorizationUrl);
        Assert.False(session.Disposed);
    }

    [AvaloniaFact]
    public async Task OpenBrowserAwaitsTheInjectedAsyncOpener()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeBrowserOAuthSession(FakeAuthorizationUrl);
        var services = new FakeAddServices { OAuthAvailable = true, PendingSession = session };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null),
            openAsync: (_, _) => gate.Task);

        var run = vm.OpenBrowserCommand.ExecuteAsync(null);

        Assert.False(run.IsCompleted);
        gate.SetResult();
        await run;
        Assert.Equal(FakeAuthorizationUrl, vm.AuthorizationUrl);
    }

    [AvaloniaFact]
    public async Task FailedManualCallbackKeepsThePendingAuthorization()
    {
        var session = new FakeBrowserOAuthSession(FakeAuthorizationUrl);
        var services = new FakeAddServices { OAuthAvailable = true, PendingSession = session };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null));

        await vm.PrimeAuthorizationAsync();
        vm.CallbackUrl = "http://localhost:1455/auth/callback?code=fake&state=fake-state";
        await vm.SubmitCallbackCommand.ExecuteAsync(null);

        Assert.Equal(FakeAuthorizationUrl, vm.AuthorizationUrl);
        Assert.False(session.Disposed);
    }

    [AvaloniaTheory]
    [InlineData(CodexClientState.DesktopRunning, "切换并重启桌面版", "DesktopButton", CodexSwitchChoice.Desktop)]
    [InlineData(CodexClientState.ServiceOnly, "切换并重启 Codex 后台服务", "CliButton", CodexSwitchChoice.CliOnly)]
    [InlineData(CodexClientState.DesktopInstalledWithService, "切换并启动桌面版", "CliButton", CodexSwitchChoice.CliOnly)]
    [InlineData(CodexClientState.DesktopInstalled, "切换并启动桌面版", "CancelButton", CodexSwitchChoice.Cancel)]
    public async Task CodexSwitchExplainsTheDetectedClientAndReturnsTheChosenAction(
        CodexClientState client, string action, string button, CodexSwitchChoice expected)
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = new DialogService(() => owner).ChooseCodexSwitchAsync(
                new CodexSwitchInput("alice@example.test（团队 A）", false, client, string.Empty));
            var dialog = Assert.Single(owner.OwnedWindows.OfType<CodexSwitchDialog>());
            Assert.Equal("切换到 alice@example.test（团队 A）", dialog.FindControl<TextBlock>("AccountText")!.Text);
            Assert.Equal(action, dialog.FindControl<TextBlock>("DesktopLabel")!.Text);
            var warning = dialog.FindControl<TextBlock>("WarningText")!;
            Assert.Equal(client != CodexClientState.DesktopInstalled, warning.IsVisible);
            if (warning.IsVisible) { Assert.Contains("中断", warning.Text); }
            dialog.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(expected, await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingCodexSwitchWithoutChoosingCancels()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = CodexSwitchDialog.ShowAsync(owner, new("本地 API", true, CodexClientState.DesktopRunning, string.Empty));
            owner.OwnedWindows.OfType<CodexSwitchDialog>().Single().Close();
            Assert.Equal(CodexSwitchChoice.Cancel, await pending);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task SettingsDialogExposesWebDavSyncFieldsAndReturnsThem()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = SettingsDialog.ShowAsync(owner, new SettingsInput
            {
                AutoRefreshMinutes = 5,
                WebDavUrl = "https://dav.example.com/dav/",
                WebDavUsername = "alice@example.com",
                WebDavPasswordStored = true,
            });
            var dialog = owner.OwnedWindows.OfType<SettingsDialog>().Single();
            dialog.UpdateLayout();
            Assert.Equal("https://dav.example.com/dav/", dialog.FindControl<TextBox>("WebDavUrlBox")!.Text);
            Assert.Equal("alice@example.com", dialog.FindControl<TextBox>("WebDavUserBox")!.Text);
            Assert.Null(dialog.FindControl<TextBox>("WebDavPathBox"));
            Assert.True(string.IsNullOrEmpty(dialog.FindControl<TextBox>("WebDavPassBox")!.Text));
            // Sync actions live inside the settings dialog now.
            Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString() == "上传到云端");
            Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), b => b.Content?.ToString() == "从云端下载");

            dialog.FindControl<TextBox>("WebDavPassBox")!.Text = "app-pass";
            Click(dialog, "保存");
            var result = await pending;
            Assert.NotNull(result);
            Assert.Equal("https://dav.example.com/dav/", result!.WebDavUrl);
            Assert.Equal("alice@example.com", result.WebDavUsername);
            Assert.Equal("app-pass", result.WebDavPassword);
            Assert.Equal(SettingsAction.None, result.Action);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task SettingsDialogShowsAndReturnsAllConfiguredClientPaths()
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = SettingsDialog.ShowAsync(owner, new SettingsInput { CodexHome = "/tmp/codex-x", OpenCodeCliPath = "/opt/oc/opencode", HermesHome = "/tmp/hermes" });
            var dialog = owner.OwnedWindows.OfType<SettingsDialog>().Single();
            dialog.UpdateLayout();
            Assert.Equal("/tmp/codex-x", dialog.FindControl<TextBox>("CodexHomeBox")!.Text);
            Assert.Equal("/opt/oc/opencode", dialog.FindControl<TextBox>("OpenCodeCliBox")!.Text);
            Assert.Equal("/tmp/hermes", dialog.FindControl<TextBox>("HermesHomeBox")!.Text);
            Assert.Null(dialog.FindControl<CheckBox>("CliSwitchBox")); // the toolbar's switch target replaced the old tick
            Assert.NotNull(ToolTip.GetTip(dialog.FindControl<TextBox>("CodexHomeBox")!));
            Assert.NotNull(ToolTip.GetTip(dialog.FindControl<TextBox>("OpenCodeCliBox")!));
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "OpenCode 命令");
            dialog.FindControl<TextBox>("CodexHomeBox")!.Text = " /tmp/other ";
            dialog.FindControl<TextBox>("OpenCodeCliBox")!.Text = "  ";
            dialog.FindControl<TextBox>("HermesHomeBox")!.Text = " /tmp/hermes/profiles/dev ";
            Click(dialog, "保存");
            var result = await pending;
            Assert.NotNull(result);
            Assert.Equal("/tmp/other", result!.CodexHome);
            Assert.Equal(string.Empty, result.OpenCodeCliPath);
            Assert.Equal("/tmp/hermes/profiles/dev", result.HermesHome);
        }
        finally { owner.Close(); }
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"SwitchTarget\":\"Dsh\"")]
    [InlineData(",\"SwitchTarget\":\"Cindy\"")]
    [InlineData(",\"SwitchTarget\":5")]
    public void RemovedOrMissingSwitchTargetsFallBackToCodexWithoutLosingSettings(string target)
    {
        var settings = new AppSettings();
        Assert.Equal(AccountManager.Core.Accounts.SwitchTarget.Codex, settings.SwitchTarget);
        Assert.Null(settings.CodexHome);
        Assert.Null(settings.OpenCodeCliPath);
        Assert.Equal(AccountManager.Core.Accounts.SwitchTarget.Codex,
            new SettingsStore(Path.Combine(Path.GetTempPath(), "setNone-" + Guid.NewGuid().ToString("N")[..8] + ".json")).Load().SwitchTarget);

        var path = Path.Combine(Path.GetTempPath(), "setOld-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            File.WriteAllText(path, "{\"DshHome\":\"/h\",\"CodexHome\":\"/c\",\"SwitchCodexCliToo\":true,\"AutoRefreshMinutes\":7" + target + "}");
            var store = new SettingsStore(path);
            var loaded = store.Load();
            Assert.Equal("/h", loaded.DshHome);
            Assert.Equal("/c", loaded.CodexHome);
            Assert.Equal(7, loaded.AutoRefreshMinutes);
            Assert.Equal(AccountManager.Core.Accounts.SwitchTarget.Codex, loaded.SwitchTarget);
            store.Save(loaded);
            Assert.DoesNotContain("SwitchCodexCliToo", File.ReadAllText(path)); // the legacy flag is dropped on the next save
            Assert.Contains("\"SwitchTarget\": \"Codex\"", File.ReadAllText(path));

            loaded.SwitchTarget = AccountManager.Core.Accounts.SwitchTarget.OpenCode;
            store.Save(loaded);
            Assert.Equal(AccountManager.Core.Accounts.SwitchTarget.OpenCode, store.Load().SwitchTarget);
        }
        finally { try { File.Delete(path); } catch { /* best effort */ } }
    }

    [AvaloniaTheory]
    [InlineData("上传到云端", SettingsAction.Upload)]
    [InlineData("从云端下载", SettingsAction.Download)]
    public async Task SettingsDialogSyncButtons_ReturnTheChosenAction(string button, SettingsAction expected)
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var pending = SettingsDialog.ShowAsync(owner, new SettingsInput
            {
                WebDavUrl = "https://dav.example.com/dav/",
                WebDavUsername = "alice@example.com",
                WebDavPasswordStored = true,
            });
            var dialog = owner.OwnedWindows.OfType<SettingsDialog>().Single();
            dialog.UpdateLayout();

            Click(dialog, button);
            var result = await pending;
            Assert.NotNull(result);
            Assert.Equal(expected, result!.Action);
        }
        finally { owner.Close(); }
    }

    // ── Provider templates: the editable name dropdown, the hint line and the Fast tick ──────────

    private static async Task<(Window Owner, ApiConfigDialog Dialog, Task<ApiConfigResult?> Pending)> OpenEditorAsync(ApiConfigInput input)
    {
        var owner = new Window();
        owner.Show();
        var pending = ApiConfigDialog.ShowAsync(owner, input);
        await Task.Yield();
        return (owner, owner.OwnedWindows.OfType<ApiConfigDialog>().Single(), pending);
    }

    [AvaloniaFact]
    public async Task EditorShowsTheStoredAddressUntouchedAndPickingATemplateFillsOnlyEmptyFields()
    {
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            ProviderId = "id", DisplayName = "Mine", BaseUrl = "https://gw.example.test/v1", Models = new[] { "m" }, HasCredential = true,
        });
        try
        {
            var name = dialog.FindControl<ComboBox>("NameBox")!;
            var url = dialog.FindControl<TextBox>("BaseUrlBox")!;
            var models = dialog.FindControl<TextBox>("ModelsBox")!;
            Assert.Contains("阿里 Token Plan", name.Items.OfType<string>());
            Assert.Equal("Mine", name.Text);
            Assert.Equal("https://gw.example.test/v1", url.Text);
            Assert.Null(name.SelectedItem); // nothing is applied until a template is picked

            name.SelectedItem = "火山 Coding Plan";
            Assert.Equal("火山 Coding Plan", name.Text);
            Assert.Equal("https://gw.example.test/v1", url.Text); // non-empty: left alone
            Assert.Equal("m", models.Text);
            Assert.False(dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked); // protocol only follows a filled-in URL

            url.Text = "";
            models.Text = "";
            name.SelectedItem = null;
            name.SelectedItem = "OpenAI";
            Assert.Equal("https://api.openai.com/v1", url.Text);
            Assert.Equal("gpt-6.2-astra", models.Text!.Split('\n', '\r').First(l => l.Length > 0));
            Assert.True(dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked);
            Assert.Contains("xhigh", dialog.FindControl<TextBlock>("AutoConfigText")!.Text);
            Assert.True(dialog.FindControl<CheckBox>("FastBox")!.IsVisible);
        }
        finally { dialog.Close(); owner.Close(); }
        _ = await pending;
    }

    [AvaloniaFact]
    public async Task AliTemplateKeepsOfflineVisionDefaultsAndAllowsAnonymousDiscovery()
    {
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            Title = "Example",
            ReadPlanGuideAsync = (_, _) => Task.FromResult<ModelQueryResult?>(null),
            QueryModelsAsync = (_, _, _, _) => throw new InvalidOperationException(),
        });
        try
        {
            dialog.FindControl<ComboBox>("NameBox")!.SelectedItem = "阿里 Token Plan";
            Assert.True(dialog.FindControl<Button>("QueryButton")!.IsEnabled);
            Assert.False(dialog.FindControl<CheckBox>("LatestGptBox")!.IsVisible);
            Assert.False(dialog.FindControl<CheckBox>("FastBox")!.IsVisible);
            Click(dialog, "保存");
            var result = Assert.IsType<ApiConfigResult>(await pending);
            Assert.Equal("https://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", result.BaseUrl);
            Assert.True(result.UseResponses);
            Assert.Equal("auto", result.Models.First());
            Assert.Contains("qwen4-max", result.VisionModels);
            Assert.DoesNotContain("auto", result.VisionModels);
        }
        finally { dialog.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EditorTemplateRefreshUsesDocumentModelsAndLimitsWithoutQueryStatus()
    {
        var guide = new TaskCompletionSource<ModelQueryResult?>();
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            Title = "Example",
            ReadPlanGuideAsync = (url, _) =>
            {
                Assert.Equal("https://ark.cn-beijing.volces.com/api/plan/v3", url);
                return guide.Task;
            },
        });
        try
        {
            dialog.FindControl<ComboBox>("NameBox")!.SelectedItem = "火山 Agent Plan";
            var models = dialog.FindControl<TextBox>("ModelsBox")!;
            Assert.StartsWith("ark-code-latest", models.Text);
            var properties = new ModelQueryProperties(256000, 128000, true);
            guide.SetResult(new(["document-model"], "test", new Dictionary<string, ModelQueryProperties> { ["document-model"] = properties }));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("document-model", models.Text);
            Assert.True(string.IsNullOrEmpty(dialog.FindControl<TextBlock>("QueryStatus")!.Text));
            Click(dialog, "保存");
            var result = Assert.IsType<ApiConfigResult>(await pending);
            Assert.Equal(new[] { "document-model" }, result.Models);
            Assert.Contains("document-model", result.VisionModels);
            Assert.Equal(properties, result.QueriedLimits!["document-model"]);
        }
        finally { dialog.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task TypingACustomProviderNameStillWorks()
    {
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            ProviderId = "id", DisplayName = "Mine", BaseUrl = "https://gw.example.test/v1", Models = new[] { "m" }, HasCredential = true,
        });
        try
        {
            dialog.FindControl<ComboBox>("NameBox")!.Text = "我的网关";
            Click(dialog, "保存");
            var result = await pending;
            Assert.Equal("我的网关", result!.DisplayName);
            Assert.False(result.Fast);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task TypingOnlyPartOfATemplateNameAppliesNothing()
    {
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            ProviderId = "id", DisplayName = "Mine", BaseUrl = "https://gw.example.test/v1", Models = new[] { "m" }, HasCredential = true,
        });
        try
        {
            dialog.FindControl<TextBox>("BaseUrlBox")!.Text = "";
            // (Avalonia selects the item when the typed text equals it exactly, which counts as picking it.)
            dialog.FindControl<ComboBox>("NameBox")!.Text = "OpenA";
            dialog.UpdateLayout();
            Assert.Equal(string.Empty, dialog.FindControl<TextBox>("BaseUrlBox")!.Text);
            Assert.Equal("m", dialog.FindControl<TextBox>("ModelsBox")!.Text);
        }
        finally { dialog.Close(); owner.Close(); }
        _ = await pending;
    }

    [AvaloniaFact]
    public async Task FastTickIsOfferedOnlyForTheOfficialOpenAiEndpointAndStartsFromTheStoredTwins()
    {
        var (owner, dialog, pending) = await OpenEditorAsync(new ApiConfigInput
        {
            ProviderId = "id", DisplayName = "OpenAI", BaseUrl = "https://api.openai.com/v1", Models = new[] { "gpt-6-astra" },
            UseResponses = true, HasCredential = true, HasFast = true,
        });
        try
        {
            var fast = dialog.FindControl<CheckBox>("FastBox")!;
            Assert.True(fast.IsVisible);
            Assert.True(fast.IsChecked);
            dialog.FindControl<TextBox>("BaseUrlBox")!.Text = "https://gw.example.test/v1";
            Assert.False(fast.IsVisible);
            Assert.Equal(string.Empty, dialog.FindControl<TextBlock>("AutoConfigText")!.Text);
            dialog.FindControl<TextBox>("BaseUrlBox")!.Text = "https://api.openai.com/v1";
            dialog.FindControl<RadioButton>("ChatRadio")!.IsChecked = true;
            Assert.False(fast.IsVisible);
            dialog.FindControl<RadioButton>("ResponsesRadio")!.IsChecked = true;
            Assert.True(fast.IsVisible);
            Click(dialog, "保存");
            var result = await pending;
            Assert.True(result!.Fast);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task AddingFromATemplateFillsTheFormAndPassesTheFastTick()
    {
        var services = new FakeAddServices();
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null), _ => throw new InvalidOperationException("No browser in tests"));
        var dialog = new AddAccountDialog { DataContext = vm };
        dialog.Show();
        try
        {
            vm.SelectedTabIndex = 1;
            dialog.UpdateLayout();
            Assert.False(vm.ShowFastOption);
            var combo = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.True(combo.IsEditable);

            combo.SelectedItem = "OpenAI";
            dialog.UpdateLayout();
            Assert.Equal("OpenAI", vm.DisplayName);
            Assert.Equal("https://api.openai.com/v1", vm.BaseUrl);
            Assert.StartsWith("gpt-6.2-astra", vm.ModelsText);
            Assert.True(vm.UseResponses);
            Assert.Equal(string.Empty, vm.ApiKey); // the key is never touched
            Assert.True(vm.ShowFastOption);
            Assert.True(vm.UseFast);
            Assert.Contains("max", vm.AutoConfigHint);
            Assert.Contains(dialog.GetVisualDescendants().OfType<CheckBox>(), c => c.IsVisible && c.Content?.ToString()?.StartsWith("OpenCode Fast") == true);

            vm.ApiKey = "fake-key";
            await vm.SaveApiCommand.ExecuteAsync(null);
            Assert.True(services.Fast);
            Assert.Equal(1, services.Writes);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("火山 Coding Plan", "coding", false)]
    [InlineData("火山 Agent Plan", "plan", true)]
    [InlineData("阿里 Token Plan", "ali", false)]
    public async Task AddTemplateRefreshReplacesOnlyTheUntouchedFallback(string name, string route, bool editModels)
    {
        var guide = new TaskCompletionSource<ModelQueryResult?>();
        var services = new FakeAddServices
        {
            ReadGuide = (url, _) =>
            {
                Assert.Equal(route == "ali" ? "https://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1" :
                    $"https://ark.cn-beijing.volces.com/api/{route}/v3", url);
                return guide.Task;
            },
        };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null)) { SelectedTabIndex = 1 };
        var status = vm.StatusText;
        vm.SelectedTemplate = name;
        Assert.StartsWith(route == "ali" ? "auto" : "ark-code-latest", vm.ModelsText);
        if (editModels) { vm.ModelsText = "my-model"; }

        var properties = new ModelQueryProperties(256000, 128000, true);
        guide.SetResult(new(["document-model"], "test", new Dictionary<string, ModelQueryProperties> { ["document-model"] = properties }));
        Dispatcher.UIThread.RunJobs();
        var expected = editModels ? "my-model" : "document-model";
        Assert.Equal(expected, vm.ModelsText);
        Assert.Equal(!editModels, Assert.Single(vm.VisionModels).IsChecked);
        Assert.Equal(status, vm.StatusText);
        Assert.Empty(vm.ErrorText);

        vm.ApiKey = "fake-key";
        await vm.SaveApiCommand.ExecuteAsync(null);
        Assert.Equal(new[] { expected }, services.Models);
        if (editModels) { Assert.Null(services.QueriedLimits); }
        else { Assert.Equal(properties, services.QueriedLimits!["document-model"]); }
    }

    [AvaloniaFact]
    public async Task ChangingAddTemplateCancelsAndDiscardsItsOldGuide()
    {
        var guide = new TaskCompletionSource<ModelQueryResult?>();
        CancellationToken token = default;
        var services = new FakeAddServices { ReadGuide = (_, ct) => { token = ct; return guide.Task; } };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null)) { SelectedTabIndex = 1 };
        vm.SelectedTemplate = "火山 Coding Plan";
        var fallback = vm.ModelsText;

        vm.SelectedTemplate = "火山 Agent Plan";
        Assert.True(token.IsCancellationRequested);
        guide.SetResult(new(["stale-model"], "test"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(fallback, vm.ModelsText);
    }

    [AvaloniaFact]
    public async Task MissingAddTemplateGuideKeepsFallbackWithoutAnError()
    {
        var guide = new TaskCompletionSource<ModelQueryResult?>();
        var services = new FakeAddServices { ReadGuide = (_, _) => guide.Task };
        await using var vm = new AddAccountViewModel(services, new DialogService(() => null)) { SelectedTabIndex = 1 };
        vm.SelectedTemplate = "火山 Agent Plan";
        var fallback = vm.ModelsText;
        Assert.StartsWith("ark-code-latest", fallback);

        guide.SetResult(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(fallback, vm.ModelsText);
        Assert.Empty(vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task PickingATemplateInTheAddFormKeepsWhatWasAlreadyTyped()
    {
        await using var vm = new AddAccountViewModel(new FakeAddServices(), new DialogService(() => null), _ => throw new InvalidOperationException("No browser in tests"))
        {
            BaseUrl = "https://gw.example.test/v1", ModelsText = "mine", UseResponses = false,
        };
        vm.SelectedTemplate = "火山 Agent Plan";
        Assert.Equal("火山 Agent Plan", vm.DisplayName);
        Assert.Equal("https://gw.example.test/v1", vm.BaseUrl);
        Assert.Equal("mine", vm.ModelsText);
        Assert.False(vm.UseResponses);
        Assert.False(vm.ShowFastOption);
    }

    internal static void CapturePreview(Window dialog, string name)
    {
        var directory = Environment.GetEnvironmentVariable("ACCOUNT_MANAGER_UI_PREVIEW_DIR");
        if (string.IsNullOrWhiteSpace(directory)) { return; }
        Directory.CreateDirectory(directory);
        using var bitmap = dialog.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        bitmap.Save(Path.Combine(directory, name));
    }

    private sealed class FakeAddServices : IAddAccountServices
    {
        public SecretRegistry Secrets { get; } = new(false);
        public List<bool> Recommendations { get; } = [];
        public ModelQueryResult QueryResult = new(["gpt-example", "gpt-example-fast"], "test");
        public Func<string?, CancellationToken, Task<ModelQueryResult?>>? ReadGuide;
        public Task<ModelQueryResult?> ReadPlanGuideAsync(string? baseUrl, CancellationToken ct)
            => ReadGuide?.Invoke(baseUrl, ct) ?? throw new InvalidOperationException("Unexpected plan guide request");
        public Task<ModelQueryResult> QueryModelsAsync(string url, string key, bool recommended, CancellationToken ct)
        {
            Recommendations.Add(recommended);
            return Task.FromResult(QueryResult);
        }
        public int Writes;
        public bool UseResponses;
        public bool Fast;
        public IReadOnlyList<string> Models = Array.Empty<string>();
        public IReadOnlySet<string>? VisionModels;
        public IReadOnlyDictionary<string, ModelQueryProperties>? QueriedLimits;
        public Task? WaitBeforeSave;

        /// <summary>Set true to let the synthetic OAuth session be created in Task 5 tests.</summary>
        public bool OAuthAvailable;

        /// <summary>Synthetic in-flight session for the Task 5 seam; never a real loopback listener.</summary>
        public IBrowserOAuthSession? PendingSession;

        /// <summary>Retained production API; the fake must never start a real OAuth service.</summary>
        public CodexOAuthService CreateOAuthService()
            => throw new InvalidOperationException("No real OAuth in UI tests");

        public IBrowserOAuthSession StartBrowserOAuthSession()
            => PendingSession ?? throw new InvalidOperationException("No real OAuth in UI tests");

        public Task<CodexAddPreview> PreviewCodexAuthorizationAsync(JsonObject account) => throw new InvalidOperationException();
        public Task<AccountAddResult> SaveCodexAuthorizationAsync(CodexAddPreview preview, bool replaceExisting) => throw new InvalidOperationException();
        public async Task<AccountAddResult> CreateApiProviderAsync(string id, string name, string url, IReadOnlyList<string> models, string key, bool useResponses, bool fast,
            IReadOnlySet<string>? visionModels, IReadOnlyDictionary<string, ModelQueryProperties>? queriedLimits)
        {
            Writes++;
            Models = models;
            UseResponses = useResponses;
            Fast = fast;
            VisionModels = visionModels;
            QueriedLimits = queriedLimits;
            if (WaitBeforeSave is not null) { await WaitBeforeSave; }
            return new AccountAddResult { Saved = true, ProviderID = id, Label = name };
        }
    }

    /// <summary>
    /// Minimal synthetic pending authorization. The callback always fails and the completion never
    /// resolves, so the view model keeps the session alive without any real network or listener.
    /// </summary>
    private sealed class FakeBrowserOAuthSession : IBrowserOAuthSession
    {
        private readonly TaskCompletionSource<JsonObject> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeBrowserOAuthSession(string authorizationUrl) => AuthorizationUrl = authorizationUrl;

        public string AuthorizationUrl { get; }

        public bool Disposed { get; private set; }

        public Task<JsonObject> Completion => _completion.Task;

        public Task SubmitCallbackAsync(string callbackUrl)
            => Task.FromException(new InvalidOperationException("callback rejected in tests"));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _completion.TrySetException(new OperationCanceledException());
            return ValueTask.CompletedTask;
        }
    }

    private static void Click(Window dialog, string content)
        => dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == content)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
