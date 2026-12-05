using System.Windows.Input;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Models;
using AccountManager.Core.Quota;
using AccountManager.Core.Sharing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

public enum QuotaLevel
{
    None,
    Ok,
    Warn,
    Critical,
}

/// <summary>Rendering data for one quota window (remaining semantics).</summary>
public sealed class QuotaCellViewModel
{
    public bool HasBar { get; init; }

    public double Percent { get; init; }

    public string Text { get; init; } = "无数据";

    public QuotaLevel Level { get; init; } = QuotaLevel.None;

    public string Tooltip { get; init; } = string.Empty;

    /// <summary>Short reset line shown under the bar, e.g. "1h8m · 10-02 01:57".</summary>
    public string ResetText { get; init; } = string.Empty;

    public static QuotaCellViewModel Note(string text, string? tooltip = null) => new()
    {
        HasBar = false,
        Text = string.IsNullOrWhiteSpace(text) ? "无数据" : text,
        Tooltip = string.IsNullOrWhiteSpace(tooltip) ? text : tooltip!,
        Level = QuotaLevel.None,
    };

    public static QuotaCellViewModel FromResult(AccountQuotaResult? result, bool primary)
    {
        if (result is null) { return Note("无数据"); }

        var state = primary ? result.Usage?.PrimaryState : result.Usage?.SecondaryState;
        var used = primary ? result.Usage?.PrimaryPercent : result.Usage?.SecondaryPercent;
        var reset = primary ? result.Usage?.PrimaryReset : result.Usage?.SecondaryReset;

        var remaining = used is null ? null : (double?)Math.Clamp(100 - used.Value, 0, 100);
        if (remaining is null)
        {
            var text = !string.IsNullOrWhiteSpace(state) ? StateText(state) : StateText(result.State.ToString());
            if (string.IsNullOrWhiteSpace(text)) { text = "无数据"; }
            var tip = text;
            if (!string.IsNullOrWhiteSpace(result.Message)) { tip += Environment.NewLine + result.Message; }
            if (result.Usage?.ResetCreditsAvailable is { } creditsNote) { tip += Environment.NewLine + "重置次数：" + creditsNote; }
            tip += Environment.NewLine + "查询（北京时间）：" + QuotaService.FormatBeijing(result.CheckedAt);
            return Note(text, tip);
        }

        var resetText = QuotaService.FormatResetShort(reset, DateTimeOffset.UtcNow);
        var usedRound = (int)Math.Round(Math.Clamp(used!.Value, 0, 100));
        var remainRound = (int)Math.Round(remaining.Value);
        var parts = new List<string> { "已用 " + usedRound + "%", "剩余 " + remainRound + "%" };
        parts.Add(reset is { } time ? "重置（北京时间）：" + QuotaService.FormatBeijing(time) : "重置未知");

        if (result.Usage?.ResetCreditsAvailable is { } credits) { parts.Add("重置次数 " + credits); }

        parts.Add("查询（北京时间）：" + QuotaService.FormatBeijing(result.CheckedAt));

        return new QuotaCellViewModel
        {
            HasBar = true,
            Percent = remaining.Value,
            Text = remainRound + "%",
            Level = LevelForRemaining(remaining.Value),
            Tooltip = string.Join(" · ", parts),
            ResetText = resetText,
        };
    }

    public static QuotaLevel LevelForRemaining(double remaining)
    {
        if (remaining > 60) { return QuotaLevel.Ok; }
        if (remaining > 15) { return QuotaLevel.Warn; }
        return QuotaLevel.Critical;
    }

    public static string StateText(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) { return string.Empty; }
        return state.ToLowerInvariant() switch
        {
            "ok" or "available" => "正常",
            "expired" => "已过期",
            "api" => "API 账号",
            "unsupported" => "不支持",
            "missingtoken" => "缺少令牌",
            "nodata" => "无窗口数据",
            "partial" => "部分窗口",
            "success" => "已更新额度",
            "error" or "failed" => "查询失败",
            "missing" or "missingwindow" => "无此窗口",
            "invalid" => "数据无法识别",
            "unlimited" => "不限制",
            "none" => "无数据",
            "unknown" => "未知",
            _ => state,
        };
    }
}

/// <summary>Row-level callbacks implemented by the main view model.</summary>
public interface IRowActions
{
    Task SwitchAsync(AccountRowViewModel row);

    Task RefreshAsync(AccountRowViewModel row);

    Task ResetAsync(AccountRowViewModel row);

    Task DeleteAsync(AccountRowViewModel row);

    Task ConfigureAsync(AccountRowViewModel row);

    Task ExportRowAsync(AccountRowViewModel row);

    Task WriteApiAsync(AccountRowViewModel row);

    /// <summary>The program selected for account switching or writing an API.</summary>
    SwitchTarget SelectedSwitchTarget => SwitchTarget.Codex;
}

/// <summary>One account row bound to the list.</summary>
public sealed partial class AccountRowViewModel : ObservableObject
{
    private readonly IRowActions _actions;
    private int _teamColor;
    private string _teamLetter = "";

