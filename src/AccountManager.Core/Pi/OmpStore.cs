using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;
using Microsoft.Data.Sqlite;

namespace AccountManager.Core.Pi;

public sealed record OmpPoolRead(string ConfigPath, Version? Version, IReadOnlyList<(string? Email, string? OrgId)> Logins,
    IReadOnlySet<string> ModelProviders, OmpRotation Rotation);

/// <summary>OMP 19 local credentials: OMP owns the cipher. Secrets only travel on redirected pipes.</summary>
public sealed partial class OmpStore(BackupService backups, string? executable = null)
{
    private readonly BackupService _backups = backups;

    private string? FindCli()
    {
        if (executable != null) return executable;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = new[] { Path.Combine(home, ".local", "bin"), Path.Combine(home, ".bun", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "omp"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        return dirs.Where(Path.IsPathFullyQualified).SelectMany(d => (OperatingSystem.IsWindows() ? new[] { "omp.exe", "omp.cmd" } : new[] { "omp" }).Select(n => Path.Combine(d, n))).FirstOrDefault(File.Exists);
    }
    private string Run(string[] args, string? input = null, string? jsonArgument = null)
    {
        var cli = FindCli() ?? throw new DshException("未找到 Oh My Pi 命令 omp");
        var shim = OperatingSystem.IsWindows() && cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
        var si = new ProcessStartInfo(shim ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        if (shim)
        {
            var command = $"\"{cli}\" {string.Join(" ", args)}";
            if (jsonArgument != null) command += " " + QuoteCmdShimJson(jsonArgument);
            si.Environment["OMP_MANAGER_COMMAND"] = command;
            si.Arguments = "/d /v:off /s /c %OMP_MANAGER_COMMAND%";
        }
        else
        {
            foreach (var arg in args) si.ArgumentList.Add(arg);
            if (jsonArgument != null) si.ArgumentList.Add(jsonArgument);
        }
        using var p = Process.Start(si) ?? throw new DshException("无法启动 omp");
        var output = p.StandardOutput.ReadToEndAsync(); var errors = p.StandardError.ReadToEndAsync();
        var send = Task.Run(async () => { try { if (input != null) await p.StandardInput.WriteAsync(input); } finally { p.StandardInput.Close(); } });
        if (!p.WaitForExit(20000)) { p.Kill(true); throw new DshException("OMP 命令超时"); }
        Task.WhenAll(send, errors, output).GetAwaiter().GetResult();
        if (p.ExitCode != 0) throw new DshException("OMP 命令失败，请确认本地版本支持此操作");
        return output.Result.Trim();
    }

    // In compact JSON, cmd's metacharacters can only appear inside strings. Encode them
    // as JSON escapes before applying native argv quoting for the shim's %* forwarding.
    internal static string QuoteCmdShimJson(string json)
    {
        const string hex = "0123456789abcdef";
        var quoted = new StringBuilder(json.Length + 2).Append('"');
        var slashes = 0;
        foreach (var c in json)
        {
            if (c == '\\') { slashes++; continue; }
            quoted.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            slashes = 0;
            if ("&|<>^%!()".Contains(c)) quoted.Append("\\u00").Append(hex[c >> 4]).Append(hex[c & 15]);
            else quoted.Append(c);
        }
        return quoted.Append('"').ToString();
    }

    private string? ConfigDir() => FindCli() != null && Run(["config", "path"]) is { } path && Path.IsPathFullyQualified(path) ? path : null;
    private string? Dir() => ConfigDir() is { } path && File.Exists(Path.Combine(path, "agent.db")) ? path : null;
    private JsonArray Export() => JsonNode.Parse(Run(["auth", "export"]))?["credentials"] as JsonArray ?? throw new DshException("无法读取 OMP 凭据");
    private void Import(JsonArray entries) => Run(["auth", "import", "-"], new JsonObject { ["version"] = 1, ["credentials"] = entries }.ToJsonString());
    private static JsonObject Entry(string id, JsonNode value) => new() { ["provider"] = id, ["credential"] = value };
    private static IEnumerable<JsonNode> For(JsonArray rows, string id) => rows.OfType<JsonObject>().Where(r => (string?)r["provider"] == id).Select(r => r["credential"]!);
    public bool Available => Dir() != null;
    private const string CodexProvider = "openai-codex";

    // OMP's auth export excludes disabled rows.
    private static IEnumerable<JsonObject> CodexLogins(JsonArray rows) => For(rows, CodexProvider).OfType<JsonObject>().Where(g => (string?)g["type"] == "oauth");
    public IReadOnlyList<JsonObject> Logins() => Dir() == null ? [] : CodexLogins(Export()).ToList();
    public string ConfigPath => Path.Combine(Dir() ?? throw new DshException("未找到 OMP 配置。"), "config.yml");

    private void BackupConfig()
    {
        var dir = ConfigDir() ?? throw new DshException("未找到 OMP 配置");
        var path = Path.Combine(dir, "config.yml");
        var legacy = Path.Combine(dir, "config.yaml");
        if (!File.Exists(path) && File.Exists(legacy)) path = legacy;
        _backups.Save([], path, File.Exists(path) ? File.ReadAllText(path) : null);
    }

    /// <summary>Reads one credential-free snapshot of the active logins, model list and rotation settings.</summary>
    public OmpPoolRead ReadPool()
    {
        var dir = Dir() ?? throw new DshException("未找到 OMP 配置，请先安装并运行一次 OMP。");
        var logins = CodexLogins(Export()).Select(g => (StringValue(g["email"]), StringValue(g["orgId"]) ?? StringValue(g["accountId"]))).ToList();
        Version? version = null;
        try
        {
            var text = Run(["--version"]);
            var number = System.Text.RegularExpressions.Regex.Match(text, @"\d+\.\d+\.\d+");
            if (number.Success) Version.TryParse(number.Value, out version);
        }
        catch (DshException) { /* Version reporting is optional; an unavailable config or rotation is not. */ }
        return new(Path.Combine(dir, "config.yml"), version, logins, ModelProviders(dir).ToHashSet(StringComparer.Ordinal), ReadRotation());
    }

    public void RemoveLogin(string email, string orgId)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(orgId)) throw new DshException("缺少 OMP 登录邮箱或工作区 ID");
        if (Dir() is not { } dir) return;
        email = email.Trim(); orgId = orgId.Trim();
        var rows = Export();
        if (!CodexLogins(rows).Any(g => LoginIdentity(g) is { } id && id.OrgId.Trim() == orgId && string.Equals(id.Email.Trim(), email, StringComparison.OrdinalIgnoreCase))) return;

        var path = Path.Combine(dir, "agent.db");
        using var db = OpenAgentDb(path);
        db.Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        // OMP 19.4.4 persists this identity separately from encrypted credential data.
        const string match = "provider=$provider AND credential_type='oauth' AND identity_key=$identity AND disabled_cause IS NULL";
        cmd.Parameters.AddWithValue("$provider", CodexProvider);
        cmd.Parameters.AddWithValue("$identity", $"email:{email.ToLowerInvariant()}|org:{orgId}");
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM auth_credentials WHERE " + match + ")";
        if ((long)cmd.ExecuteScalar()! == 0) throw new DshException("OMP 登录缺少匹配的工作区标识，无法安全移除");
        _backups.Save(rows, path, null);
        cmd.CommandText = "UPDATE auth_credentials SET disabled_cause='removed by account manager', updated_at=CAST(strftime('%s','now') AS INTEGER) WHERE " + match;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static SqliteConnection OpenAgentDb(string path)
        => new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite }.ToString());

    public IEnumerable<string> Providers()
    {
        var dir = Dir() ?? throw new DshException("未找到 OMP 配置");
        return ModelProviders(dir).Union(Export().OfType<JsonObject>().Where(e=>(string?)e["credential"]?["type"] == "api_key").Select(e=>(string)e["provider"]!)).ToList();
    }

    private static IEnumerable<string> ModelProviders(string dir)
    {
        var path = new[]{"models.yml","models.yaml","models.json"}.Select(n=>Path.Combine(dir,n)).FirstOrDefault(File.Exists);
        return path != null && YamlTree.Parse(File.ReadAllText(path),"OMP models") is {} yaml && YamlTree.ToJson(yaml,"OMP models")?["providers"] is JsonObject defs ? defs.Select(p=>p.Key) : Enumerable.Empty<string>();
    }
    public int SyncAccounts(IReadOnlyList<JsonObject> records)
    {
        var dir = Dir() ?? throw new DshException("请先安装并运行一次 OMP");
        var rows = Export();
        var existing = CodexLogins(rows).ToList();
        var pending = new JsonArray();
        var expected = new List<(string Org, string Email, string Token)>();
        foreach (var record in records)
        {
            var grant = VaultCredentialMapper.BuildGrantPayload(record);
            var org = (string?)grant["accountId"];
            var email = VaultCredentialMapper.EmailOf(record);
            if (string.IsNullOrWhiteSpace(org) || string.IsNullOrEmpty((string?)grant["access"]) || string.IsNullOrEmpty((string?)grant["refresh"])) throw new DshException("缺少工作区 ID 或登录令牌");
            // Upgrade legacy email-only rows first. Otherwise OMP may claim an unselected workspace.
            foreach (var old in existing.Where(g => g["orgId"] == null && email.Length > 0 && string.Equals((string?)g["email"], email, StringComparison.OrdinalIgnoreCase)))
            {
                var oldOrg = (string?)old["accountId"];
                if (string.IsNullOrWhiteSpace(oldOrg)) throw new DshException("同邮箱旧登录缺少工作区 ID，无法安全合并");
                old["orgId"] = oldOrg;
                pending.Add(Entry(CodexProvider, old.DeepClone()));
            }
            var current = existing.SingleOrDefault(g => ((string?)g["orgId"] ?? (string?)g["accountId"]) == org && (string.Equals((string?)g["email"], email, StringComparison.OrdinalIgnoreCase) || (string?)g["refresh"] == (string?)grant["refresh"]));
            var useCurrent = current != null && VaultCredentialMapper.GrantExpires(current) >= VaultCredentialMapper.GrantExpires(grant);
            var wanted = useCurrent ? current! : grant;
            if (!useCurrent || current!["orgId"] == null) {
                wanted["orgId"] = org; if (email.Length > 0) wanted["email"] = email;
                pending.Add(Entry(CodexProvider, wanted.DeepClone()));
            }
            expected.Add((org,email,(string)wanted["refresh"]!));
        }
        if (pending.Count > 0) { _backups.Save(rows, Path.Combine(dir, "agent.db"), null); Import(pending); }
        var verified = CodexLogins(Export()).ToList();
        if (expected.Any(x => !verified.Any(g => (string?)g["orgId"] == x.Org && (string?)g["refresh"] == x.Token))) throw new DshException("OMP 整批工作区回读不一致");
        return expected.Count;
    }

    // OMP accepts a fixed, ascending effort ladder, not pi's thinkingLevelMap or arbitrary variant ids.
    private static readonly string[] EffortOrder = ["minimal", "low", "medium", "high", "xhigh", "max"];

    private static void ApplyThinking(JsonObject entry, JsonArray variants)
    {
        JsonArray? efforts = null;
        foreach (var level in EffortOrder)
        {
            foreach (var variant in variants)
            {
                if (ProviderViewMapper.ReadString(variant?["body"]?["reasoning"], "effort") != level) continue;
                (efforts ??= new JsonArray()).Add(JsonValue.Create(level));
                break;
            }
        }
        if (efforts is null) return;
        entry["reasoning"] = true;
        entry["thinking"] = new JsonObject { ["mode"] = "effort", ["efforts"] = efforts };
    }

    public (IReadOnlyCollection<string>, bool) Sync(IReadOnlyList<SharedApi> apis, IReadOnlyCollection<string> previous)
    {
        if (apis.Count + previous.Count == 0 || Dir() is not { } dir) return (previous, false);
        var path = Path.Combine(dir, "models.yml"); if (!File.Exists(path) && File.Exists(Path.Combine(dir, "models.yaml"))) path = Path.Combine(dir, "models.yaml");
        if (!File.Exists(path) && File.Exists(Path.Combine(dir, "models.json"))) throw new DshException("请先运行 OMP 迁移旧 models.json");
        var text = File.Exists(path) ? File.ReadAllText(path) : ""; var parsed = YamlTree.Parse(text, "OMP models"); var root = parsed == null ? new JsonObject() : YamlTree.ToJson(parsed, "OMP models") as JsonObject ?? throw new DshException("OMP 模型配置格式错误");
        root["providers"] ??= new JsonObject(); var providers = root["providers"] as JsonObject ?? throw new DshException("OMP providers 格式错误");
        var rows = Export(); var imports = new JsonArray(); var changed = false; var ids = new List<string>();
        foreach (var a in apis)
        {
            var id = "dsh-managed-" + a.Id; ids.Add(id); if (!previous.Contains(id) && (providers.ContainsKey(id) || For(rows, id).Any())) throw new DshException("OMP 已有同名供应商，未覆盖");
            var models = new JsonArray();
            foreach (var model in a.Models)
            {
                var entry = new JsonObject { ["id"] = model.Id, ["name"] = ApiLabels.Model(model.Name, a.Name) };
                SharedModelLimits.ApplyPiLimits(entry, model.Limits);
                if (a.UsesResponses && model.Variants is { Count: > 0 } variants) ApplyThinking(entry, variants);
                models.Add(entry);
            }
            var desired = new JsonObject
            {
                ["auth"] = "oauth",
                ["baseUrl"] = a.BaseUrl,
                ["api"] = a.UsesResponses ? PiApiSync.ResponsesApi : PiApiSync.ChatApi,
                ["models"] = models,
            };
            if (!JsonNode.DeepEquals(providers[id], desired)) { providers[id] = desired; changed = true; }
            if (!For(rows, id).Any(c => (string?)c["key"] == a.Key)) imports.Add(Entry(id, new JsonObject { ["type"] = "api_key", ["key"] = a.Key }));
        }
        var gone = previous.Except(ids).Where(id => id.StartsWith("dsh-managed-", StringComparison.Ordinal)).ToList(); foreach (var id in gone) changed |= providers.Remove(id);
        if (changed || imports.Count > 0 || gone.Count > 0)
        {
            _backups.Save(rows, path, text); if (imports.Count > 0) Import(imports); if (changed) DshAtomicWrite.WriteBytes(path, Encoding.UTF8.GetBytes(root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })), DshAtomicWrite.PrivateFileMode, null);
            if (gone.Count > 0) { using var db = OpenAgentDb(Path.Combine(dir, "agent.db")); db.Open(); foreach (var id in gone) { using var c = db.CreateCommand(); c.CommandText = "UPDATE auth_credentials SET disabled_cause='removed by account manager' WHERE provider=$id AND credential_type='api_key' AND disabled_cause IS NULL"; c.Parameters.AddWithValue("$id", id); c.ExecuteNonQuery(); } }
            return (ids, true);
        }
        return (ids, false);
    }
}
