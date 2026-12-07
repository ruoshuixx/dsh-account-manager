using AccountManager.App.Services;
using AccountManager.Core.Hermes;

namespace AccountManager.App.ViewModels;

internal sealed class HermesInlineDraft(PoolSnapshot snapshot)
{
    internal const string Codex = "openai-codex";
    internal static readonly StringComparer ModelComparer = StringComparer.OrdinalIgnoreCase;
    internal static readonly (string Id, string Name, string Hint)[] Strategies =
    [
        ("fill_first", "按优先顺序", "优先用排在前面的可用账号"),
        ("round_robin", "轮流使用", "每次选号换下一个可用账号"),
        ("least_used", "最少使用", "选被选中次数最少的账号"),
        ("random", "随机", "随机选一个可用账号"),
    ];

    internal sealed class RouteSlot(HermesRoute route)
    {
        public HermesRoute Route { get; set; } = route;
        public string OriginalModel { get; } = route.Model;
    }

    public PoolSnapshot Snapshot { get; set; } = snapshot;
    public HermesRoutingConfig Config => Snapshot.Hermes!.Config;
    public HermesCodexPool Pool => Snapshot.Hermes!.Pool;
    private readonly List<string> _saved = snapshot.Hermes!.Pool.Members.Select(m => m.LocalId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
    private readonly List<string> _added = [];
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    public List<string> Ordered { get; } = snapshot.Hermes!.Pool.Members.Select(m => m.LocalId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
    public List<string> AddedOrder { get; } = [];
    public IReadOnlyList<HermesRouteProvider> Providers { get; private set; } = snapshot.Hermes!.Config.Providers;
    public List<RouteSlot> Routes { get; } = CreateRoutes(snapshot.Hermes!.Config);
    public string PoolModel { get; set; } = "";
    private string OriginalStrategy => Config.Strategies.GetValueOrDefault(Codex) ?? "fill_first";
    public string Strategy { get; set; } = snapshot.Hermes!.Config.Strategies.GetValueOrDefault(Codex) ?? "fill_first";
    public HermesRoute Primary => Routes.Count > 0 ? Routes[0].Route : Config.Primary;
    private IEnumerable<HermesRoute> Fallbacks => Routes.Skip(1).Select(s => s.Route);
    private bool RoutesChanged => Primary != Config.Primary || !Fallbacks.SequenceEqual(Config.Fallbacks);
    private bool SavedOrderChanged => !Ordered.SequenceEqual(_saved.Where(id => !_removed.Contains(id)));
    private bool OrderChanged => SavedOrderChanged || !AddedOrder.SequenceEqual(_added);
    public int MemberCount => Snapshot.Count + _added.Count - _removed.Count;
    public int PendingCount => _added.Count + _removed.Count + (OrderChanged ? 1 : 0)
        + (Strategy == OriginalStrategy ? 0 : 1) + (RoutesChanged ? 1 : 0);
    public string ValidationError => Routes.Any(s => string.IsNullOrWhiteSpace(s.Route.Model)) ? "请选择或输入模型。" : "";

    public bool CanJoin(string id) => _removed.Contains(id) || Pool.CanJoin;
    public bool CanLeave(string id) => _added.Contains(id) || Pool.Members.Any(m => m.LocalId == id && m.CanRemove);
    public bool Contains(string id) => Ordered.Contains(id) || AddedOrder.Contains(id) || id == Pool.SingletonLocalId;
    public bool CanSortSaved => Strategy == "fill_first" && Pool.Order.CanReorder;
    public bool CanSortAdded => Strategy == "fill_first" && AddedOrder.Count > 1;

    public void Join(string id)
    {
        if (Contains(id) || !CanJoin(id)) return;
        if (_removed.Remove(id))
        {
            var previous = _saved.TakeWhile(x => x != id).LastOrDefault(Ordered.Contains);
            Ordered.Insert(previous is null ? 0 : Ordered.IndexOf(previous) + 1, id);
        }
        else
        {
            _added.Add(id);
            AddedOrder.Add(id);
        }
    }

    public void Leave(string id)
    {
        if (!CanLeave(id)) return;
        if (Ordered.Remove(id)) _removed.Add(id);
        else if (AddedOrder.Remove(id)) _added.Remove(id);
    }

    internal static string ProviderKey(string provider, IReadOnlyList<HermesRouteProvider> catalog)
    {
        var key = Unqualified(provider);
        if (key.StartsWith("dsh-", StringComparison.Ordinal)) return key;
        var entry = catalog.FirstOrDefault(p => p.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase))
            ?? catalog.FirstOrDefault(p => Unqualified(p.Provider) == key);
        return entry is null ? key : Unqualified(entry.PoolId);
    }

    private static string Unqualified(string provider) => (provider.StartsWith("custom:", StringComparison.OrdinalIgnoreCase)
        ? provider[7..] : provider).ToLowerInvariant();

    private static List<RouteSlot> CreateRoutes(HermesRoutingConfig config)
    {
        var routes = new List<RouteSlot>();
        var used = new HashSet<(string Provider, string Model)>();
        foreach (var route in config.Fallbacks.Prepend(config.Primary))
        {
            if (route.Model.Length == 0) continue;
            var key = ProviderKey(route.Provider, config.Providers);
            if (used.Add((key, key == Codex ? "" : route.Model.ToUpperInvariant())))
                routes.Add(new(route));
        }
        return routes;
    }

    internal void Refresh(PoolSnapshot current)
    {
        var config = current.Hermes!.Config;
        Providers = config.Providers;
        // Provider-only changes can advance the revision. Keep the stale-write guard
        // if the routing settings themselves changed while the draft was open.
        var original = Config;
        var sameSettings = original.Primary == config.Primary && original.Fallbacks.SequenceEqual(config.Fallbacks)
            && original.Strategies.Count == config.Strategies.Count
            && original.Strategies.All(s => config.Strategies.GetValueOrDefault(s.Key) == s.Value);
        Snapshot = Snapshot with
        {
            Providers = current.Providers,
            Hermes = sameSettings ? Snapshot.Hermes! with { Config = config } : Snapshot.Hermes,
        };
    }

    public void AddRoute(string provider, string model, string key)
    {
        var original = Config.Fallbacks.FirstOrDefault(r => Matches(r) && Routes.All(s => s.Route.SourceIndex != r.SourceIndex))
            ?? (Matches(Config.Primary) ? Config.Primary : null);
        Routes.Add(new(original is null ? new(provider, model) : original with { Model = model }));
        if (key == Codex) PoolModel = model;

        bool Matches(HermesRoute route) => route.Model.Length > 0 && ProviderKey(route.Provider, Providers) == key
            && (key == Codex || ModelComparer.Equals(route.Model, model));
    }

    public void MoveRoute(RouteSlot slot, int to)
    {
        if (to < 0 || to >= Routes.Count || !Routes.Remove(slot)) return;
        Routes.Insert(to, slot);
    }

    public HermesPoolWrite ToWrite(IReadOnlyList<string> apiIds) => new(Snapshot.Path, Config, Primary,
        Fallbacks.ToArray(), RoutesChanged, Strategy == OriginalStrategy ? null : Strategy, apiIds,
        AddedOrder.ToArray(), Pool.Members.Where(m => m.LocalId is { } id && _removed.Contains(id)).Select(m => m.Id).ToArray(),
        SavedOrderChanged ? Ordered.ToArray() : null);
}
