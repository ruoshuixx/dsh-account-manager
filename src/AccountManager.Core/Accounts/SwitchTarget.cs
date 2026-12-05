namespace AccountManager.Core.Accounts;

/// <summary>
/// The program selected for account import or switching. Exactly one is selected at a time: a refresh token shared by several
/// programs is rejected (<c>refresh_token_reused</c>) as soon as one of them refreshes it.
/// </summary>
public enum SwitchTarget
{
    /// <summary>Legacy standalone backend only; not a target offered by the manager.</summary>
    Dsh,

    /// <summary><c>$CODEX_HOME/auth.json</c>, shared by the Codex CLI and the Codex desktop app.</summary>
    Codex,

    /// <summary>The active <c>openai</c> OAuth credential of OpenCode.</summary>
    OpenCode,

    /// <summary>pi's ChatGPT login (<c>openai-codex</c> in <c>~/.pi/agent/auth.json</c>).</summary>
    Pi,
    Omp,
    Hermes = 6, // 5 was Cindy in saved settings.
}

public static class SwitchTargetNames
{
    public static bool SupportsAccountSwitch(this SwitchTarget target)
        => target is SwitchTarget.Dsh or SwitchTarget.Codex or SwitchTarget.OpenCode or SwitchTarget.Pi;

    /// <summary>The target name shown to the user.</summary>
    public static string Display(this SwitchTarget target) => target switch
    {
        SwitchTarget.Codex => "Codex",
        SwitchTarget.OpenCode => "OpenCode",
        SwitchTarget.Omp => "OMP",
        SwitchTarget.Hermes => "Hermes",
        SwitchTarget.Pi => "Pi",
        _ => "dsh",
    };
}
