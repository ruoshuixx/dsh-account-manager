using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Json;
using AccountManager.Core.Logging;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;

namespace AccountManager.Core.Pi;

/// <summary>
/// dsh's API providers written into pi: each provider as a custom provider in <c>models.json</c> (its address, protocol and models,
/// with the model limits and reasoning tiers this program knows) and its key as an <c>api_key</c> credential in <c>auth.json</c>, so the
/// key never sits in plain <c>models.json</c>. Only providers this program wrote earlier (<paramref name="previous"/> of
/// <see cref="Sync"/>) are ever removed; every other provider and key of the user stays. A missing pi is skipped quietly.
/// </summary>
public sealed class PiApiSync
{
    public const string ModelsFileName = "models.json";
    public const string ResponsesApi = "openai-responses";
    public const string ChatApi = "openai-completions";

    /// <summary>pi's thinking levels from "minimal" to "high"; a level the model does not list is hidden (null) so pi never sends it.</summary>
    private static readonly string[] DefaultLevels = { "minimal", "low", "medium", "high" };

    /// <summary>Levels pi offers only when they are mapped.</summary>
    private static readonly string[] OptInLevels = { "xhigh", "max" };

    private readonly PiAuthStore _auth;
    private readonly BackupService? _backups;
    private readonly AppLog? _log;

    public PiApiSync(PiAuthStore auth, BackupService? backups = null, AppLog? log = null)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _backups = backups;
        _log = log;
    }

    public bool Available => _auth.Unusable() is null;

    public string ModelsPath => Path.Combine(_auth.AgentDir, ModelsFileName);

    /// <summary>Makes pi's custom providers and keys match <paramref name="apis"/>. Returns the ids now shared and whether anything changed.</summary>
    public (IReadOnlyCollection<string> Shared, bool Changed) Sync(IReadOnlyList<SharedApi> apis, IReadOnlyCollection<string> previous)
    {
        if (!Available) { return (previous, false); }
        var wanted = apis.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var gone = previous.Where(id => !wanted.Contains(id)).ToList();

        // Keys first: a provider without its key would not work, a key without a provider is inert.
        var keysChanged = _auth.SyncApiKeys(apis.ToDictionary(a => a.Id, a => a.Key, StringComparer.Ordinal), gone);
        var modelsChanged = SyncModels(apis, gone);
        var changed = keysChanged || modelsChanged;
        if (changed) { _log?.Info("已把 API 同步到 pi（" + apis.Count + " 个）"); }
        return (wanted.ToList(), changed);
    }

    private bool SyncModels(IReadOnlyList<SharedApi> apis, IReadOnlyCollection<string> gone)
    {
        var exists = File.Exists(ModelsPath);
        var original = exists ? File.ReadAllText(ModelsPath) : string.Empty;
        JsonObject root;
        if (exists)
        {
            try
            {
                var text = original.Length > 0 && original[0] == '﻿' ? original[1..] : original;
                root = JsonNode.Parse(text, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                    ?? throw new InvalidDataException();
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new DshException("pi 的 models.json 格式无法识别，没有改动它。");
            }
        }
        else
        {
            root = new JsonObject { ["$schema"] = "https://pi.dev/schemas/models.schema.json" };
        }

        if (root["providers"] is null) { root["providers"] = new JsonObject(); }
        if (root["providers"] is not JsonObject providers) { throw new DshException("pi 的 models.json 里 providers 不是对象，没有改动它。"); }

        var changed = false;
        foreach (var api in apis)
        {
            var desired = Provider(api);
            if (providers[api.Id] is JsonNode existing && JsonNode.DeepEquals(existing, desired)) { continue; }
            providers[api.Id] = desired;
            changed = true;
        }

        foreach (var id in gone) { changed |= providers.Remove(id); }
        if (!changed) { return false; }

        if (exists) { _backups?.Save(Array.Empty<JsonNode?>(), ModelsPath, original); }
        var output = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
        DshAtomicWrite.WriteBytes(ModelsPath, new UTF8Encoding(false).GetBytes(output), DshAtomicWrite.PrivateFileMode, directoryMode: null);
        return true;
    }

    /// <summary>One dsh API as a pi custom provider. The key is not here: it is the provider's credential in auth.json.</summary>
    internal static JsonObject Provider(SharedApi api)
    {
        var models = new JsonArray();
        foreach (var model in api.Models)
        {
            var entry = new JsonObject { ["id"] = model.Id, ["name"] = ApiLabels.Model(model.Name, api.Name) };
            if (api.UsesResponses && ThinkingLevels(model) is { } levels)
            {
                entry["reasoning"] = true;
                entry["thinkingLevelMap"] = levels;
            }

            if (KnownLimits(model, api.BaseUrl) is { } limits)
            {
                if (JsonNum.ToLong(limits["contextWindow"]) is > 0 and var window) { entry["contextWindow"] = window; }
                if (JsonNum.ToLong(limits["maxTokens"]) is > 0 and var max) { entry["maxTokens"] = max; }
                if (limits["input"] is JsonArray input)
                {
                    var kinds = input.Select(n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null)
                        .Where(k => k is "text" or "image").Distinct().ToArray();
                    if (kinds.Length > 0) { entry["input"] = new JsonArray(kinds.Select(k => (JsonNode)k!).ToArray()); }
                }
            }

            models.Add(entry);
        }

        return new JsonObject
        {
            ["name"] = ApiLabels.Provider(api.Name),
            ["baseUrl"] = api.BaseUrl,
            ["api"] = api.UsesResponses ? ResponsesApi : ChatApi,
            ["models"] = models,
        };
    }

    /// <summary>
    /// What dsh keeps for the model, with the documented limits of official OpenAI GPT-6 and DeepSeek models filled in where missing:
    /// pi would otherwise assume a 128K window and 16K output.
    /// </summary>
    private static JsonObject? KnownLimits(SharedModel model, string baseUrl)
    {
        var probe = new JsonObject();
        if (model.Limits is not null) { probe[ProviderViewMapper.ExtraKey] = model.Limits.DeepClone(); }
        ModelVariantBuilder.TryAddMissingOpenAiLimits(probe, model.Id, baseUrl);
        ModelVariantBuilder.TryAddMissingDeepSeekLimits(probe, model.Id, baseUrl);
        return probe[ProviderViewMapper.ExtraKey] as JsonObject;
    }

    /// <summary>
    /// The model's reasoning tiers as pi's <c>thinkingLevelMap</c>: a tier named like a pi level is sent with the model's own value,
    /// a default level the model does not list is hidden, and <c>xhigh</c> / <c>max</c> appear only when listed. Null without tiers.
    /// </summary>
    private static JsonObject? ThinkingLevels(SharedModel model)
    {
        var tiers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variant in model.Variants?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
        {
            var id = JsonMerge.GetString(variant, "id");
            var effort = JsonMerge.GetString(JsonMerge.Get(variant["body"], "reasoning"), "effort");
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(effort)) { tiers[id] = effort; }
        }

        if (tiers.Count == 0) { return null; }
        var map = new JsonObject();
        foreach (var level in DefaultLevels) { map[level] = tiers.TryGetValue(level, out var value) ? value : null; }
        foreach (var level in OptInLevels) { if (tiers.TryGetValue(level, out var value)) { map[level] = value; } }
        return map;
    }
}