    public AccountRowViewModel(AccountRow row, IRowActions actions)
    {
        Row = row;
        _actions = actions;
        _teamColor = StableIndex(TeamKeyOf(row)) % TeamTones.Length;
        Quota5h = QuotaCellViewModel.Note("未查询");
        QuotaWk = QuotaCellViewModel.Note("未查询");
        StateText = AccountStateText(row.StatusCode);

        RefreshSubscriptionClock();
    }

    /// <summary>Subscription info: remaining time (天/小时/分), or "—" when the source has no expiry.</summary>
    [ObservableProperty]
    private string _subscriptionDaysText = string.Empty;

    [ObservableProperty]
    private string _subscriptionTooltip = string.Empty;

    /// <summary>
    /// Recomputes the subscription countdown for the current time. Called when the row is built and
    /// on every quota refresh so the hours/minutes tiers stay live.
    /// </summary>
    public void RefreshSubscriptionClock()
    {
        if (Row.Kind == AccountKind.Api)
        {
            SubscriptionDaysText = string.Empty;
            SubscriptionTooltip = string.Empty;
            return;
        }

        SubscriptionDaysText = SubscriptionClock.FormatRemaining(Row.SubscriptionExpires, DateTimeOffset.UtcNow);

        if (Row.SubscriptionExpires is not { } until)
        {
            SubscriptionTooltip = "订阅到期：未知（未能获取到该账号的订阅信息）";
            return;
        }

        var local = until.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        SubscriptionTooltip = SubscriptionDaysText == "已到期"
            ? "订阅到期：" + local + "（已到期）"
            : "订阅到期：" + local + "（剩余 " + SubscriptionDaysText + "）";
    }

    public AccountRow Row { get; }

    public string Key => Row.Key;

    public string IdentityKey => string.IsNullOrWhiteSpace(Row.Provider) || string.IsNullOrWhiteSpace(Row.Identity)
        ? string.Empty
        : Row.Provider + "|" + Row.Identity;

    public bool IsCodex => Row.Kind == AccountKind.Codex;

    public bool IsApi => Row.Kind == AccountKind.Api;

    public bool IsCurrent => _actions.SelectedSwitchTarget.SupportsAccountSwitch() && Row.TargetCurrent;

    public bool CanSwitch => IsCodex && _actions.SelectedSwitchTarget.SupportsAccountSwitch();

    public bool ShowWriteApi => IsApi;

    private bool _isApiWritten;
    public bool IsApiWritten
    {
        get => _isApiWritten;
        internal set
        {
            if (SetProperty(ref _isApiWritten, value)) OnPropertyChanged(nameof(WriteApiTip));
        }
    }

    public string WriteApiTip => IsApiWritten
        ? $"已写入 {_actions.SelectedSwitchTarget.Display()}，点击重新同步" : $"写入 {_actions.SelectedSwitchTarget.Display()}";

    public bool CanWriteApi => ShowWriteApi && Row.CredentialId.Length > 0
        && (_actions.SelectedSwitchTarget switch
        {
            SwitchTarget.Codex => CodexApiConfig.CanUse(Row.Provider) && OpenAiApiProtocol.UsesResponses(Row.Definition?.Package) && Row.ModelIds.Count > 0,
            SwitchTarget.Hermes => Row.ModelIds.Count > 0,
            _ => true,
        });

    public string SwitchTip => "把该账号切给当前选中的目标";

