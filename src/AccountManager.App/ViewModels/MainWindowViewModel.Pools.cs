using System.Collections;
using System.Collections.ObjectModel;
using System.Globalization;
using AccountManager.App.Services;
using AccountManager.Core.Accounts;
using AccountManager.Core.Pi;
using CommunityToolkit.Mvvm.Input;

namespace AccountManager.App.ViewModels;

internal readonly record struct PoolRule(int? Reserve, int? Reclaim);

/// <summary>A credential-free draft. Row view models can be replaced without losing an edit.</summary>
internal sealed class PoolDraft
{
    internal static readonly string[] Policies = ["confirm", "auto", "fail-closed"];
    private readonly Dictionary<PoolId, OmpAccountPolicy> _policies = [];
    private List<PoolId> _original;
    private readonly List<PoolId> _order;
    private readonly List<PoolAddition> _added = [];
    private readonly HashSet<PoolId> _removed = [];
    private readonly Dictionary<PoolId, PoolRule> _edits = [];
    public PoolSnapshot Snapshot { get; private set; }
    public string DefaultText { get; set; }
    public int PolicyIndex { get; set; }
    public IReadOnlyList<PoolId> Order => _order;
    public int MemberCount => Snapshot.Count + _added.Count - _removed.Count;
    private int OriginalDefault => Snapshot.Rotation?.DefaultReservePct ?? 10;
    private string OriginalPolicy => Snapshot.Rotation?.ReservePolicy ?? "confirm";
    private int? DefaultReserve => ParsePercent(DefaultText, out var value) ? value : null;

    public void UpdateProviders(IReadOnlySet<string> providers) => Snapshot = Snapshot with { Providers = providers };

    public PoolDraft(PoolSnapshot snapshot, IEnumerable<PoolId> localOrder)
    {
        Snapshot = snapshot;
        if (snapshot.Rotation is { } rotation)
            foreach (var policy in rotation.Accounts) _policies.TryAdd(new(policy.Email, policy.OrgId), policy);
        _original = SavedOrder(localOrder);
        _order = [.. _original];
        DefaultText = OriginalDefault.ToString(CultureInfo.InvariantCulture);
        PolicyIndex = Array.IndexOf(Policies, OriginalPolicy);
    }

    private List<PoolId> SavedOrder(IEnumerable<PoolId> localIds) => localIds.Where(Snapshot.Members.Contains).Distinct()
        .OrderByDescending(id => _policies.GetValueOrDefault(id)?.Priority).ToList();

    // A vault import/deletion can rebuild the local rows while the user has a draft.
    // Do not stage a login import for a newly visible local account that's already present in OMP.
    public void ObserveLocalRows(IEnumerable<PoolId> localIds)
    {
        var saved = SavedOrder(localIds);
        if (saved.SequenceEqual(_original)) return;
        var orderedByUser = !_order.SequenceEqual(NaturalOrder);
        var visible = saved.ToHashSet();
        // An explicit rule change/removal still addresses the target identity even if
        // the corresponding vault record disappears before the user writes the draft.
        saved.AddRange(_original.Where(id => !visible.Contains(id) && (_edits.ContainsKey(id) || _removed.Contains(id))));
        _order.RemoveAll(id => Snapshot.Members.Contains(id) && !visible.Contains(id) && !_edits.ContainsKey(id));
        if (orderedByUser)
        {
            foreach (var id in saved)
                if (!_removed.Contains(id) && !_order.Contains(id)) _order.Add(id);
        }
        _original = saved;
        if (!orderedByUser)
        {
            _order.Clear();
            _order.AddRange(NaturalOrder);
        }
    }

    private IEnumerable<PoolId> NaturalOrder => _original.Where(id => !_removed.Contains(id)).Concat(_added.Select(a => a.Id));
    public int PendingCount => _added.Count + _removed.Count + _edits.Keys.Count(Snapshot.Members.Contains)
        + (_order.SequenceEqual(NaturalOrder) ? 0 : 1) + (DefaultReserve == OriginalDefault ? 0 : 1)
        + (PolicyIndex == Array.IndexOf(Policies, OriginalPolicy) ? 0 : 1);

    public bool Contains(PoolId id) => _order.Contains(id);
    public PoolRule Rule(PoolId id) => _edits.TryGetValue(id, out var rule) ? rule : OriginalRule(id);
    private PoolRule OriginalRule(PoolId id) => _policies.TryGetValue(id, out var p) ? new(p.ReservePct, p.ReclaimAbovePct) : default;

