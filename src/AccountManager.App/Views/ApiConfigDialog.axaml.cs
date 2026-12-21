using AccountManager.App.Services;
using AccountManager.Core.Actions;
using AccountManager.Core.Dsh;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AccountManager.App.Views;

/// <summary>Editor for one API provider: name, protocol, baseURL, models and optional key rotation.</summary>
public partial class ApiConfigDialog : Window
{
    private ApiConfigInput? _input;
    private CancellationTokenSource? _query;
    private CancellationTokenSource? _planGuideQuery;
    private readonly HashSet<string> _visionModels = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, ModelQueryProperties>? _queriedLimits;

    public ApiConfigDialog()
    {
        InitializeComponent();
        NameBox.ItemsSource = ApiProviderTemplates.Names;
        NameBox.SelectionChanged += OnTemplatePicked;
        KeyBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { UpdateQueryButton(); } };
        Closed += (_, _) =>
        {
            _query?.Cancel();
            _planGuideQuery?.Cancel();
        };
        // Property notifications are synchronous (the TextChanged event is not), so the hints never lag behind the fields.
        BaseUrlBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { RefreshHints(); } };
        ModelsBox.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) { RebuildVisionModels(); } };
        ResponsesRadio.IsCheckedChanged += (_, _) => RefreshHints();
        DialogWindowBounds.KeepOnScreen(this);
    }

    // True while the dialog is being filled from the stored provider: nothing may be applied then.
    private bool _loading;

    public ApiConfigResult? Result { get; private set; }

    public static async Task<ApiConfigResult?> ShowAsync(Window owner, ApiConfigInput input)
    {
        var dialog = new ApiConfigDialog { _input = input };
        dialog.HeaderText.Text = "配置供应商：" + input.Title;
        dialog.ProviderText.Text = "供应商 ID：" + input.ProviderId;
        dialog._loading = true;
        dialog.NameBox.Text = string.IsNullOrWhiteSpace(input.DisplayName) ? input.Title : input.DisplayName;
        dialog.BaseUrlBox.Text = input.BaseUrl == "地址未配置" ? string.Empty : input.BaseUrl;
        dialog._visionModels.UnionWith(input.VisionModels);
        dialog.ModelsBox.Text = string.Join(Environment.NewLine, input.Models);
        dialog.ResponsesRadio.IsChecked = input.UseResponses;
        dialog.ChatRadio.IsChecked = !input.UseResponses;
        dialog.FastBox.IsChecked = input.HasFast;
        dialog.RefreshHints();
        dialog._loading = false;
        dialog.KeyBox.IsEnabled = true;
        dialog.KeyBox.Watermark = input.HasCredential ? "留空保留当前密钥" : "该行没有本地密钥，可在此新建";
        dialog.HintText.Text = input.HasCredential
            ? "留空保留现有密钥；填写新密钥会替换本地密钥。"
            : "当前供应商没有本地密钥；填写后会保存在管理器本地。";
        DialogWindowBounds.Fit(dialog, owner, center: true);
        await dialog.ShowDialog(owner);
        return dialog.Result;
    }

    /// <summary>Picking a template (not typing) fills the empty fields; see <see cref="ApiProviderTemplates.Apply"/>.</summary>
    private void OnTemplatePicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) { return; }
        _planGuideQuery?.Cancel();
        if (e.AddedItems.Count == 0 || ApiProviderTemplates.Find(e.AddedItems[0] as string) is not { } template) { return; }
        var modelsWereEmpty = string.IsNullOrWhiteSpace(ModelsBox.Text);
        var applied = ApiProviderTemplates.Apply(template, BaseUrlBox.Text, ModelsBox.Text, ResponsesRadio.IsChecked == true);
        NameBox.Text = applied.Name;
        BaseUrlBox.Text = applied.BaseUrl;
        if (modelsWereEmpty && AliTokenPlan.Matches(applied.BaseUrl))
        {
            foreach (var id in template.Models)
                if (ModelVariantBuilder.SupportsImagesByDefault(id, applied.UseResponses, applied.BaseUrl)) { _visionModels.Add(id); }
        }
        ModelsBox.Text = applied.Models;
        ResponsesRadio.IsChecked = applied.UseResponses;
        ChatRadio.IsChecked = !applied.UseResponses;
        RefreshHints();
        if (modelsWereEmpty && OfficialModelList.HasPlanGuide(template.BaseUrl) &&
            OfficialModelList.MatchBase(applied.BaseUrl)?.AbsoluteUri == template.BaseUrl && _input?.ReadPlanGuideAsync is { } readGuide)
        {
            _ = RefreshPlanModelsAsync(template, applied.Models, readGuide);
        }
    }

    private async Task RefreshPlanModelsAsync(ApiProviderTemplate template, string fallback,
        Func<string, CancellationToken, Task<ModelQueryResult?>> readGuide)
    {
        using var query = new CancellationTokenSource();
        _planGuideQuery = query;
        try
        {
            var result = await readGuide(template.BaseUrl, query.Token);
            if (result is not null && !query.IsCancellationRequested && Equals(NameBox.SelectedItem, template.Name) &&
                OfficialModelList.MatchBase(BaseUrlBox.Text)?.AbsoluteUri == template.BaseUrl && ModelsBox.Text == fallback)
            {
                ApplyModelQueryResult(result);
            }
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        finally { if (_planGuideQuery == query) { _planGuideQuery = null; } }
    }

    private bool FastOffered => ApiFastTwins.Qualifies(BaseUrlBox.Text?.Trim(), ResponsesRadio.IsChecked == true);

    /// <summary>The auto-configuration hint under the models box and the Fast tick follow the address and protocol.</summary>
    private void RefreshHints()
    {
        UpdateQueryButton();
        AutoConfigText.Text = ApiProviderTemplates.AutoConfigHint(BaseUrlBox.Text?.Trim(), ResponsesRadio.IsChecked == true);
        AutoConfigText.IsVisible = !string.IsNullOrEmpty(AutoConfigText.Text);
        FastBox.IsVisible = FastOffered;
    }

    private void UpdateQueryButton()
    {
        var target = OfficialModelList.MatchBase(BaseUrlBox.Text);
        var openAi = OpenAiModelFilter.AppliesTo(target);
        var arkPlan = ModelVariantBuilder.IsArkPlanEndpoint(target?.AbsoluteUri);
        LatestGptBox.IsVisible = openAi || arkPlan;
        LatestGptBox.Content = arkPlan ? "仅推荐模型（火山限时优惠）" : "仅推荐模型（按 OpenAI 官方选型指南）";
        QueryButton.IsEnabled = _input?.QueryModelsAsync is not null && target is not null &&
            (AliTokenPlan.Matches(target.AbsoluteUri) || !string.IsNullOrWhiteSpace(KeyBox.Text) ||
             (_input.HasCredential && OfficialModelList.MatchBase(_input.BaseUrl) == target));
    }

    private void RebuildVisionModels()
    {
        VisionModelsPanel.Children.Clear();
        List<string> models;
        try { models = ApiProviderValidation.ParseModels(ModelsBox.Text); }
        catch (DshException) { return; } // The user can temporarily leave an invalid draft while editing.

        foreach (var model in models)
        {
            var box = new CheckBox { Content = model, IsChecked = _visionModels.Contains(model) };
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true) { _visionModels.Add(model); }
                else { _visionModels.Remove(model); }
            };
            VisionModelsPanel.Children.Add(box);
        }
    }

    private async void OnQuery(object? sender, RoutedEventArgs e)
    {
        if (_query is not null || _input?.QueryModelsAsync is not { } queryModels) { return; }
        _planGuideQuery?.Cancel();
        using var query = new CancellationTokenSource();
        _query = query;
        FormPanel.IsEnabled = SaveButton.IsEnabled = false;
        QueryStatus.Text = "正在查询官方模型列表 …";
        ErrorText.Text = string.Empty;
        try
        {
            var recommended = LatestGptBox.IsVisible && LatestGptBox.IsChecked == true;
            var result = await queryModels(BaseUrlBox.Text ?? string.Empty, KeyBox.Text ?? string.Empty, recommended, query.Token);
            if (query.IsCancellationRequested) { return; }
            ApplyModelQueryResult(result);
            QueryStatus.Text = $"{result.Source}：已填入 {result.Models.Count} 个模型。保存将移除未保留的旧条目。";
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (DshException ex) { QueryStatus.Text = "模型列表未更改。"; ErrorText.Text = ex.Message; }
        catch (Exception) { QueryStatus.Text = "查询失败，模型列表未更改。"; }
        finally { FormPanel.IsEnabled = SaveButton.IsEnabled = true; _query = null; }
    }

    private void ApplyModelQueryResult(ModelQueryResult result)
    {
        var modelText = string.Join(Environment.NewLine, result.Models);
        _queriedLimits = result.Properties;
        if (_queriedLimits is not null)
        {
            foreach (var model in result.Models)
            {
                if (!_queriedLimits.TryGetValue(model, out var properties) || properties.Image is not bool image) { continue; }
                if (image) { _visionModels.Add(model); }
                else { _visionModels.Remove(model); }
            }
        }
        if (ModelsBox.Text == modelText) { RebuildVisionModels(); }
        else { ModelsBox.Text = modelText; }
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        try
        {
            var models = ApiProviderValidation.ParseModels(ModelsBox.Text);
            Result = new ApiConfigResult
            {
                DisplayName = ApiProviderValidation.Name(NameBox.Text),
                BaseUrl = ApiProviderValidation.Endpoint(BaseUrlBox.Text),
                Models = models,
                VisionModels = models.Where(_visionModels.Contains).ToHashSet(StringComparer.Ordinal),
                QueriedLimits = _queriedLimits is null ? null : models.Where(_queriedLimits.ContainsKey)
                    .ToDictionary(model => model, model => _queriedLimits[model], StringComparer.Ordinal),
                UseResponses = ResponsesRadio.IsChecked == true,
                Fast = FastOffered && FastBox.IsChecked == true,
                NewKey = ApiProviderValidation.Key(KeyBox.Text, required: false),
            };
            KeyBox.Text = string.Empty;
            Close();
        }
        catch (DshException ex) { ErrorText.Text = ex.Message; }
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }
}
