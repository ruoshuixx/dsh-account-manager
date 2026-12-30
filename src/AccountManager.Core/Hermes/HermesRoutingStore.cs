using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AccountManager.Core.Dsh;
using AccountManager.Core.Security;
using static AccountManager.Core.Hermes.HermesRoutingYaml;

namespace AccountManager.Core.Hermes;

/// <summary>A config route. Retain SourceIndex when moving/editing a fallback; -1 creates a new entry.</summary>
public sealed record HermesRoute(string Provider, string Model, int SourceIndex = -1);
public sealed record HermesRouteProvider(string Provider, string Label, IReadOnlyList<string> Models)
{
    // A named route can be an alias while auth.json uses the key of the providers mapping.
    public string PoolId { get; init; } = Provider;
    public IReadOnlyList<string> UsedByModels { get; init; } = [];
    public override string ToString() => Provider;
}
public sealed record HermesRoutingConfig(HermesRoute Primary, IReadOnlyList<HermesRoute> Fallbacks,
    IReadOnlyDictionary<string, string> Strategies, IReadOnlyList<HermesRouteProvider> Providers);

/// <summary>Edits the selected profile's on-disk config.yaml only; does not load env or auth state.</summary>
public sealed class HermesRoutingStore(BackupService backups, string home)
{
    private const string Modern = "fallback_providers";
    private const string Legacy = "fallback_model";
    private const string Strategies = "credential_pool_strategies";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly object WriteGate = new();
    private static readonly ConditionalWeakTable<HermesRoutingConfig, Revision> Snapshots = new();
    private static readonly string[] EndpointFields = ["base_url", "api_base", "api", "url", "api_key", "key_env", "api_key_env",
        "key_cmd", "api_mode", "transport", "extra_headers", "headers", "extra_body", "session_affinity_header",
        "ssl_ca_cert", "ssl_verify", "reasoning_echo", "context_length"];
    private static readonly string[] CodexModels = ["gpt-6.2-sol", "gpt-6.3-astra", "gpt-6.2-astra", "gpt-6.1-sol", "gpt-6-sol", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra",
        "gpt-5.6-luna", "gpt-5.5", "gpt-5.4-mini", "gpt-5.4", "gpt-5.3-codex-spark"];
    private readonly string _path = Path.Combine(Path.GetFullPath(home), "config.yaml");

    private sealed record Revision(string Path, byte[]? Hash, IReadOnlyList<string>? Catalog);
    private sealed record Entry(HermesRoute Route, Node Node, Piece Piece);
    private sealed record ChainSection(Node Value, List<Piece> Pieces);

    public HermesRoutingConfig Read(IReadOnlyList<string>? catalog = null)
    {
        var raw = ReadRaw();
        var config = new Document(WithoutBom(raw), catalog).Snapshot;
        Snapshots.Add(config, new(_path, Fingerprint(raw), catalog));
        return config;
    }

    /// <summary>Adopt the revision produced by a provider sync only if the draft's routing settings still match.</summary>
    public HermesRoutingConfig ReadAfterProviderSync(HermesRoutingConfig original)
    {
        var current = Read(RequireRevision(original).Catalog);
        if (current.Primary != original.Primary || !current.Fallbacks.SequenceEqual(original.Fallbacks) ||
            current.Strategies.Count != original.Strategies.Count ||
            current.Strategies.Any(s => original.Strategies.GetValueOrDefault(s.Key) != s.Value))
            throw Stale();
        return current;
    }

    public void WriteRoutes(HermesRoutingConfig original, HermesRoute primary, IReadOnlyList<HermesRoute> fallbacks)
        => WriteSettings(original, primary, fallbacks, null);

    public void WriteStrategy(HermesRoutingConfig original, string provider, string strategy) =>
        WriteSettings(original, original.Primary, original.Fallbacks, new Dictionary<string, string> { [provider] = strategy });

