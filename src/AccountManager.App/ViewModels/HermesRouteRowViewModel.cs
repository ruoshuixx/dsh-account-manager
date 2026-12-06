using AccountManager.Core.Hermes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed partial class HermesRouteRowViewModel : ObservableObject
{
    private static readonly string[] StrategyNames = HermesInlineDraft.Strategies.Select(s => s.Name).ToArray();
    private readonly MainWindowViewModel _owner;
    private HermesRouteProvider _provider;
    private int _index = -1;
    private int _routeCount;
    private bool _hasPrimary;
    private AccountRowViewModel? _api;
    private IReadOnlyList<string> _choices = [];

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
    public bool IsPrimary => IsActive && _hasPrimary && _index == 0;
    public string Title => IsPool ? "Codex 订阅池" : Api?.Title ?? _provider.Label;
    public string Detail => IsPool ? $"{_owner.PoolMemberCount} 个号在池 · openai-codex"
        : Api is { } api ? api.Row.BaseUrl + (api.IsApiWritten ? "" : " · 未写入 Hermes") : _provider.PoolId;
    public bool IsModelReferenced => !IsPool && !IsApi && _provider.UsedByModels.Count > 0;
    public string Tag => IsPool ? "" : IsApi ? "API" : IsModelReferenced ? "在用" : "Hermes";
    public string? TagTip => IsModelReferenced ? "Hermes 切换到这些模型时使用：" + string.Join("、", _provider.UsedByModels) : null;
    public string Badge => IsActive ? IsPrimary ? "主力" : $"备用 {_index + (_hasPrimary ? 0 : 1)}" : "";
    public string BadgeTip => IsPrimary ? "Hermes 先用这个供应商" : "前面的都不可用时才用；API 可能按量计费";
    public bool CanDrag => IsActive && _routeCount > 1;
    public bool CanMoveUp => CanDrag && _index > 0;
    public bool CanMoveDown => CanDrag && _index + 1 < _routeCount;
    public bool CanSetPrimary => IsActive && !IsPrimary;
    public bool CanRemove => IsActive && !IsPrimary && _routeCount > 1;
    public bool CanAdd => !IsActive && _owner.PoolAvailable && (!IsApi || Api!.CanWriteApi);
    public string AddLabel => "加为备用";
    public bool CanWriteOnly => !IsActive && Api is { CanWriteApi: true, IsApiWritten: false } && _owner.PoolAvailable;
    public bool ShowMenu => IsActive || IsApi;
    public bool ShowModel => IsActive;
    public bool NeedsModelInput => IsActive && !IsPool && !IsApi && _provider.Models.Count == 0;
    public IReadOnlyList<string> Models => _choices;
    public string SelectedModel
    {
        get => Slot?.Route.Model ?? "";
        set
        {
            if (Slot is not { } slot || value is null || value == slot.Route.Model || !_owner.CanEditHermes(this)) return;
            if (!NeedsModelInput && !_choices.Contains(value, StringComparer.Ordinal)) return;
            slot.Route = slot.Route with { Model = value };
            OnPropertyChanged();
            _owner.UpdatePoolState();
        }
    }

    public bool ShowStrategy => IsPool && _owner.PoolAvailable;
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
    public string StrategyTip => HermesInlineDraft.Strategies.First(s => s.Id == _owner.HermesStrategy).Hint + "；只有按优先顺序时排序才起作用";

    internal void Update(HermesRouteProvider provider, AccountRowViewModel? api, int index, int count, bool primary)
    {
        _provider = provider;
        _api = api;
        _index = index;
        _routeCount = count;
        _hasPrimary = primary;
        var models = Api?.Row.ModelIds ?? provider.Models;
        var current = SelectedModel;
        if (current.Length > 0 && !models.Contains(current, StringComparer.Ordinal))
            models = [.. models, current];
        if (Slot is { OriginalModel.Length: > 0 } slot && !models.Contains(slot.OriginalModel, StringComparer.Ordinal))
            models = [.. models, slot.OriginalModel];
        if (!_choices.SequenceEqual(models))
        {
            _choices = models;
            OnPropertyChanged(nameof(Models));
        }
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand] private void Add() => _owner.AddHermesRoute(this);
    [RelayCommand] private void MoveUp() => _owner.MoveHermesRoute(this, -1);
    [RelayCommand] private void MoveDown() => _owner.MoveHermesRoute(this, 1);
    [RelayCommand] private void SetPrimary() => _owner.SetHermesPrimary(this);
    [RelayCommand] private void Remove() => _owner.RemoveHermesRoute(this);
}
