using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Actions;
using AccountManager.Core.Export;
using AccountManager.Core.Import;
using AccountManager.Core.Hermes;
using AccountManager.Core.Json;
using AccountManager.Core.Logging;
using AccountManager.Core.Models;
using AccountManager.Core.OpenCode;
using AccountManager.Core.Quota;
using AccountManager.Core.Security;
using AccountManager.Core.Sharing;
using AccountManager.Core.Sync;

namespace AccountManager.App.Services;

/// <summary>
/// Composition root: builds every core service once and exposes the small set of
/// operations the UI needs.
/// </summary>
public sealed partial class AppServices : IAddAccountServices
{
    /// <param name="settings">User preferences (client locations, refresh, WebDAV).</param>
    /// <param name="appDataDirectory">Test seam: where the account vault and the local mirror live.</param>
    /// <param name="log">Test seam: an already-built log.</param>
    /// <param name="backupDirectory">Test seam: where the encrypted backups go.</param>
    /// <param name="openCodeApi">Test seam: stands in for the OpenCode CLI, so no real OpenCode is ever run.</param>
    /// <param name="vault">Test seam: a vault with its own encryption, so no real key store is used.</param>
    /// <param name="backups">Test seam: a backup service with its own encryption.</param>
    /// <param name="ompStore">Test seam: an OMP store using an isolated CLI.</param>
    /// <param name="hermesExecutable">Test seam: an isolated Hermes CLI.</param>
    public AppServices(AppSettings settings, string? appDataDirectory = null, AppLog? log = null, string? backupDirectory = null, IOpenCodeCredentialApi? openCodeApi = null, AccountVault? vault = null, BackupService? backups = null, IOpenCodeConfigFile? openCodeConfig = null, ICodexDesktopApp? codexDesktop = null, AccountManager.Core.Pi.OmpStore? ompStore = null, string? hermesExecutable = null)
    {
        Settings = settings;
        Settings.SwitchTarget = SwitchTargetConverter.SupportedOrDefault(Settings.SwitchTarget);
        Secrets = new SecretRegistry();
        LogDirectory = PortablePaths.Logs;
        Log = log ?? new AppLog(Secrets, LogDirectory);

        Vault = vault ?? new AccountVault(appDataDirectory ?? AccountVault.DefaultDirectory());
        var local = LocalProviderStorage.Resolve(Vault.Directory);
        if ((appDataDirectory is null && vault is null) || !string.IsNullOrWhiteSpace(settings.DshHome))
        {
            try { LocalProviderStorage.Migrate(local, settings); }
            catch (Exception ex) when (ex is DshException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                MigrationWarning = "旧版 API 配置未能迁移；原文件未修改。";
                Log.Warn(MigrationWarning + " " + Secrets.Redact(ex.Message));
            }
        }
        CodexDesktop = codexDesktop ?? new CodexDesktopApp(Vault.Directory);
        Backups = backups ?? (backupDirectory is null ? new BackupService() : new BackupService(backupDirectory));
        Subscriptions = new SubscriptionStore(Vault.Directory, Log);
        CodexCli = new CodexCliAuthStore(() => Settings.CodexHome, Backups);
        Backend = new DshBackend(local, Vault, Secrets, Subscriptions, Log, localOnly: true);
        OpenCodeCli = new OpenCodeCli(new OpenCodeCliOptions { CliPath = settings.OpenCodeCliPath }, Secrets, Log);
        var openCodeCredentials = openCodeApi ?? new OpenCodeApi(OpenCodeCli, Secrets);
        OpenCodeAccounts = new OpenCodeAccountStore(openCodeCredentials, Secrets, Log, Backups);
        CodexApi = new CodexApiConfig(CodexCli, Backups, Path.Combine(Vault.Directory, "codex-api.json"));
        // Tests (an app-data directory given) never look at the real ~/.pi: an unset directory points into their own folder.
        var testPiDir = appDataDirectory is null ? null : Path.Combine(appDataDirectory, "pi-agent");
        Pi = new AccountManager.Core.Pi.PiAuthStore(Backups, dirOverride: () => Settings.PiAgentDir ?? testPiDir);
        var omp = _omp = ompStore ?? (appDataDirectory is null ? new AccountManager.Core.Pi.OmpStore(Backups) : null);
        _openCodeVersion = openCodeApi is null ? OpenCodeCli.GetVersionAsync : null;
        Share = new ApiShareService(Backend, CodexApi, openCodeCredentials, _targetConfig = openCodeConfig ?? new OpenCodeConfigFile(OpenCodeCli), Secrets, Log, Backups,
            _openCodeVersion, new AccountManager.Core.Pi.PiApiSync(Pi, Backups, Log), omp);
        _testHermesHome = appDataDirectory is null ? null : Path.Combine(appDataDirectory, "hermes");
        _hermesExecutable = hermesExecutable;
        _hermesModels = new HermesModelCatalog(Vault.Directory, hermesExecutable, appDataDirectory is null || hermesExecutable is not null);
        Targets = new SwitchTargets(Backend, Vault, CodexCli, OpenCodeAccounts, Secrets, Log, () => Settings.SwitchTarget, CodexApi, Pi, omp, ResolveHermesStore);
        Backend.TargetRefresher = Targets.RefreshIfCurrentAsync;
        _providerRestore = new ReferenceService(Backend, null, Backups, Secrets, Log);
        Mapper = new AccountMapper(Secrets);
        Snapshot = new AccountSnapshotService(Backend, Mapper, Secrets, Subscriptions, Targets);
        Switch = new SwitchService(Backend, Mapper, Targets);
        Quota = new QuotaService();
        Subscription = new SubscriptionService();
        SubscriptionRefresher = new SubscriptionRefresher(Subscription, Log);
        QuotaSelector = new AccountQuotaSelector(Backend, Quota, Secrets, Log, SubscriptionRefresher, Subscriptions);
        ResetCredits = new ResetCreditService();
        Reset = new AccountResetService(Backend, ResetCredits, QuotaSelector, Secrets, Log);

        Actions = new AccountActions(Backend, Backups, Secrets, Log, Mapper);
        Export = new ExportService(Backend, Secrets, Log, Subscriptions);
        Import = new ImportService(Backend, Backups, Secrets, Log, Subscriptions);
    }

