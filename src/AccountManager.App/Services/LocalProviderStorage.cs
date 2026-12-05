using System.Text.Json.Nodes;
using AccountManager.Core.Dsh;

namespace AccountManager.App.Services;

/// <summary>Keep using the existing file format, in a directory owned by the manager.</summary>
internal static class LocalProviderStorage
{
    internal static DshHome Resolve(string dataDirectory) => DshHome.Resolve(Path.Combine(dataDirectory, "providers"), "local");

    /// <summary>Copy only API definitions and their keys from the old profile, never its login or settings.</summary>
    internal static void Migrate(DshHome local, AppSettings settings)
    {
        if (Directory.Exists(local.Root)) { return; }
        var legacy = DshHome.Resolve(settings.DshHome, settings.DshProfile);
        var providers = ProfilePatchDocument.Load(legacy.PatchPath).GetProviders();
        var definitions = new JsonObject();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        CredentialsDocument? source = null;
        if (providers is not null)
        {
            foreach (var (id, node) in providers)
            {
                if (node is not JsonObject provider || !ProviderViewMapper.IsManaged(id, provider)) { continue; }
                definitions[id] = provider.DeepClone();
                if (ProviderViewMapper.ReadString(provider, "apiKeyEnv") is not { Length: > 0 } reference) { continue; }
                source ??= CredentialsDocument.Load(legacy.CredentialsPath);
                if (source.GetRef(reference) is { Length: > 0 } key) { keys.TryAdd(reference, key); }
            }
        }

        // Publish the directory only once both files are ready. Its presence also marks a completed migration.
        var staging = DshHome.Resolve(local.Root + "." + Guid.NewGuid().ToString("N"), local.Profile);
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(staging.Root); }
        else { Directory.CreateDirectory(staging.Root, DshAtomicWrite.PrivateDirectoryMode); }
        try
        {
            if (definitions.Count > 0) { ProfilePatchDocument.Update(staging.PatchPath, doc => doc.SetProviders(definitions)); }
            if (keys.Count > 0)
            {
                CredentialsDocument.Update(staging.CredentialsPath, doc =>
                {
                    foreach (var (reference, key) in keys) { doc.SetRef(reference, key); }
                    return true;
                });
            }
            try { Directory.Move(staging.Root, local.Root); }
            catch (IOException) when (Directory.Exists(local.Root)) { /* Another instance completed migration. */ }
        }
        finally
        {
            if (Directory.Exists(staging.Root)) { Directory.Delete(staging.Root, recursive: true); }
        }
    }
}
