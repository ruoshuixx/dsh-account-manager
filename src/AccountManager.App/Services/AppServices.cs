using System.Text.Json.Nodes;
using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Actions;
using AccountManager.Core.Export;
using AccountManager.Core.Import;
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
public sealed class AppServices : IAddAccountServices
{
    /// <param name="settings">User preferences (DSH home / profile overrides, intervals, WebDAV).</param>
    /// <param name="appDataDirectory">Test seam: where the account vault and the local mirror live.</param>
    /// <param name="log">Test seam: an already-built log.</param>
    /// <param name="backupDirectory">Test seam: where the encrypted backups go.</param>
    /// <param name="openCodeApi">Test seam: stands in for the OpenCode CLI, so no real OpenCode is ever run.</param>
    /// <param name="vault">Test seam: a vault with its own encryption, so no real key store is used.</param>
    /// <param name="backups">Test seam: a backup service with its own encryption.</param>
    public AppServices(AppSettings settings, string? appDataDirectory = null, AppLog? log = null, string? backupDirectory = null, IOpenCodeCredentialApi? openCodeApi = null, AccountVault? vault = null, BackupService? backups = null, IOpenCodeConfigFile? openCodeConfig = null, ICodexDesktopApp? codexDesktop = null)
    {
        Settings = settings;
        Secrets = new SecretRegistry();
        LogDirectory = PortablePaths.Logs;
        Log = log ?? new AppLog(Secrets, LogDirectory);

        Home = ResolveHome(settings);
        Vault = vault ?? new AccountVault(appDataDirectory ?? AccountVault.DefaultDirectory());
        CodexDesktop = codexDesktop ?? new CodexDesktopApp(Vault.Directory);
        Backups = backups ?? (backupDirectory is null ? new BackupService() : new BackupService(backupDirectory));
        Subscriptions = new SubscriptionStore(Vault.Directory, Log);
        CodexCli = new CodexCliAuthStore(() => Settings.CodexHome, Backups);
        Verifier = new DshRuntimeVerifier();
        Backend = new DshBackend(Home, Vault, Secrets, Subscriptions, Log, Verifier)
        {
            SelectedTarget = () => Settings.SwitchTarget,
        };
        OpenCodeCli = new OpenCodeCli(new OpenCodeCliOptions { CliPath = settings.OpenCodeCliPath }, Secrets, Log);
        var openCodeCredentials = openCodeApi ?? new OpenCodeApi(OpenCodeCli, Secrets);
        OpenCodeAccounts = new OpenCodeAccountStore(openCodeCredentials, Secrets, Log, Backups);
        CodexApi = new CodexApiConfig(CodexCli, Backups, Path.Combine(Vault.Directory, "codex-api.json"));
        // Tests (an app-data directory given) never look at the real ~/.pi: an unset directory points into their own folder.
        var testPiDir = appDataDirectory is null ? null : Path.Combine(appDataDirectory, "pi-agent");
        Pi = new AccountManager.Core.Pi.PiAuthStore(Backups, dirOverride: () => Settings.PiAgentDir ?? testPiDir);
        var omp = _omp = appDataDirectory is null ? new AccountManager.Core.Pi.OmpStore(Backups) : null;
        Share = new ApiShareService(Backend, CodexApi, openCodeCredentials, _targetConfig = openCodeConfig ?? new OpenCodeConfigFile(OpenCodeCli), Secrets, Log, Backups,
            openCodeApi is null ? OpenCodeCli.GetVersionAsync : null, new AccountManager.Core.Pi.PiApiSync(Pi, Backups, Log), omp);
        Mirror = new DshProfileMirror(() => Backend.Home, Backups, Log);
        Targets = new SwitchTargets(Backend, Vault, CodexCli, OpenCodeAccounts, Secrets, Log, () => Settings.SwitchTarget, CodexApi, Pi, omp);
        Backend.TargetRefresher = Targets.RefreshIfCurrentAsync;
        References = new ReferenceService(Backend, Verifier, Backups, Secrets, Log);
        SubagentRoutes = new SubagentRouteService(() => Backend.Home, Backups, Secrets, Log);
        Backend.Subagents = SubagentRoutes;
        CodexFast = new CodexFastService(() => Backend.Home, Backups, Secrets, Log, SubagentRoutes, null,
            new CodexModelCatalogClient("dsh-account-manager/" + AppUpdateInfo.DisplayVersion), new CodexModelOwnership(Vault.Directory));
        Backend.Fast = CodexFast;
        Mapper = new AccountMapper(Secrets);
        Snapshot = new AccountSnapshotService(Backend, Mapper, Secrets, Subscriptions, Targets);
        Switch = new SwitchService(Backend, Mapper, Targets);
        Quota = new QuotaService();
        Subscription = new SubscriptionService();
        SubscriptionRefresher = new SubscriptionRefresher(Subscription, Log);
        QuotaSelector = new AccountQuotaSelector(Backend, Quota, Secrets, Log, SubscriptionRefresher, Subscriptions);
        ResetCredits = new ResetCreditService();
        Reset = new AccountResetService(Backend, ResetCredits, QuotaSelector, Secrets, Log);

        Actions = new AccountActions(Backend, Backups, Secrets, Log, Mapper, References) { FastInstaller = CodexFast.Installer };
        Export = new ExportService(Backend, Secrets, Log, Subscriptions);
        Import = new ImportService(Backend, Backups, Secrets, Log, Subscriptions, References, SubagentRoutes, CodexFast);
    }