    public AppSettings Settings { get; }

    public string LogDirectory { get; }

    public SecretRegistry Secrets { get; }

    public AppLog Log { get; }

    public AccountVault Vault { get; }

    public string? MigrationWarning { get; }

    private readonly ReferenceService _providerRestore;

    public DshBackend Backend { get; }

    public CodexCliAuthStore CodexCli { get; }

    public OpenCodeCli OpenCodeCli { get; }

    public OpenCodeAccountStore OpenCodeAccounts { get; }

    public CodexApiConfig CodexApi { get; }

    /// <summary>Copies selected local API providers to the chosen client.</summary>
    public ApiShareService Share { get; }

    /// <summary>The Codex desktop app, restarted on request after a Codex switch.</summary>
    public ICodexDesktopApp CodexDesktop { get; }

    /// <summary>Account switching and refresh-token tracking across the supported clients.</summary>
    public SwitchTargets Targets { get; }

    public AccountManager.Core.Pi.PiAuthStore Pi { get; }

    public BackupService Backups { get; }

    public SubscriptionStore Subscriptions { get; }

    public AccountMapper Mapper { get; }

    public AccountSnapshotService Snapshot { get; }

    public SwitchService Switch { get; }

    public QuotaService Quota { get; }

    public SubscriptionService Subscription { get; }

    public SubscriptionRefresher SubscriptionRefresher { get; }

    public AccountQuotaSelector QuotaSelector { get; }

    public ResetCreditService ResetCredits { get; }

    public AccountResetService Reset { get; }

    public AccountActions Actions { get; }

    public ExportService Export { get; }

    public ImportService Import { get; }

    /// <summary>Points the OpenCode CLI at the path chosen in Settings (null = auto-detect).</summary>
    public void ApplyOpenCodeCliPath() => OpenCodeCli.SetCliPath(Settings.OpenCodeCliPath);

    // ---- WebDAV sync (manual upload / download) ----------------------------

    /// <summary>Neutral folder shared by every tool that syncs Cockpit account JSON; the file-name prefix tells them apart.</summary>
    public const string WebDavFolder = "/AccountManager/";

    /// <summary>The folder earlier versions of this tool used. Only read from (when the shared folder is empty), never written.</summary>
    public const string LegacyWebDavFolder = "/DshAccountManager/";

    /// <summary>True when a (protected) WebDAV app password is stored.</summary>
    public bool HasWebDavPassword => !string.IsNullOrEmpty(Settings.WebDavPassword);