    public void Join(PoolId id, string credentialId)
    {
        if (Contains(id)) return;
        if (_removed.Remove(id))
        {
            // Undoing a removal restores the account's saved rule and position.
            var previous = _original.TakeWhile(x => x != id).LastOrDefault(x => _order.Contains(x));
            _order.Insert(_order.IndexOf(previous) + 1, id);
        }
        else
        {
            _order.Add(id);
            _added.Add(new(id, credentialId));
        }
    }

    public void Leave(PoolId id)
    {
        if (!_order.Remove(id)) return;
        _edits.Remove(id);
        if (_added.RemoveAll(a => a.Id == id) == 0) _removed.Add(id);
    }

    public void Move(PoolId id, int index)
    {
        if (index < 0 || index >= _order.Count || !_order.Remove(id)) return;
        _order.Insert(index, id);
    }

    public string SetRule(PoolId id, string reserve, string reclaim)
    {
        if (!Contains(id)) return "此账号不在 OMP 池中。";
        if (!ParsePercent(reserve, out var rv)) return "保留要在 0～100 之间。";
        if (!ParsePercent(reclaim, out var cv)) return "回切要在 0～100 之间。";
        var rule = new PoolRule(rv, cv);
        var error = ValidateRule(rule);
        if (error.Length != 0) return error;
        if (rule == OriginalRule(id)) _edits.Remove(id); else _edits[id] = rule;
        return "";
    }

    private static bool ParsePercent(string text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 100) return false;
        value = n;
        return true;
    }

    private string ValidateRule(PoolRule rule)
    {
        if (rule.Reserve is < 0 or > 100) return "保留要在 0～100 之间。";
        if (rule.Reclaim is not { } reclaim) return "";
        if ((rule.Reserve ?? DefaultReserve) is not { } effective) return "默认保留要在 0～100 之间。";
        return reclaim <= effective || reclaim > 100 ? $"回切要大于保留（{effective}%），且不超过 100。" : "";
    }

    public string ValidationError
    {
        get
        {
            if (DefaultReserve is null) return "默认保留要在 0～100 之间。";
            if (PolicyIndex < 0 || PolicyIndex >= Policies.Length) return "请选择保留区策略。";
            foreach (var id in _order)
                if (ValidateRule(Rule(id)) is { Length: > 0 } error) return $"{id.Email}：{error}";
            return "";
        }
    }

    public PoolWrite ToWrite()
    {
        var policies = new List<OmpAccountPolicy>(_order.Count + _removed.Count);
        for (var i = 0; i < _order.Count; i++)
        {
            var id = _order[i];
            var rule = Rule(id);
            policies.Add(new(id.Email, id.OrgId, MemberCount > 1 ? (_order.Count - i) * 100 : null, rule.Reserve, rule.Reclaim));
        }
        foreach (var id in _removed) policies.Add(new(id.Email, id.OrgId, null, null, null));
        return new(Snapshot.Target, Snapshot.Path, _added.ToArray(), _removed.ToArray(),
            new OmpRotation(policies, DefaultReserve!.Value, Policies[PolicyIndex]));
    }
}

public sealed partial class MainWindowViewModel
{
    private PoolDraft? _pool;
    private int _poolGeneration;
    private readonly ObservableCollection<object> _ompRows = [];
    private readonly SubscriptionPoolRowViewModel _ompPoolRow;
    public IEnumerable TableRows => SelectedSwitchTarget switch
    {
        SwitchTarget.Hermes => _hermesRows,
        SwitchTarget.Omp => _ompRows,
        _ => Accounts,
    };

    private bool IsTableAccountVisible(AccountRowViewModel row) => row.IsVisible
        && (!row.IsCodex || !(SwitchTargetOmp && _ompPoolRow.IsCollapsed || SwitchTargetHermes && HermesPoolRow.IsCollapsed));

    public string PoolReadError { get; private set; } = "";
    public bool PoolAvailable => (SwitchTargetHermes ? _hermes is not null : _pool?.Snapshot.Target == SelectedSwitchTarget) && PoolReadError.Length == 0;
    public int PoolMemberCount => _hermes?.MemberCount ?? _pool?.MemberCount ?? 0;
    public int PoolApiCount => (_hermes?.Snapshot ?? _pool?.Snapshot)?.Providers.Count ?? 0;
    public int PendingPoolCount { get; private set; }
    public bool HasPendingPoolChanges => PendingPoolCount != 0;
    public string PendingPoolText => HasPendingPoolChanges ? $"{PendingPoolCount} 项未写入" : "";
    public string PoolValidationError { get; private set; } = "";
    public bool CanWritePool => !IsBusy && PoolAvailable && HasPendingPoolChanges && PoolValidationError.Length == 0;

