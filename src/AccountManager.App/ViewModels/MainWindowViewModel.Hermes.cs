using System.Collections;
using System.Collections.ObjectModel;
using AccountManager.App.Services;
using AccountManager.Core.Accounts;
using AccountManager.Core.Hermes;

namespace AccountManager.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private HermesInlineDraft? _hermes;
    private HermesInlineDraft? _suspendedHermes;
    private readonly ObservableCollection<object> _hermesRows = [];
    private readonly HermesSectionRowViewModel _hermesOrderHeader = new("尝试顺序");
    private readonly HermesSectionRowViewModel _hermesProvidersHeader = new("可选供应商");
    private HermesProvidersGroupRowViewModel? _hermesProvidersGroup;
    internal SubscriptionPoolRowViewModel HermesPoolRow { get; }
    public string? PoolWriteTip => SwitchTargetHermes ? "备份后保存池、顺序、策略和备用；不发模型请求" : null;
    internal string HermesStrategy => _hermes?.Strategy ?? "fill_first";

    private void ApplyHermesRows()
    {
        var draft = _hermes;
        var poolKey = HermesInlineDraft.Codex;
        var catalog = new Dictionary<string, HermesRouteProvider>(StringComparer.Ordinal);
        if (draft is not null)
            foreach (var provider in draft.Providers)
            {
                var key = HermesInlineDraft.ProviderKey(provider.Provider, draft.Providers);
                if (catalog.TryGetValue(key, out var existing))
                    catalog[key] = existing with
                    {
                        Models = existing.Models.Concat(provider.Models).Distinct(HermesInlineDraft.ModelComparer).ToArray(),
                        UsedByModels = existing.UsedByModels.Concat(provider.UsedByModels).Distinct(StringComparer.Ordinal).ToArray(),
                    };
                else
                    catalog.Add(key, provider);
            }
        var codex = catalog.GetValueOrDefault(poolKey) ?? new(poolKey, "Codex 订阅池", []);
        var apis = new Dictionary<string, AccountRowViewModel>(StringComparer.Ordinal);
        foreach (var row in Accounts.OrderBy(r => r.PoolListIndex))
            if (row.IsApi)
            {
                row.IsApiWritten = draft?.Snapshot.Providers.Contains(row.Row.Provider) == true;
                var key = HermesApiSync.ProviderName(row.Row.Provider);
                apis.TryAdd(key, row);
            }

        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        if (draft is not null)
        {
            using var ordered = draft.Ordered.GetEnumerator();
            var rank = 0;
            foreach (var member in draft.Pool.Members)
            {
                if (member.LocalId is null) { rank++; continue; }
                if (!draft.Contains(member.LocalId)) continue;
                if (ordered.MoveNext()) ranks[ordered.Current] = ++rank;
            }
            if (draft.Pool.SingletonLocalId is { } singleton) ranks[singleton] = ++rank;
            foreach (var id in draft.AddedOrder) ranks[id] = ++rank;
        }

        foreach (var row in Accounts)
        {
            var id = row.Row.CredentialId;
            var rank = row.IsCodex ? ranks.GetValueOrDefault(id) : 0;
            var group = rank == 0 ? null : SortableHermesGroup(id);
            var index = group?.IndexOf(id) ?? -1;
            var canDrag = index >= 0 && group!.Count > 1;
            var tip = canDrag || rank == 0 ? null
                : HermesStrategy != "fill_first" ? "当前策略不按优先顺序选号。"
                : id == draft!.Pool.SingletonLocalId ? "Hermes 单例登录不能排序。"
                : draft.AddedOrder.Contains(id) ? "新加入的账号写入时排在最后。"
                : !draft.Pool.Order.CanReorder ? draft.Pool.Order.Hint : "没有其他本地账号可排序。";
            row.SetPool(this, rank, 0, default, row.IsCodex && id.Length > 0 && draft?.CanJoin(id) == true,
                rank > 0 && draft!.CanLeave(id), canDrag, index > 0, canDrag && index + 1 < group!.Count, tip);
        }

        var routes = draft?.Routes;
        var routeCount = routes?.Count ?? 0;
        var rows = new List<object>(Accounts.Count + catalog.Count + routeCount + 3);
        var existingRows = _hermesRows.OfType<HermesRouteRowViewModel>().ToDictionary(r => (object?)r.Slot ?? r.Key);
        var occupied = new Dictionary<string, List<(HermesInlineDraft.RouteSlot Slot, string Badge)>>(StringComparer.Ordinal);
        if (routeCount > 0)
        {
            rows.Add(_hermesOrderHeader);
            var keys = new string[routeCount];
            for (var i = 0; i < routeCount; i++)
            {
                var slot = routes![i];
                var key = HermesInlineDraft.ProviderKey(slot.Route.Provider, draft!.Providers);
                keys[i] = key;
                if (!occupied.TryGetValue(key, out var entries)) occupied.Add(key, entries = []);
                entries.Add((slot, HermesRouteRowViewModel.BadgeAt(i)));
            }
            for (var i = 0; i < routeCount; i++)
            {
                var slot = routes![i];
                var id = slot.Route.Provider;
                AddRow(keys[i], catalog.GetValueOrDefault(keys[i]) ?? new(id, id.Length == 0 ? "自动选择" : id, []), slot, i);
            }
        }

        rows.Add(_hermesProvidersHeader);
        HermesPoolRow.UpdateMemberCount(draft?.MemberCount ?? 0);
        AddRow(poolKey, codex);
        if (!HermesPoolRow.IsCollapsed)
            rows.AddRange(Accounts.Where(r => r.IsCodex).OrderBy(r => !r.InPool).ThenBy(r => r.PoolRank).ThenBy(r => r.PoolListIndex));
        foreach (var (key, api) in apis)
            AddRow(key, new("custom:" + key, api.Title, api.Row.ModelIds));

        HermesProvidersGroupRowViewModel? externalGroup = null;
        var externalCount = 0;
        var referencedCount = 0;
        foreach (var (key, provider) in catalog)
        {
            if (key == poolKey || apis.ContainsKey(key)) continue;
            if (externalGroup is null)
            {
                externalGroup = _hermesProvidersGroup ??= new(ApplyHermesRows);
                rows.Add(externalGroup);
            }
            externalCount++;
            if (provider.UsedByModels.Count > 0) referencedCount++;
            if (externalGroup.IsExpanded) AddRow(key, provider);
        }
        externalGroup?.Update(externalCount, referencedCount);

        SyncTableRows(_hermesRows, rows);

        void AddRow(string key, HermesRouteProvider provider, HermesInlineDraft.RouteSlot? slot = null, int index = -1)
        {
            var row = existingRows.GetValueOrDefault((object?)slot ?? key);
            if (row is null || row.Key != key) row = new(this, key, provider, slot);
            row.Update(provider, apis.GetValueOrDefault(key), index, routeCount, occupied.GetValueOrDefault(key) ?? [], draft?.PoolModel ?? "");
            rows.Add(row);
        }
    }

    internal bool CanEditHermes(HermesRouteRowViewModel row) => SwitchTargetHermes && !IsBusy && PoolAvailable && _hermesRows.Contains(row);

    internal void SetHermesStrategy(HermesRouteRowViewModel row, string strategy)
    {
        if (!row.ShowStrategy || !CanEditHermes(row) || strategy == _hermes!.Strategy) return;
        _hermes.Strategy = strategy;
        ApplyPoolRows();
    }

    internal void AddHermesRoute(HermesRouteRowViewModel row)
    {
        if (!CanEditHermes(row) || !row.CanAdd) return;
        _hermes!.AddRoute(row.Provider, row.SelectedModel, row.Key);
        ApplyPoolRows();
    }

    internal void HermesModelChanged(HermesRouteRowViewModel row)
    {
        if (row.IsPool) _hermes!.PoolModel = row.SelectedModel;
        if (row.IsActive) ApplyPoolRows();
    }

    internal void SetHermesPrimary(HermesRouteRowViewModel row)
    {
        if (!CanEditHermes(row) || !row.CanSetPrimary) return;
        _hermes!.MoveRoute(row.Slot!, 0);
        ApplyPoolRows();
    }

    internal void RemoveHermesRoute(HermesRouteRowViewModel row)
    {
        if (!CanEditHermes(row) || !row.CanRemove) return;
        if (row.IsPool) _hermes!.PoolModel = row.SelectedModel;
        _hermes!.Routes.Remove(row.Slot!);
        ApplyPoolRows();
    }

    internal void MoveHermesRoute(HermesRouteRowViewModel row, int delta)
    {
        if (!CanEditHermes(row) || !row.CanDrag) return;
        var draft = _hermes!;
        draft.MoveRoute(row.Slot!, draft.Routes.IndexOf(row.Slot!) + delta);
        ApplyPoolRows();
    }

    internal void MoveHermesRouteBefore(HermesRouteRowViewModel source, HermesRouteRowViewModel destination)
    {
        if (!CanEditHermes(source) || !source.CanDrag || !destination.CanDrag || !_hermesRows.Contains(destination)) return;
        var draft = _hermes!;
        var index = draft.Routes.IndexOf(destination.Slot!);
        draft.MoveRoute(source.Slot!, draft.Routes.IndexOf(source.Slot!) < index ? index - 1 : index);
        ApplyPoolRows();
    }

    private List<string>? SortableHermesGroup(string id) => _hermes is not { } draft ? null
        : draft.CanSortSaved && draft.Ordered.Contains(id) ? draft.Ordered
        : draft.CanSortAdded && draft.AddedOrder.Contains(id) ? draft.AddedOrder : null;

    internal bool CanMovePoolBefore(AccountRowViewModel source, AccountRowViewModel destination) => source.CanDragPoolRank && destination.CanDragPoolRank
        && Accounts.Contains(source) && Accounts.Contains(destination)
        && (!SwitchTargetHermes || ReferenceEquals(SortableHermesGroup(source.Row.CredentialId), SortableHermesGroup(destination.Row.CredentialId)));

    private void MoveHermesAccount(List<string> group, string source, int to)
    {
        if (to < 0 || to >= group.Count || !group.Remove(source)) return;
        group.Insert(to, source);
        ApplyPoolRows();
    }

    private async Task WriteHermesDraftAsync()
    {
        var draft = _hermes!;
        var apis = _hermesRows.OfType<HermesRouteRowViewModel>().Where(row => row.IsActive && row.Api is { IsApiWritten: false })
            .Select(row => row.Api!.Row.Provider).Distinct(StringComparer.Ordinal).ToArray();
        var write = draft.ToWrite(apis);
        var generation = ++_poolGeneration;
        IsBusy = true;
        try
        {
            string? error = null;
            try { await Task.Run(() => _services.WriteHermesPoolAsync(write, PersistSettings)); }
            catch (Exception ex) { error = _services.Secrets.Redact(ex.Message); }

            try
            {
                var actual = await _services.ReadPoolAsync(SwitchTarget.Hermes);
                if (generation != _poolGeneration || !SwitchTargetHermes) return;
                AcceptPoolRead(actual);
                if (!AppServices.SamePoolPath(actual.Path, write.Path)) error ??= "目标档案已改变。";
            }
            catch (Exception ex)
            {
                if (generation != _poolGeneration || !SwitchTargetHermes) return;
                _hermes = null;
                PoolReadError = "Hermes 回读失败：" + _services.Secrets.Redact(ex.Message);
                ApplyPoolRows();
                error = error is null ? PoolReadError : error + "\n" + PoolReadError;
            }

            if (error is null)
            {
                StatusText = "已写入 Hermes。";
                _services.Log.Info(StatusText);
            }
            else
            {
                StatusText = "Hermes 写入未全部确认：" + error;
                _services.Log.Warn(StatusText);
                await _dialogs.ShowWarningAsync("账号池写入未确认", StatusText);
            }
        }
        finally { IsBusy = false; }
    }
}
