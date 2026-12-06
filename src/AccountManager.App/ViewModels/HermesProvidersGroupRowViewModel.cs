using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed class HermesProvidersGroupRowViewModel : ObservableObject
{
    private int _count;
    private int _referencedCount;

    internal HermesProvidersGroupRowViewModel(Action applyRows)
    {
        ToggleCommand = new RelayCommand(() =>
        {
            IsExpanded = !IsExpanded;
            OnPropertyChanged(nameof(Indicator));
            applyRows();
        });
    }

    internal bool IsExpanded { get; private set; }
    public string Indicator => IsExpanded ? "▾" : "▸";
    public string Title => $"其他 Hermes 供应商（{_count}）";
    public string? Tip => _referencedCount == 0 ? null : $"其中 {_referencedCount} 个在 Hermes 切换模型时使用";
    public IRelayCommand ToggleCommand { get; }

    internal void Update(int count, int referencedCount)
    {
        SetProperty(ref _count, count, nameof(Title));
        SetProperty(ref _referencedCount, referencedCount, nameof(Tip));
    }
}
