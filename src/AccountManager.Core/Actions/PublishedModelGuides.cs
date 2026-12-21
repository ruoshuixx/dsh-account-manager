using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AccountManager.Core.Dsh;

namespace AccountManager.Core.Actions;

internal static class PublishedModelGuides
{
    internal const string CodingUrl = "https://ark.volcengine.com/region:cn-beijing/docs/coding-plan-personal-plan-overview.md";
    internal const string AgentUrl = "https://ark.volcengine.com/region:cn-beijing/docs/agent-plan-personal-plan-overview.md";
    internal const string OpenAiUrl = "https://developers.openai.com/api/docs/guides/model-selection.md";
    internal const string AliUrl = "https://help.aliyun.com/zh/model-studio/token-plan-personal-overview";

    private static readonly Regex PlanModelId = new(@"\A[a-zA-Z][a-zA-Z0-9]*(?:-[a-zA-Z0-9.]+)+\z");

    internal sealed record PlanModel(string Id, ModelQueryProperties Properties, bool Promoted);

    internal static IReadOnlyList<PlanModel> CodingModels(string markdown) => PlanModels(markdown, agent: false);

    internal static IReadOnlyList<PlanModel> AgentModels(string markdown) => PlanModels(markdown, agent: true);

    internal static IReadOnlyList<PlanModel> AliModels(string html)
    {
        // The page also embeds a JSON-escaped copy. Read only the rendered section, whose
        // table heads and bodies are XML-compatible (the preceding HTML <col> tags aren't).
        var start = html.IndexOf("<h2 id=\"支持的模型\">", StringComparison.Ordinal);
        if (start < 0) { return []; }
        var end = html.IndexOf("<h2", start + 1, StringComparison.Ordinal);
        if (end < 0) { return []; }
        var rows = new List<PlanModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while ((start = html.IndexOf("<thead", start, end - start, StringComparison.Ordinal)) >= 0)
        {
            var close = html.IndexOf("</tbody>", start, end - start, StringComparison.Ordinal);
            if (close < 0) { return []; }
            close += "</tbody>".Length;
            XElement table;
            try { table = XElement.Parse("<table>" + html[start..close] + "</table>"); }
            catch (System.Xml.XmlException) { return []; }
            start = close;
            var headers = table.Descendants("th").Select(cell => cell.Value.Trim());
            if (!headers.SequenceEqual(["模型 ID（Model ID）", "模型能力"])) { continue; }
            foreach (var row in table.Elements("tbody").Elements("tr"))
            {
                var cells = row.Elements("td").ToArray();
                if (cells.Length != 2) { continue; }
                var id = cells[0].Value.Trim();
                var ability = cells[1].Element("p")?.Value ?? cells[1].Value;
                // decision-model is served on /systemone, not the conversation API.
                if (id == "decision-model" || (id != "auto" && !Regex.IsMatch(id, @"\A[a-z][a-z0-9.]*(?:-[a-z0-9.]+)+\z")) ||
                    !ability.Contains("文本生成") || !seen.Add(id)) { continue; }
                rows.Add(new(id, AliTokenPlan.Properties(id, ability.Contains("视觉理解")), false));
            }
        }
        return rows;
    }

