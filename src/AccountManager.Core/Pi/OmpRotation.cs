using System.Globalization;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;

namespace AccountManager.Core.Pi;

public sealed record OmpAccountPolicy(string Email, string OrgId, int? Priority, int? ReservePct, int? ReclaimAbovePct);
public sealed record OmpRotation(IReadOnlyList<OmpAccountPolicy> Accounts, int DefaultReservePct, string ReservePolicy);

public sealed partial class OmpStore
{
    private const string AccountPoliciesKey = "auth.accountPolicies";
    private const string DefaultReserveKey = "retry.usageReservePct";
    private const string ReservePolicyKey = "retry.usageReservePolicy";

    private readonly record struct AccountIdentity(string Email, string OrgId);
    private static readonly EqualityComparer<AccountIdentity> IdentityComparer = EqualityComparer<AccountIdentity>.Create(
        (a, b) => a.OrgId == b.OrgId && string.Equals(a.Email, b.Email, StringComparison.OrdinalIgnoreCase),
        a => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(a.Email), a.OrgId));

    public OmpRotation ReadRotation()
    {
        var (rows, reserve, policy) = ReadRotationConfig();
        var accounts = new List<OmpAccountPolicy>();
        foreach (var row in rows.OfType<JsonObject>())
            if (PolicyIdentity(row) is { } id)
                accounts.Add(new(id.Email, id.OrgId, IntValue(row["priority"]), IntValue(row["reservePct"]), IntValue(row["reclaimAbovePct"])));
        return new(accounts, reserve, policy);
    }

    public void WriteRotation(OmpRotation rotation)
    {
        if (rotation.DefaultReservePct is < 0 or > 100) throw new DshException("默认保留比例须为 0–100");
        if (rotation.ReservePolicy is not ("confirm" or "auto" or "fail-closed")) throw new DshException("无效的 OMP 保留策略");
        var requested = new Dictionary<AccountIdentity, OmpAccountPolicy>(IdentityComparer);
        foreach (var account in rotation.Accounts)
        {
            var id = Identity(account.Email, account.OrgId) ?? throw new DshException("缺少 OMP 登录邮箱或工作区 ID");
            if (account.ReservePct is < 0 or > 100) throw new DshException("账号保留比例须为 0–100");
            if (account.ReclaimAbovePct is { } reclaim && (reclaim <= (account.ReservePct ?? rotation.DefaultReservePct) || reclaim > 100))
                throw new DshException("回收比例须大于保留比例且不超过 100");
            if (!requested.TryAdd(id, account)) throw new DshException("OMP 轮换账号重复");
        }

        // Only identities passed in are rewritten (all-null = rule removed); rules for OMP logins the manager doesn't know stay.
        var (rows, reserve, policy) = ReadRotationConfig();
        var emitted = new HashSet<AccountIdentity>(IdentityComparer);
        var merged = new JsonArray();
        foreach (var row in rows)
        {
            var identity = PolicyIdentity(row);
            if (identity is { } id && requested.TryGetValue(id, out var account))
            {
                if (emitted.Add(id)) AddPolicy(merged, account, id.Email);
            }
            else merged.Add(row?.DeepClone());
        }
        foreach (var (id, account) in requested) if (emitted.Add(id)) AddPolicy(merged, account, account.Email);

        var accountsChanged = !JsonNode.DeepEquals(rows, merged);
        if (!accountsChanged && reserve == rotation.DefaultReservePct && policy == rotation.ReservePolicy) return;
        BackupConfig();
        if (accountsChanged) Run(["config", "set", AccountPoliciesKey], jsonArgument: merged.ToJsonString());
        if (reserve != rotation.DefaultReservePct) Run(["config", "set", DefaultReserveKey, rotation.DefaultReservePct.ToString(CultureInfo.InvariantCulture)]);
        if (policy != rotation.ReservePolicy) Run(["config", "set", ReservePolicyKey, rotation.ReservePolicy]);
        var (savedRows, savedReserve, savedPolicy) = ReadRotationConfig();
        if (!JsonNode.DeepEquals(savedRows, merged) || savedReserve != rotation.DefaultReservePct || savedPolicy != rotation.ReservePolicy)
            throw new DshException("OMP 轮换配置回读不一致");
    }

    private (JsonArray Accounts, int DefaultReservePct, string ReservePolicy) ReadRotationConfig()
    {
        if (GetConfig(AccountPoliciesKey) is not JsonArray rows || IntValue(GetConfig(DefaultReserveKey)) is not { } reserve || StringValue(GetConfig(ReservePolicyKey)) is not { } policy)
            throw new DshException("无法读取 OMP 轮换配置");
        return (rows, reserve, policy);
    }

    private JsonNode? GetConfig(string key) => (JsonNode.Parse(Run(["config", "get", key, "--json"])) as JsonObject)?["value"];
    private static string? StringValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;
    private static int? IntValue(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var value) ? value : null;
    private static AccountIdentity? Identity(string? email, string? orgId)
        => string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(orgId) ? null : new(email, orgId);
    private static AccountIdentity? PolicyIdentity(JsonNode? row)
        => row is JsonObject entry && StringValue(entry["provider"]) == CodexProvider && entry["account"] is JsonObject account
            ? Identity(StringValue(account["email"]), StringValue(account["orgId"])) : null;
    private static AccountIdentity? LoginIdentity(JsonObject grant)
        => Identity(StringValue(grant["email"]), StringValue(grant["orgId"]) ?? StringValue(grant["accountId"]));

    private static void AddPolicy(JsonArray rows, OmpAccountPolicy account, string email)
    {
        if (account.Priority is null && account.ReservePct is null && account.ReclaimAbovePct is null) return;
        var entry = new JsonObject { ["provider"] = CodexProvider, ["account"] = new JsonObject { ["email"] = email, ["orgId"] = account.OrgId } };
        if (account.Priority is { } priority) entry["priority"] = priority;
        if (account.ReservePct is { } reserve) entry["reservePct"] = reserve;
        if (account.ReclaimAbovePct is { } reclaim) entry["reclaimAbovePct"] = reclaim;
        rows.Add(entry);
    }
}