    public AppSettings Settings { get; }

    public string LogDirectory { get; }

    public SecretRegistry Secrets { get; }

    public AppLog Log { get; }

    /// <summary>The resolved dsh home and profile currently in use.</summary>
    public DshHome Home { get; private set; }

    public AccountVault Vault { get; }

    public DshBackend Backend { get; }

    public CodexCliAuthStore CodexCli { get; }

    public OpenCodeCli OpenCodeCli { get; }

    public OpenCodeAccountStore OpenCodeAccounts { get; }

    public CodexApiConfig CodexApi { get; }

    /// <summary>Keeps OpenCode's, Codex's and pi's API providers equal to dsh's.</summary>
    public ApiShareService Share { get; }

    /// <summary>
    /// Writes dsh's API list into OpenCode and Codex and remembers what was written. Returns the notes worth showing
    /// (a missing program is not one) and whether anything changed.
    /// </summary>
    public async Task<ShareResult> ShareApisAsync(CancellationToken ct = default)
    {
        var previous = new SharedState(Settings.SharedOpenCodeApis.ToList(), Settings.SharedCodexApis.ToList(), Settings.SharedPiApis.ToList(),Settings.SharedOmpApis.ToList());
        var result = await Share.SyncAsync(previous, ct).ConfigureAwait(false);
        Settings.SharedOpenCodeApis = result.State.OpenCode.ToList();
        Settings.SharedCodexApis = result.State.Codex.ToList();
        Settings.SharedOmpApis = result.State.Omp?.ToList() ?? new();
        Settings.SharedPiApis = result.State.PiOrEmpty.ToList();

        // The dsh CLI's own profile gets the same providers as the desktop profile.
        var mirrored = Mirror.Sync(Settings.MirroredDshProviders.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.Ordinal));
        Settings.MirroredDshProviders = mirrored.State.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal);
        return mirrored.Notes.Count == 0 && !mirrored.Changed
            ? result
            : result with { Notes = result.Notes.Concat(mirrored.Notes).ToList(), Changed = result.Changed || mirrored.Changed };
    }

    /// <summary>The Codex desktop app, restarted on request after a Codex switch.</summary>
    public ICodexDesktopApp CodexDesktop { get; }

    /// <summary>Copies dsh's providers into the other client profiles (desktop / tauri / cli).</summary>
    public DshProfileMirror Mirror { get; }

    /// <summary>dsh, Codex and OpenCode as switch targets.</summary>
    public SwitchTargets Targets { get; }

    public AccountManager.Core.Pi.PiAuthStore Pi { get; }

    public DshRuntimeVerifier Verifier { get; }

    public ReferenceService References { get; }

    public SubagentRouteService SubagentRoutes { get; }

    public CodexFastService CodexFast { get; }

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

    private static DshHome ResolveHome(AppSettings settings) => DshHome.Resolve(settings.DshHome, settings.DshProfile);

    /// <summary>Re-resolves the dsh home / profile after the settings changed and points the backend at it.</summary>
    public void ApplyDshLocation()
    {
        Home = ResolveHome(Settings);
        Backend.SetHome(Home);
    }

    /// <summary>Points the OpenCode CLI at the path chosen in Settings (null = auto-detect).</summary>
    public void ApplyOpenCodeCliPath() => OpenCodeCli.SetCliPath(Settings.OpenCodeCliPath);

    /// <summary>The status line shown next to the read button.</summary>
    public string DshStatus
    {
        get
        {
            var mirrors = DshProfileMirror.Targets(Home);
            return "DSH：" + Home.Root + " · 档案 " + Home.Profile + (Home.ProfileExists ? string.Empty : "（未找到）")
                + (mirrors.Count == 0 ? string.Empty : "（供应商同步到 " + string.Join("、", mirrors) + "）");
        }
    }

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

    /// <summary>The vault ids of every account some other program than the selected target currently uses (auto-switch skips them).</summary>
    public async Task<IReadOnlySet<string>> GetIdsUsedByOtherTargetsAsync(CancellationToken ct = default)
        => (await Targets.GetUsedByOthersAsync(Settings.SwitchTarget, ct).ConfigureAwait(false)).Keys.ToHashSet(StringComparer.Ordinal);

    public Task<DeleteResult> DeleteAsync(AccountRow row, CancellationToken ct = default)
        => Actions.RemoveManagedAccountAsync(row.CredentialId, row.Provider, ct);

    /// <summary>Deletes an account; an API provider that dsh's settings still refer to is resolved with <paramref name="resolution"/> first.</summary>
    public Task<DeleteResult> DeleteAsync(AccountRow row, ReferenceResolution? resolution, CancellationToken ct = default)
        => Actions.RemoveManagedAccountAsync(row.CredentialId, row.Provider, resolution, ct);

    // ---- model references (health check, guard, repair, undo) ----

    public Task<ReferenceScan> ScanReferencesAsync(CancellationToken ct = default) => References.ScanAsync(ct);

    public Task<IReadOnlyList<ModelReference>> FindReferencesAsync(string providerId, IReadOnlyCollection<string>? models, CancellationToken ct = default)
        => Actions.FindReferencesAsync(providerId, models, ct);

    public Task<IReadOnlyList<ProviderChoice>> GetProviderChoicesAsync(string? excludeProviderId, CancellationToken ct = default)
        => References.GetProviderChoicesAsync(excludeProviderId, ct);

    /// <summary>The newest backup that contains each provider id (key = provider id), for "restore from backup".</summary>
    public async Task<Dictionary<string, string>> FindBackupsAsync(IEnumerable<string> providerIds, CancellationToken ct = default)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in providerIds.Distinct(StringComparer.Ordinal))
        {
            var backups = await References.FindBackupsContainingAsync(id, ct: ct).ConfigureAwait(false);
            if (backups.Count > 0) { found[id] = backups[0]; }
        }

        return found;
    }

    public Task RestoreProviderAsync(string backupPath, string providerId, CancellationToken ct = default)
        => References.RestoreProviderAsync(backupPath, providerId, ct);

    public Task<string> ApplyReferenceActionsAsync(IReadOnlyList<ReferenceAction> actions, CancellationToken ct = default)
        => References.ApplyAsync(actions, ct);

    private readonly OfficialModelList _modelList = new();

    public Task<ModelQueryResult> QueryModelsAsync(string url, string key, bool recommended, CancellationToken ct)
        => _modelList.QueryAsync(url, key, recommended, ct);

    public async Task<ModelQueryResult> QueryModelsAsync(AccountRow row, string url, string key, bool recommended, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(key)) { return await QueryModelsAsync(url, key, recommended, ct).ConfigureAwait(false); }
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

    public async Task<ApiSaveResult> SaveApiAsync(AccountRow row, string displayName, string baseUrl, IReadOnlyList<string> models, string? newKey, CancellationToken ct = default)
    {
        var save = await Actions.UpdateManagedApiProviderAsync(row.CredentialId, row.Provider, displayName, baseUrl, models, newKey, ct).ConfigureAwait(false);
        return await VerifyApiSaveAsync(save, OpenAiApiProtocol.PackageFor(OpenAiApiProtocol.UsesResponses(row.Definition?.Package))).ConfigureAwait(false);
    }

    public async Task<ApiSaveResult> SaveApiAsync(AccountRow row, string displayName, string baseUrl, IReadOnlyList<string> models, string? newKey, bool useResponses, CancellationToken ct = default)
        => await SaveApiAsync(row, displayName, baseUrl, models, newKey, useResponses, null, ct).ConfigureAwait(false);

    public async Task<ApiSaveResult> SaveApiAsync(AccountRow row, string displayName, string baseUrl, IReadOnlyList<string> models, string? newKey, bool useResponses, ReferenceResolution? resolution, CancellationToken ct = default)
        => await SaveApiAsync(row, displayName, baseUrl, models, newKey, useResponses, resolution, null, ct).ConfigureAwait(false);

    /// <param name="fast">The Fast twins of an official OpenAI provider: true writes them, false removes them, null leaves them.</param>
    public async Task<ApiSaveResult> SaveApiAsync(AccountRow row, string displayName, string baseUrl, IReadOnlyList<string> models, string? newKey, bool useResponses, ReferenceResolution? resolution, bool? fast, CancellationToken ct = default)
    {
        var save = await Actions.UpdateManagedApiProviderAsync(row.CredentialId, row.Provider, displayName, baseUrl, models, newKey, useResponses, resolution, fast, ct).ConfigureAwait(false);
        return await VerifyApiSaveAsync(save, OpenAiApiProtocol.PackageFor(useResponses)).ConfigureAwait(false);
    }

    private async Task<ApiSaveResult> VerifyApiSaveAsync(ApiSaveResult save, string expectedPackage)
    {
        if (!save.Updated || !save.Complete) { return save; }
        // After a completed write, a read timeout/cancel is not a failed save. Never redo a write.
        var runtime = await Backend.VerifyProviderAsync(save.ProviderID, expectedPackage).ConfigureAwait(false);
        save.RuntimeVerified = runtime.State == ProviderRuntimeState.Applied;
        save.Warning = runtime.Message;
        return save;
    }

    /// <summary>The OAuth client follows the platform's default proxy settings, like the quota queries do.</summary>
    public CodexOAuthService CreateOAuthService() => new(Secrets, useProxy: true);

    public Task<CodexAddPreview> PreviewCodexAuthorizationAsync(JsonObject account)
        => Actions.PreviewCodexAuthorizationAsync(account);

    public Task<AccountAddResult> SaveCodexAuthorizationAsync(CodexAddPreview preview, bool replaceExisting)
        => Actions.SaveCodexAuthorizationAsync(preview, replaceExisting);

    public async Task<AccountAddResult> CreateApiProviderAsync(string id, string name, string url, IReadOnlyList<string> models, string key, bool useResponses, bool fast)
    {
        var added = await Actions.CreateManagedApiProviderAsync(id, name, url, models, key, useResponses, fast).ConfigureAwait(false);
        if (!added.Saved || !added.Complete) { return added; }
        var runtime = await Backend.VerifyProviderAsync(id, OpenAiApiProtocol.PackageFor(useResponses)).ConfigureAwait(false);
        return new AccountAddResult
        {
            Saved = added.Saved, Complete = added.Complete, Kind = added.Kind,
            CredentialID = added.CredentialID, ProviderID = added.ProviderID, Label = added.Label,
            Backup = added.Backup, Warning = runtime.Message, FastNote = added.FastNote, RuntimeVerified = runtime.State == ProviderRuntimeState.Applied,
        };
    }

    public Task<ExportResult> ExportAsync(IReadOnlyList<string> credentialIds, string path, CancellationToken ct = default)
        => Export.ExportAsync(credentialIds, path, ct);

    public async Task<string> ImportToTargetAsync(SwitchTarget target, IReadOnlyList<string> accounts, IReadOnlyList<string> apis, CancellationToken ct = default)
    {
        if (Settings.SwitchTarget != target) throw new DshException("目标已改变，请重新预览");
        var notes = new List<string>();
        foreach (var api in apis.Distinct())
        {
            try {
                await Share.ImportSelectedAsync(target, [api], Settings.SharedOmpApis, ct);
                if (target == SwitchTarget.Omp && !Settings.SharedOmpApis.Contains("dsh-managed-"+api)) Settings.SharedOmpApis.Add("dsh-managed-"+api);
                notes.Add(api + (target == SwitchTarget.Dsh ? "：本地已存在" : "：API 已同步"));
            } catch(Exception ex) when (ex is not OperationCanceledException) { notes.Add(api + "：未同步，" + Secrets.Redact(ex.Message)); }
        }
        if (target == SwitchTarget.Omp && accounts.Count > 0) {
            try { var count = Targets.SyncOmpAccounts(accounts.Distinct().Select(id => Vault.FindById(id) ?? throw new DshException("账号已不存在")).ToList()); notes.Add($"已核对 {count} 个工作区登录"); }
            catch(Exception ex) { notes.Add("OMP 登录导入未确认：" + Secrets.Redact(ex.Message)); }
            return string.Join(Environment.NewLine,notes);
        }
        foreach (var id in accounts.Distinct())
        {
            try {
                var record = Vault.FindById(id) ?? throw new DshException("账号已不存在");
                if (target == SwitchTarget.Omp) { if(Targets.SyncOmpAccounts([record]) != 1) throw new DshException("凭据不完整"); }
                else if (target == SwitchTarget.OpenCode) await OpenCodeAccounts.ImportAsync(record, ct);
                else { if (Settings.SwitchTarget != target) throw new DshException("目标已改变"); await Switch.SwitchAsync(id, ct); }
                notes.Add(id + "：登录已同步");
            } catch(Exception ex) when(ex is not OperationCanceledException) { notes.Add(id + "：未同步，" + Secrets.Redact(ex.Message)); }
        }
        return string.Join(Environment.NewLine, notes);
    }

    private readonly AccountManager.Core.Pi.OmpStore? _omp;
    private readonly IOpenCodeConfigFile _targetConfig;
    public async Task<string> ReadTargetAsync(SwitchTarget target)
    {
        var logins = new List<string>(); IEnumerable<string> providers = [];
        void Login(JsonObject? grant,string? email=null) { if(grant != null) logins.Add((email ?? (string?)grant["email"] ?? VaultCredentialMapper.GrantEmail(grant)) + " · 工作区 " + ((string?)grant["orgId"] ?? (string?)grant["accountId"] ?? "未知")); }
        switch(target) {
            case SwitchTarget.Omp:
                if (_omp?.Available != true) throw new DshException("未找到 OMP 配置");
                foreach(var g in _omp.Logins()) Login(g); providers = _omp.Providers(); break;
            case SwitchTarget.OpenCode:
                foreach(var l in await OpenCodeAccounts.ListAsync(default)) Login(l.Grant,l.Email);
                var config=(await _targetConfig.ReadAsync()).Config;
                providers=new[]{"providers","provider"}.SelectMany(k=>(config[k] as JsonObject ?? new()).Select(p=>p.Key)).Distinct(); break;
            case SwitchTarget.Pi:
                Login(Pi.ReadCurrent()?.ToGrant()); var path=Path.Combine(Pi.AgentDir,"models.json");
                if(File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["providers"] is JsonObject defs) providers=defs.Select(p=>p.Key); break;
            case SwitchTarget.Codex:
                if(CodexCli.CheckUsable(false) is {} issue) throw new DshException(issue.Message);
                Login(CodexCli.ReadCurrent()?.ToGrant()); providers=CodexApi.Read().ProviderIds(); break;
            case SwitchTarget.Dsh:
                Login(Backend.ReadCurrentGrant()); providers=AccountMapper.GetProviderDefinitions(await Backend.GetConfigEntriesAsync()).Keys; break;
        }
        var ids=providers.Distinct().Order().ToList();
        return $"{target.Display()}：{logins.Count} 个 Codex 登录 · {ids.Count} 个 API 供应商" + Environment.NewLine + string.Join(Environment.NewLine,logins.Concat(ids.Select(id=>"API · " + id)));
    }

    public Task<ImportPreview> PreviewAsync(string path, CancellationToken ct = default)
        => Import.PreviewAsync(path, ct);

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