    public WebDavOptions BuildWebDavOptions(string folder = WebDavFolder) => new()
    {
        BaseUrl = Settings.WebDavUrl ?? string.Empty,
        Username = Settings.WebDavUsername ?? string.Empty,
        Password = SecretProtector.UnprotectText(Settings.WebDavPassword) ?? string.Empty,
        Folder = folder,
    };

    /// <summary>Stores a new app password (protected); null/empty keeps the existing one.</summary>
    public void SetWebDavPassword(string? plain)
    {
        if (!string.IsNullOrEmpty(plain)) { Settings.WebDavPassword = SecretProtector.ProtectText(plain); }
    }

    public Task<AccountSnapshot> LoadSnapshotAsync(CancellationToken ct = default)
        => Snapshot.GetSnapshotAsync(ct);

    public Task<SwitchResult> SwitchAsync(string credentialId, CancellationToken ct = default)
        => Switch.SwitchAsync(credentialId, ct);

    /// <summary>The other programs (not the selected target) that currently use this account; switching to it would share its refresh token.</summary>
    public Task<IReadOnlyList<SwitchTarget>> GetOtherTargetUsersAsync(string credentialId, CancellationToken ct = default)
        => Targets.GetOtherUsersAsync(credentialId, Settings.SwitchTarget, ct);

    public async Task<DeleteResult> DeleteAsync(AccountRow row, CancellationToken ct = default)
    {
        var result = await Actions.RemoveManagedAccountAsync(row.CredentialId, row.Provider, ct).ConfigureAwait(false);
        if (result.Removed && result.Kind == AccountKind.Api && RemoveHermesApi(result.ProviderID) is { } warning)
            result.Warning = string.IsNullOrEmpty(result.Warning) ? warning : result.Warning + "\n" + warning;
        return result;
    }

    public Task RestoreProviderAsync(string backupPath, string providerId, CancellationToken ct = default)
        => _providerRestore.RestoreProviderAsync(backupPath, providerId, ct);

    private readonly OfficialModelList _modelList = new();

    public Task<ModelQueryResult> QueryModelsAsync(string url, string key, bool recommended, CancellationToken ct)
        => _modelList.QueryAsync(url, key, recommended, ct);

    public Task<ModelQueryResult?> ReadPlanGuideAsync(string? baseUrl, CancellationToken ct)
        => _modelList.ReadPlanGuideAsync(baseUrl, ct);

    public async Task<ModelQueryResult> QueryModelsAsync(AccountRow row, string url, string key, bool recommended, CancellationToken ct)
    {
        if (AliTokenPlan.Matches(url) || !string.IsNullOrWhiteSpace(key))
            return await QueryModelsAsync(url, key, recommended, ct).ConfigureAwait(false);
        var target = OfficialModelList.MatchBase(url);
        if (target is null || target != OfficialModelList.MatchBase(row.Definition?.EditableBaseUrl ?? row.BaseUrl) || string.IsNullOrEmpty(row.CredentialId))
            throw new DshException("请为当前官方地址填写 API Key 后再查询。");

        // Compare the actual configured URL, not just the UI projection (which strips query/userinfo).
        var providers = AccountMapper.GetProviderDefinitions(await Backend.GetConfigEntriesAsync(ct).ConfigureAwait(false));
        if (!providers.TryGetValue(row.Provider, out var provider) ||
            target != OfficialModelList.MatchBase(JsonMerge.GetString(JsonMerge.Get(provider, "settings"), "baseURL")))
            throw new DshException("供应商地址已变化，请重新打开配置或填写当前地址的 API Key。");
        var creds = await Backend.GetCredentialsAsync(ct).ConfigureAwait(false);
        var matches = creds.Where(c => JsonMerge.GetString(c, "id") == row.CredentialId &&
            JsonMerge.GetString(c, "integrationID") == row.Provider).ToList();
        var value = matches.Count == 1 ? JsonMerge.Get(matches[0], "value") : null;
        if (JsonMerge.GetString(value, "type") != "key") { throw new DshException("未找到该供应商的本地 API Key。"); }
        return await _modelList.QueryAsync(url, JsonMerge.GetString(value, "key"), recommended, ct).ConfigureAwait(false);
    }

    public Task<ApiSaveResult> SaveApiAsync(AccountRow row, string displayName, string baseUrl, IReadOnlyList<string> models, string? newKey,
        bool useResponses, bool fast, CancellationToken ct = default, IReadOnlySet<string>? visionModels = null,
        IReadOnlyDictionary<string, ModelQueryProperties>? queriedLimits = null)
        => Actions.UpdateManagedApiProviderAsync(row.CredentialId, row.Provider, displayName, baseUrl, models, newKey, useResponses,
            null, fast, ct, visionModels, queriedLimits);

