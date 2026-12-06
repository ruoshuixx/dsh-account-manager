using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Json;

namespace AccountManager.Core.Hermes;

public sealed record HermesPoolMember(string Id, string Label);

/// <param name="Provider">Exact auth.json pool key, not a display name or model provider alias.</param>
/// <param name="Members">Members in Hermes priority order; invalid IDs are display-only.</param>
/// <param name="CanReorder">Whether this profile owns the pool and at least two members can change relative order.</param>
/// <param name="Hint">What priority controls, or why this pool is read-only.</param>
public sealed record HermesCredentialPool(string Provider, IReadOnlyList<HermesPoolMember> Members, bool CanReorder, string Hint);

public sealed partial class HermesAccountStore
{
    private const string OrderReadOnly = "此 Hermes 凭据池不可排序。改选拥有该池的档案，或刷新后查看原因。";
    private const string OrderStale = "Hermes 凭据池已变更，请刷新后重试排序。";
    private const string OrderPermutation = "排序必须且只能包含原凭据池的每个成员一次。";
    private const string OrderAnthropic = "Anthropic 固定手动凭据在前，并按来源排列自动凭据；只能在同一优先组内调整。";
    private const string OrderSelection = "仅保存磁盘上的顺序；Hermes 按优先顺序选择（fill_first）时使用此顺序。";

    /// <summary>Read persisted pools without loading Hermes, seeding rows, or taking locks.</summary>
    public IReadOnlyList<HermesCredentialPool> ReadCredentialPools()
    {
        try
        {
            CheckDirectoryPath(Path.GetDirectoryName(AuthPath)!);
            var local = ReadStore(AuthPath).Store;
            var root = _rootAuthPath is null ? null : ReadStore(_rootAuthPath).Store;
            var localPools = PoolMap(local);
            var rootPools = PoolMap(root);
            var providers = new SortedSet<string>(StringComparer.Ordinal);
            if (localPools is not null) providers.UnionWith(localPools.Select(pair => pair.Key));
            if (rootPools is not null) providers.UnionWith(rootPools.Select(pair => pair.Key));
            if (providers.Count == 0) return [];

            var secrets = new HashSet<string>(StringComparer.Ordinal);
            CollectPoolSecrets(local, secrets);
            CollectPoolSecrets(root, secrets);
            var result = new List<HermesCredentialPool>(providers.Count);
            foreach (var provider in providers)
            {
                var hasLocal = localPools is not null && localPools.ContainsKey(provider);
                var localPool = localPools?[provider];
                var rootPool = rootPools?[provider];
                // Hermes falls back per provider when there are no local rows, not per entry.
                var inherited = localPool is not JsonArray { Count: > 0 } &&
                    (rootPool is JsonArray { Count: > 0 } || !hasLocal);
                result.Add(PoolOrderSnapshot(provider, AnalyzePoolOrder(provider, inherited ? rootPool : localPool),
                    inherited, secrets));
            }
            return result;
        }
        catch (Exception ex) when (IsOrderStoreError(ex))
        {
            throw InvalidStore();
        }
    }

