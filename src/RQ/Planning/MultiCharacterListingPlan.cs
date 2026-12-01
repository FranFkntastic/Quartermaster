using Franthropy.FFXIV.Filtering;
using Franthropy.Filtering.Evaluation;
using RQ.Courier;
using RQ.Domain;

namespace RQ.Planning;

/// <summary>One character's view of a plan: its slice of the plan evaluated against that character's own stock and listings.</summary>
public sealed record CharacterListingPlanEvaluation(OwnerScope Character, ListingPlanEvaluation Evaluation);

/// <summary>One item of a multi-character plan on one character.</summary>
public sealed record CharacterListingItemEvaluation(OwnerScope Character, ListingPlanItemEvaluation Item);

/// <summary>
/// One (item, quality) of a plan totalled over every character it lists on. A total is unknown when any character
/// that lists the item is unobserved or has an unknown part.
/// </summary>
public sealed record MultiCharacterListingItemEvaluation(
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    int DesiredUnits,
    FieldEvidence<int> ListedUnits,
    FieldEvidence<int> NeedUnits,
    FieldEvidence<int> MissingUnits,
    IReadOnlyList<CharacterListingItemEvaluation> Characters);

public sealed record MultiCharacterListingPlanEvaluation(
    Guid PlanId,
    long PlanRevision,
    IReadOnlyList<OwnerScope> Characters,
    IReadOnlyList<CharacterListingPlanEvaluation> PerCharacter,
    IReadOnlyList<OwnerScope> UnobservedCharacters,
    IReadOnlyList<MultiCharacterListingItemEvaluation> Items)
{
    public bool IsMultiCharacter => Characters.Count > 1;

    public MultiCharacterListingItemEvaluation? Find(uint itemId, ItemQualityPolicy quality) =>
        Items.FirstOrDefault(item => item.ItemId == itemId && item.Quality == quality);
}

/// <summary>
/// Evaluates one Listing Plan across every character it lists on. Each character's assignments are compared only with
/// that character's own <see cref="BrowserProjection"/> (keyed by <see cref="OwnerScope.LocalContentId"/>); the
/// per-character results are then totalled per item. Single-character callers keep using
/// <see cref="ListingPlanEvaluator.Evaluate"/>.
/// </summary>
public static class MultiCharacterListingPlanEvaluator
{
    public static MultiCharacterListingPlanEvaluation Evaluate(
        ListingPlan plan,
        IReadOnlyDictionary<ulong, BrowserProjection> projectionsByCharacter)
    {
        var characters = ListingPlanCatalog.ParticipatingCharacters(plan);
        var perCharacter = new List<CharacterListingPlanEvaluation>();
        var unobserved = new List<OwnerScope>();
        foreach (var character in characters)
        {
            if (projectionsByCharacter.GetValueOrDefault(character.LocalContentId ?? 0) is not { } projection)
            {
                unobserved.Add(character);
                continue;
            }
            perCharacter.Add(new(character, ListingPlanEvaluator.Evaluate(ListingPlanCatalog.ForCharacter(plan, character), projection)));
        }

        var enabled = plan.Assignments.Where(assignment => assignment.Enabled && assignment.ItemId > 0).ToArray();
        var keys = enabled.Select(assignment => new ListingItemKey(assignment.ItemId, assignment.Quality))
            .Concat(perCharacter.SelectMany(entry => entry.Evaluation.Items).Select(item => new ListingItemKey(item.ItemId, item.Quality)))
            .Distinct();
        var items = keys.Select(key =>
            {
                var rows = perCharacter
                    .Select(entry => entry.Evaluation.Find(key.ItemId, key.Quality) is { } item ? new CharacterListingItemEvaluation(entry.Character, item) : null)
                    .OfType<CharacterListingItemEvaluation>()
                    .ToArray();
                var keyAssignments = enabled.Where(assignment => assignment.ItemId == key.ItemId && assignment.Quality == key.Quality).ToArray();
                // An unobserved character that lists this item leaves every total of it unknown.
                var missing = unobserved.FirstOrDefault(character => keyAssignments.Any(assignment =>
                    ListingPlanCatalog.SameCharacter(assignment.EffectiveOwner(plan.Owner), character)));
                var reason = missing is null ? null : $"{missing.CharacterName} has not been observed on this client.";
                var name = keyAssignments.Select(assignment => assignment.ItemName)
                    .Concat(rows.Select(row => row.Item.ItemName))
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? $"Item {key.ItemId}";
                return new MultiCharacterListingItemEvaluation(
                    key.ItemId,
                    name,
                    key.Quality,
                    keyAssignments.Sum(assignment => assignment.DesiredUnits),
                    Total(rows.Select(row => row.Item.ListedUnits), reason),
                    Total(rows.Select(row => row.Item.NeedUnits), reason),
                    Total(rows.Select(row => row.Item.MissingUnits), reason),
                    rows);
            })
            .OrderBy(item => item.ItemName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Quality)
            .ThenBy(item => item.ItemId)
            .ToArray();
        return new(plan.Id, plan.Revision, characters, perCharacter, unobserved, items);
    }