    /// <summary>The OAuth client follows the platform's default proxy settings, like the quota queries do.</summary>
    public CodexOAuthService CreateOAuthService() => new(Secrets, useProxy: true);

    public Task<CodexAddPreview> PreviewCodexAuthorizationAsync(JsonObject account)
        => Actions.PreviewCodexAuthorizationAsync(account);

    public Task<AccountAddResult> SaveCodexAuthorizationAsync(CodexAddPreview preview, bool replaceExisting)
        => Actions.SaveCodexAuthorizationAsync(preview, replaceExisting);

    public Task<AccountAddResult> CreateApiProviderAsync(string id, string name, string url, IReadOnlyList<string> models, string key, bool useResponses, bool fast,
        IReadOnlySet<string>? visionModels = null, IReadOnlyDictionary<string, ModelQueryProperties>? queriedLimits = null)
        => Actions.CreateManagedApiProviderAsync(id, name, url, models, key, useResponses, fast, visionModels: visionModels, queriedLimits: queriedLimits);

    public Task<ExportResult> ExportAsync(IReadOnlyList<string> credentialIds, string path, CancellationToken ct = default)
        => Export.ExportAsync(credentialIds, path, ct);

    public string HermesAuthPath => ResolveHermesStore().AuthPath;

    public HermesImportResult ImportHermes(string expectedAuthPath, ImportPreview? preview, IReadOnlyList<string> accountIds, CancellationToken ct = default)
    {
        var destination = ResolveHermesStore();
        if (Settings.SwitchTarget != SwitchTarget.Hermes || destination.AuthPath != expectedAuthPath)
            throw new DshException("Hermes 目标或主目录已改变，请重新预览。");
        if (preview is not null) return destination.Import(ImportService.SelectedCodexLogins(preview), ct);
        var recordsById = Vault.Load().Where(record => VaultCredentialMapper.IdOf(record) is not null)
            .ToLookup(record => VaultCredentialMapper.IdOf(record), StringComparer.Ordinal);
        var records = new List<JsonObject>(accountIds.Count);
        foreach (var id in accountIds.Distinct(StringComparer.Ordinal))
            records.Add(recordsById[id].FirstOrDefault()
                ?? throw new DshException("所选本地账号已不存在，请刷新后重新预览。"));
        return destination.Import(records, ct);
    }

    private HermesAccountStore ResolveHermesStore() => new(Backups, Settings.HermesHome ?? _testHermesHome);

