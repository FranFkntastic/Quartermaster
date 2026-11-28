using Franthropy.FFXIV.Filtering;
using Franthropy.Filtering.Evaluation;
using RQ.Domain;

namespace RQ.Planning;

/// <summary>
/// One enabled assignment as the market run sees it. Listings with the planned shape but a
/// different or unobserved price already hold the right stock, so they are not short.
/// Only a known different price is actionable repricing work.
/// </summary>
public sealed record MarketRunAssignment(
    ListingPlanAssignment Assignment,
    int PlannedListings,
    FieldEvidence<int> ExactListings,
    FieldEvidence<int> RepriceListings,
    FieldEvidence<int> ShortListings,
    FieldEvidence<int> RefillListings,
    FieldEvidence<int> UnfilledListings,
    FieldEvidence<int> BlockedBySlotsListings);

public sealed record MarketRunPullListing(ListingRow Listing, int ObservationIndex);

public sealed record MarketRunRetainer(
    ulong RetainerId,
    string RetainerName,
    bool ListingsComplete,
    IReadOnlyList<MarketRunAssignment> Assignments,
    int PlannedListings,
    FieldEvidence<int> ExactListings,
    FieldEvidence<int> ShortListings,
    FieldEvidence<int> RefillListings,
    FieldEvidence<int> UnfilledListings,
    FieldEvidence<int> ObservedListingCount,
    FieldEvidence<int> FreeSlots,
    FieldEvidence<int> PullListings,
    FieldEvidence<int> BlockedBySlotsListings,
    IReadOnlyList<MarketRunPullListing> ListingsToPull);

public sealed record MarketRunItem(
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    int PlannedUnits,
    FieldEvidence<int> ListedUnits,
    FieldEvidence<int> SpareUnits,
    FieldEvidence<int> RefillUnits,
    FieldEvidence<int> UnfilledUnits,
    ListingReserveRule? Reserve,
    int ReserveUnits,
    FieldEvidence<int> ReserveAfterRun,
    FieldEvidence<int> CraftUnits);

public sealed record MarketRunCraftLine(uint ItemId, string ItemName, ItemQualityPolicy Quality, int Quantity);

public sealed record MarketRunEvaluation(
    Guid? PlanId,
    long PlanRevision,
    IReadOnlyList<MarketRunRetainer> Retainers,
    IReadOnlyList<MarketRunItem> Items,
    IReadOnlyList<MarketRunCraftLine> CraftQueue)
{
    /// <summary>Bag units the stow step is projected to route to a destination; set by the caller that has capacity data.</summary>
    public int StowUnits { get; init; }
    /// <summary>Retainer units Reorganize retainers would relocate; set by the caller that has capacity data.</summary>
    public int MoveUnits { get; init; }
    /// <summary>False when any listing or stock number the run depends on is unknown.</summary>
    public bool IsComplete =>
        Retainers.All(retainer => retainer.ListingsComplete) &&
        Items.All(item => item.CraftUnits.IsKnown);

    public MarketRunItem? Find(uint itemId, ItemQualityPolicy quality) =>
        Items.FirstOrDefault(item => item.ItemId == itemId && item.Quality == quality);
}

/// <summary>
/// Compares the owner's Listing Plan with observed listings and accessible stock, works out which
/// short listings spare stock can refill, and what must be crafted to restore each reserve. The plan
/// is the only authority: items and retainers without enabled plan entries are ignored.
/// </summary>
public static class MarketRunPlanner
{
    /// <summary>
    /// Every (item, quality) the plan owns: an enabled assignment, or an enabled reserve that keeps units. A market run
    /// for the plan touches these items and nothing else.
    /// </summary>
    public static HashSet<ListingItemKey> PlanItems(ListingPlan plan) =>
        plan.OwnedItems.Select(item => new ListingItemKey(item.ItemId, item.Quality)).ToHashSet();

