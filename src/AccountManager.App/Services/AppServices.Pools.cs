using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Models;
using AccountManager.Core.Pi;
using AccountManager.Core.Hermes;

namespace AccountManager.App.Services;

// OMP addresses a login by email + case-sensitive workspace, never by the local row label.
// Hermes addresses a local match by vault id after comparing the target's OAuth principal in Core.
internal readonly record struct PoolId(string Email, string OrgId)
{
    public bool Equals(PoolId other) => StringComparer.OrdinalIgnoreCase.Equals(Email, other.Email) && OrgId == other.OrgId;
    public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Email), OrgId);

    public static PoolId? Omp(string? email, string? org) => string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(org) ? null : new PoolId(email, org);
    public static PoolId? FromRow(SwitchTarget target, AccountRow row) => row.Kind != AccountKind.Codex || row.CredentialId.Length == 0 ? null : target switch
    {
        SwitchTarget.Omp => Omp(row.Email, row.AccountId),
        SwitchTarget.Hermes => new PoolId("", row.CredentialId),
        _ => null,
    };
}

internal sealed record PoolSnapshot(SwitchTarget Target, string Path, Version? Version, int Count,
    IReadOnlySet<PoolId> Members, IReadOnlySet<string> Providers, OmpRotation? Rotation, OmpExtras? Extras)
{
    public HermesPoolSnapshot? Hermes { get; init; }
}
internal sealed record PoolAddition(PoolId Id, string CredentialId);
internal sealed record PoolWrite(SwitchTarget Target, string Path, IReadOnlyList<PoolAddition> Added,
    IReadOnlyList<PoolId> Removed, OmpRotation? Rotation);

public sealed partial class AppServices
{
    internal static bool SamePoolPath(string actual, string expected) => string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expected),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal async Task<PoolSnapshot> ReadPoolAsync(SwitchTarget target)
    {
        if (target == SwitchTarget.Hermes) return await Task.Run(ReadHermesPool).ConfigureAwait(false);
        if (target != SwitchTarget.Omp) throw new ArgumentOutOfRangeException(nameof(target));
        var omp = _omp ?? throw new DshException("未找到 OMP 配置。");
        var poolRead = Task.Run(omp.ReadPool);
        var extrasRead = Task.Run(() => ReadPoolExtras(omp));
        await Task.WhenAll(poolRead, extrasRead).ConfigureAwait(false);
        var pool = await poolRead;
        var members = new HashSet<PoolId>();
        foreach (var (email, orgId) in pool.Logins)
            if (PoolId.Omp(email, orgId) is { } id) members.Add(id);
        return new(target, pool.ConfigPath, pool.Version, pool.Logins.Count, members, pool.ModelProviders, pool.Rotation, await extrasRead);
    }

    private readonly HermesModelCatalog _hermesModels;

    private async Task<PoolSnapshot> ReadHermesPool()
    {
        var store = ResolveHermesStore();
        var home = Path.GetDirectoryName(store.AuthPath)!;
        var pool = store.ReadCodexPool(Vault.Load());
        var catalog = await _hermesModels.ReadAsync(home).ConfigureAwait(false);
        Log.Info($"Hermes：ChatGPT / Codex 模型来源：{catalog.Source}");
        var config = new HermesRoutingStore(Backups, home).Read(catalog.Models);
        var apis = HermesApis(home).ReadManaged();
        var members = pool.Members.Select(m => m.LocalId).OfType<string>().Select(id => new PoolId("", id)).ToHashSet();
        if (pool.SingletonLocalId is { } singleton) members.Add(new("", singleton));
        return new(SwitchTarget.Hermes, store.AuthPath, null, pool.Members.Count + (pool.SingletonLocalId is null ? 0 : 1),
            members, apis, null, null) { Hermes = new(pool, config) };
    }

    private OmpExtras? ReadPoolExtras(OmpStore omp)
    {
        try { return omp.ReadExtras(); }
        catch (Exception ex) when (ex is DshException or System.Text.Json.JsonException or IOException or System.ComponentModel.Win32Exception)
        {
            Log.Warn("OMP 设置读取失败：" + Secrets.Redact(ex.Message));
            return null;
        }
    }

    private OmpStore RequireOmpPool(string path)
    {
        var omp = _omp ?? throw new DshException("未找到 OMP 配置。");
        if (!SamePoolPath(omp.ConfigPath, path)) throw new DshException("OMP 配置目录已改变，请重新读取账号池。");
        return omp;
    }

    internal OmpExtras ReadOmpExtras(string path) => RequireOmpPool(path).ReadExtras();
    internal OmpExtras WriteOmpExtras(string path, bool enabled) => RequireOmpPool(path).WriteExtras(enabled);
    internal OmpExtras WriteOmpExtras(string path, OmpContextPreset preset) => RequireOmpPool(path).WriteExtras(preset);

    internal string WritePool(PoolWrite changes)
    {
        if (Settings.SwitchTarget != changes.Target) throw new DshException("目标已改变，请重新读取账号池。");
        var omp = RequireOmpPool(changes.Path);
        if (changes.Added.Count > 0)
        {
            var requested = changes.Added.ToDictionary(a => a.CredentialId, StringComparer.Ordinal);
            var records = new List<System.Text.Json.Nodes.JsonObject>(requested.Count);
            foreach (var record in Vault.Load())
            {
                if (VaultCredentialMapper.IdOf(record) is not { } key || !requested.Remove(key, out var added)) continue;
                if (PoolId.Omp(VaultCredentialMapper.EmailOf(record), VaultCredentialMapper.AccountIdOf(record)) != added.Id)
                    throw new DshException("要加入的工作区已改变，请重新读取账号池。");
                records.Add(record);
            }
            if (requested.Count > 0) throw new DshException("要加入的账号已不存在，请重新读取账号池。");
            omp.SyncAccounts(records);
        }
        foreach (var id in changes.Removed) omp.RemoveLogin(id.Email, id.OrgId);
        omp.WriteRotation(changes.Rotation!);
        return $"已写入 OMP：加入 {changes.Added.Count} 个号，移出 {changes.Removed.Count} 个号，轮换规则已保存。";
    }
}