    public async Task<string> ImportToTargetAsync(SwitchTarget target, IReadOnlyList<string> accounts, IReadOnlyList<string> apis, CancellationToken ct = default)
    {
        if (Settings.SwitchTarget != target) throw new DshException("目标已改变，请重新预览");
        if (target == SwitchTarget.Hermes) throw new DshException("请通过 Hermes 导入预览确认账号和目标目录。");
        var notes = new List<string>();
        foreach (var api in apis.Distinct())
        {
            try {
                await Share.ImportSelectedAsync(target, [api], Settings.SharedOmpApis, ct);
                if (target == SwitchTarget.Omp && !Settings.SharedOmpApis.Contains("dsh-managed-"+api)) Settings.SharedOmpApis.Add("dsh-managed-"+api);
                notes.Add(api + "：API 已同步");
            } catch(Exception ex) when (ex is not OperationCanceledException) { notes.Add(api + "：未同步，" + Secrets.Redact(ex.Message)); }
        }
        if (target == SwitchTarget.Omp && accounts.Count > 0) {
            try { var count = Targets.SyncOmpAccounts(accounts.Distinct().Select(id => Vault.FindById(id) ?? throw new DshException("账号已不存在")).ToList()); notes.Add($"已核对 {count} 个工作区登录"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("OMP 登录导入未确认：" + Secrets.Redact(ex.Message)); }
            return string.Join(Environment.NewLine,notes);
        }
        foreach (var id in accounts.Distinct())
        {
            try {
                var record = Vault.FindById(id) ?? throw new DshException("账号已不存在");
                if (target == SwitchTarget.OpenCode) await OpenCodeAccounts.ImportAsync(record, ct);
                else { if (Settings.SwitchTarget != target) throw new DshException("目标已改变"); await Switch.SwitchAsync(id, ct); }
                notes.Add(id + "：登录已同步");
            } catch(Exception ex) when(ex is not OperationCanceledException) { notes.Add(id + "：未同步，" + Secrets.Redact(ex.Message)); }
        }
        return string.Join(Environment.NewLine, notes);
    }

    private readonly string? _testHermesHome;
    private readonly AccountManager.Core.Pi.OmpStore? _omp;
    private readonly IOpenCodeConfigFile _targetConfig;
    private readonly Func<CancellationToken, Task<Version?>>? _openCodeVersion;

    internal async Task<(string Report, IReadOnlySet<string> Providers, bool Available)> ReadTargetAsync(SwitchTarget target)
    {
        int logins;
        IReadOnlySet<string> providers;
        string location;
        switch (target)
        {
            case SwitchTarget.OpenCode:
                logins = (await OpenCodeAccounts.ListAsync(default)).Count;
                var document = await _targetConfig.ReadAsync();
                providers = ProviderIds(document.Config["providers"]).Concat(ProviderIds(document.Config["provider"]))
                    .ToHashSet(StringComparer.Ordinal);
                var version = _openCodeVersion is null ? null : await _openCodeVersion(default);
                location = version is null ? document.Path : $"{document.Path} · OpenCode {version}";
                break;
            case SwitchTarget.Pi:
                if (Pi.Unusable() is { } reason) { throw new DshException(reason); }
                logins = Pi.ReadCurrent() is { HasLogin: true } ? 1 : 0;
                location = Pi.AuthPath;
                var modelsPath = Path.Combine(Pi.AgentDir, Core.Pi.PiApiSync.ModelsFileName);
                providers = ProviderIds(File.Exists(modelsPath) ? Jsonc.Parse(File.ReadAllText(modelsPath))?["providers"] : null)
                    .ToHashSet(StringComparer.Ordinal);
                break;
            case SwitchTarget.Codex:
                providers = CodexApi.ReadStoredProviderIds();
                if (CodexCli.CheckUsable(false) is { } issue) { return (issue.Message, providers, false); }
                location = CodexCli.AuthPath;
                logins = CodexCli.ReadCurrent() is { HasLogin: true } ? 1 : 0;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target));
        }
        return ($"{target.Display()}：{location} · {logins} 个 Codex 登录 · {providers.Count} 个 API 供应商", providers, true);

        static IEnumerable<string> ProviderIds(JsonNode? definitions) => definitions is JsonObject map
            ? map.Where(p => p.Value is JsonObject).Select(p => p.Key) : Enumerable.Empty<string>();
    }

    public Task<ImportPreview> PreviewAsync(string path, CancellationToken ct = default, bool directCodex = false)
        => Import.PreviewAsync(path, ct, directCodex);

    public Task<ImportResult> ImportAsync(ImportPreview preview, CancellationToken ct = default)
        => Import.ImportAsync(preview, ct);

    public Task<List<AccountQuotaResult>> QueryAsync(IReadOnlyList<AccountRow> rows, IProgress<AccountQuotaResult>? progress, CancellationToken ct = default, bool forceSubscription = false)
        => QuotaSelector.RunBatchAsync(rows, progress, ct, forceSubscription);

    /// <summary>Persists a live subscription expiry into the local mirror (best effort).</summary>
    public Task SaveSubscriptionAsync(string accountId, string email, DateTimeOffset activeUntil, CancellationToken ct = default)
        => Subscriptions.UpdateActiveUntilAsync(accountId, email, activeUntil, ct);

    public Task ClearSubscriptionAsync(string accountId, string email, CancellationToken ct = default)
        => Subscriptions.ClearActiveUntilAsync(accountId, email, ct);

    public Task<ResetCreditList> GetResetCreditsAsync(AccountRow row, CancellationToken ct = default)
        => Reset.GetListAsync(row, ct);

    public Task<ResetConsumeResult> ConsumeResetCreditAsync(AccountRow row, string creditId, CancellationToken ct = default)
        => Reset.ConsumeAsync(row, creditId, ct);

    /// <summary>All credential ids currently saved (for reference only).</summary>
    public async Task<List<JsonNode>> GetCredentialsAsync(CancellationToken ct = default)
    {
        var array = await Backend.GetCredentialsAsync(ct).ConfigureAwait(false);
        return array.Where(n => n is not null).Select(n => n!).ToList();
    }
}
