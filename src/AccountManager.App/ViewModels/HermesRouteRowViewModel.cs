using AccountManager.Core.Hermes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed record HermesSectionRowViewModel(string Title);

public sealed record HermesModelChoice(string Model, string? OccupiedBy)
{
    public string Label => OccupiedBy is null ? Model : $"{Model} · {OccupiedBy}";
    public bool IsSelectable => OccupiedBy is null;
}

public sealed partial class HermesRouteRowViewModel : ObservableObject
{
    private static readonly string[] StrategyNames = HermesInlineDraft.Strategies.Select(s => s.Name).ToArray();
    private readonly MainWindowViewModel _owner;
    private HermesRouteProvider _provider;
    private int _index;
    private int _routeCount;
    private AccountRowViewModel? _api;
    private IReadOnlyList<HermesModelChoice> _choices = [];
    private IReadOnlyList<(HermesInlineDraft.RouteSlot Slot, string Badge)> _occupied = [];
    private string _selectedModel = "";

    internal HermesRouteRowViewModel(MainWindowViewModel owner, string key, HermesRouteProvider provider, HermesInlineDraft.RouteSlot? slot)
    {
        _owner = owner;
        Key = key;
        _provider = provider;
        Slot = slot;
    }

    internal HermesInlineDraft.RouteSlot? Slot { get; }
    internal string Key { get; }
    internal string Provider => _provider.Provider;
    public AccountRowViewModel? Api => _api;
    public bool IsApi => Api is not null;
    public bool IsPool => Key == HermesInlineDraft.Codex;
    public bool IsActive => Slot is not null;
    public bool IsPrimary => IsActive && _index == 0;
    public bool ShowPoolDisclosure => IsPool && !IsActive;
    public SubscriptionPoolRowViewModel PoolDisclosure => _owner.HermesPoolRow;
    public string Title => IsPool ? PoolDisclosure.Title : Api?.Title ?? _provider.Label;
    public string Detail => IsPool ? IsActive ? HermesInlineDraft.Codex : PoolDisclosure.Detail
        : Api is { } api ? api.Row.BaseUrl + (api.IsApiWritten ? "" : " · 未写入 Hermes") : _provider.PoolId;
    public bool IsModelReferenced => !IsPool && !IsApi && _provider.UsedByModels.Count > 0;
    public string Tag => IsPool ? "" : IsApi ? "API" : IsModelReferenced ? "在用" : "Hermes";
    public string? TagTip => IsModelReferenced ? "Hermes 切换到这些模型时使用：" + string.Join("、", _provider.UsedByModels) : null;
    internal static string BadgeAt(int index) => index == 0 ? "主力" : $"备用 {index}";
    public string Badge => IsActive ? BadgeAt(_index) : "";
    public string BadgeTip => IsPrimary ? "Hermes 先用这个供应商" : "前面的都不可用时才用；API 可能按量计费";
    public bool CanDrag => IsActive && _routeCount > 1;
    public bool CanMoveUp => CanDrag && _index > 0;
    public bool CanMoveDown => CanDrag && _index + 1 < _routeCount;
    public bool CanSetPrimary => IsActive && !IsPrimary;
    public bool CanRemove => IsActive && !IsPrimary;
    public bool CanAdd => !IsActive && _owner.PoolAvailable && (!IsApi || Api!.CanWriteApi)
        && (!IsPool || _occupied.Count == 0) && !string.IsNullOrWhiteSpace(SelectedModel)
        && (IsPool || IsActive || OccupiedBy(SelectedModel) is null);
    // Every model of a candidate row is already ordered: keep showing where one sits instead of a blank box.
    public bool CanPickModel => IsActive || IsPool || Models.Any(m => m.IsSelectable);
    // A disabled ComboBox item cannot stay selected, so list where each model sits instead.
    public bool ShowModelPicker => !NeedsModelInput && CanPickModel;
    public string AddedModelsText => CanPickModel || NeedsModelInput ? "" : string.Join("、", Models.Select(m => m.Label));
    public string AddLabel => IsPool && _occupied.Count > 0
        ? _occupied[0].Badge == "主力" ? "已设为主力" : $"已设{_occupied[0].Badge}"
        : Models.Count > 0 && Models.All(m => !m.IsSelectable) ? "已全部加入"
        : _routeCount == 0 ? "设为主力" : "加为备用";
    public bool CanWriteOnly => !IsActive && Api is { CanWriteApi: true, IsApiWritten: false } && _owner.PoolAvailable;
    public bool ShowMenu => IsActive || IsApi;
    public bool ShowModel => IsActive || !IsPool || _occupied.Count == 0;
    public string PoolModelText => IsPool && !IsActive && _occupied.Count > 0 ? _occupied[0].Slot.Route.Model : "";
    public bool NeedsModelInput => !IsPool && !IsApi && _provider.Models.Count == 0;
    public IReadOnlyList<HermesModelChoice> Models => _choices;
    public HermesModelChoice? SelectedChoice
    {
        get => Models.FirstOrDefault(m => ModelComparer.Equals(m.Model, SelectedModel));
        set { if (value is { IsSelectable: true }) SelectedModel = value.Model; }
    }

