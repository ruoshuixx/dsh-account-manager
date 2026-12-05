using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;

namespace AccountManager.App.Services;

public sealed partial class AppServices
{
    private readonly string? _hermesExecutable;

    private HermesApiSync HermesApis(string home) => new(Backups, home, _hermesExecutable);

    internal async Task<string> WriteHermesApiAsync(string id)
    {
        if (Settings.SwitchTarget != SwitchTarget.Hermes) throw new DshException("目标已改变，请重试");
        var home = Path.GetDirectoryName(HermesAuthPath)!;
        var api = (await Share.ReadDshAsync().ConfigureAwait(false)).FirstOrDefault(a => a.Id == id)
            ?? throw new DshException("所选 API 已不存在或缺少密钥");
        Secrets.RegisterValue(api.Key);
        var tracked = Settings.SharedHermesApis;
        var existingHome = tracked.Keys.FirstOrDefault(path => string.Equals(path, home,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        List<string> owned = existingHome is null ? [] : tracked[existingHome];
        var (_, changed) = HermesApis(home).Sync([api], []);
        if (!owned.Contains(id, StringComparer.Ordinal))
        {
            owned.Add(id);
            tracked[existingHome ?? home] = owned;
        }
        var name = HermesApiSync.ProviderName(id);
        Log.Info($"{(changed ? "已同步" : "已核对")} Hermes 供应商 {name}：{home} · {api.Models.Count} 个模型");
        return $"已写入 Hermes：{api.Name}（在 Hermes 中用 /model custom:{name}:{api.Models[0].Id} 选择）";
    }

    private string? RemoveHermesApi(string id)
    {
        List<string>? warnings = null;
        var tracked = Settings.SharedHermesApis;
        foreach (var (home, ids) in tracked.Where(p => p.Value.Contains(id, StringComparer.Ordinal)).ToArray())
        {
            try
            {
                var safeHome = Path.GetDirectoryName(new HermesAccountStore(Backups, home).AuthPath)!;
                var (_, changed) = HermesApis(safeHome).Sync([], [id]);
                ids.Remove(id);
                if (ids.Count == 0) tracked.Remove(home);
                if (changed) Log.Info($"已从 Hermes 移除供应商 {HermesApiSync.ProviderName(id)}：{home}");
            }
            catch (Exception ex) when (ex is DshException or IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
            {
                var warning = $"未能从 Hermes 移除 API（{home}）：{Secrets.Redact(ex.Message)}";
                Log.Warn(warning);
                (warnings ??= []).Add(warning);
            }
        }
        return warnings is null ? null : string.Join("\n", warnings);
    }
}
