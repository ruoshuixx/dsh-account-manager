using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Json;

namespace AccountManager.Core.Hermes;

public sealed record HermesCodexMember(string Id, string? LocalId, bool CanRemove);

public sealed record HermesCodexPool(HermesCredentialPool Order, IReadOnlyList<HermesCodexMember> Members,
    bool CanJoin, string? SingletonLocalId)
{
    /// <summary>Reorder the selected existing members in their slots, leaving other members fixed and appending imports.</summary>
    public IReadOnlyList<string> MapOrder(IReadOnlyList<string> desiredLocalIds, IReadOnlySet<string> addedLocalIds)
    {
        var selected = new Dictionary<string, string?>(desiredLocalIds.Count, StringComparer.Ordinal);
        foreach (var localId in desiredLocalIds)
            if (!selected.TryAdd(localId, null)) throw UnmappedOrder();
        foreach (var localId in addedLocalIds)
            if (!selected.ContainsKey(localId)) throw UnmappedOrder();

        var result = new string[Members.Count];
        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        var oldCount = 0;
        foreach (var member in Members)
        {
            if (!entryIds.Add(member.Id)) throw UnmappedOrder();
            if (member.LocalId is not { } localId || !selected.TryGetValue(localId, out var entryId))
                result[oldCount++] = member.Id;
            else
            {
                if (entryId is not null) throw UnmappedOrder();
                selected[localId] = member.Id;
                if (!addedLocalIds.Contains(localId)) oldCount++;
            }
        }

        var nextOldSlot = 0;
        var nextImport = oldCount;
        foreach (var localId in desiredLocalIds)
        {
            if (selected[localId] is not { } entryId) throw UnmappedOrder();
            if (addedLocalIds.Contains(localId)) result[nextImport++] = entryId;
            else
            {
                while (result[nextOldSlot] is not null) nextOldSlot++;
                result[nextOldSlot++] = entryId;
            }
        }
        return result;
    }

    private static DshException UnmappedOrder() => new("无法将所选账号唯一对应到 Hermes 池成员；未写入新顺序。");
}

public sealed partial class HermesAccountStore
{
    /// <summary>Read ordered Codex rows and match local accounts without refreshing, locking, or writing.</summary>
    public HermesCodexPool ReadCodexPool(IReadOnlyList<JsonObject> records)
    {
        try
        {
            CheckDirectoryPath(Path.GetDirectoryName(AuthPath)!);
            RequireConfigured();
            var local = ReadStore(AuthPath).Store;
            var root = _rootAuthPath is null ? null : ReadStore(_rootAuthPath).Store;
            var view = ViewOf(local, root);
            var inherited = view.WouldShadowRoot;
            var analysis = view.EffectivePool is null
                ? (Rows: Array.Empty<PoolOrderRow>(), Blocked: true, Hint: "没有已保存的凭据。")
                : AnalyzePoolOrder(Provider, view.EffectivePool);
            var secrets = new HashSet<string>(StringComparer.Ordinal);
            if (analysis.Rows.Length > 0)
            {
                CollectPoolSecrets(local, secrets);
                CollectPoolSecrets(root, secrets);
            }
            var order = PoolOrderSnapshot(Provider, analysis, inherited, secrets);
            if (analysis.Rows.Length == 0 && view.Singleton is null) return new(order, [], !inherited, null);

            var candidates = new List<(string Id, Login Login)>(records.Count);
            foreach (var record in records)
            {
                if (VaultCredentialMapper.IdOf(record) is not { } id) continue;
                var access = VaultCredentialMapper.AccessOf(record);
                var refresh = VaultCredentialMapper.RefreshOf(record);
                candidates.Add((id, new(access, refresh, IdentityOf(Jwt.ReadPayload(access)))));
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var duplicateIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in analysis.Rows)
                if (row.Id is { } rowId && !ids.Add(rowId)) duplicateIds.Add(rowId);

            var mapped = new Dictionary<string, int>(StringComparer.Ordinal);
            var members = new HermesCodexMember[analysis.Rows.Length];
            var singletonOutsidePool = view.Singleton;
            for (var i = 0; i < analysis.Rows.Length; i++)
            {
                var row = analysis.Rows[i];
                var login = PoolLogin(row.Node);
                var matchesSingleton = view.Singleton is { } singleton && IsSameLogin(singleton, row.Node);
                if (matchesSingleton) singletonOutsidePool = null;
                var localId = login is { } account ? MatchLocalId(account, candidates) : null;
                if (localId is not null && !mapped.TryAdd(localId, i))
                {
                    // Show the local account once. Removing it would not actually take that login out of the pool.
                    var first = mapped[localId];
                    members[first] = members[first] with { CanRemove = false };
                    localId = null;
                }
                members[i] = new(order.Members[i].Id, localId, !inherited && row.Id is { } id &&
                    !duplicateIds.Contains(id) && IsManualCodexMember(row.Node) && !matchesSingleton);
            }

            return new(order, members, !inherited,
                singletonOutsidePool is { } legacy ? MatchLocalId(legacy, candidates) : null);
        }
        catch (Exception ex) when (IsOrderStoreError(ex))
        {
            throw InvalidStore();
        }
    }