    private static StringComparer ModelComparer => HermesInlineDraft.ModelComparer;
    public string SelectedModel
    {
        get => Slot?.Route.Model ?? _selectedModel;
        set
        {
            if (value is null || !ShowModel || !_owner.CanEditHermes(this)) return;
            var model = value.Trim();
            if (!NeedsModelInput)
            {
                var option = Models.FirstOrDefault(m => m.IsSelectable && ModelComparer.Equals(m.Model, model));
                if (option is null) return;
                model = option.Model;
            }
            if (model == SelectedModel || OccupiedBy(model) is not null) return;
            if (Slot is { } slot)
            {
                slot.Route = slot.Route with { Model = model };
                _owner.HermesModelChanged(this);
            }
            else
            {
                _selectedModel = model;
                if (IsPool) _owner.HermesModelChanged(this);
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedChoice));
                OnPropertyChanged(nameof(CanAdd));
                AddCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool ShowStrategy => IsPool && !IsActive && _owner.PoolAvailable;
    public IReadOnlyList<string> Strategies => StrategyNames;
    public string SelectedStrategy
    {
        get => HermesInlineDraft.Strategies.First(s => s.Id == _owner.HermesStrategy).Name;
        set
        {
            foreach (var entry in HermesInlineDraft.Strategies)
                if (entry.Name == value) { _owner.SetHermesStrategy(this, entry.Id); break; }
        }
    }
    public string StrategyTip => HermesInlineDraft.Strategies.First(s => s.Id == _owner.HermesStrategy).Hint + "；只有按优先顺序时才能调整账号顺序";

    private string? OccupiedBy(string model)
    {
        foreach (var (slot, badge) in _occupied)
            if (slot != Slot && ModelComparer.Equals(slot.Route.Model, model)) return badge;
        return null;
    }

    internal void Update(HermesRouteProvider provider, AccountRowViewModel? api, int index, int count,
        IReadOnlyList<(HermesInlineDraft.RouteSlot Slot, string Badge)> occupied, string poolModel)
    {
        _provider = provider;
        _api = api;
        _index = index;
        _routeCount = count;
        _occupied = occupied;
        var choices = new List<HermesModelChoice>();
        var ids = new HashSet<string>(ModelComparer);
        var current = IsPool && !IsActive ? poolModel : SelectedModel;
        foreach (var model in Api?.Row.ModelIds ?? provider.Models)
            AddChoice(ModelComparer.Equals(current, model) ? current : model);
        if (IsActive || IsPool) AddChoice(current);
        if (Slot is { } slot) AddChoice(slot.OriginalModel);
        foreach (var entry in occupied) AddChoice(entry.Slot.Route.Model);

        if (!IsActive)
            _selectedModel = IsPool && occupied.Count > 0 ? occupied[0].Slot.Route.Model
                : NeedsModelInput ? OccupiedBy(current) is null ? current : ""
                : choices.FirstOrDefault(m => m.IsSelectable && ModelComparer.Equals(m.Model, current))?.Model
                    ?? choices.FirstOrDefault(m => m.IsSelectable)?.Model ?? choices.FirstOrDefault()?.Model ?? "";
        if (!_choices.SequenceEqual(choices))
        {
            _choices = choices;
            OnPropertyChanged(nameof(Models));
        }
        OnPropertyChanged(string.Empty);
        AddCommand.NotifyCanExecuteChanged();

        void AddChoice(string model)
        {
            if (model.Length > 0 && ids.Add(model)) choices.Add(new(model, OccupiedBy(model)));
        }
    }

    [RelayCommand(CanExecute = nameof(CanAdd))] private void Add() => _owner.AddHermesRoute(this);
    [RelayCommand] private void MoveUp() => _owner.MoveHermesRoute(this, -1);
    [RelayCommand] private void MoveDown() => _owner.MoveHermesRoute(this, 1);
    [RelayCommand] private void SetPrimary() => _owner.SetHermesPrimary(this);
    [RelayCommand] private void Remove() => _owner.RemoveHermesRoute(this);
}
