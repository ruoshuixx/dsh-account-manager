using AccountManager.Core.Actions;
using Xunit;

namespace AccountManager.Core.Tests;

public class PublishedModelGuidesTests
{
    internal const string Guide = """
        |模型 |说明 |
        |---|---|
        |outside-model |不支持 |

        <span id="supported-models"></span>
        ### 支持模型

        > **注意**
        >
        > * 已结束的活动覆盖 glm-5.3。
        > * Coding Plan 针对指定模型提供限时优惠，当前进行中的活动覆盖 kimi-k2.8-preview、Auto 模式，glm-5.4, not-in-table。具体活动时间请以活动页为准。

        当前进行中的活动覆盖 glm-5.3。
        > 当前进行中的活动覆盖 glm-5.3。

        |模型名称 |长度限制(token) |输入模态 |
        |---|---|---|
        |ark-code-latest |以实际调用模型为准 |以实际调用模型为准 | \
        |> 对应 Auto 模型 | | |
        |glm-5.4 |* 上下文窗口：1024K |文本、图片、视频 | \
        | |* 最大输出：128K | |
        |glm-5.3 |* 上下文窗口：1024K |文本 | \
        |> 说明 |* 最大输出：128K | |
        |kimi-k3 `即将下线` |* 上下文窗口：1024K |文本、图片、视频 | \
        | |* 最大输出：999K | |
        |old-model 下线 |* 上下文窗口：1024K |文本、图片、视频 |
        |kimi-k2.8-preview |* 上下文窗口：1024K |文本、图片、视频 | \
        | |* 最大输出：128k | |
        |kimi-k3.1-pro |* 上下文窗口：1024K |文本、音频 |
        |doubao-embedding-vision |* 上下文窗口：128K |文本、图片、视频 |

        <span id="usage-estimation"></span>
        ### 用量预估说明
        > **注意**
        > 当前进行中的活动覆盖 glm-5.3。
        |模型 |说明 |
        |---|---|
        |unrelated-model |其他 |
        """;

    internal const string AgentGuide = """
        <span id="plan-details"></span>
        ## 套餐权益

        <span id="supported-models-harness"></span>
        ### 支持模型及 Harness

        > **注意**
        >
        > * Agent Plan 针对指定模型提供限时优惠，当前进行中的活动覆盖 Auto 模式、minimax-m4、glm-5.4、deepseek-v4.1-flash、deepseek-v4.1-flash-economy、kimi-k2.8-preview、kimi-k3.1-pro。具体活动时间、活动状态与优惠规则请以活动页为准。
        > * `glm-5.3` 支持 1M 级上下文窗口。

        |分类 |领域 |模型名称 |长度限制(token) |输入模态 |Small |Medium |Large |Max |
        |---|---|---|---|---|---|---|---|---|
        |模型 |文本生成 |ark-code-latest |以实际调用模型为准 |以实际调用模型为准 |⬤ |⬤ |⬤ |⬤ | \
        | | |> 对应 Auto 模型 | | | | | | |
        |^^|文本生成（极速） |doubao-seed-2.0-mini |* 上下文窗口：256K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：128K |图片 | | | | | \
        | | | | |视频 | | | | | \
        | | | | |音频 | | | | |
        |^^|文本生成（标准） |deepseek-v4-flash |* 上下文窗口：1024K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：384K | | | | | |
        |^^|文本生成（进阶） |glm-5.4 |* 上下文窗口：1024K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：128K |图片 | | | | | \
        | | | | |视频 | | | | |
        | |文本生成（进阶） |glm-5.3 (glm-latest) |* 上下文窗口：1024K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：128K | | | | | |
        |^^|文本生成（进阶） |kimi-k2.8-preview |* 上下文窗口：1024K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：128k |图片 | | | | | \
        | | | | |视频 | | | | |
        |^^|文本生成（进阶） |kimi-k3 `即将下线` |* 上下文窗口：1024K |文本 |— |⬤ |⬤ |⬤ | \
        | | | |* 最大输出：999K |图片 | | | | |
        |^^|文本生成（进阶） |old-model (old-latest) 下线 |— |文本 |⬤ |⬤ |⬤ |⬤ |
        |^^|文本生成（进阶） |text-embedding-1 |— |文本 |⬤ |⬤ |⬤ |⬤ |
        |^^|向量化 |doubao-embedding-vision |* 上下文窗口：128K |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | | |图片 | | | | | \
        | | | | |视频 | | | | |
        |^^|向量化 |dense-vector |— |文本 |⬤ |⬤ |⬤ |⬤ |
        |^^|图片生成 |doubao-seedream-5-0-pro |— |文本 |⬤ |⬤ |⬤ |⬤ | \
        | | | | |图片 | | | | |
        |^^|视频生成 |doubao-seedance-2.0 |— |文本 |— |—  |⬤ |⬤ | \
        | | | | |图片 | | | | | \
        | | | | |视频 | | | | |
        |^^|语音模型 |doubao-seed-tts-2.0 |— |文本 |⬤ |⬤ |⬤ |⬤ |
        |Harness|专业数据集 |— |— |— |⬤ |⬤ |⬤ |⬤ |
        |Harness|文本生成 |harness-tool |— |— |⬤ |⬤ |⬤ |⬤ |
        """;

