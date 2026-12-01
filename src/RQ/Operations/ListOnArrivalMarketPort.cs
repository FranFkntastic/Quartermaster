using System.Collections.Immutable;
using RQ.Courier;
using RQ.Domain;
using RQ.Inventory;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.Operations;

/// <summary>
/// The courier's list-on-arrival pass (<see cref="CourierPhase.List"/>): an ordinary <see cref="MarketRunExecutor"/>
/// run on the logged-in destination, over its slice of the Listing Plan narrowed to the items of the batch that just
/// arrived, under the courier's own automation lease. The run is evaluated afresh against the live bags, so it posts
/// only what the plan still lacks: repeating it after an interruption lists nothing twice, and it can never list past
/// the plan's counts or anything outside the plan. Retainer listing slots and bag room are the market run's own limits.
/// <para>
/// A pass that stops for any reason of its own (a market-board lockout, a move that needs a check, a changed plan)
/// fails the courier step with a code the courier never retries automatically; the delivered units stay in the bags.
/// </para>
/// </summary>
internal sealed class ListOnArrivalMarketPort(MarketRunExecutor markets, Func<QuartermasterRuntimeSnapshot> runtime,
    Action<string>? warning = null, Action<string>? information = null) : ICourierListingPort
{
    // After a hand-in the runtime snapshot catches up with the bags before the pass is evaluated against it.
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    // The pass is told to stop this long before the courier's deadline, so it ends as a stop the run can explain.
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(45);
    private static readonly string[] PlayerBagNames = InventoryScanner.PlayerBags.Select(bag => bag.ToString()).ToArray();

    /// <summary>Raised after every pass that ran, with the character it listed on and the pass's market run record.</summary>
    internal event Action<OwnerScope, MarketRunRecord>? Listed;

    public async Task<Result<bool>> ListAsync(CourierPlan plan, InventoryView bags, ImmutableArray<Shipment> batch, IDisposable lease,
        Func<bool> mayContinue, Deadline deadline)
    {
        var character = bags.Character;
        var who = character.CharacterName;
        var units = batch.Sum(shipment => shipment.Units);
        var kept = $"{units} delivered unit(s) stay in {who}'s bags unlisted";
        var items = batch.Select(shipment => shipment.Item).ToHashSet();
        var retainer = plan.ListOnArrival.FirstOrDefault(mark => batch.Any(shipment => shipment.Line == mark.Line))?.Retainer;
        Result<bool> Halted() => new(CourierOutcome.Cancelled, "StopRequested", $"Stopped before {who} listed its delivery; {kept}.");

        ListingPlan slice;
        MarketRunEvaluation evaluation;
        var unknown = "the client has not reported its character";
        var until = DateTime.UtcNow + ObservationTimeout;
        while (true)
        {
            if (!mayContinue()) return Halted();
            var snapshot = runtime();
            if (ListingPlanCatalog.SameCharacter(snapshot.Owner, character))
            {
                if (snapshot.State.ListingPlans.FirstOrDefault(candidate => candidate.Id == plan.PlanId) is not { } latest)
                    return Result<bool>.Fail("ListOnArrivalPlanChanged", $"The Listing Plan was deleted during the supply leg; {kept}.");
                if (latest.Revision != plan.Revision)
                    return Result<bool>.Fail("ListOnArrivalPlanChanged", $"The Listing Plan changed during the supply leg; {kept}.");
                var local = retainer is { } id
                    ? MultiCharacterMarketRunExecutor.LocalRetainerSlice(latest, id, snapshot.Owner)
                    : MultiCharacterMarketRunExecutor.LocalCharacterSlice(latest, snapshot.Owner);
                var narrowed = ListingPlanCatalog.ForItems(local, items);
                var evaluated = MarketRunPlanner.Evaluate(narrowed, snapshot.Browser);
                var bagsObserved = PlayerBagNames.All(name => snapshot.PlayerStorage.ObservedSources.Contains(name, StringComparer.Ordinal));
                var behind = bagsObserved ? Behind(snapshot, bags, batch) : null;
                if (bagsObserved && behind is null && evaluated.IsComplete)
                {
                    (slice, evaluation) = (narrowed, evaluated);
                    break;
                }
                unknown = !bagsObserved ? "player bags have not been observed yet"
                    : behind ?? evaluated.Items.Select(item => item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason)
                        .FirstOrDefault(reason => reason is not null) ?? "part of its stock is unknown";
            }
            else unknown = $"the client is logged in as {snapshot.Owner.CharacterName}";
            if (DateTime.UtcNow >= until)
                return Result<bool>.Fail("ListOnArrivalStockUnobserved",
                    $"{who}'s stock was not fully observed within {ObservationTimeout.TotalSeconds:0}s ({unknown}); {kept}.");
            await Task.Delay(PollInterval).ConfigureAwait(false);
        }

        if (!MarketRunExecutor.HasListingWork(evaluation))
        {
            information?.Invoke($"ListOnArrivalNothingToList: plan={plan.PlanId:N} character={who} units={units}");
            return Result<bool>.Ok(true);
        }

        var before = markets.Result;
        var stopAt = deadline.Expires - DeadlineMargin;
        var timedOut = false;
        var task = markets.RunBorrowedAsync(slice, evaluation, lease);
        try
        {
            while (!task.IsCompleted)
            {
                // A stop is forwarded on every poll: the run resets its own cancel flag as it starts.
                if (!mayContinue()) markets.Cancel();
                else if (DateTimeOffset.UtcNow >= stopAt) { timedOut = true; markets.Cancel(); }
                await Task.WhenAny(task, Task.Delay(PollInterval)).ConfigureAwait(false);
            }
            await task.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            warning?.Invoke($"ListOnArrivalFaulted: plan={plan.PlanId:N} character={who}: {e}");
            return Result<bool>.Fail("ListOnArrivalStopped", $"{who}'s listing pass faulted ({e.GetType().Name}: {e.Message}); {kept}.");
        }
        if (markets.Result is not { } result || ReferenceEquals(result, before))
        {
            var blocked = markets.PersistenceError ?? (before?.RequiresAcknowledgement == true
                ? "the last market run needs review in Market first"
                : markets.IsRunning ? "another market run is going" : "the plan or its evaluation changed before it began");
            return Result<bool>.Fail("ListOnArrivalNotStarted", $"{who}'s listing pass did not start ({blocked}); {kept}.");
        }
        try { Listed?.Invoke(character, result); }
        catch (Exception e) { warning?.Invoke($"ListOnArrivalReportFailed: plan={plan.PlanId:N} character={who}: {e.Message}"); }
        var posted = result.Mutations.Count(m => m.Intent.Kind == "Post" && m.Outcome == MarketMutationOutcome.Committed);
        if (result.State == "Completed" && !result.RequiresAcknowledgement)
        {
            information?.Invoke($"ListOnArrivalListed: plan={plan.PlanId:N} character={who} units={units} listings={posted} stillShort={result.StillShort}");
            return Result<bool>.Ok(true);
        }
        if (result.State == "Cancelled" && !result.RequiresAcknowledgement && !timedOut)
            return Halted();
        var reason = result.RequiresAcknowledgement && result.Reason.Length == 0 ? "a move needs a check in Market" : result.Reason;
        return timedOut
            ? Result<bool>.Fail("ListOnArrivalTimedOut",
                $"{who}'s listing pass did not finish before its {deadline.Name} deadline and was stopped after {posted} listing(s); the rest of the delivery stays in {who}'s bags unlisted.")
            : Result<bool>.Fail("ListOnArrivalStopped",
                $"{who}'s listing pass ended {result.State} after {posted} listing(s): {reason}. The rest of the delivery stays in {who}'s bags unlisted.");
    }

    /// <summary>Why the runtime snapshot's bags are behind what the courier just observed; null once they hold the batch.</summary>
    private static string? Behind(QuartermasterRuntimeSnapshot snapshot, InventoryView bags, ImmutableArray<Shipment> batch)
    {
        foreach (var (item, hq) in batch.Select(shipment => (shipment.Item, shipment.Hq)).Distinct())
        {
            var seen = snapshot.PlayerStorage.Bags.Where(bag => PlayerBagNames.Contains(bag.BagName, StringComparer.Ordinal))
                .SelectMany(bag => bag.Items).Where(stack => stack.ItemId == item && stack.IsHq == hq).Sum(stack => (long)stack.Quantity);
            if (seen < bags.Count(item, hq))
                return "the delivered units have not shown in its bags yet";
        }
        return null;
    }
}