    internal static FieldEvidence<int> Total(IEnumerable<FieldEvidence<int>> values, string? unknownReason = null)
    {
        if (unknownReason is not null)
            return Evidence.Unknown<int>(unknownReason);
        var total = 0;
        foreach (var value in values)
        {
            if (!value.IsKnown)
                return Evidence.Unknown<int>(value.UnknownReason ?? "Part of this total is unknown.");
            total = checked(total + value.Value);
        }
        return Evidence.Known(total);
    }
}

/// <summary>One character's market run: its slice of the plan (<see cref="ListingPlanCatalog.ForCharacter"/>) and the run over it.</summary>
public sealed record CharacterMarketRun(OwnerScope Character, ListingPlan Plan, MarketRunEvaluation Run);

/// <summary>
/// Units of one plan item a scope character's stock gives a destination character's unfilled listings, carried by the
/// courier before the destination's listing pass. The courier only ever feeds listings: a plan's reserve counts wherever
/// in its scope the units are, so no unit is moved to fill one. <see cref="RetainerId"/>, when set, names the destination
/// retainer to deposit into; otherwise the units land in the destination's bags, ready to list.
/// <see cref="ListQuantity"/> is the part of <see cref="Quantity"/> the destination puts on the market board as it
/// arrives; the planner sets it to the whole quantity, and any rest would be a reserve share that needs a storage home.
/// </summary>
public sealed record MultiCharacterSupplyTransfer(
    OwnerScope Source,
    OwnerScope Destination,
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    int Quantity,
    ulong? RetainerId = null,
    int ListQuantity = 0)
{
    public bool IsHq => Quality == ItemQualityPolicy.HqOnly;

    public CourierTransferItem ToCourierItem() => new(ItemId, ItemName, IsHq, Quantity, RetainerId);
}

/// <summary>
/// What one listing character's own stock leaves of its unfilled listings of one plan item, and how much of that the
/// planned supply transfers cover. Reserves are plan-wide (<see cref="MultiCharacterScopeItem"/>), never a character's need.
/// </summary>
public sealed record MultiCharacterSupplyNeed(
    OwnerScope Character,
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    FieldEvidence<int> NeedUnits,
    int SuppliedUnits)
{
    public FieldEvidence<int> UncoveredUnits => NeedUnits.IsKnown
        ? Evidence.Known(Math.Max(0, NeedUnits.Value - SuppliedUnits))
        : NeedUnits;
}

/// <summary>
/// One plan item across the plan's whole scope once the run has landed: the plan-wide reserve, the units every scope
/// character still holds of it after listings take what they need (bags and retainers, listed units excluded, pulled
/// listings included since they return during their character's run), and what must be crafted to cover the listings
/// the scope cannot fill and the reserve it cannot keep, counted once. <see cref="HeldAfterRun"/> and
/// <see cref="CraftUnits"/> are unknown while any scope character's stock of the item is unobserved or incomplete.
/// </summary>
public sealed record MultiCharacterScopeItem(
    uint ItemId,
    ItemQualityPolicy Quality,
    ListingReserveRule? Reserve,
    int ReserveUnits,
    FieldEvidence<int> HeldAfterRun,
    FieldEvidence<int> CraftUnits);

