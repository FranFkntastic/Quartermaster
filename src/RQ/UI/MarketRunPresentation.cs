using Franthropy.Filtering.Evaluation;
using RQ.Domain;
using RQ.Operations;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

internal static class MarketRunPresentation
{
    // Disabled reserve-only rules remain reachable for re-enabling or removal, but add no demand.
    internal static IReadOnlyList<MarketRunItem> DisplayItems(MarketRunEvaluation run, ListingPlanDraft draft) =>
        run.Items.Concat(draft.Reserves.Where(r => !r.Enabled && run.Find(r.ItemId, r.Quality) is null)
            .Select(r => new MarketRunItem(r.ItemId, r.ItemName, r.Quality, 0,
                Evidence.Unknown<int>("Reserve disabled"), Evidence.Unknown<int>("Reserve disabled"),
                Evidence.Known(0), Evidence.Known(0), r, 0, Evidence.Unknown<int>("Reserve disabled"), Evidence.Known(0))))
            .OrderBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Quality).ToArray();

    internal static ListingPlan PlanView(ListingPlanDraft draft) => new()
    {
        Id = draft.PlanId, Revision = draft.SourceRevision, Owner = draft.Owner, Name = draft.Name,
        Assignments = draft.Assignments.Select(ListingPlanCatalog.Copy).ToList(),
        Reserves = draft.Reserves.Select(ListingPlanCatalog.Copy).ToList(),
        ScopeCharacters = draft.ScopeCharacters.Select(source => source with { }).ToList(),
    };

    /// <summary>
    /// The logged-in character's live projection, and every other scope character's last observed one (cached by the
    /// courier session per planning revision; nothing here reads storage).
    /// </summary>
    internal static IReadOnlyDictionary<ulong, BrowserProjection> Projections(QuartermasterRuntimeSnapshot runtime, CourierSession? courier, ListingPlan plan)
    {
        var projections = new Dictionary<ulong, BrowserProjection>();
        if (runtime.Owner.LocalContentId is { } here) projections[here] = runtime.Browser;
        if (courier is null) return projections;
        foreach (var character in ListingPlanCatalog.Scope(plan))
            if (character.LocalContentId is { } id && !projections.ContainsKey(id) && courier.Stock(runtime, character) is { } projection)
                projections[id] = projection;
        return projections;
    }

    /// <summary>
    /// One evaluation over every character of a multi-character plan, after the supply leg lands: every character's
    /// retainers, and each item totalled across them, from <paramref name="post"/> so listings reflect the courier
    /// transfers (a unit moved is counted once, at its destination). Reserve and craft are plan-wide
    /// (<see cref="MultiCharacterMarketRunPlan.ScopeItems"/>): what the whole scope still holds after the run, and the one
    /// shortfall of listings and reserve together. The logged-in character's stow and move figures come from
    /// <paramref name="owner"/>. Items an unobserved character lists add that character's planned units and leave their
    /// listed and stock figures unknown.
    /// </summary>
    internal static MarketRunEvaluation Combine(ListingPlan plan, MultiCharacterMarketRunPlan multi, MultiCharacterPostSupply post,
        MarketRunEvaluation owner, OwnerScope? local = null)
    {
        // `owner` is the logged-in character's run: the plan owner's unless a participant opened a shared plan.
        var here = local ?? plan.Owner;
        var runs = post.Runs.Select(run => run.After).ToList();
        if (!multi.PerCharacterRuns.Any(run => ListingPlanCatalog.SameCharacter(run.Character, here))) runs.Insert(0, owner);
        var unobserved = new Dictionary<(uint, ItemQualityPolicy), (int Units, string? Reason)>();
        foreach (var character in multi.UnobservedCharacters)
            foreach (var a in plan.Assignments.Where(a => a.Enabled && a.ItemId > 0 && ListingPlanCatalog.SameCharacter(a.EffectiveOwner(plan.Owner), character)))
            {
                var key = (a.ItemId, a.Quality);
                var prior = unobserved.GetValueOrDefault(key);
                unobserved[key] = (prior.Units + a.DesiredUnits, prior.Reason ?? $"{character.CharacterName} has not been observed on this client.");
            }
        const string NotPlanned = "This item is not in the plan's scope.";
        FieldEvidence<int> Held(MultiCharacterScopeItem? scope) => scope?.HeldAfterRun ?? Evidence.Unknown<int>(NotPlanned);
        FieldEvidence<int> Craft(MultiCharacterScopeItem? scope) => scope?.CraftUnits ?? Evidence.Unknown<int>(NotPlanned);
        var items = runs.SelectMany(run => run.Items).GroupBy(i => (i.ItemId, i.Quality)).Select(g =>
        {
            var first = g.First();
            var missing = unobserved.TryGetValue(g.Key, out var gap) ? gap.Reason : null;
            var scope = multi.ScopeItem(g.Key.ItemId, g.Key.Quality);
            return new MarketRunItem(first.ItemId, first.ItemName, first.Quality, g.Sum(i => i.PlannedUnits) + gap.Units,
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.ListedUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.SpareUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.RefillUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.UnfilledUnits), missing),
                scope?.Reserve, scope?.ReserveUnits ?? 0, Held(scope), Craft(scope));
        }).ToList();
        // An item no observed character runs still has its row: planned units, its plan-wide figures, nothing else known yet.
        foreach (var scope in multi.ScopeItems.Where(s => items.All(i => (i.ItemId, i.Quality) != (s.ItemId, s.Quality))))
        {
            var key = (scope.ItemId, scope.Quality);
            var (units, reason) = unobserved.GetValueOrDefault(key);
            reason ??= scope.HeldAfterRun.UnknownReason ?? "Not observed on this client.";
            var name = plan.Assignments.Where(a => (a.ItemId, a.Quality) == key).Select(a => a.ItemName)
                .Concat(plan.Reserves.Where(r => (r.ItemId, r.Quality) == key).Select(r => r.ItemName))
                .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? $"Item {scope.ItemId}";
            items.Add(new MarketRunItem(scope.ItemId, name, scope.Quality, units, Evidence.Unknown<int>(reason), Evidence.Unknown<int>(reason),
                Evidence.Unknown<int>(reason), Evidence.Unknown<int>(reason), scope.Reserve, scope.ReserveUnits, scope.HeldAfterRun, scope.CraftUnits));
        }
        var craft = items.Where(i => i.CraftUnits is { IsKnown: true, Value: > 0 })
            .Select(i => new MarketRunCraftLine(i.ItemId, i.ItemName, i.Quality, i.CraftUnits.Value))
            .OrderBy(l => l.ItemName, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Quality)
            .ToArray();
        return new MarketRunEvaluation(plan.Id, plan.Revision, runs.SelectMany(run => run.Retainers).ToArray(),
            items.OrderBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Quality).ToArray(), craft)
        {
            StowUnits = owner.StowUnits,
            MoveUnits = owner.MoveUnits,
        };
    }

    /// <summary>"Listing on Wei Ning", "Switching to Alt", ...: the live phase of a multi-character run.</summary>
    internal static string PhaseLabel(MultiCharacterRunPhase phase, OwnerScope? character) => phase switch
    {
        MultiCharacterRunPhase.Supply => "Supply",
        MultiCharacterRunPhase.Switching => character is null ? "Switching character" : $"Switching to {character.CharacterName}",
        MultiCharacterRunPhase.Listing => character is null ? "Listing" : $"Listing on {character.CharacterName}",
        MultiCharacterRunPhase.Returning => "Returning",
        _ => "Starting",
    };

    internal static string Number(FieldEvidence<int> value) => value.IsKnown ? value.Value.ToString("N0") : "—";
    // Units already listed where the plan wants them; listings on other retainers do not count. Null when unobserved.
    internal static int? InPlaceUnits(MarketRunEvaluation run, MarketRunItem item)
    {
        long units = 0;
        foreach (var row in run.Retainers.SelectMany(r => r.Assignments)
                     .Where(a => a.Assignment.ItemId == item.ItemId && a.Assignment.Quality == item.Quality))
        {
            if (!row.ShortListings.IsKnown) return null;
            units += (long)(row.PlannedListings - row.ShortListings.Value) * Math.Max(0, row.Assignment.QuantityPerListing);
        }
        return (int)Math.Min(units, int.MaxValue);
    }

    internal static string PullLabel(MarketRunPullListing pull) =>
        $"Pull · {pull.Listing.ItemName} {(pull.Listing.Quality == Franthropy.FFXIV.Filtering.FfxivItemQuality.HQ ? "HQ" : "NQ")}";
}