    /// <summary>Apply a permutation to rows still owned by this profile, using the latest on-disk credentials.</summary>
    public void WriteCredentialOrder(HermesCredentialPool original, IReadOnlyList<string> ids)
    {
        if (!original.CanReorder) throw new DshException(OrderReadOnly);
        try
        {
            var home = Path.GetDirectoryName(AuthPath)!;
            CheckDirectoryPath(home);
            RejectLink(AuthPath);
            if (!File.Exists(AuthPath)) throw new DshException(OrderStale);
            // A nonempty local pool shadows root. Neither read nor lock root for a write.
            using var authLock = LockStore(AuthPath);
            var (store, raw) = ReadStore(AuthPath);
            if (store is null || raw is null || PoolMap(store)?[original.Provider] is not JsonArray { Count: > 0 } pool)
                throw new DshException(OrderStale);

            var (rows, blocked, hint) = AnalyzePoolOrder(original.Provider, pool);
            if (!rows.Select(row => row.Id).SequenceEqual(original.Members.Select(member => member.Id), StringComparer.Ordinal))
                throw new DshException(OrderStale);
            if (blocked) throw new DshException(hint);
            if (ids.Count != rows.Length) throw new DshException(OrderPermutation);
            if (rows.Select(row => row.Id).SequenceEqual(ids, StringComparer.Ordinal)) return;

            var byId = rows.ToDictionary(row => row.Id!, StringComparer.Ordinal);
            var ordered = new PoolOrderRow[rows.Length];
            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i] is not { } id || !byId.Remove(id, out var row)) throw new DshException(OrderPermutation);
                if (i > 0 && row.Rank < ordered[i - 1].Rank) throw new DshException(OrderAnthropic);
                ordered[i] = row;
            }

            // Like Hermes's move_entry: persist zero-based contiguous priorities in pool order.
            // Change only the target array and priorities, keeping each latest row intact.
            pool.Clear();
            for (var i = 0; i < ordered.Length; i++)
            {
                var row = ordered[i].Node!;
                row["priority"] = i;
                pool.Add(row);
            }
            store["updated_at"] = DateTimeOffset.UtcNow.ToString("O");
            try { _backups.Save([], AuthPath, raw); }
            catch (Exception ex) when (IsOrderStoreError(ex) || ex is CryptographicException)
            {
                throw new DshException("无法加密备份 Hermes 凭据，未写入新顺序。");
            }
            CheckDirectoryPath(home);
            RejectLink(AuthPath);
            if (!File.Exists(AuthPath)) throw new DshException(OrderStale);
            try { WriteAndVerifyStore(store, exists: true); }
            catch (Exception ex) when (IsOrderStoreError(ex) || ex is DshException)
            {
                throw new DshException("Hermes 顺序写入未确认；已保存加密备份，请刷新凭据池后核对。");
            }
        }
        catch (Exception ex) when (IsOrderStoreError(ex))
        {
            throw InvalidStore();
        }
    }

    private static JsonObject? PoolMap(JsonObject? store) => store?["credential_pool"] as JsonObject;

    private static bool IsOrderStoreError(Exception ex)
        => ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException;

    private readonly record struct PoolOrderRow(JsonObject? Node, string? Id, long Priority, int Rank, string TieLabel, int Index);

    private static HermesCredentialPool PoolOrderSnapshot(string provider, (PoolOrderRow[] Rows, bool Blocked, string Hint) analysis,
        bool inherited, HashSet<string> secrets)
    {
        var (rows, blocked, hint) = analysis;
        var members = new HermesPoolMember[rows.Length];
        var ids = rows.Where(row => row.Id is not null).Select(row => row.Id!).ToHashSet(StringComparer.Ordinal);
        var presented = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Length; i++)
        {
            var id = rows[i].Id;
            if (id is null || !presented.Add(id))
            {
                id = $"#{i + 1}";
                while (!ids.Add(id)) id = "#" + id;
            }
            members[i] = new(id, PoolMemberLabel(provider, rows[i].Node, i + 1, secrets));
        }
        return new(provider, members, !inherited && !blocked,
            inherited ? "继承自主目录；请切换到主目录调整顺序。 " + hint : hint);
    }

    private static (PoolOrderRow[] Rows, bool Blocked, string Hint) AnalyzePoolOrder(string provider, JsonNode? pool)
    {
        if (pool is not JsonArray entries) return ([], true, "Hermes 凭据池格式不受支持。");
        var anthropic = provider == "anthropic";
        var rows = new PoolOrderRow[entries.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var invalidId = false;
        var invalidRow = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var row = entries[i] as JsonObject;
            var id = JsonMerge.GetString(row, "id");
            if (string.IsNullOrWhiteSpace(id)) { id = null; invalidId = true; }
            else if (!seen.Add(id)) invalidId = true;

            var priority = 0L; // PooledCredential.from_dict uses zero only when the field is absent.
            var source = JsonMerge.GetString(row, "source");
            if (row is null || row.TryGetPropertyValue("priority", out var value) &&
                (value is not JsonValue number || !number.TryGetValue(out priority)) ||
                source is null && row.ContainsKey("source")) invalidRow = true;
            var rank = anthropic ? AnthropicOrderRank(source ?? "manual") : 0;
            var label = rank == 0 ? "" : JsonMerge.GetString(row, "label") ?? source ?? provider;
            rows[i] = new(row, id, priority, rank, label, i);
        }
        if (!invalidRow) Array.Sort(rows, ComparePoolOrder);
        if (invalidRow) return (rows, true, "Hermes 凭据或优先级格式不受支持。");
        if (invalidId) return (rows, true, "凭据缺少稳定 ID 或 ID 重复；请先在 Hermes 中修复。");
        if (rows.Length == 0) return (rows, true, "没有已保存的凭据。");
        if (rows.Length == 1) return (rows, true, "只有一个已保存的凭据，无需排序。");
        if (!anthropic) return (rows, false, OrderSelection);
        for (var i = 1; i < rows.Length; i++)
            if (rows[i - 1].Rank == rows[i].Rank) return (rows, false, OrderAnthropic + OrderSelection);
        return (rows, true, OrderAnthropic);
    }

    private static int AnthropicOrderRank(string source)
    {
        // Mirrors _normalize_pool_priorities: manual entries first, then the native seed ranks.
        var manual = source.AsSpan().Trim();
        if (manual.Equals("manual", StringComparison.OrdinalIgnoreCase) || manual.StartsWith("manual:", StringComparison.OrdinalIgnoreCase)) return 0;
        return source switch
        {
            "env:ANTHROPIC_TOKEN" => 1,
            "env:CLAUDE_CODE_OAUTH_TOKEN" => 2,
            "hermes_pkce" => 3,
            "claude_code" => 4,
            "env:ANTHROPIC_API_KEY" => 5,
            _ => 6,
        };
    }

    private static int ComparePoolOrder(PoolOrderRow left, PoolOrderRow right)
    {
        var order = left.Rank.CompareTo(right.Rank);
        if (order != 0) return order;
        order = left.Priority.CompareTo(right.Priority);
        if (order != 0) return order;
        // Python compares seeded label ties by Unicode code point, then keeps disk order.
        if (left.Rank != 0)
        {
            var a = left.TieLabel.EnumerateRunes();
            var b = right.TieLabel.EnumerateRunes();
            while (a.MoveNext())
            {
                if (!b.MoveNext()) return 1;
                order = a.Current.Value.CompareTo(b.Current.Value);
                if (order != 0) return order;
            }
            if (b.MoveNext()) return -1;
        }
        return left.Index.CompareTo(right.Index);
    }

    private static readonly Regex SafePoolText = new(@"\A[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd} ._@+()\-]{0,95}\z");
    private static readonly Regex PoolEmail = new(@"\A[A-Za-z0-9][A-Za-z0-9._+\-]*@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+\z");
    private static readonly Regex PoolWorkspace = new(@"\A[A-Za-z0-9][A-Za-z0-9_\-]{0,63}\z");
    private static readonly Regex TokenLikeText = new(@"\b(?:bearer|basic|authorization|cookie)\b|\b(?:sk[-_]|rk[-_]|pk[-_]|gh[pousr]_|github_pat_|AIza|xox[baprs]-|hf_|eyJ)|[a-z0-9_]{24,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SecretField = new(@"(?:key|token|secret|password|credential|authorization|cookies?|headers?)s?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string PoolMemberLabel(string provider, JsonObject? row, int position, HashSet<string> secrets)
    {
        if (row is null) return $"凭据 #{position}";
        var label = SafeDisplayText(JsonMerge.GetString(row, "label"), secrets);
        var source = JsonMerge.GetString(row, "source") ?? "";
        var oauth = JsonMerge.GetString(row, "auth_type") == "oauth" || !string.IsNullOrEmpty(JsonMerge.GetString(row, "refresh_token"));
        if (oauth)
        {
            var token = JsonMerge.GetString(row, "access_token");
            if (!string.IsNullOrEmpty(token))
            {
                var claims = Jwt.ReadPayload(token);
                var identity = provider == Provider ? IdentityOf(claims) : default;
                var email = SafeDisplayText(identity.Email, secrets, PoolEmail) ??
                    SafeDisplayText(JsonMerge.GetString(claims, "email"), secrets, PoolEmail) ??
                    SafeDisplayText(JsonMerge.GetString(claims, "preferred_username"), secrets, PoolEmail) ??
                    SafeDisplayText(JsonMerge.GetString(claims, "upn"), secrets, PoolEmail);
                var workspace = SafeDisplayText(identity.Workspace, secrets, PoolWorkspace);
                if (email is not null && !string.Equals(label, email, StringComparison.OrdinalIgnoreCase))
                    label = label is null ? email : $"{label} · {email}";
                if (workspace is not null && !string.Equals(label, workspace, StringComparison.OrdinalIgnoreCase))
                    label = label is null ? $"工作区 {workspace}" : $"{label} · 工作区 {workspace}";
            }
        }
        var kind = source switch
        {
            "device_code" => "设备登录", "hermes_pkce" => "Hermes 登录", "claude_code" => "Claude Code 登录",
            "model_config" => "模型配置", _ when source.StartsWith("env:", StringComparison.Ordinal) => "环境变量",
            _ when source.StartsWith("config:", StringComparison.Ordinal) => "供应商配置",
            _ => oauth ? "OAuth" : "API 密钥",
        };
        return label ?? $"{kind} #{position}";
    }

    private static string? SafeDisplayText(string? text, HashSet<string> secrets, Regex? shape = null)
    {
        text = text?.Trim(' ');
        if (text is null || text.Length is 0 or > 96 || !SafePoolText.IsMatch(text) ||
            shape is not null && !shape.IsMatch(text) || TokenLikeText.IsMatch(text)) return null;
        foreach (var secret in secrets)
            if (text.Contains(secret, StringComparison.OrdinalIgnoreCase)) return null;
        return text;
    }

    private static void CollectPoolSecrets(JsonNode? node, HashSet<string> secrets, bool sensitive = false)
    {
        // Catch labels/claims that copy a secret (including another row's or a nested header value).
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    // Names inside these two maps are provider IDs, not credential field names.
                    if (!sensitive && name is ("providers" or "credential_pool") && child is JsonObject providers)
                    {
                        foreach (var (_, provider) in providers) CollectPoolSecrets(provider, secrets);
                    }
                    else CollectPoolSecrets(child, secrets, sensitive || SecretField.IsMatch(name));
                }
                break;
            case JsonArray array:
                foreach (var child in array) CollectPoolSecrets(child, secrets, sensitive);
                break;
            case JsonValue value when sensitive && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text):
                text = text.Trim();
                secrets.Add(text);
                var separator = text.IndexOf(' ');
                if (separator > 0)
                {
                    var scheme = text.AsSpan(0, separator);
                    if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                        scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
                        scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase))
                        secrets.Add(text[(separator + 1)..].TrimStart());
                }
                break;
        }
    }
}