    [Fact]
    public void ReadsAgentTextModelsAcrossRowsAndIgnoresAliasesAndOtherDomains()
    {
        Assert.Collection(PublishedModelGuides.AgentModels(AgentGuide),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("ark-code-latest", new(null, null, null), true), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("doubao-seed-2.0-mini", new(256000, 128000, true), false), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("deepseek-v4-flash", new(1024000, 384000, false), false), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("glm-5.4", new(1024000, 128000, true), true), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("glm-5.3", new(1024000, 128000, false), false), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("kimi-k2.8-preview", new(1024000, 128000, true), true), row));
    }

    [Fact]
    public void AgentTextAndAudioWithoutAnImageEntryDoesNotImplyTextOnly()
    {
        var markdown = AgentGuide.Replace("| | | |* 最大输出：384K | | | | | |",
            "| | | |* 最大输出：384K |音频 | | | | |", StringComparison.Ordinal);
        var model = Assert.Single(PublishedModelGuides.AgentModels(markdown), row => row.Id == "deepseek-v4-flash");
        Assert.Null(model.Properties.Image);
    }

    [Fact]
    public void AgentGuideDoesNotSkipAnUnknownFirstTable()
    {
        var markdown = AgentGuide.Replace("### 支持模型及 Harness",
            "### 支持模型及 Harness\n\n|模型|说明|\n|---|---|\n|unknown-model|未知|", StringComparison.Ordinal);
        Assert.Empty(PublishedModelGuides.AgentModels(markdown));
    }

    [Fact]
    public void ReadsSupportedModelsLimitsModalitiesAndCurrentPromotions()
    {
        var rows = PublishedModelGuides.CodingModels(Guide);
        Assert.Collection(rows,
            row => Assert.Equal(new PublishedModelGuides.PlanModel("ark-code-latest", new(null, null, null), true), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("glm-5.4", new(1024000, 128000, true), true), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("glm-5.3", new(1024000, 128000, false), false), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("kimi-k2.8-preview", new(1024000, 128000, true), true), row),
            row => Assert.Equal(new PublishedModelGuides.PlanModel("kimi-k3.1-pro", new(1024000, null, null), false), row));
    }

    [Fact]
    public void ReadsLegacyTableWithoutInferringPropertiesFromDescription()
    {
        var rows = PublishedModelGuides.CodingModels("""
            <span id="supported-models"></span>
            ### 支持的模型
            |模型 |说明 |
            |---|---|
            |`Legacy-Model` |上下文窗口：128K、图片 |
            |legacy-embedding |向量化模型 |
            """);
        Assert.Equal(new PublishedModelGuides.PlanModel("legacy-model", new(null, null, null), false), Assert.Single(rows));
    }

    [Fact]
    public void UnknownHeaderDoesNotSelectALaterTableInTheSameSection()
    {
        Assert.Empty(PublishedModelGuides.CodingModels("""
            <span id="supported-models"></span>
            ### 支持模型
            |模型名称 |价格 |
            |---|---|
            |unknown-model |未知 |

            |模型 |说明 |
            |---|---|
            |unrelated-model |其他 |
            """));
    }

    [Theory]
    [InlineData("# 目录")]
    [InlineData("<span id=\"supported-models\"></span>\n### 支持模型\n\n### 下一个章节")]
    [InlineData("<span id=\"supported-models\"></span>\n### 支持模型\n\n<span id=\"usage-estimation\"></span>")]
    public void NeverReadsTableOutsideAnchoredSection(string prefix)
    {
        Assert.Empty(PublishedModelGuides.CodingModels(prefix + "\n|模型|说明|\n|---|---|\n|unrelated-model|其他|"));
    }

    [Theory]
    [InlineData("1.5K", 1500)]
    [InlineData("0K", null)]
    [InlineData("-20K", null)]
    [InlineData("2147484K", null)]
    [InlineData("以实际调用模型为准", null)]
    public void OnlyReadsPositiveTokenLimitsThatFitInInt32(string limit, int? expected)
    {
        var rows = PublishedModelGuides.CodingModels($"""
            <span id="supported-models"></span>
            |模型名称 |长度限制(token) |输入模态 |
            |---|---|---|
            |example-model |* 上下文窗口：{limit} |文本 |
            """);
        Assert.Equal(expected, Assert.Single(rows).Properties.ContextWindow);
    }
}
