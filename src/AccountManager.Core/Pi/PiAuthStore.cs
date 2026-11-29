using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Json;
using AccountManager.Core.Security;

namespace AccountManager.Core.Pi;

/// <summary>The ChatGPT login pi holds under <c>openai-codex</c> in its <c>auth.json</c>.</summary>
public sealed class PiLogin
{
    public string Access { get; init; } = string.Empty;

    public string Refresh { get; init; } = string.Empty;

    /// <summary>Milliseconds since the epoch, as pi stores it.</summary>
    public long Expires { get; init; }

    public string AccountId { get; init; } = string.Empty;

    public bool HasLogin => Access.Length > 0 && Refresh.Length > 0;

    /// <summary>The login in dsh's grant shape (pi's own shape is the same), so the vault matching rules apply unchanged.</summary>
    public JsonObject ToGrant() => new()
    {
        ["type"] = "oauth",
        ["access"] = Access,
        ["refresh"] = Refresh,
        ["expires"] = Expires > 0 ? Expires : VaultCredentialMapper.ExpiryFromJwt(Access),
        ["accountId"] = AccountId.Length > 0 ? AccountId
            : JsonMerge.GetString(JsonMerge.Get(Jwt.ReadPayload(Access), "https://api.openai.com/auth"), "chatgpt_account_id") ?? string.Empty,
    };
}

public enum PiWriteKind
{
    Unchanged,
    Written,

    /// <summary>Not written; the message says why (no pi directory, unreadable file ...). Nothing changed.</summary>
    Skipped,

    /// <summary>A write was attempted and did not verify.</summary>
    Failed,
}

public sealed record PiWriteResult(PiWriteKind Kind, string Message);

/// <summary>
/// pi's credential file <c>auth.json</c> in its agent directory: <c>PI_CODING_AGENT_DIR</c> when set, else <c>~/.pi/agent</c>
/// (the same rule pi itself uses). The ChatGPT subscription login lives under the key <c>openai-codex</c> as
/// <c>{ type: "oauth", access, refresh, expires, accountId }</c>; it uses the same OAuth client as the Codex CLI, so a vault account
/// can be written there as it is. Every other key of the file (other providers, API keys) is kept. A write takes pi's own lock
/// (the <c>auth.json.lock</c> directory of proper-lockfile), makes an encrypted backup, replaces the file atomically with mode 0600
/// and reads it back. pi reloads the file when it changes, so a running pi picks the new login up by itself.
/// The agent directory is never created: a user without pi keeps none.
/// </summary>
public sealed class PiAuthStore
{
    public const string ProviderKey = "openai-codex";
    public const string AuthFileName = "auth.json";
    public const string AgentDirVariable = "PI_CODING_AGENT_DIR";

    private readonly Func<string, string?> _env;
    private readonly Func<string> _userHome;
    private readonly Func<string?> _override;
    private readonly BackupService? _backups;

    /// <param name="dirOverride">A directory set in this program's settings; wins over the environment variable.</param>
    public PiAuthStore(BackupService? backups = null, Func<string, string?>? env = null, Func<string>? userHome = null, Func<string?>? dirOverride = null)
    {
        _backups = backups;
        _override = dirOverride ?? (() => null);
        _env = env ?? Environment.GetEnvironmentVariable;
        _userHome = userHome ?? (() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>pi's agent directory (it may not exist).</summary>
    public string AgentDir
    {
        get
        {
            var configured = _override();
            if (string.IsNullOrWhiteSpace(configured)) { configured = _env(AgentDirVariable); }
            if (!string.IsNullOrWhiteSpace(configured))
            {
                var value = configured.Trim();
                if (value == "~") { value = _userHome(); }
                else if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)) { value = Path.Combine(_userHome(), value[2..]); }
                return Path.GetFullPath(value);
            }

            return Path.Combine(_userHome(), ".pi", "agent");
        }
    }

    public string AuthPath => Path.Combine(AgentDir, AuthFileName);

    /// <summary>Why pi cannot be used (null = usable). Never creates anything.</summary>
    public string? Unusable()
        => Directory.Exists(AgentDir) ? null : "没有找到 pi（" + AgentDir + "）。请先安装并运行一次 pi";

    /// <summary>The ChatGPT login in auth.json; null when there is no pi, no file, an unreadable file or no such login.</summary>
    public PiLogin? ReadCurrent()
    {
        if (Unusable() is not null || !TryRead(AuthPath, out var root, out _)) { return null; }
        return Parse(root!);
    }

