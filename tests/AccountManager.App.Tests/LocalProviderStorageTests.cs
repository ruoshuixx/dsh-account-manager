using AccountManager.App.Services;
using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;
using AccountManager.Core.Actions;
using AccountManager.Core.Logging;
using AccountManager.Core.Security;
using Xunit;

namespace AccountManager.App.Tests;

public sealed class LocalProviderStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "local-api-" + Guid.NewGuid().ToString("N"));

    public LocalProviderStorageTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "dsh", "profiles", "tauri"));
    }

    private AppServices Create(AppSettings settings)
    {
        var secrets = new SecretRegistry();
        return new AppServices(settings, Path.Combine(_root, "app"), new AppLog(secrets, Path.Combine(_root, "logs")), Path.Combine(_root, "backups"));
    }

    [Fact]
    public async Task LegacyProvidersAndTheirKeysAreCopiedOnceWithoutTouchingTheClient()
    {
        var legacy = DshHome.Resolve(Path.Combine(_root, "dsh"));
        var source = new JsonObject
        {
            ["kept"] = new JsonObject
            {
                ["displayName"] = "Legacy API",
                ["api"] = "openai-responses",
                ["baseURL"] = "https://example.test/v1",
                ["apiKeyEnv"] = "KEPT_API_KEY",
                ["models"] = new JsonArray(new JsonObject { ["id"] = "test-model" }),
            },
            ["openai-codex"] = new JsonObject(),
        };
        ProfilePatchDocument.Update(legacy.PatchPath, doc => doc.SetProviders(source));
        CredentialsDocument.Update(legacy.CredentialsPath, doc =>
        {
            doc.SetRef("KEPT_API_KEY", "old-api-key");
            doc.SetRef("UNRELATED_TOKEN", "do-not-copy");
            doc.SetGrant(DshBackend.CodexGrantKey, new JsonObject
            {
                ["access"] = "old-access",
                ["refresh"] = "old-refresh",
                ["accountId"] = "legacy-workspace",
            });
            return true;
        });
        var expected = File.ReadAllBytes(legacy.PatchPath);
        var originalCredentials = File.ReadAllBytes(legacy.CredentialsPath);
        var settings = new AppSettings { DshHome = legacy.Root, CodexHome = Path.Combine(_root, "codex") };
        var services = Create(settings);
        var row = Assert.Single((await services.LoadSnapshotAsync()).Accounts);
        Assert.Equal("kept", row.Provider);
        Assert.Equal("old-api-key", Assert.Single(await services.Share.ReadDshAsync()).Key);
        Assert.Null(CredentialsDocument.Load(services.Backend.Home.CredentialsPath).GetRef("UNRELATED_TOKEN"));
        Assert.Empty(services.Vault.Load());

        var saved = await services.SaveApiAsync(row, "Edited", "https://example.test/v1", ["test-model"], "new-api-key", true, false);
        Assert.True(saved.Complete, saved.Warning);
        Assert.Equal(expected, File.ReadAllBytes(legacy.PatchPath));
        Assert.Equal(originalCredentials, File.ReadAllBytes(legacy.CredentialsPath));
        Assert.Equal("new-api-key", Assert.Single(await Create(settings).Share.ReadDshAsync()).Key);
    }

    [Fact]
    public async Task AddingAndDeletingProvidersWorksWithoutAnInstalledClient()
    {
        var services = Create(new AppSettings { CodexHome = Path.Combine(_root, "missing-codex") });
        var added = await services.CreateApiProviderAsync(AccountActions.NewApiProviderId(), "Official API", "https://api.openai.com/v1", ["gpt-6-astra"],
            "test-api-key", useResponses: true, fast: true);
        Assert.True(added.Complete, added.Warning);
        Assert.True(Assert.Single(Assert.Single(await services.Share.ReadDshAsync()).Models).Fast);
        var row = Assert.Single((await services.LoadSnapshotAsync()).Accounts);
        var deleted = await services.DeleteAsync(row);
        Assert.True(deleted.Removed, deleted.Warning);
        Assert.Empty((await services.LoadSnapshotAsync()).Accounts);
        await services.RestoreProviderAsync(deleted.Backup, row.Provider);
        Assert.Equal("test-api-key", Assert.Single(await services.Share.ReadDshAsync()).Key);
    }

    [Fact]
    public async Task AnInvalidLegacyProfileIsNotOverwrittenAndDoesNotPreventReadingLocalAccounts()
    {
        var legacy = DshHome.Resolve(Path.Combine(_root, "dsh"));
        File.WriteAllText(legacy.PatchPath, "not: a sequence\n");
        var services = Create(new AppSettings { DshHome = legacy.Root, CodexHome = Path.Combine(_root, "codex") });
        Assert.NotNull(services.MigrationWarning);
        Assert.Empty((await services.LoadSnapshotAsync()).Accounts);
        Assert.Equal("not: a sequence\n", File.ReadAllText(legacy.PatchPath));
    }

    [Fact]
    public void LegacyCliPathInOldSettingsFilesIsIgnored()
    {
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{\"CliPath\":\"/usr/bin/some-cli\",\"DshHome\":\"/x/y\"}");

        var settings = new SettingsStore(path).Load();

        Assert.Equal("/x/y", settings.DshHome);
        Assert.Null(settings.DshProfile);
    }

    [Fact]
    public void WebDavSyncUsesTheSharedFolderAndKnowsOnlyItsOwnLegacyFolder()
    {
        var services = Create(new AppSettings { WebDavUrl = "https://dav.example.test/dav/", WebDavUsername = "u" });

        Assert.Equal("/AccountManager/", AppServices.WebDavFolder);
        Assert.Equal("/DshAccountManager/", AppServices.LegacyWebDavFolder);
        Assert.Equal("/AccountManager/", services.BuildWebDavOptions().Folder);
        Assert.Equal("/DshAccountManager/", services.BuildWebDavOptions(AppServices.LegacyWebDavFolder).Folder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }
}