public sealed record MultiCharacterMarketRunPlan(
    Guid PlanId,
    long PlanRevision,
    IReadOnlyList<CharacterMarketRun> PerCharacterRuns,
    IReadOnlyList<MultiCharacterSupplyTransfer> SupplyTransfers,
    IReadOnlyList<MultiCharacterSupplyNeed> Needs,
    IReadOnlyList<OwnerScope> UnobservedCharacters)
{
    /// <summary>Scope characters that list nothing and have never been observed on this client: their stock is unknown.</summary>
    public IReadOnlyList<OwnerScope> UnobservedScope { get; init; } = [];

    /// <summary>Every plan item's plan-wide reserve and craft, over the whole scope.</summary>
    public IReadOnlyList<MultiCharacterScopeItem> ScopeItems { get; init; } = [];

    /// <summary>False when only one character runs and nothing needs to be couriered to it.</summary>
    public bool IsMultiCharacter => PerCharacterRuns.Count + UnobservedCharacters.Count > 1 || SupplyTransfers.Count != 0;

    /// <summary>False when a scope character is unobserved, or any run, need or plan-wide number is unknown.</summary>
    public bool IsComplete =>
        UnobservedCharacters.Count == 0 && UnobservedScope.Count == 0 &&
        PerCharacterRuns.All(run => run.Run.IsComplete) &&
        Needs.All(need => need.NeedUnits.IsKnown) &&
        ScopeItems.All(item => item.CraftUnits.IsKnown);

    public CharacterMarketRun? RunFor(OwnerScope character) =>
        PerCharacterRuns.FirstOrDefault(run => ListingPlanCatalog.SameCharacter(run.Character, character));

    public MultiCharacterScopeItem? ScopeItem(uint itemId, ItemQualityPolicy quality) =>
        ScopeItems.FirstOrDefault(item => item.ItemId == itemId && item.Quality == quality);
}

/// <summary>
/// One character's run before and after the supply leg lands (<see cref="MultiCharacterMarketRunPlanner.PostSupply"/>).
/// What <see cref="After"/> lists beyond <see cref="Before"/> is courier-fed; the rest comes from the character's own stock.
/// </summary>
public sealed record CharacterPostSupplyRun(OwnerScope Character, ListingPlan Plan, MarketRunEvaluation Before, MarketRunEvaluation After)
{
    /// <summary>Listings the retainer posts from courier-delivered units; zero for a retainer this character does not plan.</summary>
    public int CourierListings(ulong retainerId)
    {
        if (After.Retainers.FirstOrDefault(r => r.RetainerId == retainerId) is not { RefillListings.IsKnown: true } after) return 0;
        var before = Before.Retainers.FirstOrDefault(r => r.RetainerId == retainerId)?.Assignments
            .ToDictionary(a => a.Assignment.Id, a => a.RefillListings is { IsKnown: true } refill ? refill.Value : 0) ?? [];
        var courier = after.Assignments.Sum(a => a.RefillListings is { IsKnown: true } refill
            ? Math.Max(0, refill.Value - before.GetValueOrDefault(a.Assignment.Id)) : 0);
        return Math.Min(courier, after.RefillListings.Value);
    }

    /// <summary>Listings the retainer posts from this character's own stock.</summary>
    public int LocalListings(ulong retainerId) =>
        After.Retainers.FirstOrDefault(r => r.RetainerId == retainerId) is { RefillListings: { IsKnown: true } refill }
            ? Math.Max(0, refill.Value - CourierListings(retainerId))
            : 0;

    /// <summary>Units of the item this character lists from courier-delivered stock.</summary>
    public int CourierUnits(uint itemId, ItemQualityPolicy quality) =>
        After.Find(itemId, quality) is { RefillUnits: { IsKnown: true } after }
            ? Math.Max(0, after.Value - (Before.Find(itemId, quality)?.RefillUnits is { IsKnown: true } before ? before.Value : 0))
            : 0;

