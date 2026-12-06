using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Json;
using AccountManager.Core.Security;

namespace AccountManager.Core.Hermes;

public sealed record HermesImportResult(int Added, int Existing, int ExpiredAccessTokens, int Invalid, int Conflicts, string? Backup)
{
    public int InRoot { get; init; }
}

/// <summary>Manages persisted credential pools using Hermes's auth.json v1 write protocol.</summary>
public sealed partial class HermesAccountStore
{
    private const string Provider = "openai-codex";
    private const string BaseUrl = "https://chatgpt.com/backend-api/codex";
    private const int StoreVersion = 1;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly BackupService _backups;
    private readonly string? _rootAuthPath;

    public HermesAccountStore(BackupService backups, string? homeOverride = null)
        : this(backups, homeOverride, PlatformDefaultHome())
    {
    }

    internal HermesAccountStore(BackupService backups, string? homeOverride, string nativeHome)
    {
        _backups = backups;
        var configured = string.IsNullOrWhiteSpace(homeOverride) ? Environment.GetEnvironmentVariable("HERMES_HOME") : homeOverride;
        var home = string.IsNullOrWhiteSpace(configured) ? nativeHome : Environment.ExpandEnvironmentVariables(configured.Trim());
        if (home.StartsWith("~/", StringComparison.Ordinal) || home.StartsWith("~\\", StringComparison.Ordinal))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), home[2..]);
        if (!Path.IsPathFullyQualified(home)) throw new DshException("Hermes 主目录必须是绝对路径，请在设置中检查。");
        home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        CheckDirectoryPath(home);
        AuthPath = Path.Combine(home, "auth.json");
        nativeHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(nativeHome));
        var parent = Directory.GetParent(home);
        var root = home.StartsWith(nativeHome + Path.DirectorySeparatorChar, PathComparison) ? nativeHome
            : parent?.Parent is { } grandparent && string.Equals(parent.Name, "profiles", PathComparison) ? grandparent.FullName
            : home;
        if (!string.Equals(home, root, PathComparison)) _rootAuthPath = Path.Combine(root, "auth.json");
    }

    private static string PlatformDefaultHome()
    {
        var suffix = Environment.GetEnvironmentVariable("HERMES_DATA_DIR_SUFFIX");
        return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes" + suffix)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".hermes" + suffix);
    }

    public string AuthPath { get; }

    private void RequireConfigured()
    {
        if (!File.Exists(AuthPath) && !File.Exists(Path.Combine(Path.GetDirectoryName(AuthPath)!, "config.yaml")))
            throw new DshException("未找到 Hermes 配置。请先运行 Hermes，或在设置中指定正确的主目录。");
    }

    /// <summary>Read saved OAuth grants without refreshing them, taking locks, or materializing a store.</summary>
    public IReadOnlyList<JsonObject> Logins()
        => VisibleLogins().Select(entry => new JsonObject
        {
            ["type"] = "oauth", ["access"] = entry.Access, ["refresh"] = entry.Refresh,
            ["accountId"] = entry.Identity.Workspace, ["email"] = entry.Identity.Email,
        }).ToList();

    /// <summary>Compare the effective profile/root pool with local records, using Hermes's import identity.</summary>
    public (int Count, IReadOnlySet<string> LocalIds) ReadMembership(IReadOnlyList<JsonObject> records)
    {
        RequireConfigured();
        var logins = VisibleLogins();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var id = VaultCredentialMapper.IdOf(record);
            if (id is null) continue;
            var access = VaultCredentialMapper.AccessOf(record);
            var refresh = VaultCredentialMapper.RefreshOf(record);
            var identity = IdentityOf(Jwt.ReadPayload(access));
            if (logins.Any(login => login.Matches(access, refresh, identity)))
                ids.Add(id);
        }
        return (logins.Count, ids);
    }

    private List<Login> VisibleLogins()
    {
        var local = ReadStore(AuthPath).Store;
        var root = _rootAuthPath is null ? null : ReadStore(_rootAuthPath).Store;
        var view = ViewOf(local, root);
        var seen = new List<Login>();
        foreach (var entry in view.Visible)
        {
            if (entry.Access.Length == 0 || entry.Refresh.Length == 0 || entry.Identity.Workspace.Length == 0) continue;
            if (seen.Any(login => login.Matches(entry.Access, entry.Refresh, entry.Identity))) continue;
            seen.Add(entry);
        }
        return seen;
    }

    public HermesImportResult Import(IReadOnlyList<JsonObject> records, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (records.Count == 0) return new(0, 0, 0, 0, 0, null);
        var home = Path.GetDirectoryName(AuthPath)!;
        CheckDirectoryPath(home);
        RequireConfigured();

        // Hermes also takes the profile lock before the root lock. Lock both before deciding
        // whether the profile inherits a pool, without ever writing the root's credentials.
        using var authLock = LockStore(AuthPath);
        using var rootLock = _rootAuthPath is null ? null : LockStore(_rootAuthPath);
        var (local, raw) = ReadStore(AuthPath);
        var root = _rootAuthPath is null ? null : ReadStore(_rootAuthPath).Store;
        var view = ViewOf(local, root);
        var saved = view.LocalPool;
        var existing = view.Visible.ToList();
        var external = view.HiddenRoot.ToList();
        var candidates = new List<(Login Login, bool Expired)>(records.Count);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var skipped = 0;
        var expired = 0;
        var invalid = 0;
        var conflicts = 0;
        var inRoot = 0;
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var access = VaultCredentialMapper.AccessOf(record);
            var refresh = VaultCredentialMapper.RefreshOf(record);
            var claims = Jwt.ReadPayload(access);
            var identity = IdentityOf(claims);
            var expires = JsonNum.ToLong(JsonMerge.Get(claims, "exp"));
            if (refresh.Length == 0 || !identity.Known || expires is null or <= 0)
            {
                invalid++;
                continue;
            }
            var statedWorkspace = VaultCredentialMapper.AccountIdOf(record);
            if (statedWorkspace.Length > 0 && statedWorkspace != identity.Workspace)
            {
                conflicts++;
                continue;
            }
            if (existing.Any(login => login.Matches(access, refresh, identity)))
            {
                skipped++;
                continue;
            }
            if (external.Any(login => login.Matches(access, refresh, identity)))
            {
                inRoot++;
                continue;
            }
            // Old/partial OAuth entries may not decode to a principal. Do not add a second copy
            // when we cannot rule out a match; distinct known members of a team may coexist.
            if (existing.Concat(external).Any(login => !login.Identity.Known &&
                (login.Identity.Workspace.Length == 0 || login.Identity.Workspace == identity.Workspace)))
            {
                conflicts++;
                continue;
            }
            candidates.Add((new Login(access, refresh, identity), expires <= now));
        }

        // A JSON export can contain two generations of the same login. Expiry alone does not
        // prove which refresh token is alive, so import neither until the user selects one.
        var conflictingPrincipals = candidates.GroupBy(x => x.Login.Identity.Key)
            .Where(g => g.Select(x => x.Login.Refresh).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(g => g.Key).ToHashSet();
        var conflictingTokens = candidates.GroupBy(x => x.Login.Refresh, StringComparer.Ordinal)
            .Where(g => g.Select(x => x.Login.Identity.Key).Distinct().Skip(1).Any())
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<(string Workspace, string Subject)>();
        var pending = new List<Login>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var login = candidate.Login;
            if (conflictingPrincipals.Contains(login.Identity.Key) || conflictingTokens.Contains(login.Refresh))
                conflicts++;
            else if (!seen.Add(login.Identity.Key))
                skipped++;
            else
            {
                pending.Add(login);
                if (candidate.Expired) expired++;
            }
        }
        if (pending.Count == 0) return new(0, skipped, expired, invalid, conflicts, null) { InRoot = inRoot };
        if (view.WouldShadowRoot)
            throw new DshException("此 Hermes 档案正在继承主目录的 Codex 登录。请在设置中选择主目录后重新预览；不会新建账号池来遮蔽已有登录。");

        var lastPriority = saved is { Count: > 0 } ? saved.Max(EntryPriority) : -1;
        if (lastPriority > long.MaxValue - pending.Count) throw InvalidStore();
        var store = local ?? new JsonObject { ["version"] = StoreVersion, ["providers"] = new JsonObject() };
        var pool = ObjectAt(store, "credential_pool");
        if (pool is null) store["credential_pool"] = pool = new JsonObject();
        if (saved is null) pool[Provider] = saved = new JsonArray();
        foreach (var login in pending)
        {
            saved.Add(new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("N"),
                ["label"] = login.Identity.Email.Length > 0 ? login.Identity.Email : "Codex " + login.Identity.Workspace,
                ["auth_type"] = "oauth", ["source"] = "manual:device_code", ["priority"] = ++lastPriority,
                ["access_token"] = login.Access, ["refresh_token"] = login.Refresh, ["base_url"] = BaseUrl,
            });
        }
        store["updated_at"] = DateTimeOffset.UtcNow.ToString("O");
        ct.ThrowIfCancellationRequested();
        var backup = raw is null ? null : _backups.Save([], AuthPath, raw);
        ct.ThrowIfCancellationRequested();
        CheckDirectoryPath(home);
        RejectLink(AuthPath);
        try
        {
            WriteAndVerifyStore(store, exists: raw is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DshException)
        {
            throw new DshException("Hermes 写入未确认，请重新选择 Hermes 核对账号池，不要重复导入。" + (backup is null ? "" : " 加密备份：" + backup));
        }
        return new(pending.Count, skipped, expired, invalid, conflicts, backup) { InRoot = inRoot };
    }

    private readonly record struct Principal(string Workspace, string Subject, string Email)
    {
        public bool Known => Workspace.Length > 0 && Subject.Length > 0;
        public (string Workspace, string Subject) Key => (Workspace, Subject);
    }

    private static Principal IdentityOf(JsonNode? claims)
    {
        var auth = JsonMerge.Get(claims, "https://api.openai.com/auth");
        var workspace = JsonMerge.GetString(auth, "chatgpt_account_id")?.Trim() ?? "";
        var subject = JsonMerge.GetString(auth, "chatgpt_user_id")?.Trim();
        if (string.IsNullOrEmpty(subject)) subject = JsonMerge.GetString(claims, "sub")?.Trim() ?? "";
        var email = JsonMerge.GetString(claims, "email") ?? JsonMerge.GetString(JsonMerge.Get(claims, "https://api.openai.com/profile"), "email");
        return new(workspace, subject, email?.Trim() ?? "");
    }

    private readonly record struct Login(string Access, string Refresh, Principal Identity)
    {
        public bool Matches(string access, string refresh, Principal identity)
            => (Access.Length > 0 && Access == access) || (Refresh.Length > 0 && Refresh == refresh) ||
               (identity.Known && Identity.Key == identity.Key);
    }

    private static Login? PoolLogin(JsonNode? row)
    {
        var refresh = JsonMerge.GetString(row, "refresh_token") ?? "";
        return refresh.Length > 0 || JsonMerge.GetString(row, "auth_type") == "oauth" ? ReadLogin(row, refresh) : null;
    }

    private static Login? ReadLogin(JsonNode? row, string refresh)
    {
        var access = JsonMerge.GetString(row, "access_token") ?? "";
        return access.Length > 0 || refresh.Length > 0 ? new Login(access, refresh, IdentityOf(Jwt.ReadPayload(access))) : null;
    }

    private static Login? ProviderLogin(JsonObject? provider)
    {
        var tokens = ObjectAt(provider, "tokens");
        return ReadLogin(tokens, JsonMerge.GetString(tokens, "refresh_token") ?? "");
    }

    private static IEnumerable<Login> Entries(JsonArray? pool, Login? singleton)
    {
        if (pool is not null)
        {
            foreach (var row in pool)
                if (PoolLogin(row) is { } login) yield return login;
        }
        if (singleton is { } providerLogin) yield return providerLogin;
    }

    private static long EntryPriority(JsonNode? entry)
        => JsonMerge.Get(entry, "priority") is null ? 0
            : entry!["priority"] is JsonValue p && p.TryGetValue<long>(out var n) ? n : throw InvalidStore();

    private static JsonArray? GetPool(JsonObject? store)
    {
        var node = ObjectAt(store, "credential_pool")?[Provider];
        if (node is null) return null;
        if (node is not JsonArray entries || entries.Any(entry => entry is not JsonObject)) throw InvalidStore();
        return entries;
    }

    private static (JsonArray? LocalPool, JsonArray? EffectivePool, Login? Singleton,
        IEnumerable<Login> Visible, IEnumerable<Login> HiddenRoot, bool WouldShadowRoot)
        ViewOf(JsonObject? local, JsonObject? root)
    {
        var localPool = GetPool(local);
        var rootPool = GetPool(root);
        var ownsPool = localPool is { Count: > 0 };
        var localProvider = ObjectAt(ObjectAt(local, "providers"), Provider);
        var rootSingleton = ProviderLogin(ObjectAt(ObjectAt(root, "providers"), Provider));
        var inheritsSingleton = !ownsPool && localProvider is null;
        var singleton = inheritsSingleton ? rootSingleton : ProviderLogin(localProvider);
        var effectivePool = ownsPool ? localPool : rootPool ?? localPool;
        var visible = Entries(effectivePool, singleton);
        var hiddenRoot = Entries(ownsPool ? rootPool : null, inheritsSingleton ? null : rootSingleton);
        var wouldShadow = !ownsPool && (rootPool is { Count: > 0 } || (inheritsSingleton && rootSingleton is not null));
        return (localPool, effectivePool, singleton, visible, hiddenRoot, wouldShadow);
    }

    private static JsonObject? ObjectAt(JsonObject? parent, string key)
        => parent?[key] is { } node ? node as JsonObject ?? throw InvalidStore() : null;

    private static (JsonObject? Store, string? Raw) ReadStore(string path)
    {
        RejectLink(path);
        string raw;
        try { raw = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (null, null); }
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject store || store["version"] is not JsonValue version ||
                !version.TryGetValue<int>(out var value) || value != StoreVersion) throw InvalidStore();
            return (store, raw);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { throw InvalidStore(); }
    }

    private static DshException InvalidStore() => new("Hermes auth.json 格式不受支持或已损坏，未改写该文件。");

    private static void CheckDirectoryPath(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null || (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new DshException("Hermes 主目录经过链接或重解析点，请在设置中选择实际存储目录。");
        }
    }

    private void WriteAndVerifyStore(JsonObject store, bool exists)
    {
        WriteStore(AuthPath, store.ToJsonString(), exists);
        if (!OperatingSystem.IsWindows()) SyncDirectory(Path.GetDirectoryName(AuthPath)!);
        if (!JsonNode.DeepEquals(ReadStore(AuthPath).Store, store)) throw InvalidStore();
    }

    private static void WriteStore(string path, string json, bool exists)
    {
        var temp = new FileInfo(path + "." + Guid.NewGuid().ToString("N") + ".tmp");
        if (!OperatingSystem.IsWindows())
        {
            // The profile directory must already exist; never recreate a removed profile.
            try
            {
                using (var stream = temp.Open(new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    UnixCreateMode = DshAtomicWrite.PrivateFileMode,
                }))
                {
                    stream.Write(Encoding.UTF8.GetBytes(json));
                    stream.Flush(flushToDisk: true);
                }
                File.SetUnixFileMode(temp.FullName, DshAtomicWrite.PrivateFileMode);
                File.Move(temp.FullName, path, overwrite: exists);
            }
            catch
            {
                TryDeleteTemp(temp);
                throw;
            }
            return;
        }

        // Keep the same Windows DACL when replacing a current store. The temporary file and
        // a brand new store are private at creation, before any tokens are written.
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new DshException("无法确定 Windows 当前账户，未写入 Hermes 凭据。");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        try
        {
            using (var stream = temp.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security))
            {
                stream.Write(Encoding.UTF8.GetBytes(json));
                stream.Flush(flushToDisk: true);
            }
            if (exists) File.Replace(temp.FullName, path, destinationBackupFileName: null);
            else File.Move(temp.FullName, path);
        }
        catch
        {
            TryDeleteTemp(temp);
            throw;
        }
    }

    private static void TryDeleteTemp(FileInfo temp)
    {
        try { temp.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void SyncDirectory(string path)
    {
        var fd = Open(path, 0); // O_RDONLY: Unix allows directory fsync via a read-only descriptor.
        if (fd < 0) throw new IOException("Unable to open the Hermes directory for syncing.");
        try
        {
            if (Fsync(fd) != 0) throw new IOException("Unable to sync the Hermes directory.");
        }
        finally { _ = Close(fd); }
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new DshException("Hermes 的凭据或锁文件是链接，请在设置中选择实际存储目录。");
    }

    private static FileStream LockStore(string path)
    {
        var lockPath = Path.ChangeExtension(path, ".lock");
        RejectLink(lockPath);
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = DshAtomicWrite.PrivateFileMode;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(lockPath, options);
            if (OperatingSystem.IsWindows()) stream.Lock(0, 1);
            else if (Flock(stream.SafeFileHandle, 2 | 4) != 0) // LOCK_EX | LOCK_NB
                throw new IOException("flock");
            return stream;
        }
        catch (IOException)
        {
            stream?.Dispose();
            throw new DshException("无法锁定 Hermes 凭据库。若 Hermes 正在更新凭据，请稍后重试。");
        }
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle handle, int operation);
}
