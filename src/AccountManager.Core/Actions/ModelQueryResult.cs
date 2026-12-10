namespace AccountManager.Core.Actions;

public sealed record ModelQueryProperties(int? ContextWindow, int? MaxTokens, bool? Image);

public sealed record ModelQueryResult(IReadOnlyList<string> Models, string Source,
    IReadOnlyDictionary<string, ModelQueryProperties>? Properties = null);