    /// <summary>Units of the item this character lists from its own stock.</summary>
    public int LocalUnits(uint itemId, ItemQualityPolicy quality) =>
        After.Find(itemId, quality) is { RefillUnits: { IsKnown: true } after } ? Math.Max(0, after.Value - CourierUnits(itemId, quality)) : 0;

    public int ToListListings => After.Retainers.Sum(r => r.RefillListings is { IsKnown: true } refill ? refill.Value : 0);
    public int CourierToListListings => After.Retainers.Sum(r => CourierListings(r.RetainerId));
}

/// <summary>Every participating character's post-supply run, and the transfers that feed them.</summary>
public sealed record MultiCharacterPostSupply(IReadOnlyList<CharacterPostSupplyRun> Runs, IReadOnlyList<MultiCharacterSupplyTransfer> Transfers)
{
    public CharacterPostSupplyRun? RunFor(OwnerScope character) =>
        Runs.FirstOrDefault(run => ListingPlanCatalog.SameCharacter(run.Character, character));

    public CharacterPostSupplyRun? RunForRetainer(ulong retainerId) =>
        Runs.FirstOrDefault(run => run.After.Retainers.Any(r => r.RetainerId == retainerId));

    public IEnumerable<MultiCharacterSupplyTransfer> Outbound(OwnerScope source, uint itemId, ItemQualityPolicy quality) =>
        Transfers.Where(t => t.ItemId == itemId && t.Quality == quality && ListingPlanCatalog.SameCharacter(t.Source, source));

    public IEnumerable<MultiCharacterSupplyTransfer> Inbound(OwnerScope destination) =>
        Transfers.Where(t => ListingPlanCatalog.SameCharacter(t.Destination, destination));
}

/// <summary>
/// Plans a market run of one Listing Plan across its scope (<see cref="ListingPlanCatalog.Scope"/>): one ordinary
/// <see cref="MarketRunPlanner.Evaluate"/> per listing character over that character's slice of the plan, the courier
/// supply transfers that feed short listings from stock elsewhere in scope, and every item's plan-wide reserve and craft.
/// <para>
/// Listings outrank reserves plan-wide. A listing character's need is only what its own stock leaves of its unfilled
/// listings; the courier fills it from what every other scope character can give: a listing character's stock beyond its
/// own unfilled listings (pulled listings excluded, they return only during its own run), or a scope character's whole
/// stock when it does not list the item. Units outside the item's placement homes are drawn first, then units at those
/// homes, each in source order (characters added to the scope first, then the listing characters in plan order, then the
/// owner), so homed reserve stays put. Every transfer draws down its source, so the same units are never promised
/// twice, and an unknown stock or need never produces a transfer. The reserve is then whatever the whole scope still
/// holds: stock already in scope stays where it is, and craft covers only the plan-wide shortfall.
/// </para>
/// </summary>
public static class MultiCharacterMarketRunPlanner
{
    /// <param name="placements">The placement catalog: the plan owner's rule for an item names its homes, whose units are
    /// drawn for listings only after every other unit in scope. Null treats every unit alike.</param>
    public static MultiCharacterMarketRunPlan Evaluate(
        ListingPlan plan,
        IReadOnlyDictionary<ulong, BrowserProjection> projectionsByCharacter,
        IReadOnlyList<ItemPlacementRule>? placements = null)
    {
        var characters = ListingPlanCatalog.ParticipatingCharacters(plan).ToList();
        // The owner's slice carries the reserves: an owner that only keeps reserves still runs.
        if (MarketRunPlanner.PlanItems(ListingPlanCatalog.ForCharacter(plan, plan.Owner)).Count != 0 &&
            !characters.Any(character => ListingPlanCatalog.SameCharacter(character, plan.Owner)))
            characters.Insert(0, plan.Owner);

        BrowserProjection? Projection(OwnerScope character) => projectionsByCharacter.GetValueOrDefault(character.LocalContentId ?? 0);

        var runs = new List<CharacterMarketRun>();
        var unobserved = new List<OwnerScope>();
        var singleCharacter = !ListingPlanCatalog.IsMultiCharacter(plan);
        foreach (var character in characters)
        {
            if (Projection(character) is not { } projection)
            {
                unobserved.Add(character);
                continue;
            }
            // A plan that lists only on its owner runs exactly as before: the plan itself, not a slice of it.
            var slice = singleCharacter && ListingPlanCatalog.SameCharacter(character, plan.Owner)
                ? plan
                : ListingPlanCatalog.ForCharacter(plan, character);
            runs.Add(new(character, slice, MarketRunPlanner.Evaluate(slice, projection)));
        }

        var keys = MarketRunPlanner.PlanItems(plan)
            .Select(key => (Key: key, Name: ItemName(plan, key, runs)))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Key.Quality)
            .ThenBy(entry => entry.Key.ItemId)
            .ToArray();

