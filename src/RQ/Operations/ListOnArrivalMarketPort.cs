using System.Collections.Immutable;
using RQ.Courier;
using RQ.Domain;
using RQ.Inventory;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.Operations;

/// <summary>
/// The courier's list-on-arrival pass (<see cref="CourierPhase.List"/>): a borrowed <see cref="MarketRunExecutor"/>
/// pass on the logged-in destination (<see cref="MarketRunExecutor.RunBorrowedAsync"/>), over its slice of the Listing
/// Plan narrowed to the items of the batch that just arrived, under the courier's own automation lease. The pass posts
/// from the bags alone and only what the plan still lacks, so repeating it after an interruption lists nothing twice,
/// and it can never list past the plan's counts or anything outside the plan. It gathers, reprices and pulls nothing:
/// the character's own market run does that later.
/// <para>
/// The plan is read as it stands when a pass starts, so an edit made during the supply leg (a price, a count) applies
/// to what is listed next; only a deleted plan, or one that no longer lists the batch's items here, fails the step.
/// A pass that stops for a reason of its own (a post the game refused, a market-board lockout included, or a move that
/// needs a check) fails the courier step with a code the courier never retries automatically; the delivered units
/// stay in the bags.
/// </para>
/// </summary>
internal sealed class ListOnArrivalMarketPort(MarketRunExecutor markets, Func<QuartermasterRuntimeSnapshot> runtime,
    Action<string>? warning = null, Action<string>? information = null) : ICourierListingPort
{
    // After a hand-in the runtime snapshot catches up with the bags before the pass is evaluated against it.
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    // The pass is told to stop this long before the courier's deadline: one session call in flight and the bell
    // session's end both fit inside it, so the pass ends as a stop the run can explain with its session closed.
    private static readonly TimeSpan DeadlineMargin = TimeSpan.FromSeconds(120);
    // The walk to the bell and the session's end, the observation wait and the margin above.
    private const int BaseSeconds = 480;
    private const int RetainerSeconds = 60;
    private const int ListingSeconds = 20;
    // A pass the plan was edited under stops before its next post and is run again against the edited plan.
    private const int MaxPasses = 3;
    private static readonly string[] PlayerBagNames = InventoryScanner.PlayerBags.Select(bag => bag.ToString()).ToArray();

    /// <summary>Raised after every pass that ran, with the character it listed on and the pass's market run record.</summary>
    internal event Action<OwnerScope, MarketRunRecord>? Listed;

    public int BudgetSeconds(CourierPlan plan, OwnerScope destination, ImmutableArray<Shipment> batch)
    {
        var assignments = runtime().State.ListingPlans.FirstOrDefault(candidate => candidate.Id == plan.PlanId) is { } latest
            ? Local(plan, latest, destination, batch).Assignments.Where(a => a.Enabled && a.QuantityPerListing > 0).ToArray()
            : [];
        var listings = 0L;
        foreach (var delivered in batch.GroupBy(shipment => (shipment.Item, shipment.Hq)))
        {
            var rows = assignments.Where(a => a.ItemId == delivered.Key.Item && (a.Quality == ItemQualityPolicy.HqOnly) == delivered.Key.Hq).ToArray();
            if (rows.Length != 0)
                listings += Math.Min(rows.Sum(a => (long)a.ListingCount), delivered.Sum(shipment => (long)shipment.Units) / rows.Min(a => a.QuantityPerListing));
        }
        var retainers = assignments.Select(a => a.RetainerId).Distinct().Count();
        return (int)Math.Clamp(BaseSeconds + (long)retainers * RetainerSeconds + listings * ListingSeconds, 600, 5400);
    }

    public async Task<Result<CourierListed>> ListAsync(Guid run, CourierPlan plan, InventoryView bags, ImmutableArray<Shipment> batch,
        IDisposable lease, Func<bool> mayContinue, Deadline deadline)
    {
        var character = bags.Character;
        var who = character.CharacterName;
        var units = batch.Sum(shipment => (long)shipment.Units);
        // Units this step's passes already put on the board, by item and quality, and the listings they made.
        var posted = new Dictionary<(uint Item, bool Hq), long>();
        var listings = 0;
        string Kept() => $"{Math.Max(0, units - posted.Values.Sum()):N0} of the {units:N0} delivered unit(s) stay in {who}'s bags unlisted";
        Result<CourierListed> Halted() => new(CourierOutcome.Cancelled, "StopRequested", $"Stopped while {who} listed its delivery; {Kept()}.");
        Result<CourierListed> TimedOut() => Result<CourierListed>.Fail("ListOnArrivalTimedOut",
            $"{who}'s listing pass did not finish within its {deadline.Name} budget and was stopped after {listings} listing(s); {Kept()}.");
        var stopAt = deadline.Expires - DeadlineMargin;

        for (var pass = 1; ; pass++)
        {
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
                        return Result<CourierListed>.Fail("ListOnArrivalPlanChanged", $"The Listing Plan was deleted during the supply leg; {Kept()}.");
                    // The plan as it stands now: an edit during the supply leg changes what is listed, never whether.
                    var narrowed = Local(plan, latest, snapshot.Owner, batch);
                    var dropped = batch.Where(shipment => !narrowed.Assignments.Any(a => a.Enabled && a.ItemId == shipment.Item &&
                            (a.Quality == ItemQualityPolicy.HqOnly) == shipment.Hq))
                        .Select(shipment => shipment.Name).Distinct(StringComparer.Ordinal).ToArray();
                    if (dropped.Length != 0)
                        return Result<CourierListed>.Fail("ListOnArrivalPlanChanged",
                            $"The Listing Plan no longer lists {string.Join(", ", dropped)} on {who}; {Kept()}.");
                    var evaluated = MarketRunPlanner.Evaluate(narrowed, snapshot.Browser);
                    var bagsObserved = PlayerBagNames.All(name => snapshot.PlayerStorage.ObservedSources.Contains(name, StringComparer.Ordinal));
                    var behind = bagsObserved ? Behind(snapshot, bags, batch, posted) : null;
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
                    return Result<CourierListed>.Fail("ListOnArrivalStockUnobserved",
                        $"{who}'s stock was not fully observed within {ObservationTimeout.TotalSeconds:0}s ({unknown}); {Kept()}.");
                await Task.Delay(PollInterval).ConfigureAwait(false);
            }

            // Reprices are the character's own run's work: only short listings are this pass's.
            var missing = evaluation.Retainers.Sum(r => r.Assignments.Sum(a => a.ShortListings is { IsKnown: true, Value: > 0 } count ? count.Value : 0));
            if (missing == 0)
            {
                information?.Invoke($"ListOnArrivalSatisfied: plan={plan.PlanId:N} courier={run:N} character={who} units={units} listings={listings}");
                return Result<CourierListed>.Ok(new(true));
            }
            if (DateTimeOffset.UtcNow >= stopAt) return TimedOut();

            var before = markets.Result;
            var timedOut = false;
            var task = markets.RunBorrowedAsync(slice, evaluation, lease, run);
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
                warning?.Invoke($"ListOnArrivalFaulted: plan={plan.PlanId:N} courier={run:N} character={who}: {e}");
                return Result<CourierListed>.Fail("ListOnArrivalStopped", $"{who}'s listing pass faulted ({e.GetType().Name}: {e.Message}); {Kept()}.");
            }
            if (markets.Result is not { } result || ReferenceEquals(result, before))
            {
                var blocked = markets.PersistenceError ?? (before?.RequiresAcknowledgement == true
                    ? "the last market run needs review in Market first"
                    : markets.IsRunning ? "another market run is going" : "the plan or its evaluation changed before it began");
                return Result<CourierListed>.Fail("ListOnArrivalNotStarted", $"{who}'s listing pass did not start ({blocked}); {Kept()}.");
            }
            try { Listed?.Invoke(character, result); }
            catch (Exception e) { warning?.Invoke($"ListOnArrivalReportFailed: plan={plan.PlanId:N} courier={run:N} character={who}: {e.Message}"); }
            foreach (var post in result.Mutations.Where(m => m.Intent.Kind == "Post" && m.Outcome == MarketMutationOutcome.Committed && m.Intent.Source is not null))
            {
                var key = (post.Intent.Source!.ItemId, post.Intent.Source.IsHighQuality);
                posted[key] = posted.GetValueOrDefault(key) + post.Intent.Quantity;
                listings++;
            }

            if (result.State == "Completed" && !result.RequiresAcknowledgement)
            {
                var limits = markets.PassLimits;
                var satisfied = result.ListingSummaryComplete && result.StillShort == 0;
                information?.Invoke($"ListOnArrivalListed: plan={plan.PlanId:N} courier={run:N} character={who} units={units} listings={listings} " +
                    $"stillShort={result.StillShort} satisfied={satisfied} limits={limits.Count}");
                return Result<CourierListed>.Ok(new(satisfied, limits.Count == 0 ? null : string.Join("; ", limits)));
            }
            if (result.State == "Cancelled" && !result.RequiresAcknowledgement && !timedOut)
                return Halted();
            if (timedOut) return TimedOut();
            // An edit landed under the pass: it stopped before its next post, with nothing sent that it could not account
            // for. The step lists the rest against the edited plan instead of stranding it with the carrier.
            if (pass < MaxPasses && result.State == "Stopped" && !result.RequiresAcknowledgement && result.Reason == MarketRunExecutor.PlanChangedReason)
            {
                information?.Invoke($"ListOnArrivalPlanEdited: plan={plan.PlanId:N} courier={run:N} character={who} pass={pass}; listing the rest against the edited plan.");
                continue;
            }
            var reason = result.RequiresAcknowledgement && result.Reason.Length == 0 ? "a move needs a check in Market" : result.Reason;
            return Result<CourierListed>.Fail("ListOnArrivalStopped",
                $"{who}'s listing pass ended {result.State} after {listings} listing(s): {reason.TrimEnd('.')}. {Kept()}. " +
                "Nothing is retried on its own: if the market board refused the post, it may stay locked until this character logs out and back in.");
        }
    }

    /// <summary>
    /// The slice a pass over <paramref name="batch"/> runs on <paramref name="character"/>: the retainer the batch was
    /// planned for (or all of the character's), narrowed to the batch's items.
    /// </summary>
    private static ListingPlan Local(CourierPlan plan, ListingPlan latest, OwnerScope character, ImmutableArray<Shipment> batch)
    {
        var retainer = plan.ListOnArrival.IsDefaultOrEmpty ? null
            : plan.ListOnArrival.FirstOrDefault(mark => batch.Any(shipment => shipment.Line == mark.Line))?.Retainer;
        var local = retainer is { } id
            ? MultiCharacterMarketRunExecutor.LocalRetainerSlice(latest, id, character)
            : MultiCharacterMarketRunExecutor.LocalCharacterSlice(latest, character);
        // Narrow to the item-quality variants delivered: a pass must not list the other quality from stock the
        // transfer was sized against, which would strand the delivery in the bags.
        var narrowed = ListingPlanCatalog.ForItems(local, batch.Select(shipment => shipment.Item).ToHashSet());
        var variants = batch.Select(shipment => (shipment.Item, shipment.Hq)).ToHashSet();
        narrowed.Assignments = narrowed.Assignments.Where(a => variants.Contains((a.ItemId, a.Quality == ItemQualityPolicy.HqOnly))).ToList();
        narrowed.Reserves = narrowed.Reserves.Where(r => variants.Contains((r.ItemId, r.Quality == ItemQualityPolicy.HqOnly))).ToList();
        return narrowed;
    }

    /// <summary>
    /// Why the runtime snapshot's bags are behind what the courier just observed, less what this step already
    /// <paramref name="posted"/>; null once they hold the batch.
    /// </summary>
    private static string? Behind(QuartermasterRuntimeSnapshot snapshot, InventoryView bags, ImmutableArray<Shipment> batch,
        Dictionary<(uint Item, bool Hq), long> posted)
    {
        foreach (var (item, hq) in batch.Select(shipment => (shipment.Item, shipment.Hq)).Distinct())
        {
            var seen = snapshot.PlayerStorage.Bags.Where(bag => PlayerBagNames.Contains(bag.BagName, StringComparer.Ordinal))
                .SelectMany(bag => bag.Items).Where(stack => stack.ItemId == item && stack.IsHq == hq).Sum(stack => (long)stack.Quantity);
            if (seen + posted.GetValueOrDefault((item, hq)) < bags.Count(item, hq))
                return "the delivered units have not shown in its bags yet";
        }
        return null;
    }
}