    private static IReadOnlyList<PlanModel> PlanModels(string markdown, bool agent)
    {
        var section = agent ? "<span id=\"supported-models-harness\"></span>" : "<span id=\"supported-models\"></span>";
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } anchor)
        {
            if (anchor.AsSpan().Trim().SequenceEqual(section)) { break; }
        }

        var promoted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var atSectionStart = true;
        var inNotice = false;
        Span<Range> cells = stackalloc Range[10];
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.AsSpan().Trim();
            if (line.IsEmpty) { inNotice = false; continue; }
            if (line.StartsWith("<span id=", StringComparison.Ordinal)) { break; }
            if (line[0] == '#')
            {
                if (!atSectionStart) { break; }
                atSectionStart = false;
                continue;
            }
            atSectionStart = false;

            if (line[0] == '>')
            {
                var quote = line[1..].Trim();
                if (quote.SequenceEqual("**注意**")) { inNotice = true; }
                else if (inNotice) { AddPromotions(quote, promoted); }
                continue;
            }
            inNotice = false;
            if (line[0] != '|') { continue; }

            // Only the first table in the anchored section is eligible. Unknown schemas fail closed.
            line = line[1..];
            var columns = SplitCells(line, cells);
            if (agent)
            {
                if (columns == 9 && line[cells[0]].SequenceEqual("分类") && line[cells[1]].SequenceEqual("领域") &&
                    line[cells[2]].SequenceEqual("模型名称") && line[cells[3]].SequenceEqual("长度限制(token)") &&
                    line[cells[4]].SequenceEqual("输入模态") && line[cells[5]].SequenceEqual("Small") &&
                    line[cells[6]].SequenceEqual("Medium") && line[cells[7]].SequenceEqual("Large") &&
                    line[cells[8]].SequenceEqual("Max"))
                    return ReadPlanTable(reader, columns, promoted);
            }
            else if ((columns == 2 && line[cells[0]].SequenceEqual("模型") && line[cells[1]].SequenceEqual("说明")) ||
                (columns == 3 && line[cells[0]].SequenceEqual("模型名称") &&
                    line[cells[1]].SequenceEqual("长度限制(token)") && line[cells[2]].SequenceEqual("输入模态")))
                return ReadPlanTable(reader, columns, promoted);
            break;
        }
        return [];
    }

    private static IReadOnlyList<PlanModel> ReadPlanTable(StringReader reader, int columns, HashSet<string> promoted)
    {
        var rows = new List<PlanModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? id = null;
        int? contextWindow = null, maxTokens = null;
        bool? image = null;
        var textOnly = true;
        var nameColumn = columns == 9 ? 2 : 0;
        Span<Range> cells = stackalloc Range[10];
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.AsSpan().Trim();
            if (line.IsEmpty || line[0] != '|') { break; }
            line = line[1..];
            var validRow = SplitCells(line, cells) == columns;
            var name = validRow ? line[cells[nameColumn]] : default;
            if (!validRow || (!name.IsEmpty && name[0] != '>'))
            {
                AddModel();
                id = null;
                contextWindow = maxTokens = null;
                image = null;
                textOnly = true;
                if (nameColumn > 0)
                {
                    if (!validRow || line[cells[0]].SequenceEqual("Harness") ||
                        !line[cells[1]].StartsWith("文本生成", StringComparison.Ordinal))
                        continue;

                    var alias = name.IndexOf(" (", StringComparison.Ordinal);
                    if (alias >= 0 && name[^1] == ')' && PlanModelId.IsMatch(name[(alias + 2)..^1]))
                        name = name[..alias];
                }
                // Status suffixes (including 下线 and 即将下线) are not bare model IDs.
                name = name.Trim('`');
                if (PlanModelId.IsMatch(name) && !name.Contains("embedding", StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = name.ToString().ToLowerInvariant();
                    if (seen.Add(normalized)) { id = normalized; }
                }
            }
            if (id is null || columns == 2) { continue; }

            ReadTokenLimit(line[cells[nameColumn + 1]], ref contextWindow, ref maxTokens);
            var modality = line[cells[nameColumn + 2]];
            if (modality.Contains("图片", StringComparison.Ordinal)) { image = true; }
            else if (image != true && !modality.IsEmpty)
            {
                textOnly &= modality.SequenceEqual("文本");
                image = textOnly ? false : null;
            }
        }
        AddModel();
        return rows;

        void AddModel()
        {
            if (id is not null) { rows.Add(new(id, new(contextWindow, maxTokens, image), promoted.Contains(id))); }
        }
    }

    private static int SplitCells(ReadOnlySpan<char> line, Span<Range> cells)
    {
        var count = line.Split(cells, '|', StringSplitOptions.TrimEntries);
        // The final pipe can be followed by a hard line break marker on the first physical row.
        return line[cells[count - 1]] is [] or ['\\'] ? count - 1 : 0;
    }

    private static void ReadTokenLimit(ReadOnlySpan<char> cell, ref int? contextWindow, ref int? maxTokens)
    {
        cell = cell.TrimStart('*').TrimStart();
        var separator = cell.IndexOfAny('：', ':');
        if (separator < 0) { return; }
        var number = cell[(separator + 1)..].Trim();
        if (number.IsEmpty || number[^1] is not ('K' or 'k') ||
            !decimal.TryParse(number[..^1].TrimEnd(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var kilo) ||
            kilo <= 0 || kilo > int.MaxValue / 1000m)
            return;
        var tokens = kilo * 1000;
        if (tokens != decimal.Truncate(tokens)) { return; }

        var label = cell[..separator].TrimEnd();
        if (label.SequenceEqual("上下文窗口")) { contextWindow = (int)tokens; }
        else if (label.SequenceEqual("最大输出")) { maxTokens = (int)tokens; }
    }

    private static void AddPromotions(ReadOnlySpan<char> quote, HashSet<string> promoted)
    {
        const string marker = "当前进行中的活动覆盖";
        var start = quote.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) { return; }
        var list = quote[(start + marker.Length)..];
        var end = list.IndexOfAny('。', '；');
        if (end >= 0) { list = list[..end]; }
        while (!list.IsEmpty)
        {
            var separator = list.IndexOfAny('、', '，', ',');
            var name = (separator < 0 ? list : list[..separator]).Trim().Trim('`');
            if (name.SequenceEqual("Auto 模式")) { promoted.Add("ark-code-latest"); }
            else if (PlanModelId.IsMatch(name)) { promoted.Add(name.ToString()); }
            if (separator < 0) { break; }
            list = list[(separator + 1)..];
        }
    }

    internal static IReadOnlyList<string> OpenAiPicks(string markdown, IReadOnlyList<string> visible)
    {
        // Match names against actual IDs: never send a model name invented from prose.
        var names = Regex.Matches(markdown, @"(?m)^\d+\.\s+\*\*([^*\r\n·]+) · [^*\r\n]+\*\*")
            .Select(m => m.Groups[1].Value.Trim().Replace(' ', '-')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return visible.Where(names.Contains).ToArray();
    }
}
