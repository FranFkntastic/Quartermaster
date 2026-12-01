using RQ.Domain;
using RQ.Persistence;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

/// <summary>What one market slot plans; slots with equal plans collapse into one assignment.</summary>
internal sealed record ListingSlotPlan(uint ItemId, string ItemName, ItemQualityPolicy Quality, int Units, int Price, bool Enabled)
{
    public static ListingSlotPlan Of(ListingPlanAssignment a) => new(a.ItemId, a.ItemName, a.Quality, a.QuantityPerListing, a.UnitPrice, a.Enabled);
    public static ListingSlotPlan Of(ListingRow listing) => new(listing.ItemId, listing.ItemName, ListingRetainerProjection.Quality(listing), listing.Quantity,
        listing.UnitPrice.IsKnown ? (int)Math.Clamp(listing.UnitPrice.Value, 0, ListingPlanInput.MaxUnitPrice) : 0, true);
    public (uint, ItemQualityPolicy, int, int, bool) Shape => (ItemId, Quality, Units, Price, Enabled);
}

/// <summary>
/// Window-lifetime editing intent for the active Listing Plan. Only Save and the plan commands (create, rename,
/// duplicate, delete) write canonical state.
/// </summary>
internal sealed class ListingPlanDraftSession(
    StateRepository state,
    Func<BrowserProjection, uint, int> resolveMaxStack,
    Func<uint, bool> canBeHq,
    WorkbenchState? workbench = null)
{
    private const string NewPlanName = "New plan";
    private readonly WorkbenchState selection = workbench ?? new();
    private (int Version, long Runtime) issueKey = (-1, -1);
    private IReadOnlyList<ListingPlanValidationIssue> issues = [];
    public ListingPlanDraft? Draft { get; private set; }
    /// <summary>The logged-in character the draft was loaded for; a shared plan's <see cref="ListingPlanDraft.Owner"/> may be another.</summary>
    private OwnerScope? draftCharacter;
    public int Version { get; private set; }
    public int ChangeCount { get; private set; }
    public bool IsDirty => ChangeCount > 0;
    public int ConflictCount { get; private set; }
    public bool MergedElsewhere { get; private set; }
    public string? Error { get; private set; }
    internal Action? BeforeSaveMutate { get; set; }

    /// <summary>The Market tab's chosen plan (<see cref="WorkbenchState.SelectedListingPlanId"/>); null means the default.</summary>
    public Guid? SelectedPlanId => selection.SelectedListingPlanId;

    /// <summary>The plan the draft edits: the selected one, else the owner's default (null when the owner has none).</summary>
    private ListingPlan? ActivePlan(QuartermasterState document, OwnerScope owner) =>
        ListingPlanCatalog.SelectedOrDefault(document, owner, SelectedPlanId);

    public void Ensure(QuartermasterRuntimeSnapshot runtime) => Ensure(runtime.Owner, runtime.State, runtime.Browser);

    private void Ensure(OwnerScope owner, QuartermasterState document, BrowserProjection browser)
    {
        if (!owner.HasStableIdentity) return;
        if (Draft is null || draftCharacter is null || !draftCharacter.Matches(owner))
        {
            Reset(document, owner, browser);
            return;
        }
        var plan = ActivePlan(document, owner);
        if (!IsDirty)
        {
            if (plan is null ? !Draft.IsNew : plan.Id != Draft.PlanId || plan.Revision != Draft.SourceRevision)
                Reset(document, owner, browser);
            return;
        }
        if (!Draft.IsNew || plan is null) return;
        // A plan appeared (for example the reserve IPC created "Default") while an unsaved first plan had edits: the
        // edits join that plan rather than colliding with it.
        var local = Draft.Assignments.Select(ListingPlanCatalog.Copy).ToArray();
        var localReserves = Draft.Reserves.Select(ListingPlanCatalog.Copy).ToArray();
        var localSources = Draft.ScopeCharacters.Select(source => source with { }).ToArray();
        var localDefault = PriceTerraceSpec.CopyOf(Draft.DefaultTerrace);
        var localTerraces = ListingPlanCatalog.CopyItemTerraces(Draft.ItemTerraces);
        Draft = ListingPlanCatalog.Draft(document, owner, plan.Id, browser);
        Draft.Assignments.AddRange(local);
        if (localDefault is not null) Draft.DefaultTerrace = localDefault;
        foreach (var terrace in localTerraces)
        {
            Draft.ItemTerraces.RemoveAll(t => t.ItemId == terrace.ItemId && t.Quality == terrace.Quality);
            Draft.ItemTerraces.Add(terrace);
        }
        Draft.Reserves.AddRange(localReserves);
        foreach (var source in localSources)
            if (!Draft.ScopeCharacters.Any(known => ListingPlanCatalog.SameCharacter(known, source)))
                Draft.ScopeCharacters.Add(source);
        MergedElsewhere = true;
        Changed();
    }

    private void Reset(QuartermasterState document, OwnerScope owner, BrowserProjection browser)
    {
        Draft = ListingPlanCatalog.Draft(document, owner, ActivePlan(document, owner)?.Id, browser);
        draftCharacter = owner with { };
        ConflictCount = 0;
        MergedElsewhere = false;
        Error = null;
        Changed();
    }

    private HashSet<Guid> ChangedIds()
    {
        if (Draft is null) return [];
        var baseline = Draft.BaselineAssignments.ToDictionary(a => a.Id);
        var current = Draft.Assignments.ToDictionary(a => a.Id);
        var baselineReserves = Draft.BaselineReserves.ToDictionary(r => r.Id);
        var currentReserves = Draft.Reserves.ToDictionary(r => r.Id);
        var changed = baseline.Keys.Union(current.Keys).Where(id =>
            !baseline.TryGetValue(id, out var before) || !current.TryGetValue(id, out var after) ||
            !ListingPlanCatalog.AssignmentEquals(before, after))
            .Concat(baselineReserves.Keys.Union(currentReserves.Keys).Where(id =>
                !baselineReserves.TryGetValue(id, out var before) || !currentReserves.TryGetValue(id, out var after) ||
                !ListingPlanCatalog.ReserveEquals(before, after)))
            .ToHashSet();
        // The plan's scope is one plan-level value: a change to it is one pending change, keyed by the plan.
        if (!SameSources(Draft.ScopeCharacters, Draft.BaselineScopeCharacters)) changed.Add(Draft.PlanId);
        // Terracing is authoring policy: the default is one pending change, each item's override another.
        if (!PriceTerraceSpec.Same(Draft.DefaultTerrace, Draft.BaselineDefaultTerrace)) changed.Add(DefaultTerraceKey);
        foreach (var key in Draft.ItemTerraces.Concat(Draft.BaselineItemTerraces).Select(t => (t.ItemId, t.Quality)).Distinct())
        {
            var now = ListingPlanCatalog.FindTerrace(Draft.ItemTerraces, key.ItemId, key.Quality);
            var before = ListingPlanCatalog.FindTerrace(Draft.BaselineItemTerraces, key.ItemId, key.Quality);
            if (now is null || before is null ? now is not null || before is not null : !ListingItemTerraceOverride.Same(now, before))
                changed.Add(ItemTerraceKey(key.ItemId, key.Quality));
        }
        return changed;
    }

    private static readonly Guid DefaultTerraceKey = new("7e77ace0-0000-4000-8000-00000000d0f1");
    private static Guid ItemTerraceKey(uint itemId, ItemQualityPolicy quality) =>
        new((int)itemId, (short)quality, 0x7e77, 0x7e, 0x77, 0x61, 0x63, 0x65, 0, 0, 1);

    private static bool SameSources(IReadOnlyList<OwnerScope> left, IReadOnlyList<OwnerScope> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First == pair.Second);

    private void Changed()
    {
        Version++;
        ChangeCount = ChangedIds().Count;
    }

    public IReadOnlySet<ulong> DirtyRetainerIds()
    {
        var ids = ChangedIds();
        return Draft is null ? new HashSet<ulong>() : Draft.Assignments.Concat(Draft.BaselineAssignments)
            .Where(a => ids.Contains(a.Id)).Select(a => a.RetainerId).ToHashSet();
    }

    public IReadOnlySet<ulong> CurrentRetainerIds(QuartermasterRuntimeSnapshot runtime) => RetainerIds(runtime, runtime.Owner);

    /// <summary>The retainers the account roster currently assigns to <paramref name="character"/>.</summary>
    public static IReadOnlySet<ulong> RetainerIds(QuartermasterRuntimeSnapshot runtime, OwnerScope character) => runtime.Retainers.Values
        .Where(r => r.Owner.Matches(character) && r.IsCurrentlyAssigned is not false)
        .Select(r => r.RetainerId).ToHashSet();

    /// <summary>Whether the roster currently assigns the assignment's retainer to the character it lists on.</summary>
    private static bool RetainerAvailable(QuartermasterRuntimeSnapshot runtime, ListingPlanAssignment assignment, OwnerScope planOwner) =>
        runtime.Retainers.GetValueOrDefault(assignment.RetainerId) is { } retainer && retainer.IsCurrentlyAssigned is not false &&
        ListingPlanCatalog.SameCharacter(retainer.Owner, assignment.EffectiveOwner(planOwner));

    public IReadOnlyList<ListingPlanValidationIssue> Issues(QuartermasterRuntimeSnapshot runtime)
    {
        if (issueKey == (Version, runtime.Revision)) return issues;
        issueKey = (Version, runtime.Revision);
        return issues = Draft is null ? [] : ListingPlanCatalog.Validate(Draft.Assignments, Draft.Reserves,
                id => MaxStack(runtime.Browser, id), runtime.Retainers, Draft.Owner)
            .Concat(ListingPlanCatalog.ValidateScopeCharacters(Draft.ScopeCharacters, Draft.Owner, Draft.PlanId))
            .ToArray();
    }

    public string SaveBlockedTooltip(QuartermasterRuntimeSnapshot runtime)
    {
        var result = new List<string>();
        var validation = Issues(runtime);
        var order = runtime.Browser.Scopes.Where(s => s.RetainerId.HasValue).Select((s, i) => (s.RetainerId!.Value, i)).ToDictionary(x => x.Value, x => x.i);
        foreach (var a in (Draft?.Assignments ?? []).OrderBy(a => order.GetValueOrDefault(a.RetainerId, int.MaxValue)))
        {
            var own = validation.Where(i => i.AssignmentId == a.Id && i.Field != "RetainerCapacity").ToArray();
            if (own.Length == 0) continue;
            var fields = new List<string>();
            if (!RetainerAvailable(runtime, a, Draft!.Owner)) fields.Add("retainer unavailable");
            if (a.ListingCount == 0) fields.Add("listings");
            if (a.QuantityPerListing == 0) fields.Add("quantity");
            if (a.UnitPrice == 0) fields.Add("price");
            var listsOn = a.EffectiveOwner(Draft!.Owner);
            var retainer = !ListingPlanCatalog.SameCharacter(listsOn, runtime.Owner)
                ? $"{listsOn.CharacterName} · {a.RetainerName}" : a.RetainerName;
            result.Add($"{retainer} · {a.ItemName} ({(fields.Count > 0 ? string.Join(", ", fields) : string.Join(", ", own.Select(i => i.Message)))})");
        }
        foreach (var group in (Draft?.Assignments ?? []).Where(a => a.Enabled).GroupBy(a => a.RetainerId).Where(g => g.Sum(a => a.ListingCount) > MarketRunPlanner.ListingCapacity))
            result.Add($"{group.First().RetainerName} ({group.Sum(a => a.ListingCount):N0} / {MarketRunPlanner.ListingCapacity} planned listings)");
        foreach (var r in Draft?.Reserves ?? [])
        {
            var own = validation.Where(i => i.AssignmentId == r.Id).Select(i => i.Message).Distinct().ToArray();
            if (own.Length > 0) result.Add($"{r.ItemName} reserve ({string.Join(", ", own)})");
        }
        if (Draft is { } draft && validation.FirstOrDefault(i => i.AssignmentId == draft.PlanId) is { } sources)
            result.Add($"Supply sources ({sources.Message})");
        return string.Join("; ", result.Take(6)) + (result.Count > 6 ? $"; +{result.Count - 6} more" : "");
    }

    public int Free(ulong retainerId, Guid? exceptAssignmentId = null) => Math.Max(0, MarketRunPlanner.ListingCapacity -
        (Draft?.Assignments.Where(a => a.Enabled && a.RetainerId == retainerId && a.Id != exceptAssignmentId).Sum(a => a.ListingCount) ?? 0));
    public int MaxStack(BrowserProjection browser, uint itemId) => Math.Max(1, resolveMaxStack(browser, itemId));
    public bool CanBeHq(uint itemId) => canBeHq(itemId);

    /// <summary>
    /// Rewrites individual slots of one retainer: each key gets a new plan, or null to free it.
    /// The retainer's assignments are re-derived from its slots in plan order, so equal plans merge
    /// (summed ListingCount) and partially edited assignments split. An assignment keeps its identity
    /// when its slots are untouched or a regrouped set still matches it, else the largest unclaimed contributor is reused.
    /// Returns the rewritten slots' new keys (freed slots omitted), or null when the edit would
    /// exceed the retainer's listing capacity.
    /// </summary>
    public IReadOnlyList<ListingSlotKey>? RewriteSlots(ulong retainerId, string retainerName,
        IReadOnlyList<(ListingSlotKey Key, ListingSlotPlan? Plan)> rewrites, OwnerScope? character = null)
    {
        if (Draft is null || rewrites.Count == 0) return null;
        var targets = rewrites.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Last().Plan);
        var own = Draft.Assignments.Where(a => a.RetainerId == retainerId).ToArray();
        var entries = new List<(ListingSlotPlan Plan, Guid Source, ListingSlotKey? Key)>();
        foreach (var a in own)
            for (var n = 0; n < a.ListingCount; n++)
            {
                var key = ListingSlotKey.Planned(a.Id, n);
                if (!targets.TryGetValue(key, out var plan)) entries.Add((ListingSlotPlan.Of(a), a.Id, null));
                else if (plan is not null) entries.Add((plan, a.Id, key));
            }
        foreach (var (key, plan) in targets)
            if (key.Source != ListingSlotSource.Planned && plan is not null) entries.Add((plan, Guid.Empty, key));
        var before = own.Where(a => a.Enabled).Sum(a => a.ListingCount);
        var after = entries.Count(e => e.Plan.Enabled);
        if (after > MarketRunPlanner.ListingCapacity && after > before) return null;

        var originals = own.ToDictionary(a => a.Id);
        // Untouched slots stay in their own assignment (even beside an identically shaped one), so an
        // edit never rewrites intent the user did not touch. Touched slots join the first group of the
        // same shape, else form a new group.
        var groups = new List<((uint, ItemQualityPolicy, int, int, bool) Shape, Guid Fixed, List<(int Order, (ListingSlotPlan Plan, Guid Source, ListingSlotKey? Key) Entry)> Items)>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Key is not null) continue;
            var g = groups.FindIndex(x => x.Fixed == entries[i].Source);
            if (g < 0) { groups.Add((entries[i].Plan.Shape, entries[i].Source, [])); g = groups.Count - 1; }
            groups[g].Items.Add((i, entries[i]));
        }
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Key is null) continue;
            var g = groups.FindIndex(x => Equals(x.Shape, entries[i].Plan.Shape));
            if (g < 0) { groups.Add((entries[i].Plan.Shape, Guid.Empty, [])); g = groups.Count - 1; }
            groups[g].Items.Add((i, entries[i]));
        }
        var claimed = groups.Where(g => g.Fixed != Guid.Empty).Select(g => g.Fixed).ToHashSet();
        var rebuilt = new List<ListingPlanAssignment>();
        var moved = new Dictionary<ListingSlotKey, ListingSlotKey>();
        foreach (var raw in groups.OrderBy(g => g.Items.Min(x => x.Order)))
        {
            var group = raw.Items.OrderBy(x => x.Order).Select(x => x.Entry).ToArray();
            var id = raw.Fixed;
            if (id == Guid.Empty)
            {
                // Prefer a source whose original shape this group still is, then the biggest contributor;
                // the identity follows the intent that stayed, so Save's merge-by-id sees no false edit.
                var sources = group.Where(e => e.Source != Guid.Empty && !claimed.Contains(e.Source))
                    .GroupBy(e => e.Source).OrderByDescending(s => s.Count()).Select(s => s.Key).ToArray();
                id = sources.FirstOrDefault(s => Equals(ListingSlotPlan.Of(originals[s]).Shape, raw.Shape));
                if (id == Guid.Empty) id = sources.FirstOrDefault();
                if (id == Guid.Empty) id = Guid.NewGuid();
                claimed.Add(id);
            }
            var plan = group.First().Plan;
            rebuilt.Add(new ListingPlanAssignment
            {
                Id = id, RetainerId = retainerId, RetainerName = originals.GetValueOrDefault(id)?.RetainerName ?? retainerName,
                // A rewrite never moves a retainer to another character: kept from the assignment, else the row's.
                Character = originals.GetValueOrDefault(id)?.Character is { } kept ? kept with { } : character is null ? null : character with { },
                ItemId = plan.ItemId, ItemName = plan.ItemName, Quality = plan.Quality, ListingCount = group.Count(),
                QuantityPerListing = plan.Units, UnitPrice = plan.Price, Enabled = plan.Enabled,
            });
            var ordinal = 0;
            foreach (var entry in group)
            {
                if (entry.Key is { } key) moved[key] = ListingSlotKey.Planned(id, ordinal);
                ordinal++;
            }
        }
        // Assignments without slots have no key in the rewrite and must survive untouched.
        for (var i = own.Length - 1; i >= 0; i--)
        {
            if (own[i].ListingCount != 0) continue;
            var next = own.Skip(i + 1).Select(a => rebuilt.FindIndex(b => b.Id == a.Id)).FirstOrDefault(n => n >= 0, -1);
            rebuilt.Insert(next < 0 ? rebuilt.Count : next, own[i]);
        }
        var index = Draft.Assignments.FindIndex(a => a.RetainerId == retainerId);
        Draft.Assignments.RemoveAll(a => a.RetainerId == retainerId);
        Draft.Assignments.InsertRange(index < 0 ? Draft.Assignments.Count : index, rebuilt);
        Changed();
        return rewrites.Select(r => r.Key).Distinct().Where(moved.ContainsKey).Select(k => moved[k]).ToArray();
    }

    /// <summary>
    /// The single gate for adopting an observed listing as a slot's plan. Today it is
    /// Replan's guard; listing-specific proof (for example price evidence) belongs here.
    /// </summary>
    public bool CanAdoptListed(ulong retainerId, ListingRow listing, BrowserProjection browser, IReadOnlySet<ulong> currentRetainerIds) =>
        listing.RetainerId == retainerId && CanReplan(retainerId, browser, currentRetainerIds);

    public bool CanReplan(ulong retainerId, BrowserProjection browser, IReadOnlySet<ulong> currentRetainerIds) =>
        Draft is not null && currentRetainerIds.Contains(retainerId) &&
        browser.RetainerListingsCompleteByScope.GetValueOrDefault(BrowserScope.RetainerKey(retainerId));

    public bool CanReplanAll(BrowserProjection browser, IReadOnlySet<ulong> currentRetainerIds) =>
        currentRetainerIds.Any(id => CanReplan(id, browser, currentRetainerIds));

    public void ReplanAll(BrowserProjection browser, IReadOnlySet<ulong> currentRetainerIds)
    {
        var ids = currentRetainerIds.Where(id => CanReplan(id, browser, currentRetainerIds)).Order().ToArray();
        if (ids.Length == 0) return;
        var assignments = ids.SelectMany(id => AssignmentsFromListings(id, browser)).ToArray();
        Draft!.Assignments.RemoveAll(a => ids.Contains(a.RetainerId));
        Draft.Assignments.AddRange(assignments);
        Changed();
    }

    private static ListingPlanAssignment[] AssignmentsFromListings(ulong retainerId, BrowserProjection browser) =>
        browser.Listings.Where(l => l.RetainerId == retainerId)
            .OrderBy(l => l.SlotIndex ?? int.MaxValue)
            .GroupBy(l => new { l.ItemId, l.Quality, l.Quantity, Known = l.UnitPrice.IsKnown,
                Price = l.UnitPrice.IsKnown ? l.UnitPrice.Value : 0 })
            .Select(g => ListingPlanCatalog.AssignmentFromListings(g.ToArray())).ToArray();

    /// <summary>
    /// Sets one item's unit price on every assignment of it at that quality across every character of the plan, so the
    /// characters never drift apart on one board. A slot's own price edit still changes only that slot.
    /// </summary>
    public void SetItemUnitPrice(uint itemId, ItemQualityPolicy quality, int unitPrice)
    {
        if (Draft is null || unitPrice <= 0) return;
        if (ListingPlanCatalog.SetItemPrice(Draft, itemId, quality, Math.Min(unitPrice, ListingPlanInput.MaxUnitPrice)) > 0) Changed();
    }

    /// <summary>The item's terracing override in the draft, or null when it inherits the plan default.</summary>
    public ListingItemTerraceOverride? ItemTerrace(uint itemId, ItemQualityPolicy quality) =>
        Draft is null ? null : ListingPlanCatalog.FindTerrace(Draft.ItemTerraces, itemId, quality);

    /// <summary>The spec the item terraces by in the draft (custom, else the plan default unless forced Flat); null is Flat.</summary>
    public PriceTerraceSpec? EffectiveTerrace(uint itemId, ItemQualityPolicy quality) =>
        Draft is null ? null : ListingPlanCatalog.EffectiveTerrace(Draft.DefaultTerrace, Draft.ItemTerraces, itemId, quality);

    /// <summary>The item's Surface per character in the draft, lead character first.</summary>
    public IReadOnlyList<(OwnerScope Character, TerraceCharacterSurface Surface)> TerraceSurfaces(uint itemId, ItemQualityPolicy quality) =>
        Draft is null ? [] : ListingPlanCatalog.TerraceSurfaces(Draft.Assignments, Draft.Owner, itemId, quality);

    /// <summary>
    /// Whether the item's planned prices differ from what its effective spec materializes at its current Floor (a manual
    /// per-slot edit since the last Set). Compares each retainer's enabled slot prices as a multiset.
    /// </summary>
    public bool TerraceDiverges(uint itemId, ItemQualityPolicy quality)
    {
        if (Draft is null || ListingPlanCatalog.ItemFloor(Draft.Assignments, itemId, quality) is not (> 0 and var floor)) return false;
        var surfaces = TerraceSurfaces(itemId, quality);
        var prices = PriceTerracePlanner.Materialize(floor, EffectiveTerrace(itemId, quality), surfaces.Select(s => s.Surface).ToArray());
        for (var c = 0; c < surfaces.Count; c++)
            for (var r = 0; r < surfaces[c].Surface.Retainers.Count; r++)
            {
                var retainerId = surfaces[c].Surface.Retainers[r].RetainerId;
                var planned = ItemSlots(retainerId, itemId, quality).Select(slot => slot.Assignment.UnitPrice).Order();
                if (!planned.SequenceEqual(prices[c][r].Order())) return true;
            }
        return false;
    }

    /// <summary>The enabled planned slots of one item on one retainer, in draft order.</summary>
    private IEnumerable<(ListingPlanAssignment Assignment, int Ordinal)> ItemSlots(ulong retainerId, uint itemId, ItemQualityPolicy quality) =>
        Draft!.Assignments.Where(a => a.RetainerId == retainerId && a.ItemId == itemId && a.Quality == quality && a.Enabled)
            .SelectMany(a => Enumerable.Range(0, Math.Max(0, a.ListingCount)).Select(n => (a, n)));

    /// <summary>
    /// Sets the item's Floor and writes the prices of its effective spec into every enabled planned slot of it, on every
    /// character of the plan: concrete <see cref="ListingPlanAssignment.UnitPrice"/>s, the only thing a market run reads.
    /// A Flat item behaves exactly as <see cref="SetItemUnitPrice"/>. Returns the number of slots whose price changed.
    /// </summary>
    public int SetItemFloorWithTerrace(uint itemId, ItemQualityPolicy quality, int floor) =>
        Draft is null || floor <= 0 ? 0 : Materialize(itemId, quality, Math.Min(floor, ListingPlanInput.MaxUnitPrice), EffectiveTerrace(itemId, quality));

    private int Materialize(uint itemId, ItemQualityPolicy quality, int floor, PriceTerraceSpec? spec)
    {
        if (Draft is null) return 0;
        var before = Draft.Assignments.Where(a => a.ItemId == itemId && a.Quality == quality).Sum(a => a.UnitPrice == floor ? 0 : a.ListingCount);
        if (spec is null || spec.IsFlat)
        {
            // Flat is today's one-price-per-item behaviour, unchanged.
            ListingPlanCatalog.SetItemPrice(Draft, itemId, quality, floor);
            Changed();
            return before;
        }
        var surfaces = TerraceSurfaces(itemId, quality);
        var prices = PriceTerracePlanner.Materialize(floor, spec, surfaces.Select(s => s.Surface).ToArray());
        var changed = 0;
        for (var c = 0; c < surfaces.Count; c++)
        {
            var (character, surface) = surfaces[c];
            for (var r = 0; r < surface.Retainers.Count; r++)
            {
                var retainerId = surface.Retainers[r].RetainerId;
                var slots = ItemSlots(retainerId, itemId, quality).ToArray();
                var target = prices[c][r];
                // Lowest planned slots take the lowest prices, so a slot already at its terrace keeps its assignment.
                var ordered = slots.OrderBy(s => s.Assignment.UnitPrice).ToArray();
                var rewrites = new List<(ListingSlotKey Key, ListingSlotPlan? Plan)>(ordered.Length);
                var differs = 0;
                for (var i = 0; i < ordered.Length; i++)
                {
                    var (assignment, ordinal) = ordered[i];
                    var price = target[Math.Min(i, target.Length - 1)];
                    if (assignment.UnitPrice != price) differs++;
                    rewrites.Add((ListingSlotKey.Planned(assignment.Id, ordinal), ListingSlotPlan.Of(assignment) with { Price = price }));
                }
                if (differs == 0) continue;
                changed += differs;
                var name = slots[0].Assignment.RetainerName;
                RewriteSlots(retainerId, name, rewrites, character);
            }
        }
        // Excluded slots of the item carry the Floor, as a Flat Set always did, so including one later starts at the Floor.
        foreach (var excluded in Draft.Assignments.Where(a => a.ItemId == itemId && a.Quality == quality && !a.Enabled && a.UnitPrice != floor))
            excluded.UnitPrice = floor;
        Changed();
        return changed;
    }

    /// <summary>Replaces the plan's default terracing (null is Flat). Existing prices are untouched until applied.</summary>
    public void SetDefaultTerrace(PriceTerraceSpec? spec)
    {
        if (Draft is null) return;
        var next = spec?.Copy();
        // The plan default has no Floor to anchor a gil Ceiling: it is always +% above each item's Floor.
        if (next is not null) next.CeilingUnit = TerraceValueUnit.Percent;
        if (PriceTerraceSpec.Same(next, Draft.DefaultTerrace)) return;
        Draft.DefaultTerrace = next;
        Changed();
    }

    /// <summary>
    /// Sets the item's terracing choice: a custom spec, Flat (<paramref name="forceFlat"/>), or inherit the plan default
    /// (both null/false). Existing prices are untouched until the next Set.
    /// </summary>
    public void SetItemTerraceOverride(uint itemId, ItemQualityPolicy quality, PriceTerraceSpec? spec, bool forceFlat = false)
    {
        if (Draft is null) return;
        var current = ItemTerrace(itemId, quality);
        ListingItemTerraceOverride? next = forceFlat ? new() { ItemId = itemId, Quality = quality, ForceFlat = true }
            : spec is not null ? new() { ItemId = itemId, Quality = quality, Spec = spec.Copy() } : null;
        if (current is null ? next is null : next is not null && ListingItemTerraceOverride.Same(current, next)) return;
        var index = current is null ? -1 : Draft.ItemTerraces.IndexOf(current);
        if (index >= 0) Draft.ItemTerraces.RemoveAt(index);
        if (next is not null) Draft.ItemTerraces.Insert(index >= 0 ? index : Draft.ItemTerraces.Count, next);
        Changed();
    }

    /// <summary>The planned items (enabled, priced) that inherit the plan default.</summary>
    public IReadOnlyList<(uint ItemId, ItemQualityPolicy Quality)> InheritingItems() => Draft is null ? [] :
        Draft.Assignments.Where(a => a.Enabled && a.ListingCount > 0 && a.UnitPrice > 0).Select(a => (a.ItemId, a.Quality)).Distinct()
            .Where(key => ItemTerrace(key.ItemId, key.Quality) is null).ToArray();

    /// <summary>
    /// Re-terraces every item that inherits the plan default, each at its own current Floor (its lowest planned price).
    /// Returns the number of slots whose price changed.
    /// </summary>
    public int ApplyDefaultTerraceToInheriting()
    {
        if (Draft is null) return 0;
        var changed = 0;
        foreach (var (itemId, quality) in InheritingItems())
            if (ListingPlanCatalog.ItemFloor(Draft.Assignments, itemId, quality) is > 0 and var floor)
                changed += Materialize(itemId, quality, floor, Draft.DefaultTerrace);
        return changed;
    }

    /// <summary>Replaces the characters added to the plan's scope (in preference order); the owner is always in scope, never added.</summary>
    public void SetScopeCharacters(IEnumerable<OwnerScope> sources)
    {
        if (Draft is null) return;
        var next = new List<OwnerScope>();
        foreach (var source in sources)
            if (source is { HasStableIdentity: true } && !ListingPlanCatalog.SameCharacter(source, Draft.Owner) &&
                !next.Any(known => ListingPlanCatalog.SameCharacter(known, source)))
                next.Add(source with { });
        if (SameSources(next, Draft.ScopeCharacters)) return;
        Draft.ScopeCharacters = next;
        Changed();
    }

    /// <summary>Adds <paramref name="character"/> to the end of the plan's scope, or removes it when it is already there.</summary>
    public void ToggleScopeCharacter(OwnerScope character)
    {
        if (Draft is null) return;
        SetScopeCharacters(Draft.ScopeCharacters.Any(source => ListingPlanCatalog.SameCharacter(source, character))
            ? Draft.ScopeCharacters.Where(source => !ListingPlanCatalog.SameCharacter(source, character)).ToArray()
            : Draft.ScopeCharacters.Append(character).ToArray());
    }

    public ListingReserveRule AddReserve(uint itemId, string itemName, ItemQualityPolicy quality)
    {
        if (Draft is null)
            throw new InvalidOperationException("No Listing Plan draft is open.");
        var reserve = new ListingReserveRule { ItemId = itemId, ItemName = itemName, Quality = quality };
        Draft.Reserves.Add(reserve);
        Changed();
        return reserve;
    }

    private ListingReserveRule? FindReserve(Guid id) => Draft?.Reserves.FirstOrDefault(r => r.Id == id);
    public void SetReserveUnits(Guid id, string text) { if (FindReserve(id) is { } r) { r.ReserveUnits = ReserveInput(text); Changed(); } }
    public void SetReserveEnabled(Guid id, bool enabled) { if (FindReserve(id) is { } r) { r.Enabled = enabled; Changed(); } }
    public void RemoveReserve(Guid id) { if (Draft?.Reserves.RemoveAll(r => r.Id == id) > 0) Changed(); }

    // Zero is a meaningful reserve (keep nothing spare), unlike listing counts.
    private static int ReserveInput(string text)
    {
        long value = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '9') continue;
            value = Math.Min(ListingReserveRule.MaxReserveUnits, value * 10 + c - '0');
        }
        return (int)value;
    }

    public void Discard(QuartermasterRuntimeSnapshot runtime)
    {
        if (runtime.Owner.HasStableIdentity) Reset(state.Snapshot(), runtime.Owner, runtime.Browser);
    }

    public void Save(QuartermasterRuntimeSnapshot runtime)
    {
        if (!runtime.Owner.HasStableIdentity) return;
        Error = null;
        Ensure(runtime.Owner, state.Snapshot(), runtime.Browser);
        if (Draft is null) return;
        try
        {
            BeforeSaveMutate?.Invoke();
            var saved = state.Mutate(StateChangeKind.Listings, document => ListingPlanCatalog.Apply(document, runtime.Owner, Draft,
                id => MaxStack(runtime.Browser, id), runtime.Retainers, DateTime.UtcNow).Id);
            selection.SelectedListingPlanId = saved;
            Reset(state.Snapshot(), runtime.Owner, runtime.Browser);
        }
        catch (ListingPlanConflictException ex)
        {
            Rebase(runtime.Owner, ex.RebasedAssignments, ex.CanonicalAssignments, ex.RebasedReserves, ex.CanonicalReserves, ex.CanonicalRevision);
            ConflictCount = ex.Conflicts.Count;
        }
        catch (ListingPlanValidationException ex) when (ex.Candidate is not null && ex.CanonicalAssignments is not null)
        {
            Rebase(runtime.Owner, ex.Candidate, ex.CanonicalAssignments, ex.CandidateReserves ?? [], ex.CanonicalReserves ?? [], ex.CanonicalRevision);
            MergedElsewhere = true;
        }
        catch (InvalidOperationException ex)
        {
            var latest = state.Snapshot();
            if (Draft.IsNew && ActivePlan(latest, runtime.Owner) is not null)
                Ensure(runtime.Owner, latest, runtime.Browser);
            else Error = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = $"Listing Plan not saved: {ex.Message}";
        }
    }

    /// <summary>
    /// Saves pending edits before the session leaves the current plan. False (with <see cref="Error"/>) when they
    /// cannot be saved: the draft stays open so nothing is lost.
    /// </summary>
    private bool SettleBeforeSwitch(QuartermasterRuntimeSnapshot runtime)
    {
        if (Draft is null || !IsDirty) return true;
        if (Issues(runtime).Count > 0)
        {
            Error = "This plan has unsaved changes that can't be saved yet. Fix or discard them before switching plans.";
            return false;
        }
        Save(runtime);
        if (Error is not null) return false;
        if (!IsDirty) return true;
        Error = "This plan changed elsewhere. Review the merged changes and save before switching plans.";
        return false;
    }

    private bool Run(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return false;
        }
    }

    private void Open(QuartermasterRuntimeSnapshot runtime, Guid? planId)
    {
        selection.SelectedListingPlanId = planId;
        Reset(state.Snapshot(), runtime.Owner, runtime.Browser);
    }

    /// <summary>Makes <paramref name="planId"/> the active plan, saving the current plan's valid edits first.</summary>
    public bool SelectPlan(QuartermasterRuntimeSnapshot runtime, Guid planId)
    {
        if (!runtime.Owner.HasStableIdentity) return false;
        Ensure(runtime);
        if (Draft?.PlanId == planId) return true;
        if (state.Read(document => ListingPlanCatalog.FindPlan(document, runtime.Owner, planId)) is null)
        {
            Error = "That Listing Plan no longer exists.";
            return false;
        }
        if (!SettleBeforeSwitch(runtime)) return false;
        Error = null;
        Open(runtime, planId);
        return true;
    }

    /// <summary>Creates an empty plan ("New plan", "New plan 2", ...) and opens it.</summary>
    public Guid? CreatePlan(QuartermasterRuntimeSnapshot runtime)
    {
        if (!runtime.Owner.HasStableIdentity) return null;
        Ensure(runtime);
        if (!SettleBeforeSwitch(runtime)) return null;
        Guid created = default;
        if (!Run(() => created = state.Mutate(StateChangeKind.Listings, document => ListingPlanCatalog.CreatePlan(
                document, runtime.Owner, ListingPlanCatalog.UniqueName(document, runtime.Owner, NewPlanName), DateTime.UtcNow).Id)))
            return null;
        Error = null;
        Open(runtime, created);
        return created;
    }

    /// <summary>
    /// Renames the active plan; an unsaved first plan is saved under the name, keeping its pending edits. Returns why
    /// the name was refused (the rename input shows it), or null.
    /// </summary>
    public string? RenamePlan(QuartermasterRuntimeSnapshot runtime, string name)
    {
        if (!runtime.Owner.HasStableIdentity) return "Owner identity unavailable.";
        Ensure(runtime);
        if (Draft is null) return "No Listing Plan is open.";
        var trimmed = name.Trim();
        if (trimmed == Draft.Name) return null;
        var draft = Draft;
        if (state.Read(document => ListingPlanCatalog.NameIssue(document, runtime.Owner, trimmed, draft.PlanId)) is { } issue)
            return issue;
        if (!draft.IsNew)
        {
            if (!Run(() => state.Mutate(StateChangeKind.Listings, document =>
                    ListingPlanCatalog.RenamePlan(document, runtime.Owner, draft.PlanId, trimmed, DateTime.UtcNow))))
                return Error;
            draft.Name = trimmed;
            Changed();
            return null;
        }
        if (!Run(() => state.Mutate(StateChangeKind.Listings, document =>
                ListingPlanCatalog.CreatePlan(document, runtime.Owner, trimmed, DateTime.UtcNow, draft.PlanId))))
            return Error;
        // The plan now exists, empty: pending edits stay pending against that empty baseline.
        selection.SelectedListingPlanId = draft.PlanId;
        Draft = new ListingPlanDraft
        {
            PlanId = draft.PlanId, Owner = draft.Owner, Name = trimmed, SourceRevision = 0,
            IncompleteListingRetainerIds = draft.IncompleteListingRetainerIds,
            Assignments = draft.Assignments, BaselineAssignments = [],
            Reserves = draft.Reserves, BaselineReserves = [],
            ScopeCharacters = draft.ScopeCharacters, BaselineScopeCharacters = [],
            DefaultTerrace = draft.DefaultTerrace, BaselineDefaultTerrace = null,
            ItemTerraces = draft.ItemTerraces, BaselineItemTerraces = [],
        };
        Changed();
        return null;
    }

    /// <summary>
    /// Writes an item's placement homes straight to the Placements catalog. Placement is account-wide intent shared by
    /// every plan, so it is saved immediately and never becomes a draft change.
    /// </summary>
    public void SavePlacement(OwnerScope owner, uint itemId, string itemName, ItemQualityPolicy quality, IReadOnlyList<PlacementHome> homes)
    {
        if (!owner.HasStableIdentity || itemId == 0) return;
        Run(() => state.Mutate(StateChangeKind.Plans, document =>
        {
            var consolidate = PlacementCatalog.Find(document, owner, itemId, quality)?.Consolidate == true && homes.Count > 0;
            PlacementCatalog.Upsert(document, owner, itemId, itemName, quality, homes, consolidate, DateTime.UtcNow);
        }));
    }

    /// <summary>Copies the active plan (after saving its valid edits) as "Name (copy)" and opens the copy.</summary>
    public Guid? DuplicatePlan(QuartermasterRuntimeSnapshot runtime)
    {
        if (!runtime.Owner.HasStableIdentity) return null;
        Ensure(runtime);
        if (!SettleBeforeSwitch(runtime) || Draft is null) return null;
        if (Draft.IsNew)
        {
            Error = "Save this plan before duplicating it.";
            return null;
        }
        var source = Draft.PlanId;
        Guid copy = default;
        if (!Run(() => copy = state.Mutate(StateChangeKind.Listings, document =>
                ListingPlanCatalog.DuplicatePlan(document, runtime.Owner, source, DateTime.UtcNow).Id)))
            return null;
        Error = null;
        Open(runtime, copy);
        return copy;
    }

    /// <summary>
    /// Deletes the active plan, its unsaved edits, and its Transfer Plan links, then opens the default plan. An
    /// unsaved first plan is simply discarded.
    /// </summary>
    public bool DeletePlan(QuartermasterRuntimeSnapshot runtime)
    {
        if (!runtime.Owner.HasStableIdentity) return false;
        Ensure(runtime);
        if (Draft is null) return false;
        var planId = Draft.PlanId;
        if (!Draft.IsNew && !Run(() => state.Mutate(StateChangeKind.Listings, document =>
                ListingPlanCatalog.DeletePlan(document, runtime.Owner, planId))))
            return false;
        Error = null;
        Open(runtime, null);
        return true;
    }

    private void Rebase(OwnerScope owner, IReadOnlyList<ListingPlanAssignment> assignments, IReadOnlyList<ListingPlanAssignment> baseline,
        IReadOnlyList<ListingReserveRule> reserves, IReadOnlyList<ListingReserveRule> baselineReserves, long revision)
    {
        // Supply sources rebase as one value: the canonical list becomes the baseline and an unsaved edit of them stays
        // pending on top of it, never silently dropped.
        var planId = Draft!.PlanId;
        var (canonicalSources, canonicalDefault, canonicalTerraces) = state.Read(document =>
            ListingPlanCatalog.FindPlan(document, owner, planId) is { } plan
                ? (plan.ScopeCharacters.Select(source => source with { }).ToList(), PriceTerraceSpec.CopyOf(plan.DefaultTerrace),
                    ListingPlanCatalog.CopyItemTerraces(plan.ItemTerraces))
                : ([], null, []));
        var sources = SameSources(Draft.ScopeCharacters, Draft.BaselineScopeCharacters) ? canonicalSources : Draft.ScopeCharacters;
        // Terracing rebases like the plan's scope: an unsaved edit stays pending on top of the canonical value.
        var defaultTerrace = PriceTerraceSpec.Same(Draft.DefaultTerrace, Draft.BaselineDefaultTerrace) ? canonicalDefault : Draft.DefaultTerrace;
        var itemTerraces = ListingItemTerraceOverride.Same(Draft.ItemTerraces, Draft.BaselineItemTerraces) ? canonicalTerraces : Draft.ItemTerraces;
        Draft = new ListingPlanDraft
        {
            PlanId = Draft!.PlanId, Owner = Draft.Owner, IsNew = Draft.IsNew, Name = Draft.Name,
            IncompleteListingRetainerIds = Draft.IncompleteListingRetainerIds,
            Assignments = assignments.Select(ListingPlanCatalog.Copy).ToList(),
            BaselineAssignments = baseline.Select(ListingPlanCatalog.Copy).ToList(),
            Reserves = reserves.Select(ListingPlanCatalog.Copy).ToList(),
            BaselineReserves = baselineReserves.Select(ListingPlanCatalog.Copy).ToList(),
            ScopeCharacters = sources.Select(source => source with { }).ToList(),
            BaselineScopeCharacters = canonicalSources.Select(source => source with { }).ToList(),
            DefaultTerrace = PriceTerraceSpec.CopyOf(defaultTerrace),
            BaselineDefaultTerrace = PriceTerraceSpec.CopyOf(canonicalDefault),
            ItemTerraces = ListingPlanCatalog.CopyItemTerraces(itemTerraces),
            BaselineItemTerraces = ListingPlanCatalog.CopyItemTerraces(canonicalTerraces),
            SourceRevision = revision,
        };
        Changed();
    }
}