    /// <summary>Save one editor draft as one revision, encrypted backup and atomic config replacement.</summary>
    public void WriteSettings(HermesRoutingConfig original, HermesRoute primary, IReadOnlyList<HermesRoute> fallbacks,
        IReadOnlyDictionary<string, string>? strategies)
    {
        Update(original, doc =>
        {
            var old = doc.Snapshot;
            var samePrimary = Same(primary, old.Primary);
            var nextPrimary = samePrimary ? old.Primary : RequiredRoute(primary);
            var next = new HermesRoute[fallbacks.Count];
            var sources = new HashSet<int>();
            for (var i = 0; i < next.Length; i++)
            {
                var route = RequiredRoute(fallbacks[i]);
                var source = route.SourceIndex;
                if (source != -1 && (source < 0 || source >= doc.Entries.Count || !sources.Add(source)))
                    throw new DshException("Hermes 回退路由来源无效，请重新读取配置。");
                next[i] = route;
            }
            var sameChain = next.SequenceEqual(old.Fallbacks);
            var changed = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (strategies is not null)
                foreach (var (id, value) in strategies)
                {
                    var provider = RequireId(id);
                    var strategy = value?.Trim().ToLowerInvariant() ?? "";
                    if (!SupportedStrategy(strategy)) throw new DshException("Hermes 凭据轮换策略不受支持。");
                    if (old.Strategies.GetValueOrDefault(provider) != strategy) changed.Add(provider, Quote(strategy));
                }
            if (samePrimary && sameChain && changed.Count == 0) return doc.Yaml.Text;

            var root = new Dictionary<string, string?>(StringComparer.Ordinal);
            var edits = new List<Edit>();
            if (!samePrimary) doc.ChangePrimary(nextPrimary, root, edits);
            if (!sameChain) doc.ChangeChain(next, root, edits);
            if (changed.Count != 0)
            {
                var map = doc.RootFields.GetValueOrDefault(Strategies);
                if (map is null || map.IsNull)
                    root[Strategies] = "{" + string.Join(", ", changed.Select(kv => Quote(kv.Key) + ": " + kv.Value)) + "}";
                else doc.Yaml.ChangeFields(map, changed, edits);
            }
            var output = doc.Apply(root, edits);
            var check = new Document(output).Snapshot;
            if (!Same(check.Primary, nextPrimary) || check.Fallbacks.Count != next.Length ||
                !check.Fallbacks.Zip(next).All(pair => Same(pair.First, pair.Second)))
                throw new DshException("Hermes 路由重复或保存后的路由与预期不符，未改写配置。");
            if (changed.Any(kv => !check.Strategies.TryGetValue(kv.Key, out var value) || Quote(value) != kv.Value))
                throw Format();
            return output;
        });
    }

    private static bool SupportedStrategy(string strategy) => strategy is "fill_first" or "round_robin" or "least_used" or "random";
    private static bool Same(HermesRoute a, HermesRoute b) => a.Provider == b.Provider && a.Model == b.Model;
    private static HermesRoute RequiredRoute(HermesRoute route) => new(RequireId(route.Provider), RequireId(route.Model), route.SourceIndex);
    private static bool IsId(string text) => text.Length != 0 && !text.Any(char.IsControl) &&
        !text.Contains("://", StringComparison.Ordinal) && !text.Contains("${", StringComparison.Ordinal);
    private static string RequireId(string? text) => text?.Trim() is { } id && IsId(id) ? id :
        throw new DshException("Hermes 供应商或模型标识无效。");
    private static string Value(Node? node) => node is null || node.IsNull ? "" : ScalarText(node).Trim();
    private static string Id(Node? node) => Value(node) is { } id && (id.Length == 0 || IsId(id)) ? id : throw Format();

    private sealed class Document
    {
        internal readonly HermesRoutingYaml Yaml;
        internal readonly Dictionary<string, Node> RootFields;
        internal readonly List<Entry> Entries = [];
        internal readonly HermesRoutingConfig Snapshot;
        private readonly Node? _model;
        private readonly Dictionary<string, Node> _modelFields;
        private readonly List<ChainSection> _sections = [];

