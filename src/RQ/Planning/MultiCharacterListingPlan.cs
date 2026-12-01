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
/// Units of one plan item a source character's surplus covers for a short destination character, carried by the courier
/// before the destination's listing pass. <see cref="AboveReserveQuantity"/> is the part that came from the source's
/// stock beyond its own reserve; the rest is drawn from that reserve to fill the destination's unfilled listings, so it
/// moves craft need to the source instead of reducing it. <see cref="RetainerId"/>, when set, names the destination
/// retainer to deposit into; otherwise the units land in the destination's bags, ready to list.
/// <see cref="ListQuantity"/> is the part of <see cref="Quantity"/> the destination puts on the market board as it
/// arrives (supplied units fill its unfilled listings first); the rest is the destination's reserve share, which is kept
/// and so needs a storage home.
/// </summary>
public sealed record MultiCharacterSupplyTransfer(
    OwnerScope Source,
    OwnerScope Destination,
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    int Quantity,
    int AboveReserveQuantity,
    ulong? RetainerId = null,
    int ListQuantity = 0)
{
    public bool IsHq => Quality == ItemQualityPolicy.HqOnly;

    public CourierTransferItem ToCourierItem() => new(ItemId, ItemName, IsHq, Quantity, RetainerId);
}

/// <summary>
/// What one participating character lacks of one plan item after its own stock (listing refills, unfilled listings
/// and its reserve), and how much of that the planned supply transfers cover.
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

