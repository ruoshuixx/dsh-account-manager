using System.Collections.Frozen;
using System.Windows.Input;
using AccountManager.Core.Actions;
using AccountManager.Core.Dsh;
using AccountManager.Core.Models;
using AccountManager.Core.Quota;

namespace AccountManager.App.Services;

/// <summary>Input for the API provider editor dialog.</summary>
public sealed class ApiConfigInput
{
    public string ProviderId { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string BaseUrl { get; init; } = string.Empty;

    public IReadOnlyList<string> Models { get; init; } = Array.Empty<string>();

    public IReadOnlySet<string> VisionModels { get; init; } = FrozenSet<string>.Empty;

    public bool UseResponses { get; init; }

    /// <summary>True when a local key credential exists (blank key preserves it).</summary>
    public bool HasCredential { get; init; }
    public Func<string, string, bool, CancellationToken, Task<ModelQueryResult>>? QueryModelsAsync { get; init; }
    public Func<string, CancellationToken, Task<ModelQueryResult?>>? ReadPlanGuideAsync { get; init; }

    /// <summary>The provider has Fast twin models (hidden from <see cref="Models"/>); the dialog's Fast tick starts from this.</summary>
    public bool HasFast { get; init; }
}

public enum CodexSwitchChoice { Cancel, CliOnly, Desktop }

public enum CodexClientState { DesktopInstalled, DesktopRunning, DesktopInstalledWithService, ServiceOnly }

/// <summary>The client detected before writing, and any warning about a shared refresh token.</summary>
public sealed record CodexSwitchInput(string Account, bool IsApi, CodexClientState Client, string SharedWarning);

/// <summary>Input for the settings dialog.</summary>
public sealed class SettingsInput
{
    public AppearancePreference Appearance { get; init; }

    public int AutoRefreshMinutes { get; init; } = 5;

    public ICommand? CheckUpdatesCommand { get; init; }

    /// <summary>CODEX_HOME override; empty = automatic.</summary>
    public string CodexHome { get; init; } = string.Empty;

    /// <summary>OpenCode CLI executable override; empty = automatic.</summary>
    public string OpenCodeCliPath { get; init; } = string.Empty;

    public string HermesHome { get; init; } = string.Empty;

    // --- WebDAV sync ---
    public string WebDavUrl { get; init; } = string.Empty;

    public string WebDavUsername { get; init; } = string.Empty;

    /// <summary>True when a password is already stored, so the dialog can hint "leave blank to keep".</summary>
    public bool WebDavPasswordStored { get; init; }
}

/// <summary>Optional action chosen from the settings dialog's sync buttons.</summary>
public enum SettingsAction
{
    None,
    Upload,
    Download,
}

/// <summary>Result of the settings dialog. Null when cancelled.</summary>
public sealed class SettingsResult
{
    public AppearancePreference Appearance { get; init; }

    public int AutoRefreshMinutes { get; init; } = 5;

    public string CodexHome { get; init; } = string.Empty;

    public string OpenCodeCliPath { get; init; } = string.Empty;

    public string HermesHome { get; init; } = string.Empty;

    // --- WebDAV sync ---
    public string WebDavUrl { get; init; } = string.Empty;

    public string WebDavUsername { get; init; } = string.Empty;

    /// <summary>New app password; null/empty keeps the stored one.</summary>
    public string? WebDavPassword { get; init; }

    /// <summary>When set, the view model runs this sync action after applying the settings.</summary>
    public SettingsAction Action { get; init; } = SettingsAction.None;
}

/// <summary>Result of the API provider editor dialog. Null when cancelled.</summary>
public sealed class ApiConfigResult
{
    public string DisplayName { get; init; } = string.Empty;

    public string BaseUrl { get; init; } = string.Empty;

    public List<string> Models { get; init; } = new();

    public IReadOnlySet<string> VisionModels { get; init; } = FrozenSet<string>.Empty;

    public IReadOnlyDictionary<string, ModelQueryProperties>? QueriedLimits { get; init; }

    public bool UseResponses { get; init; }

    /// <summary>New key, or null/empty to keep the current one.</summary>
    public string? NewKey { get; init; }

    /// <summary>The Fast tick (false while it is hidden, i.e. when the address / protocol is not the official OpenAI Responses one).</summary>
    public bool Fast { get; init; }
}

/// <summary>Input for the reset-credits confirmation dialog.</summary>
public sealed class ResetCreditsInput
{
    public string AccountTitle { get; init; } = string.Empty;

    public ResetCreditList List { get; init; } = new();

    /// <summary>The credit that will be consumed (earliest-expiring available), or null when none.</summary>
    public ResetCredit? Target { get; init; }
}

/// <summary>
/// All user-facing dialogs the view models need. Implemented by the view layer so the
/// view models stay free of Avalonia window types.
/// </summary>
public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, bool dangerous = false);

    Task<CodexSwitchChoice> ChooseCodexSwitchAsync(CodexSwitchInput input);

    Task ShowInfoAsync(string title, string message);

    Task ShowWarningAsync(string title, string message);

    Task<string?> PickOpenFileAsync(string title, string suggestedName);

    Task<string?> PickSaveFileAsync(string title, string suggestedName);

    Task<ApiConfigResult?> ShowApiConfigAsync(ApiConfigInput input);

    Task<AccountAddResult?> ShowAddAccountAsync(AppServices services, bool api);

    /// <summary>Shows the reset-credits list and returns true when the user confirms redeeming <see cref="ResetCreditsInput.Target"/>.</summary>
    Task<bool> ShowResetCreditsAsync(ResetCreditsInput input);

    Task<SettingsResult?> ShowSettingsAsync(SettingsInput input);
}