        internal Document(string text, IReadOnlyList<string>? codexModels = null)
        {
            Yaml = new(text);
            var root = Yaml.Root;
            RootFields = root is null || root.IsNull ? new(StringComparer.Ordinal) : Fields(root);
            _model = RootFields.GetValueOrDefault("model");
            _modelFields = _model is { IsMap: true } ? Fields(_model) : new(StringComparer.Ordinal);
            var primary = ReadPrimary();
            var strategies = ReadStrategies();
            var seen = new HashSet<(string Provider, string Model, string Url)>();
            ReadChain(Modern);
            ReadChain(Legacy);
            var routes = Array.AsReadOnly(Entries.Select(e => e.Route).ToArray());
            Snapshot = new(primary, routes, strategies, ReadProviders(primary, routes, codexModels ?? CodexModels));

            void ReadChain(string section)
            {
                var value = RootFields.GetValueOrDefault(section);
                if (value is null || value.IsNull) return;
                if (value.Shared) throw Format();
                if (value.IsList && !StandardTag(value, "seq")) throw Format();
                var pieces = value.IsMap ? [new Piece(value.Start, value.Flow ? value.End : Yaml.InlineEnd(value.End),
                    Yaml.Column(value.Start), false)] : value.IsList ? Yaml.ListPieces(value) : throw Format();
                _sections.Add(new(value, pieces));
                for (var i = 0; i < pieces.Count; i++)
                {
                    var item = value.IsMap ? value : value.Children[i];
                    var fields = Fields(item);
                    var provider = Id(fields.GetValueOrDefault("provider"));
                    var model = Id(fields.GetValueOrDefault("model"));
                    if (provider.Length == 0 || model.Length == 0) throw Format();
                    var baseUrl = Value(fields.GetValueOrDefault("base_url"));
                    if (seen.Add((CanonicalFallbackProvider(provider), model.ToLowerInvariant(), baseUrl.TrimEnd('/').ToLowerInvariant())))
                        Entries.Add(new(new(provider, model, Entries.Count), item, pieces[i]));
                }
            }
        }

        private HermesRoute ReadPrimary()
        {
            var provider = Id(_modelFields.GetValueOrDefault("provider"));
            var model = "";
            if (_model is { IsMap: true })
            {
                foreach (var key in new[] { "default", "model", "name" })
                {
                    var selected = _modelFields.GetValueOrDefault(key);
                    var id = "";
                    if (selected is { IsMap: true })
                    {
                        var fields = Fields(selected);
                        if (fields.Keys.Any(k => k is not ("default" or "model" or "provider"))) throw Format();
                        id = Id(fields.GetValueOrDefault("model"));
                        if (id.Length == 0) id = Id(fields.GetValueOrDefault("default"));
                        if (provider is "" or "auto" && Id(fields.GetValueOrDefault("provider")) is { Length: > 0 } nested)
                            provider = nested;
                    }
                    else id = Id(selected);
                    if (model.Length == 0) model = id;
                }
            }
            else model = Id(_model);
            var rootProvider = Id(RootFields.GetValueOrDefault("provider"));
            if (provider.Length == 0) provider = rootProvider;
            return new(provider, model);
        }

        private IReadOnlyDictionary<string, string> ReadStrategies()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var map = RootFields.GetValueOrDefault(Strategies);
            if (map is not null && !map.IsNull)
                foreach (var (provider, node) in Fields(map))
                {
                    var strategy = Value(node).ToLowerInvariant();
                    if (!IsId(provider) || !SupportedStrategy(strategy)) throw Format();
                    result.Add(provider, strategy);
                }
            return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(result);
        }

        private Dictionary<string, List<string>>? ReadModelAliases()
        {
            var models = _modelFields.GetValueOrDefault("models")?.Resolved;
            if (models is not { IsMap: true } || !StandardTag(models, "map")) return null;

            Dictionary<string, List<string>>? aliases = null;
            for (var i = 0; i < models.Children.Count; i += 2)
            {
                var entry = models.Children[i + 1].Resolved;
                if (!entry.IsMap) continue;
                try
                {
                    var name = ScalarText(models.Children[i].Resolved).Trim();
                    if (name == "<<" || !IsId(name)) continue;
                    var fields = Fields(entry, catalog: true);
                    var provider = Unqualify(RouteSlug(Id(fields.GetValueOrDefault("provider")?.Resolved)));
                    if (provider.Length == 0) continue;
                    aliases ??= new(StringComparer.Ordinal);
                    if (!aliases.TryGetValue(provider, out var names)) aliases.Add(provider, names = []);
                    names.Add(name);
                }
                catch (DshFormatException) { /* An unsupported alias must not hide the other entries or routes. */ }
            }
            return aliases;
        }

