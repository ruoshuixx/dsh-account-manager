using AccountManager.Core.Accounts;
using AccountManager.Core.Dsh;
using AccountManager.Core.Hermes;

namespace AccountManager.App.Services;

internal sealed record HermesPoolSnapshot(HermesCodexPool Pool, HermesRoutingConfig Config);
internal sealed record HermesPoolWrite(string Path, HermesRoutingConfig Original, HermesRoute Primary,
    IReadOnlyList<HermesRoute> Fallbacks, bool RoutesChanged, string? Strategy, IReadOnlyList<string> Apis,
    IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string>? LocalOrder);

public sealed partial class AppServices
{
    internal async Task WriteHermesPoolAsync(HermesPoolWrite write, Action persistTracking)
    {
        var step = "核对目标档案";
        try
        {
            var auth = ResolveHermesStore();
            if (Settings.SwitchTarget != SwitchTarget.Hermes || !SamePoolPath(auth.AuthPath, write.Path))
                throw new DshException("Hermes 目标或档案已改变，请重新读取后再写入。");
            var config = new HermesRoutingStore(Backups, Path.GetDirectoryName(auth.AuthPath)!);
            var revision = write.Original;
            var changesSettings = write.RoutesChanged || write.Strategy is not null;
            if (write.Apis.Count > 0)
            {
                step = "写入 API";
                foreach (var id in write.Apis)
                {
                    await WriteHermesApiAsync(id).ConfigureAwait(false);
                    persistTracking();
                }
                if (changesSettings)
                {
                    step = "核对 API 写入后的路由配置";
                    revision = config.ReadAfterProviderSync(revision);
                }
            }
            if (write.Added.Count > 0)
            {
                step = "加入订阅账号";
                var result = ImportHermes(write.Path, null, write.Added);
                if (result.Added + result.Existing != write.Added.Count || result.Existing > 0 &&
                    !auth.ReadCodexPool(Vault.Load()).Members.Select(m => m.LocalId).OfType<string>()
                        .ToHashSet(StringComparer.Ordinal).IsSupersetOf(write.Added))
                    throw new DshException($"新增 {result.Added}，已存在 {result.Existing}，主目录已存在 {result.InRoot}，无效 {result.Invalid}，冲突 {result.Conflicts}。");
            }
            step = "移出订阅账号";
            foreach (var id in write.Removed) auth.RemoveCodexMember(id);
            if (write.LocalOrder is not null || write.Added.Count > 0)
            {
                step = "保存订阅池顺序";
                var pool = auth.ReadCodexPool(Vault.Load());
                var added = write.Added.ToHashSet(StringComparer.Ordinal);
                var localOrder = write.LocalOrder ?? pool.Members.Select(m => m.LocalId).OfType<string>()
                    .Where(id => !added.Contains(id)).ToArray();
                var ids = pool.MapOrder(localOrder.Concat(write.Added).ToArray(), added);
                if (!pool.Order.Members.Select(m => m.Id).SequenceEqual(ids, StringComparer.Ordinal))
                    auth.WriteCredentialOrder(pool.Order, ids);
            }
            if (changesSettings)
            {
                step = "保存主力、备用与选号策略";
                config.WriteSettings(revision, write.Primary, write.Fallbacks, write.Strategy is { } strategy
                    ? new Dictionary<string, string> { ["openai-codex"] = strategy } : null);
            }
        }
        catch (Exception ex)
        {
            throw new DshException($"{step}未确认：{Secrets.Redact(ex.Message)}");
        }
    }

    internal HermesRoutingConfig ReadHermesAfterProviderSync(string path, HermesRoutingConfig original) =>
        new HermesRoutingStore(Backups, Path.GetDirectoryName(path)!).ReadAfterProviderSync(original);
}
