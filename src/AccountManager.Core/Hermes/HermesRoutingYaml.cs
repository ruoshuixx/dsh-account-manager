using System.Text;
using AccountManager.Core.Dsh;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace AccountManager.Core.Hermes;

// Keep the source, not an emitted YAML object: irrelevant settings can have shared anchors,
// comments, block scalars, and types that must not be normalized by a routing edit.
internal sealed class HermesRoutingYaml
{
    internal sealed class Node(ParsingEvent token)
    {
        internal readonly ParsingEvent Token = token;
        internal readonly List<Node> Children = [];
        internal Node? Target;
        internal int Start => (int)Token.Start.Index;
        internal int End = (int)token.End.Index;
        internal bool IsMap => Token is MappingStart;
        internal bool IsList => Token is SequenceStart;
        internal bool Flow => Token is MappingStart { Style: MappingStyle.Flow } or SequenceStart { Style: SequenceStyle.Flow };
        internal bool Shared => Token is AnchorAlias || Token is NodeEvent { Anchor.IsEmpty: false };
        internal Node Resolved => Target ?? this;
        internal bool IsNull => Token is Scalar s && (s.Tag == "tag:yaml.org,2002:null" ||
            s.Tag.IsEmpty && s.Style == ScalarStyle.Plain && s.Value is "" or "~" or "null" or "Null" or "NULL");
    }

    internal readonly record struct Edit(int Start, int End, string Text);
    internal readonly record struct Piece(int Start, int End, int Indent, bool HasDash);
    internal readonly string Text;
    internal readonly string Newline;
    internal readonly Node? Root;

    internal HermesRoutingYaml(string text)
    {
        Text = text;
        Newline = YamlText.DetectNewline(text);
        var parser = new Parser(new StringReader(text));
        var anchors = new Dictionary<AnchorName, Node>();
        try
        {
            parser.Consume<StreamStart>();
            if (parser.TryConsume<DocumentStart>(out _))
            {
                Root = ReadNode(0);
                parser.Consume<DocumentEnd>();
            }
            parser.Consume<StreamEnd>();
        }
        catch (Exception ex) when (ex is YamlException or InvalidOperationException) { throw Format(); }

        Node ReadNode(int depth)
        {
            if (depth > 100 || parser.Current is not (NodeEvent or AnchorAlias)) throw Format();
            var node = new Node(parser.Current);
            if (node.Token is NodeEvent { Anchor.IsEmpty: false } anchored && !anchors.TryAdd(anchored.Anchor, node))
                throw Format();
            if (node.Token is AnchorAlias alias)
                node.Target = anchors.TryGetValue(alias.Value, out var target) ? target : throw Format();
            parser.MoveNext();
            if (!node.IsMap && !node.IsList) return node;
            while (parser.Current is not (MappingEnd or SequenceEnd)) node.Children.Add(ReadNode(depth + 1));
            // YamlDotNet marks a flow end at (not after) the closing delimiter.
            if (node.Flow) node.End = (int)parser.Current.Start.Index + 1;
            else if (node.Children.Count != 0) node.End = node.Children[^1].End;
            parser.MoveNext();
            return node;
        }
    }

    internal static DshFormatException Format() => new("Hermes config.yaml 格式无效或包含不支持的路由设置，未改写配置。");

    // Routing maps must be explicit. Catalog maps are read-only and can inherit YAML merges.
    internal static Dictionary<string, Node> Fields(Node map, bool catalog = false)
    {
        var remaining = 100_000;
        return ReadFields(map, 0);

        Dictionary<string, Node> ReadFields(Node map, int depth)
        {
            remaining -= map.Resolved.Children.Count + 1;
            if (remaining < 0 || depth > 24 || !catalog && map.Token is AnchorAlias) throw Format();
            map = map.Resolved;
            if (!map.IsMap || !StandardTag(map, "map")) throw Format();
            var fields = new Dictionary<string, Node>(StringComparer.Ordinal);
            Node? merge = null;
            for (var i = 0; i < map.Children.Count; i += 2)
            {
                var key = map.Children[i];
                var val = map.Children[i + 1];
                if (key.Token is Scalar s && s.Value == "<<" &&
                    (s.Tag == "tag:yaml.org,2002:merge" || s.Tag.IsEmpty && s.Style == ScalarStyle.Plain))
                {
                    if (!catalog || merge is not null) throw Format();
                    merge = val.Resolved;
                }
                else if (!fields.TryAdd(ScalarText(key), val)) throw Format();
            }
            if (merge is not null)
            {
                if (merge.IsList)
                {
                    foreach (var source in merge.Children) Inherit(source);
                }
                else Inherit(merge);
            }
            return fields;

            void Inherit(Node source)
            {
                foreach (var field in ReadFields(source, depth + 1)) fields.TryAdd(field.Key, field.Value);
            }
        }
    }

    internal static bool StandardTag(Node node, string kind) => node.Token is not NodeEvent t ||
        t.Tag.IsEmpty || t.Tag == "tag:yaml.org,2002:" + kind;

    internal static string ScalarText(Node node)
    {
        if (node.Token is not Scalar s || !StandardTag(node, "str") || node.IsNull ||
            s.Tag.IsEmpty && s.Style == ScalarStyle.Plain && NonString.IsMatch(s.Value)) throw Format();
        return s.Value;
    }

