using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccountManager.Core.Dsh;

namespace AccountManager.Core.Hermes;

public sealed class HermesModelCatalog(string dataDirectory, string? executable = null, bool discover = true)
{
    // The interactive `hermes model --refresh` wipes every provider's cache. Use the
    // launcher's own runtime and only the read-only, live part of its Codex picker.
    private const string Probe = """
        import json, os
        from pathlib import Path
        from hermes_constants import get_hermes_home
        from hermes_cli.auth_codex import resolve_codex_catalog_credentials
        from hermes_cli.auth import _codex_access_token_is_expiring
        from hermes_cli.codex_models import _fetch_models_from_api
        if get_hermes_home().resolve() != Path(os.environ['HERMES_HOME']).resolve():
            raise SystemExit(1)
        token, url = resolve_codex_catalog_credentials()
        ids = _fetch_models_from_api(token, base_url=url) if token and not _codex_access_token_is_expiring(token, 0) else []
        print('\nHERMES_CODEX_MODELS=' + json.dumps(ids))
        """;

    public async Task<(string[]? Models, string Source)> ReadAsync(string home)
    {
        var key = OperatingSystem.IsWindows() ? home.ToUpperInvariant() : home;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var saved = Path.Combine(dataDirectory, "hermes-models", hash + ".json");
        if (discover && HermesApiSync.FindCli(executable) is { } cli &&
            await QueryAsync(cli, home).ConfigureAwait(false) is { } live)
        {
            try
            {
                var content = JsonSerializer.Serialize(live);
                if (!File.Exists(saved) || File.ReadAllText(saved) != content) DshAtomicWrite.WriteText(saved, content);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (live, "Hermes 在线（本地缓存保存失败）");
            }
            return (live, "Hermes 在线");
        }
        if (ReadCache(Path.Combine(home, "provider_models_cache.json"), true) is { } cached)
            return (cached, "Hermes 缓存");
        if (ReadCache(saved, false) is { } previous) return (previous, "管理器上次成功列表");
        return (null, "内置列表");
    }

    private static string[]? ReadCache(string path, bool hermes)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var file = File.OpenRead(path);
            using var doc = JsonDocument.Parse(file);
            var models = doc.RootElement;
            if (hermes && (models.ValueKind != JsonValueKind.Object ||
                !models.TryGetProperty("openai-codex", out var row) || row.ValueKind != JsonValueKind.Object ||
                (row.TryGetProperty("fallback", out var fallback) && fallback.ValueKind == JsonValueKind.True) ||
                !row.TryGetProperty("models", out models))) return null;
            return Ids(models);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string[]? Ids(JsonElement models)
    {
        if (models.ValueKind != JsonValueKind.Array) return null;
        var ids = models.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String)
            .Select(m => m.GetString()!.Trim()).Where(id => id.Length > 0 && !id.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length > 0 ? ids : null;
    }

    private static async Task<string[]?> QueryAsync(string cli, string home)
    {
        const string marker = "HERMES_CODEX_MODELS=";
        var start = HermesApiSync.Command(cli, home, "--run-module", ["code"]);
        using var process = new Process { StartInfo = start };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            if (!process.Start()) return null;
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            // A single statement on stdin: no shell interpolation or profile data in the code.
            await process.StandardInput.WriteLineAsync($"exec({JsonSerializer.Serialize(Probe)}); raise SystemExit").ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), errors, output).ConfigureAwait(false);
            if (process.ExitCode != 0) return null;
            var text = await output.ConfigureAwait(false);
            var index = text.LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0) return null;
            using var doc = JsonDocument.Parse(text.AsMemory(index + marker.Length));
            return Ids(doc.RootElement);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException or JsonException)
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception stopped) when (stopped is InvalidOperationException or Win32Exception) { }
            return null;
        }
    }
}