        // Sources: every scope character once, those added to the scope first, then the runs, then the rest of the scope.
        var sources = new List<(OwnerScope Character, CharacterMarketRun? Run)>();
        void AddSource(OwnerScope character)
        {
            if (!sources.Any(known => ListingPlanCatalog.SameCharacter(known.Character, character)))
                sources.Add((character, runs.FirstOrDefault(run => ListingPlanCatalog.SameCharacter(run.Character, character))));
        }
        foreach (var source in plan.ScopeCharacters.Where(source => source is { HasStableIdentity: true }))
            AddSource(source);
        foreach (var run in runs)
            AddSource(run.Character);
        foreach (var character in ListingPlanCatalog.Scope(plan))
            AddSource(character);
        // A scope character that lists nothing and was never observed: its stock is unknown, never zero.
        var unobservedScope = sources
            .Where(source => source.Run is null && Projection(source.Character) is null &&
                             !unobserved.Any(known => ListingPlanCatalog.SameCharacter(known, source.Character)))
            .Select(source => source.Character)
            .ToArray();

        var transfers = new List<MultiCharacterSupplyTransfer>();
        var needs = new List<MultiCharacterSupplyNeed>();
        foreach (var (key, name) in keys)
        {
            // What each source can give, split into units outside the item's homes and units at them.
            var homes = HomeRetainers(placements, plan.Owner, key);
            var loose = new int[sources.Count];
            var homed = new int[sources.Count];
            for (var index = 0; index < sources.Count; index++)
            {
                var projection = Projection(sources[index].Character);
                if (Surplus(sources[index].Character, sources[index].Run, key, projection) is not { IsKnown: true } known)
                    continue;
                homed[index] = Math.Min(known.Value, HomedUnits(projection, key, homes));
                loose[index] = known.Value - homed[index];
            }
            foreach (var destination in runs)
            {
                var need = ListingNeedEvidence(destination.Run, key);
                if (need is { IsKnown: true, Value: 0 })
                    continue;
                var supplied = 0;
                if (need.IsKnown)
                {
                    var given = new int[sources.Count];
                    foreach (var pool in new[] { loose, homed })
                        for (var index = 0; index < sources.Count && supplied < need.Value; index++)
                        {
                            if (pool[index] <= 0 || ListingPlanCatalog.SameCharacter(sources[index].Character, destination.Character))
                                continue;
                            var quantity = Math.Min(pool[index], need.Value - supplied);
                            pool[index] -= quantity;
                            given[index] += quantity;
                            supplied += quantity;
                        }
                    // Every supplied unit fills an unfilled listing, so all of it is listed on arrival.
                    for (var index = 0; index < sources.Count; index++)
                        if (given[index] > 0)
                            transfers.Add(new(sources[index].Character with { }, destination.Character with { }, key.ItemId, name,
                                key.Quality, given[index], ListQuantity: given[index]));
                }
                needs.Add(new(destination.Character, key.ItemId, name, key.Quality, need, supplied));
            }
        }
        var planned = new MultiCharacterMarketRunPlan(plan.Id, plan.Revision, runs, transfers, needs, unobserved)
        {
            UnobservedScope = unobservedScope,
        };
        var post = PostSupply(planned, projectionsByCharacter);
        return planned with
        {
            ScopeItems = keys.Select(entry => ScopeItem(plan, entry.Key, sources.Select(source => source.Character).ToArray(),
                unobserved, post, projectionsByCharacter)).ToArray(),
        };
    }

    /// <summary>
    /// One item over the whole scope once the supply leg and every listing pass have landed: what each scope character
    /// still holds (a listing character's post-supply run; any other character's stock less what the courier takes),
    /// and the craft that covers the unfilled listings plus the plan-wide reserve shortfall, counted once.
    /// <para>
    /// A listing character that is unobserved, or whose listings or stock of the item are unknown, leaves the item unknown:
    /// its unfilled listings could be anything. A character that does not list the item and whose stock is unobserved or
    /// incomplete only ever adds units (the courier never draws on unknown stock), so the observed figures are a floor:
    /// when they already cover the listings and the reserve, the item is known (held is at least that, craft is 0);
    /// otherwise it is unknown, naming the character whose stock could cover the rest.
    /// </para>
    /// </summary>
    private static MultiCharacterScopeItem ScopeItem(ListingPlan plan, ListingItemKey key, IReadOnlyList<OwnerScope> scope,
        IReadOnlyList<OwnerScope> unobserved, MultiCharacterPostSupply post, IReadOnlyDictionary<ulong, BrowserProjection> projections)
    {
        var reserve = plan.Reserves.FirstOrDefault(rule => rule.Enabled && rule.ItemId == key.ItemId && rule.Quality == key.Quality && rule.ReserveUnits > 0);
        var reserveUnits = reserve?.ReserveUnits ?? 0;
        string? reason = unobserved.FirstOrDefault() is { } missing ? $"{missing.CharacterName} has not been observed on this client." : null;
        var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
        long held = 0, unfilled = 0, pulled = 0;
        // Set when a non-listing character's stock is unknown: the observed figures are then only a floor.
        string? floorOnly = null;
        foreach (var character in scope)
        {
            if (reason is not null) break;
            if (post.RunFor(character)?.After is { } run && run.Find(key.ItemId, key.Quality) is { } item)
            {
                if (!item.ReserveAfterRun.IsKnown || !item.UnfilledUnits.IsKnown)
                {
                    reason = $"{character.CharacterName}: {item.ReserveAfterRun.UnknownReason ?? item.UnfilledUnits.UnknownReason ?? "this item's stock is unknown."}";
                    break;
                }
                held += item.ReserveAfterRun.Value;
                unfilled += item.UnfilledUnits.Value;
                pulled += run.Retainers.SelectMany(retainer => retainer.ListingsToPull)
                    .Where(pull => pull.Listing.ItemId == key.ItemId && pull.Listing.Quality == quality)
                    .Sum(pull => pull.Listing.Quantity);
                continue;
            }
            // A character that does not list the item keeps its whole stock of it, less what the courier takes away.
            if (projections.GetValueOrDefault(character.LocalContentId ?? 0) is not { } projection)
            {
                floorOnly ??= $"{character.CharacterName} has not been observed on this client.";
                continue;
            }
            var spare = MarketRunPlanner.SpareUnits(projection, key);
            if (!spare.IsKnown)
            {
                floorOnly ??= $"{character.CharacterName}: {spare.UnknownReason ?? "this item's stock is unknown."}";
                continue;
            }
            held += spare.Value - post.Outbound(character, key.ItemId, key.Quality).Sum(transfer => transfer.Quantity)
                    + post.Inbound(character).Where(t => t.ItemId == key.ItemId && t.Quality == key.Quality).Sum(t => t.Quantity);
        }
        if (reason is not null)
            return new(key.ItemId, key.Quality, reserve, reserveUnits, Evidence.Unknown<int>(reason), Evidence.Unknown<int>(reason));
        // As one character's run counts it: unfilled listings plus the reserve the remaining stock cannot keep, less the
        // pulled listings that come back.
        var craft = Math.Max(0, unfilled + Math.Max(0, reserveUnits - (held - pulled)) - pulled);
        if (floorOnly is not null && craft > 0)
            return new(key.ItemId, key.Quality, reserve, reserveUnits, Evidence.Unknown<int>(floorOnly), Evidence.Unknown<int>(floorOnly));
        return new(key.ItemId, key.Quality, reserve, reserveUnits, Evidence.Known((int)Math.Min(held, int.MaxValue)),
            Evidence.Known((int)Math.Min(craft, int.MaxValue)));
    }

    /// <summary>The item's home retainers: the plan owner's placement rule for it (one chain per plan item).</summary>
    private static IReadOnlySet<ulong> HomeRetainers(IReadOnlyList<ItemPlacementRule>? placements, OwnerScope owner, ListingItemKey key) =>
        placements is null ? new HashSet<ulong>()
            : (PlacementCatalog.Find(placements, owner, key.ItemId, key.Quality)?.Homes ?? []).Select(home => home.RetainerId).ToHashSet();

    /// <summary>Units of the item a character holds in its home retainers.</summary>
    private static int HomedUnits(BrowserProjection? projection, ListingItemKey key, IReadOnlySet<ulong> homes)
    {
        if (projection is null || homes.Count == 0) return 0;
        var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
        return projection.FindItem(key.ItemId)?.Stacks
            .Where(stack => stack.ScopeKind == BrowserScopeKind.Retainer && stack.RetainerId is { } id && homes.Contains(id) && stack.Quality == quality)
            .Sum(stack => stack.Quantity) ?? 0;
    }

    /// <summary><see cref="ListingNeed"/> as evidence: unknown when the character's stock or listings of the item are.</summary>
    private static FieldEvidence<int> ListingNeedEvidence(MarketRunEvaluation run, ListingItemKey key)
    {
        if (run.Find(key.ItemId, key.Quality) is not { } item)
            return Evidence.Known(0);
        if (!item.UnfilledUnits.IsKnown || !item.ReserveAfterRun.IsKnown)
            return Evidence.Unknown<int>(item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason ?? "This item's stock is unknown.");
        return Evidence.Known(ListingNeed(run, key));
    }

    /// <summary>What the character's own stock leaves of its unfilled listings of the item, in units.</summary>
    internal static int ListingNeed(MarketRunEvaluation run, ListingItemKey key) =>
        run.Find(key.ItemId, key.Quality) is { } item && item.UnfilledUnits.IsKnown && item.ReserveAfterRun.IsKnown
            ? Math.Max(0, item.UnfilledUnits.Value - item.ReserveAfterRun.Value)
            : 0;

    /// <summary>
    /// Units of the item the character can give away before its own run: for a character that lists it, what its run
    /// leaves beyond its own unfilled listings, without the pulled listings that only return during that run; for any
    /// other scope character (or one that does not list this item), its whole accessible stock of it.
    /// </summary>
    private static FieldEvidence<int> Surplus(OwnerScope character, CharacterMarketRun? run, ListingItemKey key, BrowserProjection? projection)
    {
        if (run?.Run.Find(key.ItemId, key.Quality) is { } item)
        {
            if (!item.UnfilledUnits.IsKnown || !item.ReserveAfterRun.IsKnown)
                return Evidence.Unknown<int>(item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason ?? "This item's stock is unknown.");
            var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
            var pulled = run.Run.Retainers.SelectMany(retainer => retainer.ListingsToPull)
                .Where(pull => pull.Listing.ItemId == key.ItemId && pull.Listing.Quality == quality)
                .Sum(pull => pull.Listing.Quantity);
            return Evidence.Known(Math.Max(0, item.ReserveAfterRun.Value - pulled - item.UnfilledUnits.Value));
        }
        if (projection is null)
            return Evidence.Unknown<int>($"{character.CharacterName} has not been observed on this client.");
        return MarketRunPlanner.SpareUnits(projection, key);
    }

    /// <summary>
    /// Every participating character's run as it will look once the supply leg has landed: each character's slice
    /// re-evaluated over its projection with the planned transfers applied (inbound units added to its bags, outbound
    /// units taken from its stock). Listing allocation, slot room, reserves and craft therefore follow
    /// <see cref="MarketRunPlanner.Evaluate"/> exactly, and a unit promised to the courier is never also promised to
    /// its source's reserve or stow. A plan without transfers projects to its own runs.
    /// </summary>
    public static MultiCharacterPostSupply PostSupply(MultiCharacterMarketRunPlan plan,
        IReadOnlyDictionary<ulong, BrowserProjection> projectionsByCharacter)
    {
        var runs = plan.PerCharacterRuns.Select(run =>
        {
            var delta = new Dictionary<ListingItemKey, int>();
            foreach (var transfer in plan.SupplyTransfers)
            {
                var key = new ListingItemKey(transfer.ItemId, transfer.Quality);
                if (ListingPlanCatalog.SameCharacter(transfer.Destination, run.Character))
                    delta[key] = delta.GetValueOrDefault(key) + transfer.Quantity;
                if (ListingPlanCatalog.SameCharacter(transfer.Source, run.Character))
                    delta[key] = delta.GetValueOrDefault(key) - transfer.Quantity;
            }
            var after = delta.Values.All(value => value == 0) ||
                        projectionsByCharacter.GetValueOrDefault(run.Character.LocalContentId ?? 0) is not { } projection
                ? run.Run
                : MarketRunPlanner.Evaluate(run.Plan, WithStock(projection, delta, plan.SupplyTransfers));
            return new CharacterPostSupplyRun(run.Character, run.Plan, run.Run, after);
        }).ToArray();
        return new(runs, plan.SupplyTransfers);
    }

    /// <summary>The projection with <paramref name="delta"/> units per item added to its bags (positive) or taken from its stock (negative).</summary>
    private static BrowserProjection WithStock(BrowserProjection projection, IReadOnlyDictionary<ListingItemKey, int> delta,
        IReadOnlyList<MultiCharacterSupplyTransfer> transfers)
    {
        var items = projection.Items.ToDictionary(item => item.ItemId);
        foreach (var (key, units) in delta.Where(entry => entry.Value != 0))
        {
            var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
            var name = items.GetValueOrDefault(key.ItemId)?.ItemName ??
                       transfers.FirstOrDefault(t => t.ItemId == key.ItemId)?.ItemName ?? $"Item {key.ItemId}";
            var stacks = items.GetValueOrDefault(key.ItemId)?.Stacks.ToList() ?? [];
            if (units > 0)
                stacks.Add(new StockStack(BrowserScope.PlayerKey, BrowserScopeKind.Player, null, projection.Owner.CharacterName,
                    "Courier", null, key.ItemId, name, units, quality, null));
            else
            {
                // Bags first, then retainers: only the total the planner counts matters here.
                var take = -units;
                for (var index = 0; index < stacks.Count && take > 0; index++)
                {
                    var stack = stacks[index];
                    if (stack.Quality != quality || stack.ScopeKind is not (BrowserScopeKind.Player or BrowserScopeKind.Retainer)) continue;
                    var taken = Math.Min(take, stack.Quantity);
                    stacks[index] = stack with { Quantity = stack.Quantity - taken };
                    take -= taken;
                }
                stacks.RemoveAll(stack => stack.Quantity <= 0);
            }
            items[key.ItemId] = new StockGroup(key.ItemId, name, stacks, items.GetValueOrDefault(key.ItemId)?.Definition);
        }
        return new BrowserProjection
        {
            RetainerStock = projection.RetainerStock,
            Scopes = projection.Scopes,
            Items = items.Values.ToArray(),
            Listings = projection.Listings,
            Owner = projection.Owner,
            RetainerInventoryCompleteByScope = projection.RetainerInventoryCompleteByScope,
            RetainerListingsCompleteByScope = projection.RetainerListingsCompleteByScope,
        };
    }

    private static string ItemName(ListingPlan plan, ListingItemKey key, IReadOnlyList<CharacterMarketRun> runs) =>
        plan.Assignments.Where(assignment => assignment.ItemId == key.ItemId && assignment.Quality == key.Quality)
            .Select(assignment => assignment.ItemName)
            .Concat(plan.Reserves.Where(reserve => reserve.ItemId == key.ItemId && reserve.Quality == key.Quality).Select(reserve => reserve.ItemName))
            .Concat(runs.Select(run => run.Run.Find(key.ItemId, key.Quality)?.ItemName))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? $"Item {key.ItemId}";
}
