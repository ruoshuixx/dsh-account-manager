using System.Net.Http.Headers;
using System.Text.Json;
using AccountManager.Core.Actions;

namespace AccountManager.Core.Dsh;

/// <summary>Read-only discovery. User input selects a fixed destination, never an arbitrary URL.</summary>
public sealed class OfficialModelList
{
    private static readonly Uri[] Bases = Array.ConvertAll(new[]
    {
        "https://api.openai.com/v1",
        AliTokenPlan.BaseUrl,
        "https://ark.cn-beijing.volces.com/api/v3",
        "https://ark.cn-beijing.volces.com/api/coding/v3",
        "https://ark.cn-beijing.volces.com/api/plan/v3",
    }, url => new Uri(url));

    private sealed record PlanGuide(string Url, string Source, Func<string, IReadOnlyList<PublishedModelGuides.PlanModel>> Parse, string KeyHint);

    private static readonly PlanGuide CodingGuide = new(PublishedModelGuides.CodingUrl, "火山 Coding Plan 官方文档", PublishedModelGuides.CodingModels,
        "Coding Plan 需用 Coding Plan 专属 Key");
    private static readonly PlanGuide AgentGuide = new(PublishedModelGuides.AgentUrl, "火山 Agent Plan 官方文档", PublishedModelGuides.AgentModels,
        "Agent Plan 需用 Agent Plan 专属 Key，Coding Plan Key 不能用");

