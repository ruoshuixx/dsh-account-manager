using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using Xunit;

namespace AccountManager.Core.Tests;

public class ModelVariantBuilderTests
{
    private const string ArkUrl = "https://ark.cn-beijing.volces.com/api/coding/v3";

    [Theory]
    [InlineData("qwen4-max", 1_000_000, 131_072, true, "low,high,xhigh")]
    [InlineData("qwen3.8-flash", 1_000_000, 131_072, true, "low,medium,xhigh")]
    [InlineData("qwen3.7-max", 1_000_000, 131_072, false, "")]
    [InlineData("qwen3.6-flash", 1_000_000, 65_536, true, "")]
    [InlineData("deepseek-v4-pro", 1_000_000, 393_216, false, "high,max")]
    [InlineData("deepseek-v4-pro-0813", 1_000_000, 393_216, false, "low,high,max")]
    [InlineData("deepseek-v4.1-flash-1214", 1_000_000, 393_216, true, "")]
    [InlineData("glm-5.3", 1_048_576, 131_072, false, "low,high,max")]
    [InlineData("glm-5.4", 1_048_576, 131_072, true, "")]
    public void AliPlanUsesExactModelCapabilities(string id, int window, int output, bool image, string efforts)
    {
        var entry = ModelVariantBuilder.NewModelEntry(id, true, AliTokenPlan.BaseUrl + "/");
        var limits = entry[ProviderViewMapper.ExtraKey]!;
        Assert.Equal(window, limits["contextWindow"]!.GetValue<int>());
        Assert.Equal(output, limits["maxTokens"]!.GetValue<int>());
        Assert.Equal(image, limits["input"]!.AsArray().Any(v => v!.GetValue<string>() == "image"));
        Assert.Equal(image, ModelVariantBuilder.SupportsImagesByDefault(id, true, AliTokenPlan.BaseUrl));
        if (efforts == "") { Assert.False(entry.ContainsKey("variants")); }
        else { Assert.Equal(efforts.Split(','), entry["variants"]!.AsArray().Select(v => v!["body"]!["reasoning"]!["effort"]!.GetValue<string>())); }
    }

    [Fact]
    public void AliPlanDoesNotGuessAutoLimitsOrCapabilitiesForUnlistedModels()
    {
        var auto = ModelVariantBuilder.NewModelEntry("auto", true, AliTokenPlan.BaseUrl);
        Assert.Null(auto["variants"]);
        Assert.Null(auto[ProviderViewMapper.ExtraKey]?["contextWindow"]);
        Assert.Null(auto[ProviderViewMapper.ExtraKey]?["maxTokens"]);
        Assert.False(ModelVariantBuilder.SupportsImagesByDefault("auto", true, AliTokenPlan.BaseUrl));
        var unknown = ModelVariantBuilder.NewModelEntry("deepseek-v4-pro-new", true, AliTokenPlan.BaseUrl);
        Assert.Null(unknown["variants"]);
        Assert.Null(unknown[ProviderViewMapper.ExtraKey]);
        Assert.Equal(new AccountManager.Core.Actions.ModelQueryProperties(null, null, true),
            AliTokenPlan.Properties("deepseek-v4-pro-new", true));
        Assert.False(AliTokenPlan.Properties("qwen4-max", false).Image);
    }

    [Fact]
    public void AliChatPreservesExplicitOverridesWhenFillingMissingValues()
    {
        var entry = ModelVariantBuilder.NewModelEntry("qwen3.6-flash", false, AliTokenPlan.BaseUrl);
        Assert.Equal(new[] { "low", "medium", "xhigh" }, entry["variants"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()));
        entry["variants"] = new JsonArray();
        var limits = entry[ProviderViewMapper.ExtraKey]!.AsObject();
        limits["input"] = new JsonArray("text");
        limits["contextWindow"] = 128000;
        limits.Remove("maxTokens");
        Assert.True(ModelVariantBuilder.TryAddMissingVariants(entry, "qwen3.6-flash", false, AliTokenPlan.BaseUrl));
        Assert.Equal(65536, limits["maxTokens"]!.GetValue<int>());
        Assert.Equal(128000, limits["contextWindow"]!.GetValue<int>());
        Assert.Single(limits["input"]!.AsArray());
        Assert.Empty(entry["variants"]!.AsArray());
        Assert.False(ModelVariantBuilder.TryAddMissingVariants(entry, "qwen3.6-flash", false, AliTokenPlan.BaseUrl));
    }