    /// <summary>
    /// The owner's placement rules for the plan's own items (<see cref="PlanItems"/>) that have a home on the plan owner:
    /// the only rules a market run for the plan may stow or relocate by. Rules for items outside the plan are dropped
    /// even when those items sit in the bags or retainers.
    /// </summary>
    public static IReadOnlyList<ItemPlacementRule> PlanPlacements(ListingPlan plan, IEnumerable<ItemPlacementRule> ownerPlacements)
    {
        var items = PlanItems(plan);
        return ownerPlacements
            .Where(rule => rule.ItemId > 0 && items.Contains(new ListingItemKey(rule.ItemId, rule.Quality)) &&
                           PlacementHome.SameCharacter(rule.Owner, plan.Owner) && PlacementRouter.HasOwnerHome(rule.Homes, plan.Owner))
            .GroupBy(rule => (rule.ItemId, rule.Quality))
            .Select(group => group.First())
            .ToArray();
    }

    private static bool QualityMatches(ItemQualityPolicy quality, bool hq) =>
        !(quality == ItemQualityPolicy.NqOnly && hq || quality == ItemQualityPolicy.HqOnly && !hq);

    /// <summary>Bag stow for the plan's own items only: the plan-scoped overload over <see cref="PlanPlacements"/>.</summary>
    public static IReadOnlyList<StowageDepositRequest> StowRequests(ListingPlan plan,
        IEnumerable<ItemPlacementRule> ownerPlacements, IEnumerable<(uint ItemId, bool Hq, int Quantity)> stacks, OwnerScope owner) =>
        StowRequests(plan.Id, PlanPlacements(plan, ownerPlacements), stacks, owner);

