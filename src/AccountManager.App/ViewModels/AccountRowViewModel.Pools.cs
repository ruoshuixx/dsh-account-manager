using System.Globalization;
using AccountManager.Core.Accounts;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed partial class AccountRowViewModel
{
    private MainWindowViewModel? _poolOwner;
    private readonly record struct PoolPresentation(SwitchTarget Target, int Rank, int Total, PoolRule Rule, string Default,
        bool Eligible, bool ShowJoin, bool CanLeave, bool Draggable, bool MoveUp, bool MoveDown, string? RankTip);
    private PoolPresentation _poolView;
    private bool InPoolView => _poolView.Target is SwitchTarget.Omp or SwitchTarget.Hermes;
    internal int PoolListIndex { get; set; } = -1;
    public bool IsHermesPoolRow => _poolView.Target == SwitchTarget.Hermes && IsCodex;
    public bool IsSubscriptionPoolAccount => InPoolView && IsCodex;
    public string PoolLeaveLabel => IsHermesPoolRow ? "移出 Hermes 池" : "移出 OMP 池";
    public string PoolLeaveHint => InPoolView ? $"只是不交给 {_poolView.Target.Display()} 用，账号还在" : "";
    public string? PoolJoinTip => !IsHermesPoolRow ? null : CanJoinPool ? "加入 Hermes 订阅池，排在最后" : "此档案继承主目录的订阅池，不能在此加入。";

    public bool InPool => IsCodex && _poolView.Rank > 0;
    public int PoolRank => InPoolView ? _poolView.Rank : 0;
    public bool ShowPoolRank => PoolRank > 0;
    public bool CanDragPoolRank => ShowPoolRank && _poolView.Draggable;
    public string PoolRankTip => _poolView.RankTip ?? "拖动调整顺序，也可在更多菜单中上下移动";
    public bool ShowPoolRule => ShowPoolRank && _poolView.Target == SwitchTarget.Omp;
    public bool IsOutsidePool => InPoolView && IsCodex && !InPool;
    public bool CanJoinPool => IsCodex && _poolView.Eligible && !InPool;
    public bool ShowJoinPool => CanJoinPool || _poolView.ShowJoin;
    public bool CanLeavePool => InPool && _poolView.CanLeave;
    public bool CanMovePoolUp => CanDragPoolRank && _poolView.MoveUp;
    public bool CanMovePoolDown => CanDragPoolRank && _poolView.MoveDown;
    public string PoolReserveText => _poolView.Rule.Reserve?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string PoolReclaimText => _poolView.Rule.Reclaim?.ToString(CultureInfo.InvariantCulture) ?? "";
    public string PoolRuleText => _poolView.Rule == default ? "默认" :
        $"留{(_poolView.Rule.Reserve.HasValue ? PoolReserveText : _poolView.Default)}%" + (_poolView.Rule.Reclaim.HasValue ? $" 回{PoolReclaimText}%" : "");

    internal void SetPool(MainWindowViewModel owner, int rank, int total, PoolRule rule, bool eligible, bool canLeave,
        bool draggable = true, bool? moveUp = null, bool? moveDown = null, string? rankTip = null)
    {
        _poolOwner = owner;
        var presentation = new PoolPresentation(owner.SelectedSwitchTarget, rank, total, rule, owner.DefaultReserveText,
            eligible, owner.SwitchTargetHermes && IsCodex && owner.PoolAvailable && Row.CredentialId.Length > 0 && rank == 0,
            canLeave, draggable, moveUp ?? rank > 1, moveDown ?? rank < total, rankTip);
        if (_poolView == presentation) return;
        _poolView = presentation;
        OnPropertyChanged(nameof(IsHermesPoolRow));
        OnPropertyChanged(nameof(IsSubscriptionPoolAccount));
        OnPropertyChanged(nameof(PoolLeaveLabel));
        OnPropertyChanged(nameof(PoolLeaveHint));
        OnPropertyChanged(nameof(InPool));
        OnPropertyChanged(nameof(PoolRank));
        OnPropertyChanged(nameof(ShowPoolRank));
        OnPropertyChanged(nameof(CanDragPoolRank));
        OnPropertyChanged(nameof(PoolRankTip));
        OnPropertyChanged(nameof(ShowPoolRule));
        OnPropertyChanged(nameof(IsOutsidePool));
        OnPropertyChanged(nameof(CanJoinPool));
        OnPropertyChanged(nameof(ShowJoinPool));
        OnPropertyChanged(nameof(PoolJoinTip));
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
