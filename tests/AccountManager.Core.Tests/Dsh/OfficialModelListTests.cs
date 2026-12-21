using System.Net;
using AccountManager.Core.Actions;
using AccountManager.Core.Dsh;
using Xunit;

namespace AccountManager.Core.Tests;

public class OfficialModelListTests
{
    private const string ArkBase = "https://ark.cn-beijing.volces.com/api/";
    private const string CodingGuideUrl = "https://ark.volcengine.com/region:cn-beijing/docs/coding-plan-personal-plan-overview.md";
    private const string AgentGuideUrl = "https://ark.volcengine.com/region:cn-beijing/docs/agent-plan-personal-plan-overview.md";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(send(request));
    }

    [Theory]
    [InlineData("coding", CodingGuideUrl, "火山 Coding Plan 官方文档")]
    [InlineData("plan", AgentGuideUrl, "火山 Agent Plan 官方文档")]
    public async Task ReadsAllPlanTextModelsAnonymously(string route, string guideUrl, string source)
    {
        var requests = 0;
        using var client = new HttpClient(new Handler(r =>
        {
            requests++;
            AssertGuideRequest(r, guideUrl);
            var guide = route == "plan" ? PublishedModelGuidesTests.AgentGuide : PublishedModelGuidesTests.Guide;
            return new(HttpStatusCode.OK) { Content = new StringContent(guide) };
        }));
        var result = Assert.IsType<ModelQueryResult>(await new OfficialModelList(client).ReadPlanGuideAsync(ArkBase + route + "/v3/", default));
        Assert.Equal(1, requests);
        Assert.Equal(source, result.Source);
        Assert.Equal(route == "plan"
            ? new[] { "ark-code-latest", "doubao-seed-2.0-mini", "deepseek-v4-flash", "glm-5.4", "glm-5.3", "kimi-k2.8-preview" }
            : new[] { "ark-code-latest", "glm-5.4", "glm-5.3", "kimi-k2.8-preview", "kimi-k3.1-pro" }, result.Models);
        Assert.Equal(new ModelQueryProperties(1024000, 128000, true), result.Properties!["glm-5.4"]);
        Assert.Equal(new ModelQueryProperties(1024000, 128000, false), result.Properties["glm-5.3"]);
    }

    [Fact]
    public async Task PlanGuidePutsAutoBeforeOtherDocumentModels()
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent("""
            <span id="supported-models"></span>
            ### 支持的模型
            |模型 |说明 |
            |---|---|
            |first-model |文字 |
            |ark-code-latest |Auto |
            |last-model |文字 |
            """) }));
        var result = Assert.IsType<ModelQueryResult>(await new OfficialModelList(client).ReadPlanGuideAsync(ArkBase + "coding/v3", default));
        Assert.Equal(new[] { "ark-code-latest", "first-model", "last-model" }, result.Models);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(null)]
    public async Task UnavailableOrUnrecognizedPlanGuideReturnsNull(HttpStatusCode? status)
    {
        using var client = new HttpClient(new Handler(_ => status is { } code
            ? new(code) { Content = new StringContent("not a model table") }
            : throw new HttpRequestException("connection failed")));
        Assert.Null(await new OfficialModelList(client).ReadPlanGuideAsync(ArkBase + "coding/v3", default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ArkBase + "v3")]
    [InlineData(ArkBase + "plan/v3#fragment")]
    [InlineData("https://api.openai.com/v1")]
    public async Task NonPlanEndpointDoesNotFetchDocument(string? url)
    {
        using var client = new HttpClient(new Handler(_ => throw new NotSupportedException("unexpected request")));
        Assert.Null(await new OfficialModelList(client).ReadPlanGuideAsync(url, default));
    }

    [Fact]
    public async Task PlanGuidePropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new OfficialModelList(client).ReadPlanGuideAsync(ArkBase + "plan/v3", cancellation.Token));
    }

    [Theory]
    [InlineData("https://API.OPENAI.COM/v1/", "https://api.openai.com/v1/models", null)]
    [InlineData(ArkBase + "v3", ArkBase + "v3/models", null)]
    public async Task QueriesSelectedCatalogAndPreservesExactIds(string url, string expected, string? guideUrl)
    {
        var requests = 0;
        using var client = new HttpClient(new Handler(r =>
        {
            if (++requests == 2)
            {
                AssertGuideRequest(r, guideUrl);
                var guide = guideUrl == AgentGuideUrl ? PublishedModelGuidesTests.AgentGuide : PublishedModelGuidesTests.Guide;
                return new(HttpStatusCode.OK) { Content = new StringContent(guide) };
            }
            Assert.Equal(expected, r.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal("Bearer test-key", r.Headers.Authorization!.ToString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"new"},{"id":"new-fast"},{"id":"new"}]}""") };
        }));
        Assert.Equal(new[] { "new", "new-fast" }, (await new OfficialModelList(client).QueryAsync(url, "test-key", false, default)).Models);
        Assert.Equal(guideUrl is null ? 1 : 2, requests);
    }

    [Theory]
    [InlineData("https://api.openai.com.evil.test/v1")]
    [InlineData("https://api.openai.com@evil.test/v1")]
    [InlineData("https://api.openai.com/v1?x=1")]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v3#x")]
    [InlineData("https://ark.cn-beijing.volces.com:444/api/v3")]
    [InlineData("http://api.openai.com/v1")]
    [InlineData("https://api.openai.com/v1/responses")]
    public async Task RejectsUnknownAddressBeforeSendingKey(string url)
    {
        using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("unexpected request")));
        await Assert.ThrowsAsync<DshException>(() => new OfficialModelList(client).QueryAsync(url, "test-key", false, default));
    }

    [Fact]
    public async Task CodingFallbackOnlyReadsAnonymousSupportedModelsTable()
    {
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.Host == "ark.cn-beijing.volces.com") { return new(HttpStatusCode.NotFound); }
            AssertGuideRequest(r, CodingGuideUrl);
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                <span id="supported-models"></span>
                ### 支持的模型
                |模型 |说明 |
                |---|---|
                |Auto |控制台 |
                |Kimi-K3 `即将下线` |旧款 |
                |Kimi-K3.1-Pro |新款 |
                | |引用 `not-a-model` |

                ### 支持的工具
                |not-a-model |其他 |
                """) };
        }));
        var result = await new OfficialModelList(client).QueryAsync("https://ark.cn-beijing.volces.com/api/coding/v3", "test-key", true, default);
        Assert.Equal(new[] { "kimi-k3.1-pro" }, result.Models);
        Assert.Equal(new ModelQueryProperties(null, null, null), result.Properties!["kimi-k3.1-pro"]);
        Assert.Contains("未验证当前账号", result.Source);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true, true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, true, false)]
    [InlineData(HttpStatusCode.OK, true, true)]
    [InlineData(HttpStatusCode.NotFound, false, true)]
    public async Task CodingFallbackUsesTablePropertiesAndPromotions(HttpStatusCode status, bool recommended, bool promotionMatches)
    {
        var guide = PublishedModelGuidesTests.Guide;
        if (!promotionMatches)
            guide = guide.Replace("kimi-k2.8-preview、Auto 模式，glm-5.4, not-in-table", "not-in-table", StringComparison.Ordinal);
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.AbsoluteUri == ArkBase + "coding/v3/models")
            {
                Assert.Equal("Bearer test-key", r.Headers.Authorization?.ToString());
                return new(status) { Content = new StringContent("""{"data":[]}""") };
            }
            AssertGuideRequest(r, CodingGuideUrl);
            return new(HttpStatusCode.OK) { Content = new StringContent(guide) };
        }));

        var result = await new OfficialModelList(client).QueryAsync(ArkBase + "coding/v3", "test-key", recommended, default);
        bool filtered = recommended && promotionMatches;
        var expected = filtered
            ? new[] { "ark-code-latest", "glm-5.4", "kimi-k2.8-preview" }
            : new[] { "ark-code-latest", "glm-5.4", "glm-5.3", "kimi-k2.8-preview", "kimi-k3.1-pro" };
        Assert.Equal(expected, result.Models);
        Assert.Equal(new ModelQueryProperties(1024000, 128000, true), result.Properties!["glm-5.4"]);
        Assert.Equal(expected.OrderBy(id => id), result.Properties.Keys.OrderBy(id => id));
        Assert.StartsWith("火山 Coding Plan 官方文档", result.Source);
        Assert.Equal(filtered, result.Source.Contains("限时优惠模型", StringComparison.Ordinal));
        Assert.Contains("未验证当前账号", result.Source);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, true)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task AgentFallbackUsesItsOwnAnonymousGuide(HttpStatusCode status, bool recommended)
    {
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.AbsoluteUri == ArkBase + "plan/v3/models")
            {
                Assert.Equal("Bearer test-key", r.Headers.Authorization?.ToString());
                return new(status) { Content = new StringContent("""{"data":[]}""") };
            }
            AssertGuideRequest(r, AgentGuideUrl);
            return new(HttpStatusCode.OK) { Content = new StringContent(PublishedModelGuidesTests.AgentGuide) };
        }));

        var result = await new OfficialModelList(client).QueryAsync(ArkBase + "plan/v3", "test-key", recommended, default);
        Assert.Equal(recommended ? new[] { "ark-code-latest", "glm-5.4", "kimi-k2.8-preview" }
            : new[] { "ark-code-latest", "doubao-seed-2.0-mini", "deepseek-v4-flash", "glm-5.4", "glm-5.3", "kimi-k2.8-preview" },
            result.Models);
        Assert.Equal(new ModelQueryProperties(1024000, 128000, true), result.Properties!["kimi-k2.8-preview"]);
        Assert.StartsWith("火山 Agent Plan 官方文档", result.Source);
        Assert.Equal(recommended, result.Source.Contains("限时优惠模型", StringComparison.Ordinal));
        Assert.Contains("未验证当前账号", result.Source);
    }

    [Theory]
    [InlineData("plan", true)]
    [InlineData("coding", true)]
    [InlineData("plan", false)]
    [InlineData("coding", false)]
    public async Task VerifiedKeyUsesDocumentInsteadOfDatedCatalog(string route, bool recommended)
    {
        var endpoint = ArkBase + route + "/v3";
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.AbsoluteUri == endpoint + "/models")
            {
                Assert.Equal("Bearer test-key", r.Headers.Authorization?.ToString());
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"glm-5-4-261123"},{"id":"doubao-seedance-2-5-flash-261115"}]}""") };
            }
            AssertGuideRequest(r, route == "plan" ? AgentGuideUrl : CodingGuideUrl);
            var guide = route == "plan" ? PublishedModelGuidesTests.AgentGuide : PublishedModelGuidesTests.Guide;
            return new(HttpStatusCode.OK) { Content = new StringContent(guide) };
        }));

        var result = await new OfficialModelList(client).QueryAsync(endpoint, "test-key", recommended, default);
        Assert.DoesNotContain(result.Models, id => id.Contains("261", StringComparison.Ordinal));
        Assert.Equal("ark-code-latest", result.Models[0]);
        Assert.Contains("glm-5.4", result.Models);
        Assert.Equal(new ModelQueryProperties(1024000, 128000, true), result.Properties!["glm-5.4"]);
        Assert.StartsWith(route == "plan" ? "火山 Agent Plan 官方文档" : "火山 Coding Plan 官方文档", result.Source);
        Assert.Equal(recommended, result.Source.Contains("限时优惠模型", StringComparison.Ordinal));
        Assert.Contains("密钥已验证", result.Source);
    }

    [Theory]
    [InlineData("coding")]
    [InlineData("plan")]
    public async Task UnavailableDocumentAfterVerifiedKeyKeepsExistingList(string route)
    {
        var endpoint = ArkBase + route + "/v3";
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.AbsoluteUri == endpoint + "/models")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"glm-5-4-261123"}]}""") };
            AssertGuideRequest(r, route == "plan" ? AgentGuideUrl : CodingGuideUrl);
            return new(HttpStatusCode.ServiceUnavailable);
        }));
        var error = await Assert.ThrowsAsync<DshException>(() => new OfficialModelList(client).QueryAsync(endpoint, "test-key", true, default));
        Assert.Contains("已保留原列表", error.Message);
    }

    [Theory]
    [InlineData("plan", HttpStatusCode.Unauthorized, "Agent Plan 专属")]
    [InlineData("plan", HttpStatusCode.Forbidden, "Agent Plan 专属")]
    [InlineData("coding", HttpStatusCode.Unauthorized, "Coding Plan 专属")]
    public async Task RejectedPlanKeyStillListsDocumentModelsUnverified(string route, HttpStatusCode status, string hint)
    {
        var endpoint = ArkBase + route + "/v3";
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.AbsoluteUri == endpoint + "/models")
                return new(status) { Content = new StringContent("""{"error":{"code":"AuthenticationError","message":"The API key doesn't exist. Request id: 0217x"}}""") };
            AssertGuideRequest(r, route == "plan" ? AgentGuideUrl : CodingGuideUrl);
            var guide = route == "plan" ? PublishedModelGuidesTests.AgentGuide : PublishedModelGuidesTests.Guide;
            return new(HttpStatusCode.OK) { Content = new StringContent(guide) };
        }));
        var result = await new OfficialModelList(client).QueryAsync(endpoint, "test-key", false, default);
        Assert.Equal("ark-code-latest", result.Models[0]);
        Assert.Contains("glm-5.4", result.Models);
        Assert.Contains("未验证", result.Source);
        Assert.Contains(hint, result.Source);
        Assert.Contains("The API key doesn't exist", result.Source);
        Assert.DoesNotContain("Request id", result.Source);
    }

    [Theory]
    [InlineData("coding", HttpStatusCode.OK, """{"data":null}""")]
    [InlineData("plan", HttpStatusCode.OK, """{"data":null}""")]
    public async Task UnauthorizedOrMalformedPlanCatalogCannotUseDocumentFallback(string route, HttpStatusCode status, string body)
    {
        var endpoint = ArkBase + route + "/v3";
        using var client = new HttpClient(new Handler(r =>
        {
            Assert.Equal(endpoint + "/models", r.RequestUri!.AbsoluteUri);
            return new(status) { Content = new StringContent(body) };
        }));
        await Assert.ThrowsAsync<DshException>(() => new OfficialModelList(client).QueryAsync(endpoint, "test-key", true, default));
    }

    [Fact]
    public async Task AliUsesOnlyPublishedConversationTablesWithoutSendingTheKey()
    {
        const string page = """
            <h2 id="支持的模型">支持的模型</h2>
            <table><colgroup><col></colgroup><thead><tr><th>模型 ID（Model ID）</th><th>模型能力</th></tr></thead>
            <tbody><tr><td><p>auto</p></td><td><p>推理模型、文本生成</p></td></tr>
            <tr><td>qwen3.8-max</td><td>视觉理解、文本生成</td></tr>
            <tr><td>qwen-image-3.0-pro</td><td>图片生成</td></tr>
            <tr><td>decision-model</td><td>文本生成、视觉理解</td></tr></tbody></table>
            <table><thead><tr><th>模型 ID（Model ID）</th><th>模型能力</th></tr></thead>
            <tbody><tr><td>new-model</td><td>视觉理解、文本生成</td></tr>
            <tr><td>auto</td><td>文本生成</td></tr></tbody></table>
            <h2>其他</h2>
            """;
        using var client = new HttpClient(new Handler(request =>
        {
            AssertGuideRequest(request, "https://help.aliyun.com/zh/model-studio/token-plan-personal-overview");
            return new(HttpStatusCode.OK) { Content = new StringContent(page) };
        }));
        var list = new OfficialModelList(client);
        var result = await list.QueryAsync(AliTokenPlan.BaseUrl + "/", "never-send", true, default);
        Assert.Equal(new[] { "auto", "qwen3.8-max", "new-model" }, result.Models);
        Assert.True(result.Properties!["new-model"].Image);
        Assert.Contains("未验证", result.Source);
        Assert.Null(await list.ReadPlanGuideAsync(AliTokenPlan.BaseUrl + "?redirect=1", default));
    }

    [Fact]
    public async Task AliMalformedPageKeepsTheExistingList()
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("<h2 id=\"支持的模型\"><thead><tbody></tbody><h2>其他</h2>"),
        }));
        var list = new OfficialModelList(client);
        Assert.Null(await list.ReadPlanGuideAsync(AliTokenPlan.BaseUrl, default));
        await Assert.ThrowsAsync<DshException>(() => list.QueryAsync(AliTokenPlan.BaseUrl, null, false, default));
    }

    private static void AssertGuideRequest(HttpRequestMessage request, string? guideUrl)
    {
        Assert.Equal(guideUrl, request.RequestUri!.AbsoluteUri);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public async Task GuideCanIntroduceANewFamilyButCannotInventAccountAccess()
    {
        using var client = new HttpClient(new Handler(r =>
        {
            if (r.RequestUri!.Host == "api.openai.com")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"gpt-7-nova"},{"id":"tts-1"}]}""") };
            Assert.Null(r.Headers.Authorization);
            return new(HttpStatusCode.OK) { Content = new StringContent("1. **GPT-7 Nova · Low**\n2. **GPT-7 Terra · Medium**") };
        }));
        var result = await new OfficialModelList(client).QueryAsync("https://api.openai.com/v1", "test-key", true, default);
        Assert.Equal(new[] { "gpt-7-nova" }, result.Models);
    }

    [Theory]
    [InlineData(200, "{\"data\":[]}")]
    [InlineData(200, "{\"data\":[{\"id\":\"a,b\"}]}")]
    [InlineData(200, "<html>test-key</html>")]
    [InlineData(401, "test-key")]
    [InlineData(302, "test-key")]
    public async Task BadResponseFailsWithoutReturningEmptyListOrExposingResponse(int status, string body)
    {
        using var client = new HttpClient(new Handler(_ => new((HttpStatusCode)status) { Content = new StringContent(body) }));
        var ex = await Assert.ThrowsAsync<DshException>(() => new OfficialModelList(client).QueryAsync("https://api.openai.com/v1", "test-key", false, default));
        Assert.DoesNotContain("test-key", ex.Message);
    }
}