    /// <summary>
    /// Every bag unit of a plan-scoped placement item that has homes on the owner: routed over those homes in their
    /// global rank order with their caps (<see cref="PlacementRouter.LocalBatch(IEnumerable{StowageDepositRequest}, IReadOnlyDictionary{ulong, CachedRetainer}, OwnerScope, Func{uint, int}, DateTime)"/>).
    /// Homes on other characters are the courier's, never the market run's. <paramref name="planPlacements"/> must
    /// already be scoped to the plan (<see cref="PlanPlacements"/>).
    /// </summary>
    public static IReadOnlyList<StowageDepositRequest> StowRequests(Guid planId,
        IEnumerable<ItemPlacementRule> planPlacements, IEnumerable<(uint ItemId, bool Hq, int Quantity)> stacks, OwnerScope owner)
    {
        var remaining = stacks.GroupBy(s => (s.ItemId, s.Hq)).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));
        var requests = new List<StowageDepositRequest>();
        foreach (var rule in planPlacements.Where(r => r.ItemId > 0 && PlacementRouter.HasOwnerHome(r.Homes, owner)))
        foreach (var hq in new[] { false, true })
        {
            if (!QualityMatches(rule.Quality, hq)) continue;
            var key = (rule.ItemId, hq);
            var quantity = remaining.GetValueOrDefault(key);
            if (quantity <= 0) continue;
            var (routing, caps) = PlacementRouter.OwnerRouting(rule, owner);
            requests.Add(new(planId, rule.Id, rule.ItemId, rule.ItemName, hq, quantity, routing, Caps: caps));
            remaining[key] = 0; // Overlapping rules must not authorize the same units twice.
        }
        return requests;
    }

    /// <summary>Projected bag stow for the plan's own items only (<see cref="PlanPlacements"/>).</summary>
    public static IReadOnlyList<StowageDepositRequest>? ProjectedStowRequests(ListingPlan plan,
        IEnumerable<ItemPlacementRule> ownerPlacements, MarketRunEvaluation run, IEnumerable<(uint ItemId, bool Hq, int Quantity)> bagStacks, OwnerScope owner) =>
        ProjectedStowRequests(plan.Id, PlanPlacements(plan, ownerPlacements), run, bagStacks, owner);

    /// <summary>
    /// What the run's stow step will find in the bags once listing is done: today's bag stock, less the
    /// units listing posts (gather only tops the bags up to the refill, so posts consume bag stock first),
    /// plus pulled listings. Null when a refill amount is unknown.
    /// </summary>
    public static IReadOnlyList<StowageDepositRequest>? ProjectedStowRequests(Guid planId,
        IEnumerable<ItemPlacementRule> planPlacements, MarketRunEvaluation run, IEnumerable<(uint ItemId, bool Hq, int Quantity)> bagStacks, OwnerScope owner)
    {
        var bags = bagStacks.GroupBy(s => (s.ItemId, s.Hq)).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));
        foreach (var item in run.Items)
        {
            if (!item.RefillUnits.IsKnown) return null;
            var key = (item.ItemId, item.Quality == ItemQualityPolicy.HqOnly);
            if (bags.TryGetValue(key, out var held)) bags[key] = Math.Max(0, held - item.RefillUnits.Value);
        }
        foreach (var pull in run.Retainers.SelectMany(r => r.ListingsToPull))
        {
            var key = (pull.Listing.ItemId, pull.Listing.Quality == FfxivItemQuality.HQ);
            bags[key] = bags.GetValueOrDefault(key) + pull.Listing.Quantity;
        }
        return StowRequests(planId, planPlacements, bags.Select(b => (b.Key.ItemId, b.Key.Hq, b.Value)), owner);
    }

    /// <summary>Retainer relocation for the plan's own items only (<see cref="PlanPlacements"/>).</summary>
    public static IReadOnlyList<StowageDepositRequest> RelocationRequests(ListingPlan plan,
        IEnumerable<ItemPlacementRule> ownerPlacements, IReadOnlyDictionary<ulong, CachedRetainer> cache, OwnerScope owner) =>
        RelocationRequests(plan.Id, PlanPlacements(plan, ownerPlacements), cache, owner);

    /// <summary>
    /// Units of plan-scoped placement items held by the owner's retainers that are not their homes, to move home.
    /// <paramref name="planPlacements"/> must already be scoped to the plan (<see cref="PlanPlacements"/>).
    /// </summary>
    public static IReadOnlyList<StowageDepositRequest> RelocationRequests(Guid planId,
        IEnumerable<ItemPlacementRule> planPlacements, IReadOnlyDictionary<ulong, CachedRetainer> cache, OwnerScope owner)
    {
        var requests = new List<StowageDepositRequest>();
        var seen = new HashSet<(uint, bool)>();
        foreach (var rule in planPlacements.Where(r => r.ItemId > 0 && PlacementRouter.HasOwnerHome(r.Homes, owner)))
        foreach (var hq in new[] { false, true })
        {
            if (!QualityMatches(rule.Quality, hq)) continue;
            if (!seen.Add((rule.ItemId, hq))) continue;
            var (routing, caps) = PlacementRouter.OwnerRouting(rule, owner);
            var quantity = cache.Values.Where(r => r.Owner.Matches(owner) && r.IsCurrentlyAssigned is not false &&
                    r.IsUiAccessible is not false && !routing.PreferredRetainerIds.Contains(r.RetainerId))
                .SelectMany(r => r.Bags.Where(b => b.BagName.StartsWith("RetainerPage", StringComparison.Ordinal)))
                .SelectMany(b => b.Items).Where(i => i.ItemId == rule.ItemId && i.IsHq == hq)
                .Sum(i => checked((int)i.Quantity));
            if (quantity > 0) requests.Add(new(planId, rule.Id, rule.ItemId, rule.ItemName, hq,
                quantity, routing, Caps: caps));
        }
        return requests;
    }

    public const int ListingCapacity = 20;

    /// <summary>
    /// Selects pulls from one retainer's complete scan. ObservationIndex is relative to that
    /// scan; callers must reselect against live observations rather than reuse stale slot identities.
    /// </summary>
    public static IReadOnlyList<MarketRunPullListing> SelectListingsToPull(
        IReadOnlyList<ListingRow> observedListings,
        IReadOnlyList<ListingPlanAssignment> enabledAssignments,
        int roomNeeded)
    {
        if (roomNeeded <= 0) return [];
        var matches = ListingPlanEvaluator.MatchListings(enabledAssignments, observedListings);
        var planned = matches.Where(match => match.Kind is ListingMatchKind.Exact or ListingMatchKind.UnknownPrice or ListingMatchKind.PriceDiffers)
            .Select(match => match.Listing).ToHashSet(ReferenceEqualityComparer.Instance);
        var needed = Math.Max(0, roomNeeded - (ListingCapacity - observedListings.Count));
        // Pull unknown-price listings first, then lowest unit price × quantity; ties use
        // slot index (missing slots last), then original observation order.
        return observedListings.Select((listing, index) => new MarketRunPullListing(listing, index))
            .Where(row => !planned.Contains(row.Listing))
            .OrderBy(row => row.Listing.UnitPrice.IsKnown ? 1 : 0)
            .ThenBy(row => row.Listing.UnitPrice.IsKnown ? row.Listing.UnitPrice.Value * row.Listing.Quantity : 0)
            .ThenBy(row => row.Listing.SlotIndex ?? int.MaxValue)
            .ThenBy(row => row.ObservationIndex)
            .Take(needed).ToArray();
    }

    public static MarketRunEvaluation Evaluate(ListingPlan? plan, BrowserProjection projection)
    {
        if (plan is null)
            return new(null, 0, [], [], []);

        var listingEvaluation = ListingPlanEvaluator.Evaluate(plan, projection);
        var matchByAssignment = listingEvaluation.Items
            .SelectMany(item => item.Assignments)
            .ToDictionary(match => match.Assignment.Id);

        // Allocation order when spare stock cannot refill every short listing: retainer name
        // (case-insensitive), then retainer id, then the assignment's order in the plan. Earlier
        // assignments are refilled first, one whole listing of QuantityPerListing at a time.
        var assignments = plan.Assignments
            .Select((assignment, index) => (Assignment: assignment, Index: index))
            .Where(entry => entry.Assignment.Enabled)
            .OrderBy(entry => entry.Assignment.RetainerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Assignment.RetainerId)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Assignment)
            .ToArray();

        var counted = assignments.ToDictionary(assignment => assignment.Id, assignment =>
            Count(assignment, matchByAssignment.GetValueOrDefault(assignment.Id), ListingsComplete(projection, assignment.RetainerId)));

        // Only reserves that keep units belong to the plan; a zero reserve owns nothing.
        var reserves = plan.Reserves
            .Where(reserve => reserve.Enabled && reserve.ItemId > 0 && reserve.ReserveUnits > 0)
            .GroupBy(reserve => new ListingItemKey(reserve.ItemId, reserve.Quality))
            .ToDictionary(group => group.Key, group => group.First());
        var keys = assignments.Select(assignment => new ListingItemKey(assignment.ItemId, assignment.Quality))
            .Concat(reserves.Keys)
            .Distinct()
            .ToArray();

        var refills = new Dictionary<Guid, (FieldEvidence<int> Refill, FieldEvidence<int> Unfilled, FieldEvidence<int> Blocked)>();
        var availableSlots = assignments.GroupBy(a => a.RetainerId).ToDictionary(g => g.Key, g =>
        {
            var observed = projection.Listings.Where(l => l.RetainerId == g.Key).ToArray();
            return Math.Max(0, ListingCapacity - observed.Length +
                SelectListingsToPull(observed, g.ToArray(), observed.Length + ListingCapacity).Count);
        });
        var spares = keys.ToDictionary(key => key, key => SpareUnits(projection, key));
        var remainingStock = keys.ToDictionary(key => key, key => spares[key].IsKnown ? spares[key].Value : 0);
        // Allocation is sequential, so one unknown assignment leaves two things unknown for every
        // later assignment: how much of that item's stock is left, and how much slot room its
        // retainer has left. Later assignments that depend on either are unknown too.
        const string unobserved = "Listings have not been observed for every planned retainer.";
        var uncertainStock = keys.Where(key => !spares[key].IsKnown)
            .ToDictionary(key => key, key => spares[key].UnknownReason ?? unobserved);
        var uncertainSlots = new Dictionary<ulong, string>();
        foreach (var assignment in assignments)
        {
            var key = new ListingItemKey(assignment.ItemId, assignment.Quality);
            var shortCount = counted[assignment.Id].Short;
            var reason = !shortCount.IsKnown ? shortCount.UnknownReason ?? unobserved
                : uncertainStock.GetValueOrDefault(key) ?? uncertainSlots.GetValueOrDefault(assignment.RetainerId);
            if (reason is not null)
            {
                uncertainStock.TryAdd(key, reason);
                uncertainSlots.TryAdd(assignment.RetainerId, reason);
                var unknown = Evidence.Unknown<int>(reason);
                refills[assignment.Id] = (unknown, unknown, unknown);
                continue;
            }
            var shortListings = counted[assignment.Id].Short.Value;
            var quantity = Math.Max(0, assignment.QuantityPerListing);
            var stockBacked = quantity == 0 ? 0 : Math.Min(shortListings, remainingStock[key] / quantity);
            var refill = Math.Min(stockBacked, availableSlots[assignment.RetainerId]);
            availableSlots[assignment.RetainerId] -= refill;
            remainingStock[key] -= refill * quantity;
            refills[assignment.Id] = (Evidence.Known(refill), Evidence.Known(shortListings - stockBacked),
                Evidence.Known(stockBacked - refill));
        }
        // Pulls are settled before item totals: a pulled listing lands in the player's inventory,
        // so its units count toward that item's stock after the run.
        var pullsByRetainer = assignments.GroupBy(assignment => assignment.RetainerId).ToDictionary(group => group.Key, group =>
        {
            var refillTotal = Sum(group.Select(assignment => refills[assignment.Id].Refill));
            var blockedTotal = Sum(group.Select(assignment => refills[assignment.Id].Blocked));
            return ListingsComplete(projection, group.Key) && refillTotal.IsKnown && blockedTotal.IsKnown
                ? SelectListingsToPull(projection.Listings.Where(l => l.RetainerId == group.Key).ToArray(), group.ToArray(),
                    refillTotal.Value + blockedTotal.Value)
                : [];
        });
        var items = new List<MarketRunItem>();
        foreach (var key in keys)
        {
            var itemAssignments = assignments.Where(assignment => assignment.ItemId == key.ItemId && assignment.Quality == key.Quality).ToArray();
            var spare = spares[key];
            var refillUnits = 0;
            var unfilledUnits = 0;
            var known = !uncertainStock.ContainsKey(key);
            if (known)
            {
                foreach (var assignment in itemAssignments)
                {
                    var perListing = assignment.QuantityPerListing;
                    var refill = refills[assignment.Id].Refill.Value;
                    refillUnits += refill * Math.Max(0, perListing);
                    unfilledUnits += refills[assignment.Id].Unfilled.Value * Math.Max(0, perListing);
                }
            }

            var unknownReason = uncertainStock.GetValueOrDefault(key) ?? unobserved;
            var reserve = reserves.GetValueOrDefault(key);
            var reserveUnits = reserve?.ReserveUnits ?? 0;
            var pulledQuality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
            var pulledUnits = pullsByRetainer.Values.SelectMany(pulls => pulls)
                .Where(pull => pull.Listing.ItemId == key.ItemId && pull.Listing.Quality == pulledQuality)
                .Sum(pull => pull.Listing.Quantity);
            var reserveAfterRun = known ? Evidence.Known(spare.Value - refillUnits + pulledUnits) : Evidence.Unknown<int>(unknownReason);
            var listingItem = listingEvaluation.Find(key.ItemId, key.Quality);
            items.Add(new(
                key.ItemId,
                ItemName(key, itemAssignments, reserve, listingItem, projection),
                key.Quality,
                itemAssignments.Sum(assignment => assignment.DesiredUnits),
                listingItem?.ListedUnits ?? ListedUnits(projection, key),
                spare,
                known ? Evidence.Known(refillUnits) : Evidence.Unknown<int>(unknownReason),
                known ? Evidence.Known(unfilledUnits) : Evidence.Unknown<int>(unknownReason),
                reserve,
                reserveUnits,
                reserveAfterRun,
                known
                    ? Evidence.Known(Math.Max(0, unfilledUnits + Math.Max(0, reserveUnits - (spare.Value - refillUnits)) - pulledUnits))
                    : Evidence.Unknown<int>(unknownReason)));
        }

        var retainers = assignments
            .GroupBy(assignment => assignment.RetainerId)
            .Select(group =>
            {
                var rows = group.Select(assignment =>
                {
                    var count = counted[assignment.Id];
                    var refill = refills[assignment.Id];
                    return new MarketRunAssignment(assignment, assignment.ListingCount, count.Exact, count.Reprice,
                        count.Short, refill.Refill, refill.Unfilled, refill.Blocked);
                }).ToArray();
                var name = group.Select(assignment => assignment.RetainerName).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ??
                           $"Retainer {group.Key}";
                var complete = ListingsComplete(projection, group.Key);
                var observed = projection.Listings.Where(l => l.RetainerId == group.Key).ToArray();
                var refillTotal = Sum(rows.Select(row => row.RefillListings));
                var blockedTotal = Sum(rows.Select(row => row.BlockedBySlotsListings));
                var pulls = pullsByRetainer[group.Key];
                var unknown = Evidence.Unknown<int>($"Listings for {name} have not been observed.");
                return new MarketRunRetainer(
                    group.Key,
                    name,
                    ListingsComplete(projection, group.Key),
                    rows,
                    rows.Sum(row => row.PlannedListings),
                    Sum(rows.Select(row => row.ExactListings)),
                    Sum(rows.Select(row => row.ShortListings)),
                    Sum(rows.Select(row => row.RefillListings)),
                    Sum(rows.Select(row => row.UnfilledListings)),
                    complete ? Evidence.Known(observed.Length) : unknown,
                    complete ? Evidence.Known(ListingCapacity - observed.Length) : unknown,
                    !complete ? unknown : refillTotal.IsKnown && blockedTotal.IsKnown ? Evidence.Known(pulls.Count) : refillTotal,
                    !complete ? unknown : blockedTotal,
                    pulls);
            })
            .ToArray();

        var orderedItems = items
            .OrderBy(item => item.ItemName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Quality)
            .ThenBy(item => item.ItemId)
            .ToArray();
        var craftQueue = orderedItems
            .Where(item => item.CraftUnits is { IsKnown: true, Value: > 0 })
            .Select(item => new MarketRunCraftLine(item.ItemId, item.ItemName, item.Quality, item.CraftUnits.Value))
            .ToArray();
        return new(plan.Id, plan.Revision, retainers, orderedItems, craftQueue);
    }

    private static (FieldEvidence<int> Exact, FieldEvidence<int> Reprice, FieldEvidence<int> Short) Count(
        ListingPlanAssignment assignment,
        ListingAssignmentEvaluation? match,
        bool listingsComplete)
    {
        if (!listingsComplete)
        {
            var unknown = Evidence.Unknown<int>($"Listings for {assignment.RetainerName} have not been observed.");
            return (unknown, unknown, unknown);
        }
        var exact = match?.ExactListings ?? 0;
        var reprice = match?.WrongPriceListings ?? 0;
        return (Evidence.Known(exact), Evidence.Known(reprice),
            Evidence.Known(Math.Max(0, assignment.ListingCount - exact - reprice - (match?.UnknownPriceListings ?? 0))));
    }

    // Same accessible stock ListingPlanEvaluator counts: player bags plus retainer inventories
    // (listed stock is excluded because listings are not inventory stacks).
    internal static FieldEvidence<int> SpareUnits(BrowserProjection projection, ListingItemKey key)
    {
        if (!projection.RetainerInventoryCompleteByScope.GetValueOrDefault(BrowserScope.AllKey))
            return Evidence.Unknown<int>("Retainer inventory has not been observed for every retainer.");
        var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
        var stacks = projection.FindItem(key.ItemId)?.Stacks ?? [];
        return Evidence.Known(stacks
            .Where(stack => stack.ScopeKind is BrowserScopeKind.Player or BrowserScopeKind.Retainer && stack.Quality == quality)
            .Sum(stack => stack.Quantity));
    }

    private static FieldEvidence<int> ListedUnits(BrowserProjection projection, ListingItemKey key)
    {
        if (!projection.RetainerListingsCompleteByScope.GetValueOrDefault(BrowserScope.AllKey))
            return Evidence.Unknown<int>("Listings have not been observed for every retainer.");
        var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
        return Evidence.Known(projection.Listings
            .Where(listing => listing.ItemId == key.ItemId && listing.Quality == quality)
            .Sum(listing => listing.Quantity));
    }

    private static bool ListingsComplete(BrowserProjection projection, ulong retainerId) =>
        projection.RetainerListingsCompleteByScope.GetValueOrDefault(BrowserScope.RetainerKey(retainerId));

    private static string ItemName(
        ListingItemKey key,
        IReadOnlyList<ListingPlanAssignment> assignments,
        ListingReserveRule? reserve,
        ListingPlanItemEvaluation? listingItem,
        BrowserProjection projection) =>
        assignments.Select(assignment => assignment.ItemName)
            .Append(reserve?.ItemName)
            .Append(listingItem?.ItemName)
            .Append(projection.FindItem(key.ItemId)?.ItemName)
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? $"Item {key.ItemId}";

    private static FieldEvidence<int> Sum(IEnumerable<FieldEvidence<int>> values)
    {
        var total = 0;
        foreach (var value in values)
        {
            if (!value.IsKnown)
                return Evidence.Unknown<int>(value.UnknownReason ?? "Part of this total is unknown.");
            total += value.Value;
        }
        return Evidence.Known(total);
    }
}
