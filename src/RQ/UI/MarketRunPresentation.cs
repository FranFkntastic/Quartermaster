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
        SupplySources = draft.SupplySources.Select(source => source with { }).ToList(),
    };

    /// <summary>
    /// The logged-in character's live projection, and every other participant's or supply source's last observed one
    /// (cached by the courier session per planning revision; nothing here reads storage).
    /// </summary>
    internal static IReadOnlyDictionary<ulong, BrowserProjection> Projections(QuartermasterRuntimeSnapshot runtime, CourierSession? courier, ListingPlan plan)
    {
        var projections = new Dictionary<ulong, BrowserProjection>();
        if (runtime.Owner.LocalContentId is { } here) projections[here] = runtime.Browser;
        if (courier is null) return projections;
        foreach (var character in ListingPlanCatalog.ParticipatingCharacters(plan).Append(plan.Owner).Concat(plan.SupplySources))
            if (character.LocalContentId is { } id && !projections.ContainsKey(id) && courier.Stock(runtime, character) is { } projection)
                projections[id] = projection;
        return projections;
    }

    /// <summary>
    /// One evaluation over every character of a multi-character plan: every character's retainers, and each item totalled
    /// across them (the owner's own run, with its stow and move figures, stands in for the owner). Items an unobserved
    /// character lists add that character's planned units and leave their listed and stock figures unknown.
    /// </summary>
    internal static MarketRunEvaluation Combine(ListingPlan plan, MultiCharacterMarketRunPlan multi, MarketRunEvaluation owner,
        OwnerScope? local = null)
    {
        // `owner` is the logged-in character's run: the plan owner's unless a participant opened a shared plan.
        var here = local ?? plan.Owner;
        var runs = multi.PerCharacterRuns
            .Select(run => ListingPlanCatalog.SameCharacter(run.Character, here) ? owner : run.Run)
            .ToList();
        if (!multi.PerCharacterRuns.Any(run => ListingPlanCatalog.SameCharacter(run.Character, here))) runs.Insert(0, owner);
        var unobserved = new Dictionary<(uint, ItemQualityPolicy), (int Units, string? Reason)>();
        foreach (var character in multi.UnobservedCharacters)
            foreach (var a in plan.Assignments.Where(a => a.Enabled && a.ItemId > 0 && ListingPlanCatalog.SameCharacter(a.EffectiveOwner(plan.Owner), character)))
            {
                var key = (a.ItemId, a.Quality);
                var prior = unobserved.GetValueOrDefault(key);
                unobserved[key] = (prior.Units + a.DesiredUnits, prior.Reason ?? $"{character.CharacterName} has not been observed on this client.");
            }
        // Only units from beyond a source's reserve lower the craft need; units drawn from a reserve move it to the source.
        var suppliedByItem = multi.SupplyTransfers
            .GroupBy(t => (t.ItemId, t.Quality))
            .ToDictionary(g => g.Key, g => g.Sum(t => t.AboveReserveQuantity));
        var ownItems = owner.Items.ToDictionary(i => (i.ItemId, i.Quality));
        var items = runs.SelectMany(run => run.Items).GroupBy(i => (i.ItemId, i.Quality)).Select(g =>
        {
            var first = g.First();
            var own = ownItems.GetValueOrDefault(g.Key);
            var missing = unobserved.TryGetValue(g.Key, out var gap) ? gap.Reason : null;
            var rawCraft = MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.CraftUnits));
            var supplied = suppliedByItem.GetValueOrDefault(g.Key);
            var netCraft = rawCraft.IsKnown ? Evidence.Known(Math.Max(0, rawCraft.Value - supplied)) : rawCraft;
            return new MarketRunItem(first.ItemId, first.ItemName, first.Quality, g.Sum(i => i.PlannedUnits) + gap.Units,
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.ListedUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.SpareUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.RefillUnits), missing),
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.UnfilledUnits), missing),
                own?.Reserve, own?.ReserveUnits ?? 0,
                MultiCharacterListingPlanEvaluator.Total(g.Select(i => i.ReserveAfterRun), missing),
                netCraft);
        }).ToList();
        // An item only an unobserved character lists still has its row: planned units, nothing known about it yet.
        foreach (var (key, (units, reason)) in unobserved.Where(entry => items.All(i => (i.ItemId, i.Quality) != entry.Key)).Select(entry => (entry.Key, (entry.Value.Units, entry.Value.Reason!))))
        {
            var name = plan.Assignments.First(a => (a.ItemId, a.Quality) == key).ItemName;
            items.Add(new MarketRunItem(key.Item1, name, key.Item2, units, Evidence.Unknown<int>(reason), Evidence.Unknown<int>(reason),
                Evidence.Unknown<int>(reason), Evidence.Unknown<int>(reason), null, 0, Evidence.Unknown<int>(reason), Evidence.Known(0)));
        }
        var craft = runs.SelectMany(run => run.CraftQueue).GroupBy(l => (l.ItemId, l.Quality))
            .Select(g => g.First() with { Quantity = Math.Max(0, g.Sum(l => l.Quantity) - suppliedByItem.GetValueOrDefault(g.Key)) })
            .Where(l => l.Quantity > 0)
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
