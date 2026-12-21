using AccountManager.Core.Actions;

namespace AccountManager.Core.Dsh;

/// <summary>Beijing Token Plan personal subscription, not the pay-as-you-go or Coding Plan API.</summary>
public static class AliTokenPlan
{
    public const string BaseUrl = "https://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";
    private static readonly Uri Endpoint = new(BaseUrl);

    public static bool Matches(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && uri.Host.Equals(Endpoint.Host, StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.TrimEnd('/') == Endpoint.AbsolutePath;

    private static readonly string[] LowHighMax = ["low", "high", "max"];
    private static readonly string[] HighMax = ["high", "max"];
    private static readonly string[] LowMediumXHigh = ["low", "medium", "xhigh"];

    // Conversation models only: https://help.aliyun.com/zh/model-studio/token-plan-personal-overview
    // Exact windows and output caps from the Beijing model cards. Qwen4 counts reasoning in its
    // 262144-token thinking-mode cap; use the reply cap that also works with thinking off.
    // Effective tiers only (no aliases or off): https://help.aliyun.com/zh/model-studio/qwen-api-via-openai-responses
    private static readonly Dictionary<string, (ModelQueryProperties Limits, string[] Efforts)> Catalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["auto"] = (new(null, null, false), []),
        ["qwen4-max"] = (new(1_000_000, 131_072, true), ["low", "high", "xhigh"]),
        ["qwen3.8-max"] = (new(1_000_000, 131_072, true), LowMediumXHigh),
        ["qwen3.8-flash"] = (new(1_000_000, 131_072, true), LowMediumXHigh),
        ["qwen3.7-max"] = (new(1_000_000, 131_072, false), []),
        ["qwen3.7-plus"] = (new(1_000_000, 131_072, true), []),
        ["qwen3.6-flash"] = (new(1_000_000, 65_536, true), []),
        ["deepseek-v4.1-flash-1214"] = (new(1_000_000, 393_216, true), []),
        ["deepseek-v4.1-flash-1017"] = (new(1_000_000, 393_216, true), []),
        ["deepseek-v4.1-flash"] = (new(1_000_000, 393_216, true), LowHighMax),
        ["deepseek-v4-pro"] = (new(1_000_000, 393_216, false), HighMax),
        ["deepseek-v4-pro-0813"] = (new(1_000_000, 393_216, false), LowHighMax),
        ["deepseek-v4-flash-0731"] = (new(1_000_000, 393_216, false), LowHighMax),
        ["glm-5.4"] = (new(1_048_576, 131_072, true), []),
        ["glm-5.3"] = (new(1_048_576, 131_072, false), LowHighMax),
        ["glm-5.2"] = (new(1_048_576, 131_072, false), HighMax),
    };

    public static IReadOnlyList<string> Models { get; } = Array.AsReadOnly(Catalog.Keys.ToArray());

    internal static ModelQueryProperties Properties(string id, bool image)
    {
        var limits = Catalog.GetValueOrDefault(id.Trim()).Limits;
        return limits?.Image == image ? limits : new(limits?.ContextWindow, limits?.MaxTokens, image);
    }

    internal static ModelQueryProperties? Defaults(string id) => Catalog.GetValueOrDefault(id.Trim()).Limits;

    internal static IReadOnlyList<string> Efforts(string id, bool useResponses)
    {
        id = id.Trim();
        // The Chat Completions effort table additionally names qwen3.6-flash.
        if (!useResponses && id.Equals("qwen3.6-flash", StringComparison.OrdinalIgnoreCase)) { return LowMediumXHigh; }
        return Catalog.GetValueOrDefault(id).Efforts ?? [];
    }
}