    /// <summary>Remove one identified manual row from the current profile's own Codex pool.</summary>
    public void RemoveCodexMember(string entryId)
    {
        const string unavailable = "只能移出此 Hermes 档案自己的手动凭据，且不能移出与单例登录相同的凭据。";
        try
        {
            var home = Path.GetDirectoryName(AuthPath)!;
            CheckDirectoryPath(home);
            RejectLink(AuthPath);
            if (!File.Exists(AuthPath) || string.IsNullOrWhiteSpace(entryId)) throw new DshException(unavailable);
            using var authLock = LockStore(AuthPath);
            var (store, raw) = ReadStore(AuthPath);
            if (store is null || raw is null || GetPool(store) is not { Count: > 0 } pool) throw new DshException(unavailable);

            var index = -1;
            for (var i = 0; i < pool.Count; i++)
            {
                if (JsonMerge.GetString(pool[i], "id") != entryId) continue;
                if (index >= 0) throw new DshException(unavailable);
                index = i;
            }
            var singleton = ProviderLogin(ObjectAt(ObjectAt(store, "providers"), Provider));
            if (index < 0 || !IsManualCodexMember(pool[index]) || singleton is { } login && IsSameLogin(login, pool[index]))
                throw new DshException(unavailable);

            try { _backups.Save([], AuthPath, raw); }
            catch (Exception ex) when (IsOrderStoreError(ex) || ex is CryptographicException)
            {
                throw new DshException("无法加密备份 Hermes 凭据，未移出账号。");
            }

            pool.RemoveAt(index);
            store["updated_at"] = DateTimeOffset.UtcNow.ToString("O");
            CheckDirectoryPath(home);
            RejectLink(AuthPath);
            if (!File.Exists(AuthPath)) throw new DshException(unavailable);
            try { WriteAndVerifyStore(store, exists: true); }
            catch (Exception ex) when (IsOrderStoreError(ex) || ex is DshException)
            {
                throw new DshException("Hermes 账号移出未确认；已保存加密备份，请重新核对凭据池。");
            }
        }
        catch (Exception ex) when (IsOrderStoreError(ex))
        {
            throw InvalidStore();
        }
    }

    private static bool IsManualCodexMember(JsonNode? row)
        => JsonMerge.GetString(row, "source")?.StartsWith("manual", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSameLogin(Login login, JsonNode? row)
        => ReadLogin(row, JsonMerge.GetString(row, "refresh_token") ?? "") is { } item &&
           login.Matches(item.Access, item.Refresh, item.Identity);

    private static string? MatchLocalId(Login login, List<(string Id, Login Login)> candidates)
    {
        string? match = null;
        foreach (var (id, item) in candidates)
        {
            if (!login.Matches(item.Access, item.Refresh, item.Identity)) continue;
            if (match is not null && match != id) return null;
            match = id;
        }
        return match;
    }
}