    public string DefaultReserveText
    {
        get => _pool?.DefaultText ?? "";
        set
        {
            if (EditableOmp && value != _pool!.DefaultText) { _pool.DefaultText = value ?? ""; ApplyPoolRows(); }
        }
    }
    public int ReservePolicyIndex
    {
        get => _pool?.PolicyIndex ?? -1;
        set
        {
            if (EditableOmp && value >= 0 && value < PoolDraft.Policies.Length && value != _pool!.PolicyIndex)
            { _pool.PolicyIndex = value; ApplyPoolRows(); }
        }
    }
    private bool EditableOmp => PoolAvailable && SwitchTargetOmp && !IsBusy;

    private PoolDraft CreatePoolDraft(PoolSnapshot snapshot) => new(snapshot, Accounts.OrderBy(r => r.PoolListIndex)
        .Select(r => PoolId.FromRow(snapshot.Target, r.Row)).OfType<PoolId>());

    internal async Task LoadPoolAsync()
    {
        if (!SwitchTargetHermes && !SwitchTargetOmp) return;
        var target = SelectedSwitchTarget;
        var generation = ++_poolGeneration;
        try
        {
            var snapshot = await _services.ReadPoolAsync(target);
            if (generation != _poolGeneration || target != SelectedSwitchTarget) return;
            if (target == SwitchTarget.Hermes)
            {
                var draft = _hermes ?? _suspendedHermes;
                _suspendedHermes = null;
                if (draft is not null)
                {
                    if (AppServices.SamePoolPath(draft.Snapshot.Path, snapshot.Path))
                    {
                        if (draft.PendingCount != 0)
                        {
                            draft.Refresh(snapshot);
                            _hermes = draft;
                            PoolReadError = "";
                            ApplyPoolRows();
                            return;
                        }
                        _hermes = draft;
                    }
                    else if (draft.PendingCount != 0)
                    {
                        StatusText = "Hermes 档案已改变，已丢弃原档案未写入的草稿。";
                        _services.Log.Info(StatusText);
                    }
                }
            }
            else if (HasPendingPoolChanges)
            {
                if (_pool is { } omp && AppServices.SamePoolPath(omp.Snapshot.Path, snapshot.Path))
                {
                    omp.UpdateProviders(snapshot.Providers);
                    ApplyPoolRows();
                }
                return;
            }
            AcceptPoolRead(snapshot);
        }
        catch (Exception ex)
        {
            if (generation != _poolGeneration || target != SelectedSwitchTarget || HasPendingPoolChanges) return;
            _pool = null;
            _hermes = null;
            PoolReadError = $"{target.Display()} 读取失败：" + _services.Secrets.Redact(ex.Message);
            SetOmpExtras(null);
            _services.Log.Warn(PoolReadError);
            ApplyPoolRows();
        }
    }

    internal void AcceptPoolRead(PoolSnapshot snapshot)
    {
        var previous = _hermes;
        _hermes = snapshot.Target == SwitchTarget.Hermes ? new(snapshot) : null;
        if (_hermes is { } hermes)
        {
            var poolRoute = hermes.Routes.FirstOrDefault(s =>
                HermesInlineDraft.ProviderKey(s.Route.Provider, hermes.Providers) == HermesInlineDraft.Codex);
            hermes.PoolModel = poolRoute?.Route.Model
                ?? (previous is not null && AppServices.SamePoolPath(previous.Snapshot.Path, snapshot.Path) ? previous.PoolModel : "");
        }
        _pool = snapshot.Target == SwitchTarget.Omp ? CreatePoolDraft(snapshot) : null;
        PoolReadError = "";
        SetOmpExtras(snapshot.Extras);
        var version = snapshot.Version is null ? "" : " " + snapshot.Version;
        _services.Log.Info($"读取 {snapshot.Target.Display()}{version}：{snapshot.Path} · {snapshot.Count} 个号、{snapshot.Providers.Count} 个 API");
        ApplyPoolRows();
    }