    // PyYAML's SafeLoader uses YAML 1.1 implicit types, including booleans, sexagesimal and dates.
    private static readonly System.Text.RegularExpressions.Regex NonString = new(
        @"\A(?:yes|no|on|off|true|false|[-+]?(?:(?:[0-9][0-9_]*)(?::[0-5]?[0-9])*(?:\.[0-9_]*(?:e[+-][0-9]+)?)?|\.[0-9_]+(?:e[+-][0-9]+)?|0[xob][0-9a-f_]+|\.(?:inf|nan))|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[Tt ].*)?)\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    internal string Apply(List<Edit> edits, int start = 0, int? end = null)
    {
        if (edits.Count == 0) return end is null && start == 0 ? Text : Text[start..(end ?? Text.Length)];
        // Preserve order for an insertion immediately before a replacement at the same position.
        var output = new StringBuilder();
        var pos = start;
        foreach (var edit in edits.OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (edit.Start < pos) throw Format();
            output.Append(Text, pos, edit.Start - pos).Append(edit.Text);
            pos = edit.End;
        }
        return output.Append(Text, pos, (end ?? Text.Length) - pos).ToString();
    }

    internal int Column(int pos) => YamlText.Column(Text, pos);
    internal int InlineEnd(int end)
    {
        if (end > 0 && Text[end - 1] is '\r' or '\n') return end;
        var lineEnd = YamlText.LineEnd(Text, end);
        var p = end;
        while (p < lineEnd && Text[p] is ' ' or '\t') p++;
        return p == lineEnd || Text[p] == '#' ? lineEnd : end;
    }

    internal List<Piece> ListPieces(Node list)
    {
        var pieces = new List<Piece>(list.Children.Count);
        var from = list.Start;
        var indent = Column(from);
        foreach (var item in list.Children)
        {
            var start = list.Flow ? item.Start : FindDash(from, item.Start, indent);
            var end = list.Flow ? item.End : InlineEnd(item.End);
            pieces.Add(new(start, end, list.Flow ? Column(start) : indent, !list.Flow));
            from = end;
        }
        return pieces;
    }

    private int FindDash(int from, int to, int indent)
    {
        for (var p = from; p < to; p++)
            if (Text[p] == '-' && char.IsWhiteSpace(Text[p + 1]) && Column(p) == indent) return p;
        throw Format();
    }

    // Gaps between YAML events contain only trivia and collection punctuation. Keep comments
    // that don't belong to any item even when the neighboring routes are removed or reordered.
    internal void AppendComments(StringBuilder output, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (Text[i] != '#') continue;
            var stop = Math.Min(YamlText.LineEnd(Text, i), end);
            if (output.Length > 0 && output[^1] != '\n') output.Append(Newline);
            output.Append(Text, i, stop - i).Append(Newline);
            i = stop;
        }
    }

    internal string Reindent(string value, int from, int to)
    {
        if (from == to || !value.Contains('\n')) return value;
        var b = new StringBuilder(value.Length);
        var p = 0;
        while (p < value.Length)
        {
            var nl = value.IndexOf('\n', p);
            if (nl < 0) nl = value.Length - 1;
            b.Append(value, p, nl - p + 1);
            p = nl + 1;
            var start = p;
            while (p < value.Length && value[p] == ' ') p++;
            if (p < value.Length && value[p] is not ('\r' or '\n')) b.Append(' ', Math.Max(0, p - start + to - from));
            else b.Append(value, start, p - start);
        }
        return b.ToString();
    }

    internal void ChangeFields(Node map, IReadOnlyDictionary<string, string?> changes, List<Edit> edits)
    {
        if (map.Shared) throw Format();
        var found = new HashSet<string>(StringComparer.Ordinal);
        var lastKept = -1;
        var hasComma = false;
        for (var i = 0; i < map.Children.Count; i += 2)
        {
            var key = map.Children[i];
            var value = map.Children[i + 1];
            var name = ScalarText(key);
            var comma = map.Flow ? FindComma(value.End,
                i + 2 < map.Children.Count ? map.Children[i + 2].Start : map.End - 1) : -1;
            if (!changes.TryGetValue(name, out var replacement))
            {
                lastKept = value.End;
                hasComma = comma >= 0;
                continue;
            }
            found.Add(name);
            if (key.Shared || value.Shared) throw Format();
            if (replacement is null)
            {
                var remaining = string.Empty;
                if (!map.Flow)
                {
                    if (value.Start > YamlText.LineEnd(Text, key.End))
                    {
                        var comments = new StringBuilder();
                        AppendComments(comments, key.End, value.Start);
                        remaining = comments.ToString();
                    }
                    if (remaining.Length == 0 && EndsLine(value.End)) remaining = Newline;
                }
                edits.Add(new(key.Start, value.End, remaining));
                if (comma >= 0) edits.Add(new(comma, comma + 1, string.Empty));
                continue;
            }
            var before = value.Start == key.End + 1 ? " " : "";
            var after = !map.Flow && EndsLine(value.End) && value.End > value.Start &&
                !replacement.EndsWith('\n') ? Newline : "";
            edits.Add(new(value.Start, value.End, before + replacement + after));
            lastKept = value.End;
            hasComma = comma >= 0;
        }
        var add = changes.Where(pair => pair.Value is not null && !found.Contains(pair.Key)).ToArray();
        if (add.Length == 0) return;
        var fields = add.Select(pair => Quote(pair.Key) + ": " + pair.Value);
        if (map.Flow)
        {
            if (lastKept >= 0 && !hasComma) edits.Add(new(lastKept, lastKept, ","));
            edits.Add(new(map.End - 1, map.End - 1, (lastKept >= 0 ? " " : "") + string.Join(", ", fields)));
        }
        else
        {
            var start = map.Children[0].Start;
            var gap = Newline + new string(' ', Column(start));
            edits.Add(new(start, start, string.Join(gap, fields) + gap));
        }
    }

    private bool EndsLine(int pos) => pos > 0 && Text[pos - 1] is '\r' or '\n';

    private int FindComma(int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (Text[i] == ',') return i;
            if (Text[i] == '#') i = YamlText.LineEnd(Text, i);
        }
        return -1;
    }
}