        private IReadOnlyList<HermesRouteProvider> ReadProviders(HermesRoute primary, IReadOnlyList<HermesRoute> routes,
            IReadOnlyList<string> codexModels)
        {
            var poolIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rows = new Dictionary<string, (string Label, HashSet<string> Models)>(StringComparer.OrdinalIgnoreCase);
            var codex = Row("openai-codex", "ChatGPT / Codex");
            codex.UnionWith(codexModels);
            var keyed = RootFields.GetValueOrDefault("providers")?.Resolved;
            if (keyed is not null && !keyed.IsNull)
                foreach (var (key, provider) in Fields(keyed, catalog: true))
                    AddConfigured(key, provider.Resolved, legacy: false);
            var legacy = RootFields.GetValueOrDefault("custom_providers")?.Resolved;
            if (legacy is not null && !legacy.IsNull)
            {
                if (!legacy.IsList || !StandardTag(legacy, "seq")) throw Format();
                foreach (var provider in legacy.Children) AddConfigured("", provider.Resolved, legacy: true);
            }
            foreach (var route in routes.Prepend(primary))
                if (route.Provider.Length > 0 && route.Provider != "auto")
                {
                    var models = Row(route.Provider, route.Provider);
                    if (route.Model.Length > 0) models.Add(route.Model);
                }
            var aliases = ReadModelAliases();
            return Array.AsReadOnly(rows.Select(pair =>
            {
                var poolId = poolIds.GetValueOrDefault(pair.Key);
                var referenced = aliases is not null && poolId is not null
                    ? aliases.GetValueOrDefault(Unqualify(RouteSlug(poolId))) : null;
                return new HermesRouteProvider(pair.Key, pair.Value.Label, Array.AsReadOnly(pair.Value.Models.ToArray()))
                {
                    PoolId = poolId ?? pair.Key,
                    UsedByModels = referenced is null ? [] : referenced.AsReadOnly(),
                };
            }).ToArray());

            HashSet<string> Row(string id, string label)
            {
                if (!rows.TryGetValue(id, out var row)) rows.Add(id, row = (label, new(StringComparer.Ordinal)));
                return row.Models;
            }

            void AddConfigured(string key, Node definition, bool legacy)
            {
                var fields = Fields(definition, catalog: true);
                var enabled = fields.GetValueOrDefault("enabled")?.Resolved;
                if (enabled?.Token is YamlDotNet.Core.Events.Scalar flag && flag.Value.Trim().ToLowerInvariant() is
                    "false" or "no" or "off" or "0" || enabled?.IsNull == true) return;
                var name = Id(fields.GetValueOrDefault("name")?.Resolved);
                var id = RouteSlug(legacy ? name : key);
                if (id.Length == 0) throw Format();
                if (ReservedRouteName(Unqualify(id)) && (legacy || HasEndpoint(fields)))
                {
                    // The fallback client strips "custom:" before its built-in dispatch,
                    // so qualifying a reserved key alone does not pin the configured endpoint.
                    var alias = RouteSlug(name);
                    if (alias.Length == 0 || ReservedRouteName(Unqualify(alias))) return;
                    id = Qualify(alias);
                }
                else if (legacy) id = Qualify(id);
                if (!IsId(id) || id == "custom:") throw Format();
                var poolKey = legacy ? Id(fields.GetValueOrDefault("provider_key")?.Resolved) : key;
                poolIds[id] = poolKey.Length == 0 ? Qualify(RouteSlug(name)) : poolKey.ToLowerInvariant();
                var models = Row(id, name.Length == 0 ? key : name);
                var defaultModel = Id(fields.GetValueOrDefault("default_model")?.Resolved);
                if (defaultModel.Length == 0) defaultModel = Id(fields.GetValueOrDefault("model")?.Resolved);
                if (defaultModel.Length > 0) models.Add(defaultModel);
                var catalog = fields.GetValueOrDefault("models")?.Resolved;
                if (catalog is null || catalog.IsNull) return;
                if (catalog.IsMap)
                {
                    foreach (var model in Fields(catalog, catalog: true).Keys)
                        if (model is not ("__discovered_model_catalog__" or "__explicit_model_allowlist__"))
                            AddModel(model);
                }
                else if (catalog.IsList && StandardTag(catalog, "seq"))
                    foreach (var item in catalog.Children)
                    {
                        var row = item.Resolved;
                        if (!row.IsMap) AddModel(Id(row));
                        else
                        {
                            var model = Fields(row, catalog: true);
                            var modelId = Id(model.GetValueOrDefault("id")?.Resolved);
                            AddModel(modelId.Length > 0 ? modelId : Id(model.GetValueOrDefault("name")?.Resolved));
                        }
                    }
                else throw Format();

                void AddModel(string model)
                {
                    if (!IsId(model)) throw Format();
                    models.Add(model);
                }
            }
        }

