using AccountManager.Core.Import;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private (string ProviderId, string Title, string Backup)? _lastDeleted;

    [ObservableProperty]
    private string _undoText = string.Empty;

    [ObservableProperty]
    private bool _hasUndo;

    [ObservableProperty]
    private string _importNotes = string.Empty;

    [ObservableProperty]
    private bool _hasImportNotes;

    private void SetUndo(string providerId, string title, string backup)
    {
        if (string.IsNullOrWhiteSpace(backup)) { return; }
        _lastDeleted = (providerId, title, backup);
        UndoText = "已删除供应商“" + title + "”";
        HasUndo = true;
    }

    [RelayCommand]
    private void DismissUndo()
    {
        _lastDeleted = null;
        HasUndo = false;
    }

    [RelayCommand]
    private async Task UndoDeleteAsync()
    {
        if (_lastDeleted is not { } deleted || IsBusy) { return; }
        IsBusy = true;
        string? message = null;
        try
        {
            StatusText = "正在从备份恢复 …";
            await _services.RestoreProviderAsync(deleted.Backup, deleted.ProviderId).ConfigureAwait(true);
            message = "已恢复供应商“" + deleted.Title + "”。";
            DismissUndo();
        }
        catch (Exception ex)
        {
            StatusText = _services.Secrets.Redact(ex.Message);
            await _dialogs.ShowWarningAsync("恢复失败", StatusText);
        }
        finally
        {
            IsBusy = false;
        }

        await ReloadAccountsAsync();
        if (message is not null) { StatusText = message; }
    }

    private void LoadImportPlan(ImportPreview preview)
    {
        ImportNotes = string.Join("\n", preview.Notes);
        HasImportNotes = ImportNotes.Length > 0;
    }

    private void ClearImportPlan()
    {
        ImportNotes = string.Empty;
        HasImportNotes = false;
    }
}