    [Theory]
    [InlineData("https://TOKEN-PLAN.cn-beijing.maas.aliyuncs.com:443/compatible-mode/v1/", true)]
    [InlineData("https://token-plan.cn-beijing.maas.aliyuncs.com.example.test/compatible-mode/v1", false)]
    [InlineData("https://user@token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", false)]
    [InlineData("https://token-plan.cn-beijing.maas.aliyuncs.com:8443/compatible-mode/v1", false)]
    [InlineData("http://token-plan.cn-beijing.maas.aliyuncs.com/compatible-mode/v1", false)]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", false)]
    [InlineData("https://coding.dashscope.aliyuncs.com/v1", false)]
    [InlineData(AliTokenPlan.BaseUrl + "/responses", false)]
    [InlineData(AliTokenPlan.BaseUrl + "?test", false)]
    [InlineData(AliTokenPlan.BaseUrl + "#fragment", false)]
    [InlineData(null, false)]
    public void AliDefaultsAreLimitedToTheOfficialPlanEndpoint(string? url, bool expected)
    {
        var entry = ModelVariantBuilder.NewModelEntry("qwen4-max", true, url);
        Assert.Equal(expected, entry.ContainsKey("variants"));
        Assert.Equal(expected, entry.ContainsKey(ProviderViewMapper.ExtraKey));
        Assert.Equal(expected, ModelVariantBuilder.SupportsImagesByDefault("qwen4-max", true, url));
    }

    [Theory]
    [InlineData("deepseek-v4-pro", "low,high")]
    [InlineData("deepseek-v4.1-flash", "low,high")]
    [InlineData("glm-5.3-flash", "low,high,max")]
    [InlineData("glm-5.2", "high,max")]
    [InlineData("doubao-seed-2.1-turbo", "low,medium,high")]
    public void ResponsesEntryUsesExpectedBodyShape(string modelId, string expected)
    {
        var entry = ModelVariantBuilder.NewModelEntry(modelId, true, ArkUrl);
        var variants = entry["variants"]!.AsArray();
        Assert.Equal(modelId, entry["name"]!.GetValue<string>());
        Assert.Equal(expected.Split(','), variants.Select(v => v!["id"]!.GetValue<string>()));
        foreach (var variant in variants)
        {
            Assert.Equal(variant!["id"]!.GetValue<string>(), variant["body"]!["reasoning"]!["effort"]!.GetValue<string>());
            Assert.DoesNotContain(variant["id"]!.GetValue<string>(), new[] { "none", "minimal" });
        }
    }

    [Theory]
    [InlineData("glm-5.3")]
    [InlineData("kimi-k2.7-code")]
    [InlineData("minimax-m3")]
    [InlineData("ark-code-latest")]
    [InlineData("deepseek-v4-professional")]
    [InlineData("unknown-model")]
    public void UnlistedModelDoesNotGetVariants(string modelId)
    {
        Assert.False(ModelVariantBuilder.NewModelEntry(modelId, true, ArkUrl).ContainsKey("variants"));
    }

    [Fact]
    public void ChatDoesNotGetVariants()
    {
        Assert.False(ModelVariantBuilder.NewModelEntry("deepseek-v4-pro", false, ArkUrl).ContainsKey("variants"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("[{\"id\":\"custom\"}]")]
    public void BuilderPreservesExplicitVariants(string json)
    {
        var entry = new JsonObject { ["name"] = "deepseek-v4-pro", ["variants"] = JsonNode.Parse(json) };
        var before = entry.DeepClone();
        Assert.False(ModelVariantBuilder.TryAddMissingVariants(entry, "deepseek-v4-pro", true, ArkUrl));
        Assert.True(JsonNode.DeepEquals(before, entry));
    }

    [Theory]
    [InlineData("https://ark.cn-beijing.volces.com/api/coding/v3", true)]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v3/", true)]
    [InlineData("https://ARK.CN-BEIJING.VOLCES.COM/api/coding/v3/", true)]
    [InlineData("https://ark.cn-beijing.volces.com/api/v3", false)]
    [InlineData("https://example.test/api/coding/v3", false)]
    [InlineData("https://ark.cn-beijing.volces.com.example.test/api/plan/v3", false)]
    [InlineData("https://ark.cn-beijing.volces.com@evil.test/api/plan/v3", false)]
    [InlineData("https://user@ark.cn-beijing.volces.com/api/plan/v3", false)]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v3/responses", false)]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v30", false)]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v3?x=1", false)]
    [InlineData("https://ark.cn-beijing.volces.com/api/plan/v3#x", false)]
    [InlineData("https://ark.cn-beijing.volces.com:8443/api/plan/v3", false)]
    [InlineData("http://ark.cn-beijing.volces.com/api/plan/v3", false)]
    [InlineData("", false)]
    public void UrlLimitsGenerationToTheTwoArkPlans(string url, bool expected)
    {
        Assert.Equal(expected, ModelVariantBuilder.IsArkPlanEndpoint(url));
        Assert.Equal(expected, ModelVariantBuilder.NewModelEntry("deepseek-v4-pro", true, url).ContainsKey("variants"));
    }
}