        internal void ChangePrimary(HermesRoute primary, Dictionary<string, string?> root, List<Edit> edits)
        {
            var fields = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["provider"] = Quote(primary.Provider), ["default"] = Quote(primary.Model),
            };
            if (!string.Equals(Snapshot.Primary.Provider, primary.Provider, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var key in EndpointFields) fields[key] = null;
                foreach (var key in new[] { "provider", "base_url", "api_base", "context_length" }) root[key] = null;
            }
            if (_model is { IsMap: true })
            {
                fields["name"] = fields["model"] = null;
                Yaml.ChangeFields(_model, fields, edits);
            }
            else root["model"] = "{provider: " + fields["provider"] + ", default: " + fields["default"] + "}";
        }

        internal void ChangeChain(HermesRoute[] routes, Dictionary<string, string?> root, List<Edit> edits)
        {
            var modern = RootFields.GetValueOrDefault(Modern);
            var oldBlock = modern is { IsList: true, Flow: false };
            var flow = Yaml.Root?.Flow == true;
            var comments = new StringBuilder();
            foreach (var section in _sections)
            {
                var pos = section.Value.Start;
                foreach (var piece in section.Pieces)
                {
                    Yaml.AppendComments(comments, pos, piece.Start);
                    pos = piece.End;
                }
                if (pos < section.Value.End) Yaml.AppendComments(comments, pos, section.Value.End);
            }
            var indent = oldBlock ? Yaml.Column(modern!.Start) : 2;
            var list = new StringBuilder();
            if (flow) list.Append('[');
            foreach (var route in routes)
            {
                if (flow && list.Length > 1) list.Append(", ");
                if (!flow && list.Length > 0 && list[^1] != '\n') list.Append(Yaml.Newline);
                var entry = route.SourceIndex < 0 ? null : Entries[route.SourceIndex];
                if (entry is null || !string.Equals(entry.Route.Provider, route.Provider, StringComparison.OrdinalIgnoreCase))
                {
                    if (!flow) list.Append(' ', indent).Append("- ");
                    list.Append("{provider: ").Append(Quote(route.Provider)).Append(", model: ").Append(Quote(route.Model)).Append('}');
                    continue;
                }
                var piece = entry.Piece;
                var changes = new List<Edit>();
                if (entry.Route.Model != route.Model || entry.Route.Provider != route.Provider)
                    Yaml.ChangeFields(entry.Node, new Dictionary<string, string?>
                    {
                        ["provider"] = Quote(route.Provider), ["model"] = Quote(route.Model),
                    }, changes);
                var raw = Yaml.Apply(changes, piece.Start, piece.End);
                if (flow) list.Append(raw);
                else if (piece.HasDash) list.Append(' ', indent).Append(Yaml.Reindent(raw, piece.Indent, indent));
                else if (entry.Node.Flow) list.Append(' ', indent).Append("- ").Append(Yaml.Reindent(raw, piece.Indent, indent + 2));
                else list.Append(' ', indent).Append('-').Append(Yaml.Newline).Append(' ', indent + 2)
                    .Append(Yaml.Reindent(raw, piece.Indent, indent + 2));
            }
            if (flow) list.Append(']');
            else if (list.Length == 0) list.Append(' ', Math.Max(2, indent)).Append("[]");
            if (comments.Length > 0)
            {
                if (list[^1] != '\n') list.Append(Yaml.Newline);
                list.Append(comments);
            }
            // A block list can be indentless (PyYAML/ruamel output). Keep its existing header
            // and indentation. For other shapes put the new list below the existing key.
            if (oldBlock)
            {
                var end = Yaml.InlineEnd(modern!.End);
                if (end > 0 && Yaml.Text[end - 1] == '\n' && list[^1] != '\n') list.Append(Yaml.Newline);
                edits.Add(new(modern.Start - indent, end, list.ToString()));
            }
            else if (flow) root[Modern] = list.ToString();
            else if (routes.Length == 0 && comments.Length == 0) root[Modern] = "[]";
            else root[Modern] = Yaml.Newline + list;
            root[Legacy] = null;
        }

        internal string Apply(Dictionary<string, string?> root, List<Edit> edits)
        {
            if (Yaml.Root is null || Yaml.Root.IsNull)
            {
                var body = string.Join(Yaml.Newline, root.Where(pair => pair.Value is not null)
                    .Select(pair => pair.Key + ": " + pair.Value));
                if (Yaml.Root is { } empty && empty.Start != empty.End)
                    edits.Add(new(empty.Start, empty.End,
                        (Yaml.Column(empty.Start) > 0 ? Yaml.Newline : "") + body + Yaml.Newline));
                else
                {
                    var pos = Yaml.Root?.Start ?? Yaml.Text.Length;
                    edits.Add(new(pos, pos, (pos > 0 && Yaml.Text[pos - 1] != '\n' ? Yaml.Newline : "") + body + Yaml.Newline));
                }
            }
            else if (root.Count > 0) Yaml.ChangeFields(Yaml.Root, root, edits);
            return Yaml.Apply(edits);
        }
    }

    // fallback_config.get_fallback_chain deduplicates by normalized provider, model and endpoint.
    // Hermes can additionally have plugin aliases; the file editor doesn't execute those plugins.
    private static readonly Dictionary<string, string> FallbackAliases = BuildFallbackAliases();
    private static Dictionary<string, string> BuildFallbackAliases()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in new[] {
            "openrouter openai", "zai glm z-ai z.ai zhipu", "xai x-ai x.ai grok", "xai-oauth grok-oauth x-ai-oauth xai-grok-oauth",
            "nvidia nim nvidia-nim build-nvidia nemotron", "kimi-for-coding kimi kimi-coding kimi-coding-cn moonshot",
            "stepfun step stepfun-coding-plan", "minimax-cn minimax-china minimax_cn", "anthropic claude claude-code",
            "openai-codex chatgpt chatgpt-codex", "vercel ai-gateway aigateway vercel-ai-gateway", "opencode opencode-zen zen",
            "opencode-go go opencode-go-sub", "kilo kilocode kilo-code kilo-gateway", "deepseek deep-seek",
            "alibaba dashscope aliyun qwen alibaba-cloud", "alibaba-coding-plan alibaba_coding alibaba-coding alibaba_coding_plan",
            "huggingface hf hugging-face huggingface-hub", "novita novita-ai novitaai", "xiaomi mimo xiaomi-mimo",
            "tencent-tokenhub tencent tokenhub tencent-cloud tencentmaas", "tencent-tokenplan tokenplan tencent-lkeap",
            "bedrock aws aws-bedrock amazon-bedrock amazon", "arcee arcee-ai arceeai", "gmi gmi-cloud gmicloud",
            "fireworks fireworks-ai fw", "upstage solar", "actual actual-computer actualcomputer aci",
            "nebius-token-factory nebius nebius-tokenfactory nebius-tf token-factory tokenfactory",
            "lmstudio lm-studio lm_studio", "custom ollama local vllm llamacpp llama.cpp llama-cpp" })
        {
            var ids = group.Split(' ');
            for (var i = 1; i < ids.Length; i++) result.Add(ids[i], ids[0]);
        }
        return result;
    }
    private static string CanonicalFallbackProvider(string provider)
    {
        var id = provider.ToLowerInvariant();
        return FallbackAliases.GetValueOrDefault(id, id);
    }

    private static string RouteSlug(string id) => id.Trim().ToLowerInvariant().Replace(' ', '-');
    private static string Qualify(string id) => id.StartsWith("custom:", StringComparison.Ordinal) ? id : "custom:" + id;
    private static string Unqualify(string id) => id.StartsWith("custom:", StringComparison.Ordinal) ? id[7..] : id;
    private static bool ReservedRouteName(string id) => id is "auto" or "main" or "openai" or "openrouter" or "or" or "open-router"
        or "nous" or "openai-codex" or "codex" or "chatgpt" or "chatgpt-codex" or "xai-oauth" or "grok-oauth" or "x-ai-oauth"
        or "xai-grok-oauth" or "custom" or "moa" or "anthropic@azure" or "azure-foundry" or "vertex";

    private static bool HasEndpoint(Dictionary<string, Node> fields) =>
        Value(fields.GetValueOrDefault("api")?.Resolved).Length > 0 ||
        Value(fields.GetValueOrDefault("url")?.Resolved).Length > 0 ||
        Value(fields.GetValueOrDefault("base_url")?.Resolved).Length > 0;

    private static string WithoutBom(string? raw) => raw is null ? "" : raw.StartsWith('\uFEFF') ? raw[1..] : raw;
    private static byte[]? Fingerprint(string? raw) => raw is null ? null : SHA256.HashData(MemoryMarshal.AsBytes(raw.AsSpan()));

    private string? ReadRaw()
    {
        try
        {
            var file = new FileInfo(_path);
            if (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw UnsafePath();
            for (var dir = file.Directory; dir is not null; dir = dir.Parent)
                if (dir.LinkTarget is not null || dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw UnsafePath();
            using var stream = new StreamReader(_path, Utf8, detectEncodingFromByteOrderMarks: false);
            return stream.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (DecoderFallbackException) { throw Format(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new DshException("无法读取 Hermes config.yaml。"); }
    }

    private static DshException UnsafePath() => new("Hermes 配置路径经过链接或重解析点，请选择实际存储目录。");
    private static DshException Stale() => new("Hermes 配置已变化，请重新读取后再保存。");

    private Revision RequireRevision(HermesRoutingConfig original) =>
        Snapshots.TryGetValue(original, out var revision) && string.Equals(revision.Path, _path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? revision : throw Stale();

    private void Update(HermesRoutingConfig original, Func<Document, string> change)
    {
        lock (WriteGate)
        {
            var revision = RequireRevision(original);
            var raw = ReadRaw();
            var hash = Fingerprint(raw);
            if (revision.Hash is null ? hash is not null : hash is null || !revision.Hash.AsSpan().SequenceEqual(hash)) throw Stale();
            var doc = new Document(WithoutBom(raw));
            var next = change(doc);
            if (next == doc.Yaml.Text) return;
            if (raw?.StartsWith('\uFEFF') == true) next = '\uFEFF' + next;
            if (raw is not null)
            {
                try { backups.Save([], _path, raw); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Security.SecurityException)
                { throw new DshException("无法加密备份 Hermes config.yaml，未改写配置。"); }
            }
            Persist(raw, next);
            if (ReadRaw() != next) throw new DshException("Hermes config.yaml 保存后校验失败，请重新读取配置并检查备份。");
        }
    }

    private void Persist(string? original, string text)
    {
        var temp = new FileInfo(_path + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            if (ReadRaw() != original) throw Stale();
            var dir = Path.GetDirectoryName(_path)!;
            if (!Directory.Exists(dir))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
                else Directory.CreateDirectory(dir, DshAtomicWrite.PrivateDirectoryMode);
            }
            using (var stream = OpenPrivate(temp))
            {
                created = true;
                using var writer = new StreamWriter(stream, Utf8, leaveOpen: true);
                writer.Write(text);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp.FullName, DshAtomicWrite.PrivateFileMode);
            // Hermes's config lock is process-local. Recheck after staging, immediately before rename.
            if (ReadRaw() != original) throw Stale();
            File.Move(temp.FullName, _path, overwrite: original is not null);
            created = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or EncoderFallbackException)
        { throw new DshException("无法安全写入 Hermes config.yaml。"); }
        finally
        {
            if (created)
                try { temp.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static FileStream OpenPrivate(FileInfo file)
    {
        if (!OperatingSystem.IsWindows())
            return file.Open(new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = DshAtomicWrite.PrivateFileMode });
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new DshException("无法确定 Windows 当前账户，未改写 Hermes 配置。");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return file.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
    }
}
