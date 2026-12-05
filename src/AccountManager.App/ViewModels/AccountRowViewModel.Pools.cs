using System.Globalization;
using AccountManager.Core.Accounts;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed partial class AccountRowViewModel
{
    private MainWindowViewModel? _poolOwner;
    private readonly record struct PoolPresentation(SwitchTarget Target, int Rank, int Total, PoolRule Rule, string Default,
        bool Eligible, bool CanLeave);
    private PoolPresentation _poolView;
    private bool InPoolView => _poolView.Target is SwitchTarget.Omp or SwitchTarget.Hermes;
    internal int PoolListIndex { get; set; } = -1;
    public string PoolLeaveLabel => _poolView.Target == SwitchTarget.Hermes ? "取消加入 Hermes 池" : "移出 OMP 池";
    public string PoolLeaveHint => InPoolView ? $"只是不交给 {_poolView.Target.Display()} 用，账号还在" : "";

    public bool InPool => IsCodex && _poolView.Rank > 0;
    public int PoolRank => _poolView.Target == SwitchTarget.Omp ? _poolView.Rank : 0;
    public bool ShowPoolRank => PoolRank > 0;
    public bool IsOutsidePool => InPoolView && IsCodex && !InPool;
    public bool CanJoinPool => IsCodex && _poolView.Eligible && !InPool;
    public bool CanLeavePool => InPool && _poolView.CanLeave;
    public bool CanMovePoolUp => ShowPoolRank && PoolRank > 1;
    public bool CanMovePoolDown => ShowPoolRank && PoolRank < _poolView.Total;
    public string PoolReserveText => _poolView.Rule.Reserve?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string PoolReclaimText => _poolView.Rule.Reclaim?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string PoolRuleText => _poolView.Rule == default ? "默认" :
        $"留{(_poolView.Rule.Reserve.HasValue ? PoolReserveText : _poolView.Default)}%" + (_poolView.Rule.Reclaim.HasValue ? $" 回{PoolReclaimText}%" : "");

    internal void SetPool(MainWindowViewModel owner, int rank, int total, PoolRule rule, bool eligible, bool canLeave)
    {
        _poolOwner = owner;
        var presentation = new PoolPresentation(owner.SelectedSwitchTarget, rank, total, rule, owner.DefaultReserveText,
            eligible, canLeave);
        if (_poolView == presentation) return;
        _poolView = presentation;
        OnPropertyChanged(nameof(PoolLeaveLabel));
        OnPropertyChanged(nameof(PoolLeaveHint));
        OnPropertyChanged(nameof(InPool));
        OnPropertyChanged(nameof(PoolRank));
        OnPropertyChanged(nameof(ShowPoolRank));
        OnPropertyChanged(nameof(IsOutsidePool));
        OnPropertyChanged(nameof(CanJoinPool));
        OnPropertyChanged(nameof(CanLeavePool));
        OnPropertyChanged(nameof(CanMovePoolUp));
        OnPropertyChanged(nameof(CanMovePoolDown));
        OnPropertyChanged(nameof(PoolReserveText));
        OnPropertyChanged(nameof(PoolReclaimText));
        OnPropertyChanged(nameof(PoolRuleText));
    }

    public string TrySetPoolRule(string reserve, string reclaim) => _poolOwner?.SetPoolRule(this, reserve, reclaim) ?? "未读取 OMP 账号池。";

    [RelayCommand] private void JoinPool() => _poolOwner?.JoinPool(this);
    [RelayCommand] private void LeavePool() => _poolOwner?.LeavePool(this);
    [RelayCommand] private void MovePoolUp() => _poolOwner?.MovePoolBy(this, -1);
    [RelayCommand] private void MovePoolDown() => _poolOwner?.MovePoolBy(this, 1);
}