    private static readonly PlanGuide AliGuide = new(PublishedModelGuides.AliUrl, "阿里 Token Plan 个人版官方文档",
        PublishedModelGuides.AliModels, "Token Plan 需用专属 Key");

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, Proxy = Net.SystemProxy.Instance })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024,
    };
    private readonly HttpClient _client;
    public OfficialModelList() : this(Client) { }
    internal OfficialModelList(HttpClient client) => _client = client;

    public static Uri? MatchBase(string? url)
    {
        var text = url?.Trim().TrimEnd('/');
        return Bases.FirstOrDefault(b => text is not null &&
            text.StartsWith(b.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) &&
            text[b.GetLeftPart(UriPartial.Authority).Length..] == b.AbsolutePath);
    }

    public static bool HasPlanGuide(string? baseUrl) => MatchPlan(MatchBase(baseUrl)) is not null;

    /// <summary>Reads the selected plan's published text models without querying an account.</summary>
    public async Task<ModelQueryResult?> ReadPlanGuideAsync(string? baseUrl, CancellationToken ct)
    {
        if (MatchPlan(MatchBase(baseUrl)) is not { } plan) { return null; }
        ct.ThrowIfCancellationRequested();
        try
        {
            var rows = await ReadPlanRowsAsync(plan, ct).ConfigureAwait(false);
            return rows.Count == 0 ? null : PlanResult(rows, plan.Source, autoFirst: true);
        }
        catch (InvalidOperationException) { return null; } // The response can declare an invalid charset.
    }

    private static PlanGuide? MatchPlan(Uri? endpoint) => endpoint?.AbsolutePath switch
    {
        "/api/coding/v3" => CodingGuide,
        "/api/plan/v3" => AgentGuide,
        "/compatible-mode/v1" => AliGuide,
        _ => null,
    };

    public async Task<ModelQueryResult> QueryAsync(string? url, string? key, bool recommended, CancellationToken ct)
    {
        var endpoint = MatchBase(url) ?? throw new DshException("仅支持 OpenAI、火山方舟北京区或阿里 Token Plan 的官方基础地址。");
        var plan = MatchPlan(endpoint);
        if (plan == AliGuide)
        {
            var result = await ReadPlanGuideAsync(url, ct).ConfigureAwait(false)
                ?? throw new DshException("无法读取阿里 Token Plan 个人版官方模型表，已保留原列表。");
            return result with { Source = result.Source + "（未验证密钥）" };
        }
        key = ApiProviderValidation.Key(key, required: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.AbsoluteUri + "/models");
        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
            if (plan is not null && response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
                return await PlanFallbackAsync(plan, recommended, ct).ConfigureAwait(false);
            // The plan /models route may reject subscription keys outright; the published table still applies, unverified.
            if (plan is not null && response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return await PlanFallbackAsync(plan, recommended, ct,
                    $"接口拒绝密钥 HTTP {(int)response.StatusCode}{await ErrorCodeAsync(response, ct).ConfigureAwait(false)}，未验证；{plan.KeyHint}").ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new DshException($"模型查询失败（HTTP {(int)response.StatusCode}）。请检查密钥及该地址是否提供模型列表。");
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new DshException("供应商未返回有效的模型列表。");
            var models = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    id.GetString() is not { Length: > 0 and <= 512 } model || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is ',' or '，' or '#'))
                    throw new DshException("供应商返回了无法写入的模型 ID，已保留原列表。");
                if (seen.Add(model)) { models.Add(model); }
            }
            if (models.Count == 0)
            {
                if (plan is not null) { return await PlanFallbackAsync(plan, recommended, ct).ConfigureAwait(false); }
                throw new DshException("该密钥未查到模型，已保留原列表。");
            }
            if (plan is not null)
                return await VerifiedPlanModelsAsync(plan, recommended, ct).ConfigureAwait(false);
            if (recommended && OpenAiModelFilter.AppliesTo(endpoint))
            {
                var guide = await ReadGuideAsync(PublishedModelGuides.OpenAiUrl, ct).ConfigureAwait(false);
                var picks = PublishedModelGuides.OpenAiPicks(guide, models);
                if (picks.Count > 0) { return new(picks, $"OpenAI 选型指南 ∩ 当前 Key 可见的 {models.Count} 个模型"); }
                picks = OpenAiModelFilter.Latest(models);
                if (picks.Count == 0) { throw new DshException(OpenAiModelFilter.NoMatch); }
                return new(picks, "官方指南未匹配，按当前 Key 各系列最高版本筛选");
            }
            return new(models, "当前 Key 的模型接口");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new DshException("模型查询超时。"); }
        catch (HttpRequestException) { throw new DshException("无法读取官方模型列表，请检查网络连接。"); }
        catch (JsonException) { throw new DshException("供应商未返回有效的模型列表。"); }
        catch (FormatException) { throw new DshException("API Key 格式无效。"); }
    }

    /// <summary>The provider's short error message (e.g. "The API key doesn't exist"), without the request id.</summary>
    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String && message.GetString() is { } text)
            {
                var cut = text.IndexOf(" Request id", StringComparison.OrdinalIgnoreCase);
                text = (cut >= 0 ? text[..cut] : text).Trim().TrimEnd('.');
                if (text.Length is > 0 and <= 120 && text.All(c => c is >= ' ' and <= '~')) { return "：" + text; }
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return string.Empty;
    }

    private async Task<ModelQueryResult> PlanFallbackAsync(PlanGuide plan, bool recommended, CancellationToken ct, string? note = null)
    {
        var rows = await ReadPlanRowsAsync(plan, ct).ConfigureAwait(false);
        if (rows.Count == 0) { throw new DshException("套餐接口未提供列表，且无法读取官方「支持的模型」表；已保留原列表。"); }
        if (recommended)
        {
            var picks = rows.Where(row => row.Promoted).ToArray();
            if (picks.Length > 0) { return PlanResult(picks, $"{plan.Source} · 限时优惠模型（{note ?? "未验证当前账号"}）", autoFirst: true); }
        }
        return PlanResult(rows, $"{plan.Source}（{note ?? "套餐支持列表，未验证当前账号"}）", autoFirst: true);
    }

    /// <summary>
    /// The plan /models route lists the whole Ark catalog with dated version IDs, which plan subscriptions do not accept;
    /// once the key is verified, the published plan table is the list to use.
    /// </summary>
    private async Task<ModelQueryResult> VerifiedPlanModelsAsync(PlanGuide plan, bool recommended, CancellationToken ct)
    {
        var rows = await ReadPlanRowsAsync(plan, ct).ConfigureAwait(false);
        if (rows.Count == 0) { throw new DshException($"密钥有效，但无法读取{plan.Source}的「支持的模型」表；已保留原列表。"); }
        if (recommended)
        {
            var picks = rows.Where(row => row.Promoted).ToArray();
            if (picks.Length > 0) { return PlanResult(picks, $"{plan.Source} · 限时优惠模型（密钥已验证）", autoFirst: true); }
        }
        return PlanResult(rows, $"{plan.Source}（密钥已验证）", autoFirst: true);
    }

    private async Task<IReadOnlyList<PublishedModelGuides.PlanModel>> ReadPlanRowsAsync(PlanGuide plan, CancellationToken ct) =>
        plan.Parse(await ReadGuideAsync(plan.Url, ct).ConfigureAwait(false));

    private static ModelQueryResult PlanResult(IReadOnlyList<PublishedModelGuides.PlanModel> rows, string source, bool autoFirst = false)
    {
        var models = rows.Select(row => row.Id).ToArray();
        if (autoFirst && Array.IndexOf(models, "ark-code-latest") is > 0 and var index)
        {
            Array.Copy(models, 0, models, 1, index);
            models[0] = "ark-code-latest";
        }
        return new(models, source, rows.ToDictionary(row => row.Id, row => row.Properties, StringComparer.Ordinal));
    }

    private async Task<string> ReadGuideAsync(string fixedUrl, CancellationToken ct)
    {
        // A fresh, anonymous request; the bearer header is only on the account-list request.
        try { return await _client.GetStringAsync(fixedUrl, ct).ConfigureAwait(false); }
        catch (HttpRequestException) { return string.Empty; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return string.Empty; }
    }
}