    internal void ResetPoolState()
    {
        ++_poolGeneration;
        _pool = null;
        _hermes = null;
        PoolReadError = "";
        SetOmpExtras(null);
        ApplyPoolRows();
    }

    internal void DiscardPoolChanges()
    {
        if (_pool is not null) _pool = CreatePoolDraft(_pool.Snapshot);
        if (_hermes is not null) _hermes = new(_hermes.Snapshot);
        ApplyPoolRows();
    }

    internal void RefreshPoolCommands()
    {
        OnPropertyChanged(nameof(CanWritePool));
        OnPropertyChanged(nameof(CanEditOmpExtras));
        WritePoolCommand.NotifyCanExecuteChanged();
    }

    internal void ApplyPoolRows()
    {
        if (!SwitchTargetOmp && _ompRows.Count > 0) _ompRows.Clear();
        if (SwitchTargetHermes)
        {
            for (var i = 0; i < Accounts.Count; i++)
                if (Accounts[i].PoolListIndex < 0) Accounts[i].PoolListIndex = i;
            ApplyHermesRows();
            UpdatePoolState();
            return;
        }
        if (_hermesRows.Count > 0) _hermesRows.Clear();
        var draft = _pool;
        if (draft is not null && Accounts.Any(row => row.PoolListIndex < 0))
            draft.ObserveLocalRows(Accounts.Select(r => PoolId.FromRow(SelectedSwitchTarget, r.Row)).OfType<PoolId>());
        var order = draft?.Order;
        var ranks = order?.Select((id, index) => (id, rank: index + 1)).ToDictionary(x => x.id, x => x.rank);
        for (var i = 0; i < Accounts.Count; i++)
        {
            var row = Accounts[i];
            if (row.PoolListIndex < 0) row.PoolListIndex = i;
            var id = PoolId.FromRow(SelectedSwitchTarget, row.Row);
            var rank = id is { } key && ranks is not null ? ranks.GetValueOrDefault(key) : 0;
            var rule = rank > 0 ? draft!.Rule(id!.Value) : default;
            row.IsApiWritten = row.IsApi && draft is not null && draft.Snapshot.Providers.Contains("dsh-managed-" + row.Row.Provider);
            row.SetPool(this, rank, order?.Count ?? 0, rule, id is not null && PoolAvailable, rank > 0);
        }
        (int Group, int Rank, int Local) SortKey(AccountRowViewModel row) => SwitchTargetOmp
            ? (row.IsApi ? 2 : row.ShowPoolRank ? 0 : 1, row.PoolRank, row.PoolListIndex)
            : (0, 0, row.PoolListIndex);
        for (var index = 1; index < Accounts.Count; index++)
        {
            if (SortKey(Accounts[index - 1]).CompareTo(SortKey(Accounts[index])) <= 0) continue;
            var sorted = Accounts.OrderBy(SortKey).ToList();
            for (var i = 0; i < sorted.Count; i++)
                if (!ReferenceEquals(Accounts[i], sorted[i])) Accounts.Move(Accounts.IndexOf(sorted[i]), i);
            break;
        }
        if (SwitchTargetOmp) ApplyOmpRows();
        UpdatePoolState();
    }

    private void ApplyOmpRows()
    {
        _ompPoolRow.UpdateMemberCount(_pool?.MemberCount ?? 0);
        var rows = new List<object>(Accounts.Count + 1) { _ompPoolRow };
        foreach (var row in Accounts)
            if (!_ompPoolRow.IsCollapsed || row.IsApi) rows.Add(row);
        SyncTableRows(_ompRows, rows);
    }

