using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed class SubscriptionPoolRowViewModel : ObservableObject
{
    private int _memberCount;

    internal SubscriptionPoolRowViewModel(bool isCollapsed, Action<bool> onToggle)
    {
        IsCollapsed = isCollapsed;
        ToggleCommand = new RelayCommand(() =>
        {
            IsCollapsed = !IsCollapsed;
            OnPropertyChanged(nameof(Indicator));
            OnPropertyChanged(nameof(ToggleTip));
            onToggle(IsCollapsed);
        });
    }

    internal bool IsCollapsed { get; private set; }
    public string Indicator => IsCollapsed ? "▸" : "▾";
    public string ToggleTip => IsCollapsed ? "展开订阅账号" : "收起订阅账号";
    public string Title => "Codex 订阅池";
    public string Detail => $"{_memberCount} 个号在池 · openai-codex";
    public IRelayCommand ToggleCommand { get; }

    internal void UpdateMemberCount(int count) => SetProperty(ref _memberCount, count, nameof(Detail));
}
