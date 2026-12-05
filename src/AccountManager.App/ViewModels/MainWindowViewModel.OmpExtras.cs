using AccountManager.Core.Pi;

namespace AccountManager.App.ViewModels;

public sealed record OmpContextChoice(string Name, OmpContextPreset? Preset)
{
    public bool IsSelectable => Preset is not null;
}

public sealed partial class MainWindowViewModel
{
    private static readonly OmpContextChoice[] OmpPresetChoices = OmpContextPreset.All.Select(p => new OmpContextChoice(p.Name, p)).ToArray();
    private OmpExtras? _ompExtras;

    public bool CanEditOmpExtras => EditableOmp && _ompExtras is not null;
    public bool OmpImageGeneration => _ompExtras?.ImageGeneration == true;
    public IReadOnlyList<OmpContextChoice> OmpContextChoices { get; private set; } = OmpPresetChoices;
    public OmpContextChoice? SelectedOmpContext { get; private set; }

    private void SetOmpExtras(OmpExtras? extras)
    {
        var contextChanged = _ompExtras?.ExtendedContext != extras?.ExtendedContext
            || _ompExtras?.CompactionThresholdTokens != extras?.CompactionThresholdTokens;
        _ompExtras = extras;
        if (contextChanged)
        {
            var preset = extras is null ? null : OmpContextPreset.Match(extras);
            if (extras is null || preset is not null)
            {
                SelectedOmpContext = preset is null ? null : OmpPresetChoices.First(c => c.Preset == preset);
                OmpContextChoices = OmpPresetChoices;
            }
            else
            {
                var extended = extras.ExtendedContext ? "true" : "false";
                var custom = new OmpContextChoice(FormattableString.Invariant($"自定义（{extended}, {extras.CompactionThresholdTokens}）"), null);
                SelectedOmpContext = custom;
                OmpContextChoices = [.. OmpPresetChoices, custom];
            }
            OnPropertyChanged(nameof(OmpContextChoices));
        }
        OnPropertyChanged(nameof(SelectedOmpContext));
        OnPropertyChanged(nameof(OmpImageGeneration));
    }

    internal Task SetOmpImageGenerationAsync(bool enabled) => CanEditOmpExtras && OmpImageGeneration != enabled
        ? ApplyOmpExtrasAsync(path => _services.WriteOmpExtras(path, enabled), enabled ? "已开启 OMP 图片生成" : "已关闭 OMP 图片生成")
        : Task.CompletedTask;

    internal Task SetOmpContextAsync(OmpContextChoice? choice)
        => CanEditOmpExtras && choice?.Preset is { } preset && choice != SelectedOmpContext
            ? ApplyOmpExtrasAsync(path => _services.WriteOmpExtras(path, preset), $"OMP 上下文已设为 {preset.Name}")
            : Task.CompletedTask;

    private async Task ApplyOmpExtrasAsync(Func<string, OmpExtras> write, string success)
    {
        var path = _pool!.Snapshot.Path;
        IsBusy = true;
        try
        {
            SetOmpExtras(await Task.Run(() => write(path)));
            StatusText = success;
            _services.Log.Info(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = "OMP 设置写入未确认：" + _services.Secrets.Redact(ex.Message);
            _services.Log.Warn(StatusText);
            // A failed two-key write may have persisted its first key.
            OmpExtras? current = null;
            try { current = await Task.Run(() => _services.ReadOmpExtras(path)); }
            catch (Exception) { /* Disable these controls until the next successful pool read. */ }
            SetOmpExtras(current);
        }
        finally { IsBusy = false; }
    }
}
