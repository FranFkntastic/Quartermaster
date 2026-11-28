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
/// before the destination's listing pass. <see cref="RetainerId"/>, when set, names the destination retainer to deposit
/// into; otherwise the units land in the destination's bags, ready to list.
/// </summary>
public sealed record MultiCharacterSupplyTransfer(
    OwnerScope Source,
    OwnerScope Destination,
    uint ItemId,
    string ItemName,
    ItemQualityPolicy Quality,
    int Quantity,
    ulong? RetainerId = null)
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
/// Plans a market run of one Listing Plan across every character it lists on: one ordinary
/// <see cref="MarketRunPlanner.Evaluate"/> per character over that character's slice of the plan, plus the courier
/// supply transfers that move surplus plan stock to short characters first.
/// <para>
/// A character's surplus of an item is the stock it would still hold after its own run, less pulled listings (they
/// return only during that run, after supply), less what its own unfilled listings and reserve still need. Supply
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
            // Remaining surplus per source for this item; a source whose surplus is unknown promises nothing.
            var surplus = new int[sources.Count];
            for (var index = 0; index < sources.Count; index++)
                surplus[index] = Surplus(sources[index].Character, sources[index].Run, key, Projection(sources[index].Character)) is { IsKnown: true } known
                    ? known.Value
                    : 0;
            foreach (var destination in runs)
            {
                var need = Need(destination.Run, key);
                if (need is { IsKnown: true, Value: 0 })
                    continue;
                var supplied = 0;
                if (need.IsKnown)
                    for (var index = 0; index < sources.Count && supplied < need.Value; index++)
                    {
                        if (surplus[index] <= 0 || ListingPlanCatalog.SameCharacter(sources[index].Character, destination.Character))
                            continue;
                        var quantity = Math.Min(surplus[index], need.Value - supplied);
                        surplus[index] -= quantity;
                        supplied += quantity;
                        transfers.Add(new(sources[index].Character with { }, destination.Character with { }, key.ItemId, name,
                            key.Quality, quantity));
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

    /// <summary>
    /// Units of the item the character can give away before its own run: for a character that runs the plan, what its
    /// run leaves beyond its own unfilled listings and reserve, without the pulled listings that only return during that
    /// run; for a supply-only character (or one that does not run this item), its whole accessible stock of it.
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
            return Evidence.Known(Math.Max(0, item.ReserveAfterRun.Value - pulled - item.UnfilledUnits.Value - item.ReserveUnits));
        }
        return projection is null
            ? Evidence.Unknown<int>($"{character.CharacterName} has not been observed on this client.")
            : MarketRunPlanner.SpareUnits(projection, key);
    }

    private static string ItemName(ListingPlan plan, ListingItemKey key, IReadOnlyList<CharacterMarketRun> runs) =>
        plan.Assignments.Where(assignment => assignment.ItemId == key.ItemId && assignment.Quality == key.Quality)
            .Select(assignment => assignment.ItemName)
            .Concat(plan.Reserves.Where(reserve => reserve.ItemId == key.ItemId && reserve.Quality == key.Quality).Select(reserve => reserve.ItemName))
            .Concat(runs.Select(run => run.Run.Find(key.ItemId, key.Quality)?.ItemName))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? $"Item {key.ItemId}";
}