public sealed record MultiCharacterMarketRunPlan(
    Guid PlanId,
    long PlanRevision,
    IReadOnlyList<CharacterMarketRun> PerCharacterRuns,
    IReadOnlyList<MultiCharacterSupplyTransfer> SupplyTransfers,
    IReadOnlyList<MultiCharacterSupplyNeed> Needs,
    IReadOnlyList<OwnerScope> UnobservedCharacters)
{
    /// <summary>False when only one character runs and nothing needs to be couriered to it.</summary>
    public bool IsMultiCharacter => PerCharacterRuns.Count + UnobservedCharacters.Count > 1 || SupplyTransfers.Count != 0;

    /// <summary>False when a participating character is unobserved, or any run or need number is unknown.</summary>
    public bool IsComplete =>
        UnobservedCharacters.Count == 0 &&
        PerCharacterRuns.All(run => run.Run.IsComplete) &&
        Needs.All(need => need.NeedUnits.IsKnown);

    public CharacterMarketRun? RunFor(OwnerScope character) =>
        PerCharacterRuns.FirstOrDefault(run => ListingPlanCatalog.SameCharacter(run.Character, character));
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
/// Plans a market run of one Listing Plan across every character it lists on: one ordinary
/// <see cref="MarketRunPlanner.Evaluate"/> per character over that character's slice of the plan, plus the courier
/// supply transfers that move surplus plan stock to short characters first.
/// <para>
/// A character's surplus of an item is the stock it would still hold after its own run, less pulled listings (they
/// return only during that run, after supply), less what its own unfilled listings still need. Listings outrank
/// reserves plan-wide: stock beyond a source's reserve is given first, toward any need; its reserve then feeds only
/// other characters' unfilled listings, never their reserves. Supply
/// sources are the plan's <see cref="ListingPlan.SupplySources"/> in their order (their whole stock of plan items is
/// surplus unless they also list), then the other participating characters in plan order. Short characters are filled
/// in plan order; every transfer draws down its source's remaining surplus, so the same units are never promised
/// twice. Only the plan's own items are ever considered, and an unknown surplus or need never produces a transfer.
/// </para>
/// </summary>
public static class MultiCharacterMarketRunPlanner
{
    public static MultiCharacterMarketRunPlan Evaluate(
        ListingPlan plan,
        IReadOnlyDictionary<ulong, BrowserProjection> projectionsByCharacter)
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

        // Sources: configured supply sources first, then the other runs, each character once.
        var sources = new List<(OwnerScope Character, CharacterMarketRun? Run)>();
        foreach (var source in plan.SupplySources.Where(source => source is { HasStableIdentity: true }))
            if (!sources.Any(known => ListingPlanCatalog.SameCharacter(known.Character, source)))
                sources.Add((source, runs.FirstOrDefault(run => ListingPlanCatalog.SameCharacter(run.Character, source))));
        foreach (var run in runs)
            if (!sources.Any(known => ListingPlanCatalog.SameCharacter(known.Character, run.Character)))
                sources.Add((run.Character, run));

        var transfers = new List<MultiCharacterSupplyTransfer>();
        var needs = new List<MultiCharacterSupplyNeed>();
        foreach (var (key, name) in keys)
        {
            // Remaining surplus per source for this item, split into what lies beyond its reserve and what its reserve
            // holds; a source whose surplus is unknown promises nothing.
            var above = new int[sources.Count];
            var reserve = new int[sources.Count];
            for (var index = 0; index < sources.Count; index++)
                if (Surplus(sources[index].Character, sources[index].Run, key, Projection(sources[index].Character)) is { IsKnown: true } known)
                    (above[index], reserve[index]) = known.Value;
            foreach (var destination in runs)
            {
                var need = Need(destination.Run, key);
                if (need is { IsKnown: true, Value: 0 })
                    continue;
                var supplied = 0;
                if (need.IsKnown)
                {
                    var fromAbove = new int[sources.Count];
                    var fromReserve = new int[sources.Count];
                    // Stock beyond every source's reserve first, toward the whole need.
                    for (var index = 0; index < sources.Count && supplied < need.Value; index++)
                    {
                        if (above[index] <= 0 || ListingPlanCatalog.SameCharacter(sources[index].Character, destination.Character))
                            continue;
                        var quantity = Math.Min(above[index], need.Value - supplied);
                        above[index] -= quantity;
                        fromAbove[index] = quantity;
                        supplied += quantity;
                    }
                    // Then reserves, only toward the destination's unfilled listings (supplied units list first).
                    var listingNeed = ListingNeed(destination.Run, key);
                    for (var index = 0; index < sources.Count && supplied < listingNeed; index++)
                    {
                        if (reserve[index] <= 0 || ListingPlanCatalog.SameCharacter(sources[index].Character, destination.Character))
                            continue;
                        var quantity = Math.Min(reserve[index], listingNeed - supplied);
                        reserve[index] -= quantity;
                        fromReserve[index] = quantity;
                        supplied += quantity;
                    }
                    // Supplied units list first: every reserve-sourced unit is listed, and the stock beyond reserves
                    // covers what is left of the unfilled listings before any of it becomes the destination's reserve.
                    var listLeft = Math.Min(supplied, listingNeed) - fromReserve.Sum();
                    for (var index = 0; index < sources.Count; index++)
                        if (fromAbove[index] + fromReserve[index] > 0)
                        {
                            var listAbove = Math.Min(fromAbove[index], Math.Max(0, listLeft));
                            listLeft -= listAbove;
                            transfers.Add(new(sources[index].Character with { }, destination.Character with { }, key.ItemId, name,
                                key.Quality, fromAbove[index] + fromReserve[index], fromAbove[index], ListQuantity: fromReserve[index] + listAbove));
                        }
                }
                needs.Add(new(destination.Character, key.ItemId, name, key.Quality, need, supplied));
            }
        }
        return new(plan.Id, plan.Revision, runs, transfers, needs, unobserved);
    }

    /// <summary>
    /// Units of the item the character's own run cannot cover: its unfilled listings plus its reserve, less what it
    /// still holds after the run's refills (pulled listings included: they return during its own run).
    /// </summary>
    private static FieldEvidence<int> Need(MarketRunEvaluation run, ListingItemKey key)
    {
        if (run.Find(key.ItemId, key.Quality) is not { } item)
            return Evidence.Known(0);
        if (!item.UnfilledUnits.IsKnown || !item.ReserveAfterRun.IsKnown)
            return Evidence.Unknown<int>(item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason ?? "This item's stock is unknown.");
        return Evidence.Known(Math.Max(0, item.UnfilledUnits.Value + item.ReserveUnits - item.ReserveAfterRun.Value));
    }

    /// <summary>The unfilled-listing part of <see cref="Need"/>: what the character's own stock leaves of its unfilled listings.</summary>
    internal static int ListingNeed(MarketRunEvaluation run, ListingItemKey key) =>
        run.Find(key.ItemId, key.Quality) is { } item && item.UnfilledUnits.IsKnown && item.ReserveAfterRun.IsKnown
            ? Math.Max(0, item.UnfilledUnits.Value - item.ReserveAfterRun.Value)
            : 0;

    /// <summary>
    /// Units of the item the character can give away before its own run, split into (beyond its reserve, from its
    /// reserve): for a character that runs the plan, what its run leaves beyond its own unfilled listings, without the
    /// pulled listings that only return during that run; for a supply-only character (or one that does not run this
    /// item), its whole accessible stock of it, none of it reserve.
    /// </summary>
    private static FieldEvidence<(int Above, int Reserve)> Surplus(OwnerScope character, CharacterMarketRun? run, ListingItemKey key, BrowserProjection? projection)
    {
        if (run?.Run.Find(key.ItemId, key.Quality) is { } item)
        {
            if (!item.UnfilledUnits.IsKnown || !item.ReserveAfterRun.IsKnown)
                return Evidence.Unknown<(int, int)>(item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason ?? "This item's stock is unknown.");
            var quality = key.Quality == ItemQualityPolicy.HqOnly ? FfxivItemQuality.HQ : FfxivItemQuality.NQ;
            var pulled = run.Run.Retainers.SelectMany(retainer => retainer.ListingsToPull)
                .Where(pull => pull.Listing.ItemId == key.ItemId && pull.Listing.Quality == quality)
                .Sum(pull => pull.Listing.Quantity);
            var available = Math.Max(0, item.ReserveAfterRun.Value - pulled - item.UnfilledUnits.Value);
            var beyond = Math.Min(available, Math.Max(0, item.ReserveAfterRun.Value - item.UnfilledUnits.Value - item.ReserveUnits));
            return Evidence.Known((beyond, available - beyond));
        }
        if (projection is null)
            return Evidence.Unknown<(int, int)>($"{character.CharacterName} has not been observed on this client.");
        var spare = MarketRunPlanner.SpareUnits(projection, key);
        return spare.IsKnown
            ? Evidence.Known((spare.Value, 0))
            : Evidence.Unknown<(int, int)>(spare.UnknownReason ?? "This item's stock is unknown.");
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