    private static void SyncTableRows(ObservableCollection<object> current, IReadOnlyList<object> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == current.Count)
            {
                current.Add(rows[i]);
                continue;
            }
            if (ReferenceEquals(current[i], rows[i])) continue;
            var old = current.IndexOf(rows[i]);
            if (old < 0) current.Insert(i, rows[i]);
            else current.Move(old, i);
        }
        while (current.Count > rows.Count) current.RemoveAt(current.Count - 1);
    }

    internal void UpdatePoolState()
    {
        PendingPoolCount = _hermes?.PendingCount ?? _pool?.PendingCount ?? 0;
        PoolValidationError = _hermes?.ValidationError ?? _pool?.ValidationError ?? "";
        OnPropertyChanged(nameof(PoolAvailable));
        OnPropertyChanged(nameof(PoolReadError));
        OnPropertyChanged(nameof(PoolMemberCount));
        OnPropertyChanged(nameof(PoolApiCount));
        OnPropertyChanged(nameof(DefaultReserveText));
        OnPropertyChanged(nameof(ReservePolicyIndex));
        OnPropertyChanged(nameof(PendingPoolCount));
        OnPropertyChanged(nameof(PendingPoolText));
        OnPropertyChanged(nameof(HasPendingPoolChanges));
        OnPropertyChanged(nameof(PoolValidationError));
        OnPropertyChanged(nameof(TargetAvailable));
        OnPropertyChanged(nameof(TargetStatusText));
        OnPropertyChanged(nameof(DisplayStatusText));
        OnPropertyChanged(nameof(HasStatusWarning));
        RefreshPoolCommands();
    }

    private PoolId? EditableId(AccountRowViewModel row) => !IsBusy && PoolAvailable && Accounts.Contains(row)
        ? PoolId.FromRow(SelectedSwitchTarget, row.Row) : null;

    internal void JoinPool(AccountRowViewModel row)
    {
        if (EditableId(row) is not { } id) return;
        if (_hermes is { } hermes) hermes.Join(row.Row.CredentialId);
        else _pool!.Join(id, row.Row.CredentialId);
        ApplyPoolRows();
    }

    internal void LeavePool(AccountRowViewModel row)
    {
        if (EditableId(row) is not { } id) return;
        if (_hermes is { } hermes) hermes.Leave(row.Row.CredentialId);
        else _pool!.Leave(id);
        ApplyPoolRows();
    }

    internal string SetPoolRule(AccountRowViewModel row, string reserve, string reclaim)
    {
        if (!EditableOmp || EditableId(row) is not { } id) return "账号或目标已改变，请重新打开规则。";
        var error = _pool!.SetRule(id, reserve, reclaim);
        if (error.Length == 0) ApplyPoolRows();
        return error;
    }

    internal void MovePoolBy(AccountRowViewModel row, int delta)
    {
        if (!row.CanDragPoolRank || EditableId(row) is not { } id) return;
        if (SwitchTargetHermes)
        {
            if (SortableHermesGroup(row.Row.CredentialId) is { } group)
                MoveHermesAccount(group, row.Row.CredentialId, group.IndexOf(row.Row.CredentialId) + delta);
            return;
        }
        _pool!.Move(id, row.PoolRank - 1 + delta);
        ApplyPoolRows();
    }

    public void MovePoolBefore(AccountRowViewModel source, AccountRowViewModel destination)
    {
        if (!CanMovePoolBefore(source, destination) || EditableId(source) is not { } id) return;
        if (SwitchTargetHermes)
        {
            if (SortableHermesGroup(source.Row.CredentialId) is { } group)
            {
                var from = group.IndexOf(source.Row.CredentialId);
                var to = group.IndexOf(destination.Row.CredentialId);
                MoveHermesAccount(group, source.Row.CredentialId, from < to ? to - 1 : to);
            }
            return;
        }
        _pool!.Move(id, destination.PoolRank - (source.PoolRank < destination.PoolRank ? 2 : 1));
        ApplyPoolRows();
    }

    [RelayCommand(CanExecute = nameof(CanWritePool))]
    private async Task WritePoolAsync()
    {
        if (!CanWritePool) return;
        if (SwitchTargetHermes) { await WriteHermesDraftAsync(); return; }
        var draft = _pool!;
        var write = draft.ToWrite();
        var generation = ++_poolGeneration;
        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _services.WritePool(write));
            var snapshot = await _services.ReadPoolAsync(write.Target);
            if (generation != _poolGeneration || write.Target != SelectedSwitchTarget) return;
            if (!AppServices.SamePoolPath(snapshot.Path, write.Path) || write.Removed.Any(snapshot.Members.Contains)
                || write.Added.Any(a => !snapshot.Members.Contains(a.Id)))
                throw new InvalidOperationException("账号池或目标目录回读不一致。");
            AcceptPoolRead(snapshot);
            StatusText = result;
            _services.Log.Info(StatusText);
        }
        catch (Exception ex)
        {
            if (generation != _poolGeneration || write.Target != SelectedSwitchTarget) return;
            StatusText = $"{write.Target.Display()} 写入未确认：" + _services.Secrets.Redact(ex.Message);
            _services.Log.Warn(StatusText);
            await _dialogs.ShowWarningAsync("账号池写入未确认", StatusText);
        }
        finally { IsBusy = false; }
    }
}
