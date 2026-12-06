using AccountManager.App.Services;
using AccountManager.Core.Hermes;

namespace AccountManager.App.ViewModels;

internal sealed class HermesInlineDraft(PoolSnapshot snapshot)
{
    internal const string Codex = "openai-codex";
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
    public bool HasPrimary { get; private set; } = snapshot.Hermes!.Config.Primary.Model.Length != 0;
    public List<RouteSlot> Routes { get; } = (snapshot.Hermes!.Config.Primary.Model.Length == 0
        ? snapshot.Hermes.Config.Fallbacks : snapshot.Hermes.Config.Fallbacks.Prepend(snapshot.Hermes.Config.Primary)).Select(r => new RouteSlot(r)).ToList();
    private string OriginalStrategy => Config.Strategies.GetValueOrDefault(Codex) ?? "fill_first";
    public string Strategy { get; set; } = snapshot.Hermes!.Config.Strategies.GetValueOrDefault(Codex) ?? "fill_first";
    public HermesRoute Primary => HasPrimary ? Routes[0].Route : Config.Primary;
    private IEnumerable<HermesRoute> Fallbacks => Routes.Skip(HasPrimary ? 1 : 0).Select(s => s.Route);
    private bool RoutesChanged => Primary != Config.Primary || !Fallbacks.SequenceEqual(Config.Fallbacks);
    private bool SavedOrderChanged => !Ordered.SequenceEqual(_saved.Where(id => !_removed.Contains(id)));
    private bool OrderChanged => SavedOrderChanged || !AddedOrder.SequenceEqual(_added);
    public int MemberCount => Snapshot.Count + _added.Count - _removed.Count;
    public int PendingCount => _added.Count + _removed.Count + (OrderChanged ? 1 : 0)
        + (Strategy == OriginalStrategy ? 0 : 1) + (RoutesChanged ? 1 : 0);
    public string ValidationError => RoutesChanged && !HasPrimary ? "请先设定主力供应商。"
        : Routes.Any(s => string.IsNullOrWhiteSpace(s.Route.Model)) ? "请选择或输入模型。"
        : "";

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

    public void AddRoute(string provider, string model, Func<string, string> key)
    {
        var original = Config.Fallbacks.FirstOrDefault(r => key(r.Provider) == key(provider))
            ?? (key(Config.Primary.Provider) == key(provider) && Config.Primary.Model.Length > 0 ? Config.Primary : null);
        var slot = new RouteSlot(original ?? new(provider, model));
        if (HasPrimary) Routes.Add(slot);
        else
        {
            Routes.Insert(0, slot);
            HasPrimary = true;
        }
    }

    public void MoveRoute(RouteSlot slot, int to, bool setPrimary = false)
    {
        if (to < 0 || to >= Routes.Count || !Routes.Remove(slot)) return;
        Routes.Insert(to, slot);
        if (setPrimary) HasPrimary = true;
    }

    public HermesPoolWrite ToWrite(IReadOnlyList<string> apiIds) => new(Snapshot.Path, Config, Primary,
        Fallbacks.ToArray(), RoutesChanged, Strategy == OriginalStrategy ? null : Strategy, apiIds,
        AddedOrder.ToArray(), Pool.Members.Where(m => m.LocalId is { } id && _removed.Contains(id)).Select(m => m.Id).ToArray(),
        SavedOrderChanged ? Ordered.ToArray() : null);
}