    private static PiLogin? Parse(JsonObject root)
    {
        if (root[ProviderKey] is not JsonObject credential || JsonMerge.GetString(credential, "type") != "oauth") { return null; }
        return new PiLogin
        {
            Access = JsonMerge.GetString(credential, "access") ?? string.Empty,
            Refresh = JsonMerge.GetString(credential, "refresh") ?? string.Empty,
            Expires = JsonNum.ToLong(JsonMerge.Get(credential, "expires")) ?? 0,
            AccountId = JsonMerge.GetString(credential, "accountId") ?? string.Empty,
        };
    }

    private static bool TryRead(string path, out JsonObject? root, out string text)
    {
        root = null;
        text = string.Empty;
        try
        {
            if (!File.Exists(path)) { return false; }
            text = File.ReadAllText(path);
            var json = text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
            root = JsonNode.Parse(json) as JsonObject;
            return root is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>Makes the vault account <paramref name="record"/> pi's ChatGPT login (<c>openai-codex</c>).</summary>
    public PiWriteResult Write(JsonObject record)
    {
        if (Unusable() is { } reason) { return new PiWriteResult(PiWriteKind.Skipped, reason); }
        var grant = VaultCredentialMapper.BuildGrantPayload(record);
        var access = JsonMerge.GetString(grant, "access") ?? string.Empty;
        var refresh = JsonMerge.GetString(grant, "refresh") ?? string.Empty;
        var accountId = JsonMerge.GetString(grant, "accountId") ?? string.Empty;
        if (access.Length == 0 || refresh.Length == 0) { return new PiWriteResult(PiWriteKind.Skipped, "该账号缺少访问令牌或刷新令牌"); }
        if (accountId.Length == 0) { return new PiWriteResult(PiWriteKind.Skipped, "该账号没有 ChatGPT 账号 ID（pi 需要它）"); }

        try
        {
            return PiFileLock.Run(AuthPath, () =>
            {
                var exists = File.Exists(AuthPath);
                JsonObject root;
                var original = string.Empty;
                if (exists)
                {
                    if (!TryRead(AuthPath, out var parsed, out original)) { return new PiWriteResult(PiWriteKind.Skipped, "pi 的 auth.json 格式无法识别，没有改动它"); }
                    root = parsed!;
                    if (Parse(root) is { } current && current.Access == access && current.Refresh == refresh && current.AccountId == accountId)
                    {
                        return new PiWriteResult(PiWriteKind.Unchanged, "pi 已是该账号");
                    }
                }
                else
                {
                    root = new JsonObject();
                }

                root[ProviderKey] = grant;
                if (exists) { _backups?.Save(Array.Empty<JsonNode?>(), AuthPath, original); }
                var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                if (original.EndsWith('\n')) { text += "\n"; }
                DshAtomicWrite.WriteBytes(AuthPath, new UTF8Encoding(false).GetBytes(text), DshAtomicWrite.PrivateFileMode, directoryMode: null);

                var verify = TryRead(AuthPath, out var after, out _) ? Parse(after!) : null;
                return verify is not null && verify.Access == access && verify.Refresh == refresh && verify.AccountId == accountId
                    ? new PiWriteResult(PiWriteKind.Written, "已写入 pi 的 auth.json")
                    : new PiWriteResult(PiWriteKind.Failed, "回读校验失败，pi 的 auth.json 可能被其他程序改动");
            });
        }
        catch (PiLockTimeoutException)
        {
            return new PiWriteResult(PiWriteKind.Failed, "pi 正在写它的 auth.json，请稍后重试");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return new PiWriteResult(PiWriteKind.Failed, ex is UnauthorizedAccessException ? "没有写入权限" : "无法写入（" + ex.GetType().Name + "）");
        }
    }

    /// <summary>
    /// Sets the <c>api_key</c> credential of every provider in <paramref name="keys"/> and removes it for <paramref name="remove"/>
    /// (only entries of type <c>api_key</c>; a login is never removed). Under pi's lock, with a backup first. Returns whether the file changed.
    /// </summary>
    public bool SyncApiKeys(IReadOnlyDictionary<string, string> keys, IEnumerable<string> remove)
    {
        if (Unusable() is { } reason) { throw new DshException(reason); }
        var removeList = remove.ToList();
        try
        {
            return PiFileLock.Run(AuthPath, () =>
            {
                var exists = File.Exists(AuthPath);
                var original = string.Empty;
                JsonObject root;
                if (exists)
                {
                    if (!TryRead(AuthPath, out var parsed, out original)) { throw new DshException("pi 的 auth.json 格式无法识别，没有改动它。"); }
                    root = parsed!;
                }
                else
                {
                    root = new JsonObject();
                }

                var changed = false;
                foreach (var (provider, key) in keys)
                {
                    if (root[provider] is JsonObject current && JsonMerge.GetString(current, "type") == "api_key"
                        && JsonMerge.GetString(current, "key") == key && current.Count == 2) { continue; }
                    if (root[provider] is JsonObject other && JsonMerge.GetString(other, "type") == "oauth") { continue; } // a login wins
                    root[provider] = new JsonObject { ["type"] = "api_key", ["key"] = key };
                    changed = true;
                }

                foreach (var provider in removeList)
                {
                    if (root[provider] is JsonObject current && JsonMerge.GetString(current, "type") == "api_key") { changed |= root.Remove(provider); }
                }

                if (!changed) { return false; }
                if (exists) { _backups?.Save(Array.Empty<JsonNode?>(), AuthPath, original); }
                var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                if (!exists || original.EndsWith('\n')) { text += "\n"; }
                DshAtomicWrite.WriteBytes(AuthPath, new UTF8Encoding(false).GetBytes(text), DshAtomicWrite.PrivateFileMode, directoryMode: null);
                return true;
            });
        }
        catch (PiLockTimeoutException)
        {
            throw new DshException("pi 正在写它的 auth.json，API Key 稍后再同步。");
        }
    }
}

public sealed class PiLockTimeoutException(string lockPath) : IOException("pi 的锁被占用：" + lockPath);

/// <summary>
/// The lock pi takes on <c>auth.json</c> (npm <c>proper-lockfile</c>): the directory <c>&lt;real path&gt;.lock</c>, created atomically
/// with mkdir and removed again. A holder refreshes the directory's time while it works, so one older than
/// <see cref="StaleMs"/> is left over from a process that died and is removed.
/// </summary>
public static class PiFileLock
{
    /// <summary>pi's own async writers treat a lock as stale after 30 s.</summary>
    public const int StaleMs = 30000;

    public const int WaitMs = 10000;

    public static T Run<T>(string file, Func<T> operation, int waitMs = WaitMs)
    {
        var lockPath = LockPathFor(file);
        Acquire(lockPath, waitMs);
        try { return operation(); }
        finally
        {
            try { Directory.Delete(lockPath); } catch { /* a failed release must not mask the outcome */ }
        }
    }

    /// <summary>proper-lockfile locks the file's resolved path, so symlinked aliases share one lock.</summary>
    public static string LockPathFor(string file)
    {
        var full = Path.GetFullPath(file);
        try
        {
            if (File.Exists(full) && File.ResolveLinkTarget(full, returnFinalTarget: true) is { } target) { full = target.FullName; }
        }
        catch (IOException) { }
        return full + ".lock";
    }

    private static void Acquire(string lockPath, int waitMs)
    {
        var clock = Stopwatch.StartNew();
        var delay = 20;
        for (; ; )
        {
            if (TryCreateDirectory(lockPath)) { return; }
            try
            {
                if (Directory.Exists(lockPath) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(lockPath) > TimeSpan.FromMilliseconds(StaleMs))
                {
                    Directory.Delete(lockPath);
                    continue;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (clock.ElapsedMilliseconds >= waitMs) { throw new PiLockTimeoutException(lockPath); }
            Thread.Sleep(delay);
            delay = Math.Min(delay * 2, 200);
        }
    }

    /// <summary>mkdir that fails when the directory exists (Directory.CreateDirectory does not).</summary>
    private static bool TryCreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (CreateDirectoryW(path, IntPtr.Zero)) { return true; }
            var error = Marshal.GetLastWin32Error();
            if (error is 183 or 5) { return false; } // ERROR_ALREADY_EXISTS, ERROR_ACCESS_DENIED (a lock being removed)
            throw new IOException("无法创建 pi 的锁（错误 " + error + "）");
        }

        if (mkdir(path, Convert.ToUInt32("700", 8)) == 0) { return true; }
        var errno = Marshal.GetLastPInvokeError();
        if (errno == 17) { return false; } // EEXIST
        throw new IOException("无法创建 pi 的锁（errno " + errno + "）");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