    public void NotifySwitchTargetChanged()
    {
        OnPropertyChanged(nameof(CanSwitch));
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(ShowWriteApi));
        OnPropertyChanged(nameof(CanWriteApi));
        OnPropertyChanged(nameof(WriteApiTip));
    }

    public string Title => IsCodex && !string.IsNullOrWhiteSpace(Row.Email) ? Row.Email
        : !string.IsNullOrWhiteSpace(Row.Label) ? Row.Label : string.IsNullOrWhiteSpace(Row.Identity) ? Row.Key : Row.Identity;

    public string Subtitle => IsApi ? Row.Provider : string.Empty;

    public string ProviderDetail => IsCodex ? Row.CredentialId : $"{Row.BaseUrl} · {Row.ModelIds.Count} 个模型";

    private string Plan => PlanNames.Display(Row.Plan);
    public bool IsTeamPlan => Plan is "Team" or "TeamPro";
    public string WorkspaceText => IsApi ? "API" : IsTeamPlan ? "团队 " + (_teamLetter.Length > 0 ? _teamLetter : Row.Workspace) : "个人";
    public string PlanText => IsTeamPlan && _teamLetter.Length > 0 ? $"{Plan} {_teamLetter}" : Plan;

    /// <summary>Applies a usage-API plan without changing the workspace-based badge colour.</summary>
    public void ApplyLivePlan(string plan, DateTimeOffset observedAt)
    {
        if (!IsCodex || string.IsNullOrWhiteSpace(plan) || Row.PlanObservedAt > observedAt
            || !AccountMapper.IsPlanObservationCurrent(Row.Value, observedAt)) { return; }
        Row.PlanObservedAt = observedAt;
        if (Row.Plan == plan.Trim()) { return; }
        Row.Plan = plan.Trim();
        OnPropertyChanged(nameof(PlanText));
        OnPropertyChanged(nameof(PlanTooltip));
        OnPropertyChanged(nameof(WorkspaceText));
        OnPropertyChanged(nameof(PlanTone));
    }

    public string PlanTooltip => IsTeamPlan
        ? $"ChatGPT Business（原 Team）{(Plan == "TeamPro" ? "高级" : "标准")}席位 · 团队 {_teamLetter}：{Row.Workspace}"
        : $"个人 {Plan}";

    public string PlanTone => IsTeamPlan ? TeamTones[_teamColor] : "Personal";

    // Resolve hash collisions in stable workspace order, independent of pool rank and current account.
    internal static void AssignTeamColors(IEnumerable<AccountRowViewModel> accounts)
    {
        var teams = accounts.Where(r => r.IsTeamPlan).GroupBy(r => TeamKeyOf(r.Row), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal);
        var used = 0;
        var letter = 0;
        foreach (var team in teams)
        {
            // Short Greek label per team (α, β, γ …) instead of the long workspace name; same order every start.
            var name = letter < TeamLetters.Length ? TeamLetters[letter].ToString() : "#" + (letter + 1);
            letter++;
            foreach (var row in team)
            {
                if (row._teamLetter == name) { continue; }
                row._teamLetter = name;
                row.OnPropertyChanged(nameof(PlanText));
                row.OnPropertyChanged(nameof(PlanTooltip));
                row.OnPropertyChanged(nameof(WorkspaceText));
            }
            var index = StableIndex(team.Key) % TeamTones.Length;
            while ((used & (1 << index)) != 0) { index = (index + 1) % TeamTones.Length; }
            used |= 1 << index;
            if (used == (1 << TeamTones.Length) - 1) { used = 0; }
            foreach (var row in team)
            {
                if (row._teamColor == index) { continue; }
                row._teamColor = index;
                row.OnPropertyChanged(nameof(PlanTone));
            }
        }
    }

    private const string TeamLetters = "αβγδεζηθικλμνξοπρστυφχψω";
    private static readonly string[] TeamTones = ["Blue", "Purple", "Teal", "Orange", "Pink"];

    /// <summary>The workspace identity used for team colour: account id, else workspace, else key.</summary>
    private static string TeamKeyOf(AccountRow row)
    {
        var key = row.AccountId;
        if (string.IsNullOrWhiteSpace(key)) { key = row.Workspace; }
        if (string.IsNullOrWhiteSpace(key)) { key = row.Key; }
        return key ?? string.Empty;
    }

    private static int StableIndex(string key)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (var ch in key) { hash ^= ch; hash *= 16777619; }
            return (int)(hash & 0x7fffffff);
        }
    }

    public string AccountTooltip => Row.Kind == AccountKind.Codex
        ? "凭据 " + Row.CredentialId
        : "供应商 " + Row.Provider + Environment.NewLine + ProviderDetail;

    [ObservableProperty]
    private bool _isQuotaSelected;

    [ObservableProperty]
    private bool _isImportSelected;

    [ObservableProperty]
    private bool _isRefreshing;

    partial void OnIsQuotaSelectedChanged(bool value)
    {
        if (_actions is MainWindowViewModel owner) { owner.NotifySelectionChanged(); }
    }

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private QuotaCellViewModel _quota5h;

    [ObservableProperty]
    private QuotaCellViewModel _quotaWk;

    [ObservableProperty]
    private string _stateText = string.Empty;

    /// <summary>Live "reset credits" badge (from the usage API); hidden when unknown/API rows.</summary>
    [ObservableProperty]
    private bool _hasResetCredits;

    [ObservableProperty]
    private string _resetCreditsText = string.Empty;

    [ObservableProperty]
    private string _resetCreditsTooltip = string.Empty;

    public void SetState(string text) => StateText = text;

    /// <summary>Friendly label for an account's own status code (not the quota state).</summary>
    public static string AccountStateText(string? code) => code switch
    {
        "Ready" => "就绪",
        "Expired" => "已过期",
        "Missing" => "缺少令牌",
        "Stored" => "已保存",
        "ConfiguredOnly" => "仅配置",
        "Import" => "待导入",
        _ => string.IsNullOrWhiteSpace(code) ? "就绪" : code,
    };

    [RelayCommand]
    private Task Switch() => CanSwitch ? _actions.SwitchAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task WriteApi() => CanWriteApi ? _actions.WriteApiAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task ExportRow() => _actions.ExportRowAsync(this);

    [RelayCommand]
    private Task Refresh() => IsCodex ? _actions.RefreshAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task Reset() => IsCodex ? _actions.ResetAsync(this) : Task.CompletedTask;

    [RelayCommand]
    private Task Delete() => _actions.DeleteAsync(this);

    [RelayCommand]
    private Task Configure() => IsApi ? _actions.ConfigureAsync(this) : Task.CompletedTask;
}
