namespace AccountManager.Core.Accounts;

/// <summary>Short display names for ChatGPT plan types; unknown plans are shown as they are.</summary>
public static class PlanNames
{
    private const string SelfServeBusiness = "self_serve_business";

    public static string Display(string? plan)
    {
        if (string.IsNullOrWhiteSpace(plan)) { return "—"; }
        var p = plan.Trim();
        // Team (Business) workspaces bought in the app report "self_serve_business[_<seat>]"; a Pro seat is the upgraded one.
        if (p.StartsWith(SelfServeBusiness, StringComparison.OrdinalIgnoreCase))
        {
            var seat = p.AsSpan(SelfServeBusiness.Length).TrimStart('_');
            var suffix = seat.IndexOf('_');
            if (suffix >= 0) { seat = seat[..suffix]; }
            return seat.Equals("pro", StringComparison.OrdinalIgnoreCase) || seat.Equals("prolite", StringComparison.OrdinalIgnoreCase) || seat.Equals("premium", StringComparison.OrdinalIgnoreCase) ? "TeamPro" : "Team";
        }
        return p.ToLowerInvariant() switch
        {
            "business" or "team" => "Team",
            "plus" => "Plus",
            "pro" => "Pro",
            "free" => "Free",
            "go" => "Go",
            "enterprise" => "Enterprise",
            "edu" => "Edu",
            _ => p,
        };
    }
}
