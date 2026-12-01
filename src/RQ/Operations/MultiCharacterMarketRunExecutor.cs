using System.Collections.Immutable;
using RQ.Automation;
using RQ.Courier;
using RQ.Domain;
using RQ.Inventory;
using RQ.Persistence;
using RQ.Planning;
using RQ.Runtime;
using RQ.UI;

namespace RQ.Operations;

public enum MultiCharacterRunPhase { Idle, Supply, Switching, Listing, Returning }

/// <summary>One participating character's market run inside a multi-character run.</summary>
public sealed class CharacterMarketRunOutcome
{
    public OwnerScope Character { get; set; } = new();
    public string CharacterName { get; set; } = string.Empty;
    /// <summary>
    /// Pending, Running, Completed, NothingToDo, Failed (nothing mutated: stock unobserved or the run never started),
    /// NotRun (an earlier phase ended the run), or a market run's own end state (Stopped, Cancelled, Interrupted).
    /// </summary>
    public string State { get; set; } = "Pending";
    public int Listed { get; set; }
    public int Repriced { get; set; }
    public int StillShort { get; set; }
    public string Reason { get; set; } = string.Empty;
    /// <summary>The <see cref="MarketRunRecord.Id"/> of this character's run, in Market run history.</summary>
    public Guid? MarketRunId { get; set; }
}

/// <summary>
/// The orchestration record of one multi-character run: the supply leg's courier run and each character's market run.
/// Custody belongs to the courier journal and mutations to each market run's own record; this only says how far the
/// phases got, so nothing here ever blocks Clear.
/// </summary>
public sealed class MultiCharacterMarketRunRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PlanId { get; set; }
    public long PlanRevision { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public OwnerScope Start { get; set; } = new();
    public bool ReorganizeRetainers { get; set; }
    /// <summary>Set when the run restocked one retainer of the plan on the fly; null for a whole-plan run.</summary>
    public ulong? RetainerId { get; set; }
    public string RetainerName { get; set; } = string.Empty;
    /// <summary>Set when the run restocked one character of the plan on the fly; empty for a whole-plan or retainer run.</summary>
    public string CharacterName { get; set; } = string.Empty;
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    /// <summary>Running, Completed, Failed, Stopped, Cancelled, Refused, or Interrupted (a reload during the run).</summary>
    public string State { get; set; } = "Running";
    public MultiCharacterRunPhase Phase { get; set; } = MultiCharacterRunPhase.Idle;
    public string Reason { get; set; } = string.Empty;
    /// <summary>Units the planner meant the supply leg to carry; zero when the run needed no supply leg.</summary>
    public int SupplyUnits { get; set; }
    public Guid? CourierRun { get; set; }
    /// <summary>Empty when no supply leg ran; otherwise the courier run's end state (Completed, Refused, Failed, …).</summary>
    public string SupplyState { get; set; } = string.Empty;
    public string SupplyDetail { get; set; } = string.Empty;
    public List<CharacterMarketRunOutcome> Characters { get; set; } = [];
    public List<string> Results { get; set; } = [];
}

public sealed class MultiCharacterMarketRunStore(string path)
{
    private readonly AtomicDocumentStore<MultiCharacterMarketRunRecord> store = new(path);

    public MultiCharacterMarketRunRecord? Load()
    {
        if (!store.Exists) return null;
        var record = store.Load();
        if (record.State == "Running")
        {
            record.State = "Interrupted";
            record.Reason = $"Reload interrupted the run during {record.Phase}. Courier custody and market mutations keep their own records.";
            foreach (var character in record.Characters.Where(c => c.State == "Running"))
                character.State = "Interrupted";
            record.Phase = MultiCharacterRunPhase.Idle;
            store.Save(record);
        }
        return record;
    }

    public void Save(MultiCharacterMarketRunRecord record) => store.Save(record);

    public void Clear()
    {
        if (store.Exists) File.Delete(store.Path);
    }
}

/// <summary>
/// Runs one Listing Plan across every character it lists on (D4): first a courier supply leg moving plan stock from
/// elsewhere in the plan's scope to short listings (<see cref="CourierConductor"/> through <see cref="CourierSession"/>), then the ordinary
/// <see cref="MarketRunExecutor"/> once per character on that character's slice of the plan, evaluated afresh against
/// its live stock after logging in on it, then a return to the starting character. A plan that lists on one character
/// and has no other character in scope goes straight to <see cref="MarketRunExecutor"/>, unchanged.
/// <para>
/// Characters are switched with the courier's own <see cref="ICharacterSwitchPort"/>. Stop forwards to whichever phase
/// is running; Clear only ever waits on a courier run that is still running, because unsettled courier custody stays
/// in the courier's journal and pane, and each market run's unconfirmed moves stay under its own review.
/// </para>
/// </summary>
public sealed class MultiCharacterMarketRunExecutor
{
    // Lifestream finishing a login or travel refuses a switch as busy for a while: the courier allows the same minute.
    private const int SwitchEligibilitySeconds = 60;
    private const int SwitchSeconds = 180;
    // After a login the runtime snapshot rebuilds for the new character and its bags are scanned before it evaluates.
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(60);
    // A courier run or switch may hold the automation lease briefly after it ends, until its late calls settle.
    private static readonly TimeSpan MarketStartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    // The courier schedules its automatic resume on its 250 ms tick after a halt settles: wait this long for it to show.
    private static readonly TimeSpan AutoResumeGrace = TimeSpan.FromMilliseconds(1500);

    private readonly MarketRunExecutor markets;
    private readonly CourierSession courier;
    private readonly ICharacterSwitchPort login;
    private readonly AutomationLease automation;
    private readonly AutoRetainerSuppression? suppression;
    private readonly Func<QuartermasterRuntimeSnapshot> runtime;
    private readonly Func<OwnerScope> currentCharacter;
    private readonly Func<uint, ItemMetadata> metadata;
    private readonly MultiCharacterMarketRunStore store;
    private readonly Action<string>? warning;
    private readonly Action<string>? information;
    private readonly object gate = new();
    private int running;
    private int stopping;
    private bool disposed;

    internal MultiCharacterMarketRunExecutor(
        MarketRunExecutor markets, CourierSession courier, ICharacterSwitchPort login, AutomationLease automation,
        AutoRetainerSuppression? suppression, Func<QuartermasterRuntimeSnapshot> runtime, Func<OwnerScope> currentCharacter,
        Func<uint, ItemMetadata> metadata, MultiCharacterMarketRunStore store, Action<string>? warning = null, Action<string>? information = null)
    {
        this.markets = markets; this.courier = courier; this.login = login; this.automation = automation; this.suppression = suppression;
        this.runtime = runtime; this.currentCharacter = currentCharacter; this.metadata = metadata; this.store = store;
        this.warning = warning; this.information = information;
    }

    /// <summary>The single-character executor every per-character run goes through; its live progress is the active character's.</summary>
    public MarketRunExecutor Markets => markets;
    public bool IsRunning => Volatile.Read(ref running) != 0;
    public bool IsStopping => IsRunning && Volatile.Read(ref stopping) != 0;
    public MultiCharacterRunPhase Phase { get; private set; } = MultiCharacterRunPhase.Idle;
    /// <summary>The character being switched to or run on; null between phases and while idle.</summary>
    public OwnerScope? ActiveCharacter { get; private set; }
    public string Status { get; private set; } = string.Empty;
    public MultiCharacterMarketRunRecord? Result { get; private set; }
    public Task? ActiveTask { get; private set; }
    public string? PersistenceError { get; private set; }
    public bool CanStart => !disposed && !IsRunning && markets.CanStart;
    /// <summary>Clear is open whenever no run is going and no courier run is active or holding unsettled custody.</summary>
    public bool CanClear => !disposed && !IsRunning && Result is not null && !courier.IsActive &&
                            !(Result.CourierRun is not null && courier.IsUnresolved);

    /// <summary>Whether a plan needs the multi-character path: it lists on another character or has another character in scope.</summary>
    public static bool RequiresOrchestration(ListingPlan plan) =>
        ListingPlanCatalog.IsMultiCharacter(plan) || plan.ScopeCharacters.Count != 0;

    public void Restore(MultiCharacterMarketRunRecord? record) => Result = record;

    /// <summary>
    /// Starts a run. A plan that does not <see cref="RequiresOrchestration"/> is handed to
    /// <see cref="MarketRunExecutor.RunAsync"/> as it is. Any other plan runs its phases; <paramref name="evaluation"/>
    /// and <paramref name="ownerPlacements"/> are then only the caller's preview: every character is evaluated
    /// afresh once logged in on it.
    /// </summary>
    public Task RunAsync(ListingPlan plan, MarketRunEvaluation evaluation, bool draftDirty = false, bool reorganizeRetainers = false,
        IReadOnlyList<ItemPlacementRule>? ownerPlacements = null)
    {
        if (!RequiresOrchestration(plan))
            return markets.RunAsync(plan, evaluation, draftDirty, reorganizeRetainers, ownerPlacements);
        lock (gate)
        {
            if (draftDirty || !CanStart || evaluation.PlanId != plan.Id || evaluation.PlanRevision != plan.Revision)
                return Task.CompletedTask;
            Interlocked.Exchange(ref running, 1);
            Interlocked.Exchange(ref stopping, 0);
            return ActiveTask = Task.Run(() => RunCoreAsync(plan, reorganizeRetainers, null, null));
        }
    }

    /// <summary>
    /// Restocks and reprices one retainer of <paramref name="plan"/> on the fly, over
    /// <see cref="ListingPlanCatalog.ForRetainer"/>: the plan is not changed, no other retainer is listed on, and nothing
    /// is stowed or reorganized. A retainer of the logged-in character that needs no courier supply runs as one
    /// <see cref="MarketRunExecutor.RunAsync"/> directly; any other carries that retainer's shortfall from the plan's
    /// spare stock first, logs in on its character, runs there, and returns to the starting character.
    /// </summary>
    public Task RunRetainerAsync(ListingPlan plan, ulong retainerId, bool draftDirty = false)
    {
        lock (gate)
        {
            if (draftDirty || !CanStart || ListingPlanCatalog.RetainerOwner(plan, retainerId) is not { } character)
                return Task.CompletedTask;
            var snapshot = runtime();
            var start = snapshot.Owner;
            if (start.HasStableIdentity && ListingPlanCatalog.SameCharacter(character, start) &&
                RetainerSupply(plan, retainerId, snapshot).Count == 0)
            {
                var slice = LocalRetainerSlice(plan, retainerId, start);
                return markets.RunAsync(slice, MarketRunPlanner.Evaluate(slice, snapshot.Browser), false, false, []);
            }
            Interlocked.Exchange(ref running, 1);
            Interlocked.Exchange(ref stopping, 0);
            return ActiveTask = Task.Run(() => RunCoreAsync(plan, false, retainerId, null));
        }
    }

    /// <summary>
    /// Restocks and reprices every retainer of one <paramref name="character"/> of <paramref name="plan"/> on the fly,
    /// over that character's slice: the plan is not changed, no other character is listed on, and nothing is stowed or
    /// reorganized. The logged-in character with no courier supply runs as one <see cref="MarketRunExecutor.RunAsync"/>
    /// directly; any other carries only that character's shortfall first, logs in on it, lists, and returns.
    /// </summary>
    public Task RunCharacterAsync(ListingPlan plan, OwnerScope character, bool draftDirty = false)
    {
        lock (gate)
        {
            if (draftDirty || !CanStart || !character.HasStableIdentity)
                return Task.CompletedTask;
            var snapshot = runtime();
            var start = snapshot.Owner;
            if (start.HasStableIdentity && ListingPlanCatalog.SameCharacter(character, start) &&
                CharacterSupply(plan, character, snapshot).Count == 0)
            {
                var slice = LocalCharacterSlice(plan, start);
                return markets.RunAsync(slice, MarketRunPlanner.Evaluate(slice, snapshot.Browser), false, false, []);
            }
            Interlocked.Exchange(ref running, 1);
            Interlocked.Exchange(ref stopping, 0);
            var target = character with { };
            return ActiveTask = Task.Run(() => RunCoreAsync(plan, false, null, target));
        }
    }

    /// <summary>The slice the logged-in <paramref name="character"/> runs: the plan itself for its owner on a single-character plan.</summary>
    internal static ListingPlan LocalCharacterSlice(ListingPlan plan, OwnerScope character) =>
        !ListingPlanCatalog.IsMultiCharacter(plan) && ListingPlanCatalog.SameCharacter(character, plan.Owner)
            ? plan
            : ListingPlanCatalog.ForCharacter(plan, character);

    /// <summary>The plan's courier transfers to <paramref name="character"/>; empty when the plan needs no orchestration.</summary>
    internal IReadOnlyList<MultiCharacterSupplyTransfer> CharacterSupply(ListingPlan plan, OwnerScope character, QuartermasterRuntimeSnapshot snapshot) =>
        !RequiresOrchestration(plan)
            ? []
            : MultiCharacterMarketRunPlanner.Evaluate(plan, Projections(snapshot, plan), snapshot.State.Placements).SupplyTransfers
                .Where(t => ListingPlanCatalog.SameCharacter(t.Destination, character)).ToArray();

    /// <summary>
    /// The single-retainer slice as the logged-in <paramref name="character"/> runs it: on the plan owner of a
    /// single-character plan, out of the plan itself; otherwise out of that character's slice, so the market run's plan
    /// checks resolve the same owner.
    /// </summary>
    internal static ListingPlan LocalRetainerSlice(ListingPlan plan, ulong retainerId, OwnerScope character) =>
        ListingPlanCatalog.ForRetainer(LocalCharacterSlice(plan, character), retainerId);

    /// <summary>
    /// The courier supply one retainer's run needs: the whole plan's transfers to the retainer's character, capped per
    /// item at what that retainer's listings still lack after its character's own stock. Empty for a plan that names no
    /// supply and lists on one character, or when the retainer's character is unobserved.
    /// </summary>
    internal IReadOnlyList<MultiCharacterSupplyTransfer> RetainerSupply(ListingPlan plan, ulong retainerId, QuartermasterRuntimeSnapshot snapshot)
    {
        if (!RequiresOrchestration(plan) || ListingPlanCatalog.RetainerOwner(plan, retainerId) is not { } character)
            return [];
        var projections = Projections(snapshot, plan);
        if (projections.GetValueOrDefault(character.LocalContentId ?? 0) is not { } projection)
            return [];
        var planned = MultiCharacterMarketRunPlanner.Evaluate(plan, projections, snapshot.State.Placements);
        var retainerRun = MarketRunPlanner.Evaluate(ListingPlanCatalog.ForRetainer(ListingPlanCatalog.ForCharacter(plan, character), retainerId), projection);
        var transfers = new List<MultiCharacterSupplyTransfer>();
        foreach (var group in planned.SupplyTransfers.Where(t => ListingPlanCatalog.SameCharacter(t.Destination, character))
                     .GroupBy(t => (t.ItemId, t.Quality)))
        {
            var need = MultiCharacterMarketRunPlanner.ListingNeed(retainerRun, new ListingItemKey(group.Key.ItemId, group.Key.Quality));
            foreach (var transfer in group)
            {
                if (need <= 0) break;
                var quantity = Math.Min(need, transfer.Quantity);
                need -= quantity;
                // Capped at the retainer's own listing need: every unit of it is listed on arrival.
                transfers.Add(transfer with { Quantity = quantity, ListQuantity = quantity });
            }
        }
        return transfers;
    }

    /// <summary>Stops whichever phase runs: the courier leg, a character switch, or the active character's market run.</summary>
    public void Stop()
    {
        if (!IsRunning) return;
        Interlocked.Exchange(ref stopping, 1);
        switch (Phase)
        {
            case MultiCharacterRunPhase.Supply: courier.Stop(); break;
            case MultiCharacterRunPhase.Listing: markets.Cancel(); break;
        }
        // A switch polls the stop through the courier game's CanContinue; between phases the next check throws.
    }

    public void Clear()
    {
        lock (gate)
        {
            if (!CanClear) return;
            try { store.Clear(); Result = null; PersistenceError = null; Status = string.Empty; }
            catch (Exception e) { PersistenceError = $"Could not clear the multi-character run: {e.Message}"; }
        }
    }

    public void CancelAndWait(TimeSpan timeout)
    {
        lock (gate)
        {
            Stop();
            disposed = true;
        }
        try { ActiveTask?.Wait(timeout); } catch (AggregateException) { }
    }

    private async Task RunCoreAsync(ListingPlan plan, bool reorganizeRetainers, ulong? retainerId, OwnerScope? characterOnly)
    {
        var start = currentCharacter();
        var record = new MultiCharacterMarketRunRecord
        {
            PlanId = plan.Id, PlanRevision = plan.Revision, PlanName = plan.Name, Start = start with { },
            ReorganizeRetainers = reorganizeRetainers, StartedAtUtc = DateTime.UtcNow, RetainerId = retainerId,
            RetainerName = retainerId is { } id
                ? plan.Assignments.Where(a => a.RetainerId == id).Select(a => a.RetainerName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? $"Retainer {id}"
                : string.Empty,
            CharacterName = characterOnly?.CharacterName ?? string.Empty,
        };
        AutoRetainerSuppression.Scope? scope = null;
        try
        {
            Result = record;
            if (!start.HasStableIdentity)
                throw new StopRunException("Refused", "The logged-in character is not identified yet.");
            var snapshot = runtime();
            IReadOnlyList<MultiCharacterSupplyTransfer> transfers;
            if (retainerId is { } retainer)
            {
                // One retainer: only its character runs, and only that retainer's shortfall is carried.
                if (ListingPlanCatalog.RetainerOwner(plan, retainer) is not { } character)
                    throw new StopRunException("Refused", $"{record.RetainerName} has no assignment in the Listing Plan.");
                transfers = RetainerSupply(plan, retainer, snapshot);
                record.Characters = [new CharacterMarketRunOutcome { Character = character with { }, CharacterName = character.CharacterName }];
                if (!Projections(snapshot, plan).ContainsKey(character.LocalContentId ?? 0))
                    Add(record, $"{character.CharacterName} has not been observed on this client: {record.RetainerName} is evaluated once logged in.");
            }
            else if (characterOnly is { } only)
            {
                // One character: only it runs, and only the courier supply bound for it is carried.
                transfers = CharacterSupply(plan, only, snapshot);
                record.Characters = [new CharacterMarketRunOutcome { Character = only with { }, CharacterName = only.CharacterName }];
                if (!Projections(snapshot, plan).ContainsKey(only.LocalContentId ?? 0))
                    Add(record, $"{only.CharacterName} has not been observed on this client: it is evaluated once logged in.");
            }
            else
            {
                var planned = MultiCharacterMarketRunPlanner.Evaluate(plan, Projections(snapshot, plan), snapshot.State.Placements);
                // Current character first (no relog), then the plan's order.
                var characters = planned.PerCharacterRuns.Select(run => run.Character).Concat(planned.UnobservedCharacters)
                    .OrderBy(character => ListingPlanCatalog.SameCharacter(character, start) ? 0 : 1).ToArray();
                transfers = planned.SupplyTransfers;
                record.Characters = [.. characters.Select(character => new CharacterMarketRunOutcome { Character = character with { }, CharacterName = character.CharacterName })];
                foreach (var unobserved in planned.UnobservedCharacters)
                    Add(record, $"{unobserved.CharacterName} has not been observed on this client: it supplies nothing and is evaluated once logged in.");
                foreach (var unobserved in planned.UnobservedScope)
                    Add(record, $"{unobserved.CharacterName} has not been observed on this client: its stock supplies nothing and counts toward no reserve until it is observed.");
                if (transfers.Count == 0 && planned.Needs.Any(need => need.UncoveredUnits is { IsKnown: true, Value: > 0 }))
                    record.SupplyDetail = "No spare stock elsewhere in the plan's scope.";
            }
            Persist(record);
            // AutoRetainer stays out between phases too: a login must not hand it the character before its run starts.
            if (suppression is { IsAvailable: true }) scope = suppression.Acquire();

            if (transfers.Count != 0)
            {
                await SupplyAsync(record, plan, transfers, snapshot).ConfigureAwait(false);
                // List whoever the supply leg just landed on first (no relog), and leave start for last so
                // finishing on start skips the final Returning switch too.
                var landed = currentCharacter();
                if (record.Characters.Count > 1 && landed.HasStableIdentity)
                {
                    record.Characters = [.. record.Characters.OrderBy(c =>
                        ListingPlanCatalog.SameCharacter(c.Character, landed) ? 0 :
                        ListingPlanCatalog.SameCharacter(c.Character, start) ? 2 : 1)];
                    Persist(record);
                }
            }

            foreach (var outcome in record.Characters)
            {
                ThrowIfStopping();
                if (!ListingPlanCatalog.SameCharacter(currentCharacter(), outcome.Character))
                    await SwitchAsync(outcome.Character).ConfigureAwait(false);
                await ListAsync(record, plan, outcome, reorganizeRetainers, retainerId, characterOnly is not null).ConfigureAwait(false);
                // A run that ended unclean keeps its character: its unconfirmed moves are reviewed there.
                if (outcome.State is not ("Completed" or "NothingToDo" or "Failed"))
                    throw new StopRunException(outcome.State == "Cancelled" ? "Cancelled" : "Stopped",
                        $"{outcome.CharacterName}'s market run ended {outcome.State}: {outcome.Reason}");
            }

            ThrowIfStopping();
            if (!ListingPlanCatalog.SameCharacter(currentCharacter(), start))
            {
                SetPhase(record, MultiCharacterRunPhase.Returning, start, $"Returning to {start.CharacterName}");
                await SwitchAsync(start).ConfigureAwait(false);
            }
            var failed = record.Characters.Where(c => c.State == "Failed").ToArray();
            record.State = failed.Length == 0 ? "Completed" : "Failed";
            if (failed.Length != 0)
                record.Reason = string.Join(" ", failed.Select(c => $"{c.CharacterName}: {c.Reason}"));
        }
        catch (StopRunException e) { record.State = e.State; record.Reason = e.Message; }
        catch (OperationCanceledException) when (Volatile.Read(ref stopping) != 0)
        { record.State = "Cancelled"; record.Reason = $"Stopped during {record.Phase}."; }
        catch (Exception e)
        {
            record.State = "Stopped"; record.Reason = $"{e.GetType().Name}: {e.Message}";
            warning?.Invoke($"MultiCharacterMarketRunFaulted: run={record.Id:N} plan={record.PlanId:N} phase={record.Phase}: {e}");
        }
        finally
        {
            try
            {
                foreach (var outcome in record.Characters.Where(c => c.State is "Pending" or "Running"))
                {
                    outcome.State = outcome.State == "Running" ? "Stopped" : "NotRun";
                    if (outcome.Reason.Length == 0) outcome.Reason = record.Reason;
                }
                record.FinishedAtUtc = DateTime.UtcNow;
                record.Phase = MultiCharacterRunPhase.Idle;
                Phase = MultiCharacterRunPhase.Idle;
                ActiveCharacter = null;
                Status = record.State + (record.Reason.Length == 0 ? string.Empty : $": {record.Reason}");
                Result = record;
                Persist(record);
                if (record.State != "Completed")
                    warning?.Invoke($"MultiCharacterMarketRunEnded: run={record.Id:N} plan={record.PlanId:N} state={record.State} " +
                        $"supply={(record.SupplyState.Length == 0 ? "none" : record.SupplyState)} reason={record.Reason}");
                else
                    information?.Invoke($"MultiCharacterMarketRunCompleted: run={record.Id:N} plan={record.PlanId:N} characters={record.Characters.Count}");
            }
            finally
            {
                try { scope?.Dispose(); }
                finally { Volatile.Write(ref running, 0); }
            }
        }
    }

    // ---- Phase 1: supply ---------------------------------------------------------------------------

    private async Task SupplyAsync(MultiCharacterMarketRunRecord record, ListingPlan plan, IReadOnlyList<MultiCharacterSupplyTransfer> transfers,
        QuartermasterRuntimeSnapshot snapshot)
    {
        record.SupplyUnits = transfers.Sum(t => t.Quantity);
        SetPhase(record, MultiCharacterRunPhase.Supply, null, "Planning the supply leg");
        if (courier.Conductor is null)
            throw Supply(record, "Refused", "Refused", "The courier is not loaded.");
        // A courier start resumes an unsettled journal instead of running a new plan: never mix the two.
        if (courier.IsActive || courier.IsUnresolved)
            throw Supply(record, "Refused", "Refused", "A courier run is active or unsettled; finish or clear it in Courier first.");
        // MultiCharacterMarketRunExecutor owns returning to start after all listing passes finish;
        // skipping ReturnOwner avoids relogging back to the source only to immediately relog back to the destination.
        var settings = snapshot.State.Courier with { ReturnOwner = false };
        var carrier = courier.Link.Peers.FirstOrDefault(peer => CourierPlanner.Exact(peer.Character, settings.Carrier))?.Bags;
        var courierPlan = MultiCharacterSupplyCourier.Build(plan, transfers, courier.Locations(snapshot), carrier,
            settings, metadata, courier.WorldRegion, snapshot.Owner, snapshot.State.Placements, snapshot.Retainers, record.RetainerId);
        // Reserve units no storage home has room for stay with their source: said in the summary, never a blocker.
        var stayed = courierPlan.Unplaced.IsDefaultOrEmpty ? string.Empty : courier.UnplacedSummary(snapshot, courierPlan.Unplaced);
        if (stayed.Length != 0)
        {
            Add(record, $"Not carried: {stayed}");
            warning?.Invoke($"MultiCharacterRunSupplyUnplaced: run={record.Id:N} plan={record.PlanId:N} {stayed}");
        }
        if (courierPlan.Trips.IsEmpty && courierPlan.Refusals.IsEmpty)
        {
            record.SupplyState = "NothingToMove";
            record.SupplyDetail = stayed.Length != 0 ? $"Nothing carried: {stayed}" : "The observed containers hold none of the planned supply.";
            Add(record, stayed.Length != 0 ? "Supply leg skipped: nothing else to carry." : "Supply leg skipped: the observed containers hold none of the planned supply.");
            Persist(record);
            return;
        }
        var startGate = courier.StartGate(snapshot, courierPlan);
        if (!startGate.CanStart)
        {
            var refused = courier.RefusalSummary(snapshot, courierPlan.Refusals);
            throw Supply(record, "Refused", "Refused", startGate.Status is { Length: > 0 } status
                ? refused.Length == 0 ? status : $"{status}. {refused}"
                : refused.Length == 0 ? "The courier cannot start this supply leg." : refused);
        }
        // Listing on arrival is a market run on each destination: one that cannot start is refused here, before anything
        // is picked up, instead of failing the leg at its first hand-in.
        if (!courierPlan.ListOnArrival.IsDefaultOrEmpty && (markets.PersistenceError ?? (markets.IsRunning ? "a market run is going"
                : markets.Result?.RequiresAcknowledgement == true ? "the last market run needs review in Market first" : null)) is { } blocked)
            throw Supply(record, "Refused", "Refused", $"The supply leg lists on arrival, and a market run cannot start: {blocked}.");
        var runId = Guid.NewGuid();
        record.CourierRun = runId;
        Status = $"Carrying supply: {courierPlan.Trips.Length} trip(s)";
        Persist(record);
        var settled = new TaskCompletionSource<(CourierSnapshot? Outcome, Exception? Fault)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!courier.StartPlan(courierPlan, settings, null, runId, (outcome, fault) => settled.TrySetResult((outcome, fault))))
            throw Supply(record, "Refused", "Refused", "A courier run is already active.");
        // A Stop that landed before the launch existed is forwarded now; the launch honors it.
        if (Volatile.Read(ref stopping) != 0) courier.Stop();
        var (ended, error) = await settled.Task.ConfigureAwait(false);
        var stopped = Volatile.Read(ref stopping) != 0;
        if (error is not null)
            throw Supply(record, stopped ? "Stopped" : "Failed", "Failed",
                error is CourierFault fault ? $"{fault.Code}: {fault.Message}" : $"{error.GetType().Name}: {error.Message}");
        if (!stopped && ended is { State: "Interrupted" })
        {
            ended = await AwaitAutoResumeAsync(runId, ended).ConfigureAwait(false);
            stopped = Volatile.Read(ref stopping) != 0;
        }
        if (ended is not { State: "Completed" })
        {
            var custody = ended?.Custody is { IsDefaultOrEmpty: false } rows
                ? $" Unsettled custody: {string.Join(", ", rows.Select(row => $"{row.Item} {row.Quality} × {row.Quantity} with {row.Holder}"))}; settle or clear it in Courier."
                : string.Empty;
            throw Supply(record, stopped ? "Stopped" : ended?.State == "Refused" ? "Refused" : "Failed", ended?.State ?? "Unknown",
                $"{ended?.Code ?? "NoSnapshot"}: {ended?.Detail}{custody}");
        }
        record.SupplyState = "Completed";
        // An item is carried as several courier lines (its listed share, and one per storage home): summed per item.
        record.SupplyDetail = string.Join(", ", ended.Lines.GroupBy(line => line.Name, StringComparer.Ordinal)
            .Select(item => $"{item.Key} × {item.Sum(line => line.Moved)}"));
        Add(record, $"Supply leg completed: {record.SupplyDetail}");
        if (stayed.Length != 0) record.SupplyDetail += $" · not carried: {stayed}";
        Persist(record);
    }

    /// <summary>
    /// An interrupted supply leg the courier retries on its own (a transient refusal before a trade locks): waits while
    /// the automatic resume is pending for this run or the resumed run is going, and returns how the run finally ended.
    /// The courier schedules the resume on its next tick, so a short grace covers the gap before it shows. A Stop here
    /// stops the courier, which drops the pending resume.
    /// </summary>
    private async Task<CourierSnapshot?> AwaitAutoResumeAsync(Guid runId, CourierSnapshot? ended)
    {
        bool Resuming(out CourierAutoResumeView? pending)
        {
            pending = courier.AutoResume is { Pending: true } view && view.Run == runId ? view : null;
            return pending is not null || courier.IsActive;
        }
        var waited = false;
        while (Volatile.Read(ref stopping) == 0)
        {
            var graceUntil = DateTime.UtcNow + AutoResumeGrace;
            while (!Resuming(out _) && DateTime.UtcNow < graceUntil && Volatile.Read(ref stopping) == 0)
                await Task.Delay(PollInterval).ConfigureAwait(false);
            if (!Resuming(out _))
                break;
            while (Volatile.Read(ref stopping) == 0 && Resuming(out var pending))
            {
                waited = true;
                Status = pending is { } view
                    ? $"Supply interrupted · auto-resuming in {view.DueInSeconds}s ({view.Attempt}/{view.MaxAttempts})"
                    : "Carrying supply (resumed)";
                await Task.Delay(PollInterval).ConfigureAwait(false);
            }
            // If the resumed attempt also ended Interrupted, give the scheduler its tick before treating it as final.
            if (courier.Run is not { State: "Interrupted" } current || current.Run != runId)
                break;
        }
        if (Volatile.Read(ref stopping) != 0)
            courier.Stop();
        else if (waited)
            information?.Invoke($"MultiCharacterRunSupplyResumeSettled: courier={runId:N} state={courier.Run?.State ?? "none"}");
        return courier.Run is { } latest && latest.Run == runId ? latest : ended;
    }

    private StopRunException Supply(MultiCharacterMarketRunRecord record, string state, string supplyState, string detail)
    {
        record.SupplyState = supplyState;
        record.SupplyDetail = detail;
        return new StopRunException(state, $"Supply leg {supplyState.ToLowerInvariant()}: {detail}");
    }

    // ---- Phase 2: per-character market runs --------------------------------------------------------

    private async Task ListAsync(MultiCharacterMarketRunRecord record, ListingPlan plan, CharacterMarketRunOutcome outcome, bool reorganizeRetainers,
        ulong? retainerId, bool listOnly)
    {
        var character = outcome.Character;
        outcome.State = "Running";
        SetPhase(record, MultiCharacterRunPhase.Listing, character, $"Observing {character.CharacterName}'s stock");

        // R1: evaluate against this character's live stock, after the courier delivery and any sales since it was last seen.
        ListingPlan? slice = null;
        MarketRunEvaluation? evaluation = null;
        QuartermasterRuntimeSnapshot? snapshot = null;
        string? unknown = null;
        var until = DateTime.UtcNow + ObservationTimeout;
        while (true)
        {
            ThrowIfStopping();
            snapshot = runtime();
            if (ListingPlanCatalog.SameCharacter(snapshot.Owner, character))
            {
                if (snapshot.State.ListingPlans.FirstOrDefault(p => p.Id == plan.Id) is not { } latest)
                    throw new StopRunException("Stopped", "The Listing Plan was deleted.");
                if (latest.Revision != plan.Revision)
                    throw new StopRunException("Stopped", "The Listing Plan changed; the run stopped before the next character.");
                slice = retainerId is { } retainer
                    ? LocalRetainerSlice(latest, retainer, snapshot.Owner)
                    : LocalCharacterSlice(latest, snapshot.Owner);
                evaluation = MarketRunPlanner.Evaluate(slice, snapshot.Browser);
                var bagsObserved = InventoryScanner.PlayerBags.All(bag =>
                    snapshot.PlayerStorage.ObservedSources.Contains(bag.ToString(), StringComparer.Ordinal));
                if (bagsObserved && evaluation.IsComplete) break;
                unknown = !bagsObserved
                    ? "player bags have not been observed yet"
                    : evaluation.Items.Select(item => item.UnfilledUnits.UnknownReason ?? item.ReserveAfterRun.UnknownReason)
                        .FirstOrDefault(reason => reason is not null) ?? "part of its stock is unknown";
            }
            else unknown = $"the client is still logged in as {snapshot.Owner.CharacterName}";
            if (DateTime.UtcNow >= until)
            {
                Finish(record, outcome, "Failed",
                    $"MultiCharacterRunStockUnobserved: {character.CharacterName}'s stock was not fully observed within {ObservationTimeout.TotalSeconds:0}s ({unknown}); nothing was listed there.");
                return;
            }
            await Task.Delay(PollInterval).ConfigureAwait(false);
        }

        if (!MarketRunExecutor.HasWork(evaluation, reorganizeRetainers))
        {
            Finish(record, outcome, "NothingToDo", string.Empty);
            return;
        }
        Status = $"Waiting to start {character.CharacterName}'s market run";
        var startBy = DateTime.UtcNow + MarketStartTimeout;
        while (!markets.CanStart)
        {
            ThrowIfStopping();
            if (DateTime.UtcNow >= startBy)
            {
                var blocked = automation.AcquisitionBlockReason ?? markets.PersistenceError ??
                    (markets.Result?.RequiresAcknowledgement == true ? "the last market run needs review in Market first" : "the market run executor is busy");
                Finish(record, outcome, "Failed", $"MultiCharacterRunMarketBlocked: {character.CharacterName}'s market run could not start within {MarketStartTimeout.TotalSeconds:0}s: {blocked}");
                throw new StopRunException("Stopped", outcome.Reason);
            }
            await Task.Delay(PollInterval).ConfigureAwait(false);
        }

        // A single-retainer or single-character restock only lists: nothing is stowed or relocated.
        ItemPlacementRule[] placements = retainerId is null && !listOnly
            ? PlanOwnerPlacements(snapshot.State, plan.Owner, character)
            : [];
        var before = markets.Result;
        Status = $"Market run on {character.CharacterName}";
        var task = markets.RunAsync(slice!, evaluation, false, reorganizeRetainers, placements);
        // A Stop between the phase change and the run's own reset of its cancel flag is forwarded again.
        if (Volatile.Read(ref stopping) != 0) markets.Cancel();
        await task.ConfigureAwait(false);
        if (markets.Result is not { } result || ReferenceEquals(result, before))
        {
            Finish(record, outcome, "Failed", $"MultiCharacterRunNotStarted: {character.CharacterName}'s market run did not start " +
                $"({automation.AcquisitionBlockReason ?? "the plan or its evaluation changed before it began"}).");
            throw new StopRunException("Stopped", outcome.Reason);
        }
        outcome.MarketRunId = result.Id;
        // On top of what this character listed as its supply arrived.
        outcome.Listed += result.Mutations.Count(m => m.Intent.Kind == "Post" && m.Outcome == MarketMutationOutcome.Committed);
        outcome.Repriced += result.Mutations.Count(m => m.Intent.Kind == "Reprice" && m.Outcome == MarketMutationOutcome.Committed);
        outcome.StillShort = result.StillShort;
        // An unconfirmed move keeps the run on this character, whatever state the run itself ended in.
        Finish(record, outcome, result.State == "Completed" && result.RequiresAcknowledgement ? "Stopped" : result.State,
            result.RequiresAcknowledgement && result.Reason.Length == 0 ? "A move needs a check in Market." : result.Reason);
    }

    /// <summary>
    /// The placement rules <paramref name="character"/>'s market run stows by: the rules the Listing Plan's owner holds
    /// (one ranked chain per plan item, homes on any character), handed over as that character's own so the run honors
    /// the homes on its retainers. Homes on other characters stay the courier's. On the plan owner these are its rules.
    /// </summary>
    internal static ItemPlacementRule[] PlanOwnerPlacements(QuartermasterState state, OwnerScope planOwner, OwnerScope character) =>
        PlacementCatalog.OwnerPlacements(state, planOwner).Select(rule =>
        {
            var copy = PlacementCatalog.Copy(rule);
            if (!PlacementHome.SameCharacter(planOwner, character)) copy.Owner = character with { };
            return copy;
        }).ToArray();

    /// <summary>
    /// Counts a list-on-arrival pass of the running supply leg toward its character: the units the courier handed in
    /// were listed by <paramref name="result"/> before the next hand-in, ahead of that character's own market run.
    /// </summary>
    internal void RecordArrivalListing(OwnerScope character, MarketRunRecord result)
    {
        if (!IsRunning || Result is not { State: "Running", Phase: MultiCharacterRunPhase.Supply } record ||
            record.Characters.FirstOrDefault(c => ListingPlanCatalog.SameCharacter(c.Character, character)) is not { } outcome)
            return;
        var listed = result.Mutations.Count(m => m.Intent.Kind == "Post" && m.Outcome == MarketMutationOutcome.Committed);
        outcome.Listed += listed;
        outcome.Repriced += result.Mutations.Count(m => m.Intent.Kind == "Reprice" && m.Outcome == MarketMutationOutcome.Committed);
        Status = $"Carrying supply · {outcome.CharacterName} listed {outcome.Listed} on arrival";
        if (result.State != "Completed" || result.RequiresAcknowledgement)
            Add(record, $"{outcome.CharacterName}: listing on arrival ended {result.State} after {listed} listing(s)" +
                (result.Reason.Length == 0 ? string.Empty : $" · {result.Reason}"));
        Persist(record);
    }

    private void Finish(MultiCharacterMarketRunRecord record, CharacterMarketRunOutcome outcome, string state, string reason)
    {
        outcome.State = state;
        outcome.Reason = reason;
        if (state == "Failed") warning?.Invoke($"MultiCharacterRunCharacterFailed: run={record.Id:N} {reason}");
        Add(record, $"{outcome.CharacterName}: {state}" +
            (state is "Completed" or "Stopped" or "Cancelled" ? $" · listed {outcome.Listed}, repriced {outcome.Repriced}, still short {outcome.StillShort}" : string.Empty) +
            (reason.Length == 0 ? string.Empty : $" · {reason}"));
        ActiveCharacter = null;
        Persist(record);
    }

    // ---- Character switching -----------------------------------------------------------------------

    /// <summary>
    /// Logs in on <paramref name="target"/> through the courier's character-switch port, as the courier does: wait up
    /// to a minute for the switch to be allowed, then switch, under the automation lease so nothing else starts mid-login.
    /// </summary>
    private async Task SwitchAsync(OwnerScope target)
    {
        ThrowIfStopping();
        var phase = Phase == MultiCharacterRunPhase.Returning ? MultiCharacterRunPhase.Returning : MultiCharacterRunPhase.Switching;
        if (Result is { } record) SetPhase(record, phase, target, $"Switching to {target.CharacterName}");
        var leaseUntil = DateTime.UtcNow + MarketStartTimeout;
        IDisposable? lease;
        while (!automation.TryAcquire("multi-character market run", out lease))
        {
            ThrowIfStopping();
            if (DateTime.UtcNow >= leaseUntil)
                throw new StopRunException("Stopped", $"MultiCharacterRunSwitchBlocked: switching to {target.CharacterName}: {automation.AcquisitionBlockReason}");
            await Task.Delay(PollInterval).ConfigureAwait(false);
        }
        try
        {
            // The switch port keys its durable submission marker by step and polls the stop through CanContinue.
            CourierGame.Step.Value = Guid.NewGuid();
            CourierGame.CanContinue.Value = () => Volatile.Read(ref stopping) == 0 && !disposed;
            var eligibleBy = DateTimeOffset.UtcNow.AddSeconds(SwitchEligibilitySeconds);
            while (true)
            {
                var refusal = await login.SwitchRefusalAsync(Deadline.After("SwitchEligibilityObservation", 5)).ConfigureAwait(false);
                if (refusal is { Outcome: CourierOutcome.Succeeded, Value: null or "" }) break;
                ThrowIfStopping();
                if (DateTimeOffset.UtcNow >= eligibleBy)
                    throw new StopRunException("Stopped", $"MaySwitchNowDeadline: switching to {target.CharacterName} was not allowed within " +
                        $"{SwitchEligibilitySeconds}s: {(refusal.Outcome == CourierOutcome.Succeeded ? refusal.Value : $"{refusal.Code}: {refusal.Detail}")}");
                await Task.Delay(150).ConfigureAwait(false);
            }
            var switched = await login.SwitchAsync(target, Deadline.After("CharacterSwitch", SwitchSeconds)).ConfigureAwait(false);
            if (switched.Outcome == CourierOutcome.Cancelled || Volatile.Read(ref stopping) != 0)
                throw new OperationCanceledException();
            if (switched.Outcome != CourierOutcome.Succeeded)
                throw new StopRunException("Stopped", $"CharacterSwitch{switched.Outcome}: switching to {target.CharacterName}: {switched.Code}: {switched.Detail}");
            if (!ListingPlanCatalog.SameCharacter(switched.Value ?? new(), target))
                throw new StopRunException("Stopped", $"SwitchIdentityMismatch: expected {target.CharacterName}, logged in as {switched.Value?.CharacterName ?? "nobody"}.");
            information?.Invoke($"MultiCharacterRunSwitched: logged in as {target.CharacterName}.");
        }
        finally { lease!.Dispose(); }
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    /// <summary>The logged-in character's live projection, and every other scope character's last observed one.</summary>
    private Dictionary<ulong, BrowserProjection> Projections(QuartermasterRuntimeSnapshot snapshot, ListingPlan plan)
    {
        var projections = new Dictionary<ulong, BrowserProjection>();
        if (snapshot.Owner.LocalContentId is { } here) projections[here] = snapshot.Browser;
        foreach (var character in ListingPlanCatalog.Scope(plan))
            if (character.LocalContentId is { } id && !projections.ContainsKey(id) && courier.Stock(snapshot, character) is { } projection)
                projections[id] = projection;
        return projections;
    }

    private void SetPhase(MultiCharacterMarketRunRecord record, MultiCharacterRunPhase phase, OwnerScope? character, string status)
    {
        Phase = phase;
        record.Phase = phase;
        ActiveCharacter = character;
        Status = status;
        Persist(record);
    }

    private void ThrowIfStopping()
    {
        if (Volatile.Read(ref stopping) != 0 || disposed) throw new OperationCanceledException();
    }

    private static void Add(MultiCharacterMarketRunRecord record, string message) => record.Results.Add(message);

    /// <summary>The orchestration record is advisory (custody and mutations keep their own journals): a failed save warns and the run goes on.</summary>
    private void Persist(MultiCharacterMarketRunRecord record)
    {
        lock (gate)
        {
            if (disposed) return;
            try { store.Save(record); PersistenceError = null; }
            catch (Exception e)
            {
                PersistenceError = $"Multi-character run persistence failed: {e.Message}";
                warning?.Invoke($"MultiCharacterRunPersistFailed: run={record.Id:N}: {e.Message}");
            }
        }
    }

    private sealed class StopRunException(string state, string message) : Exception(message)
    {
        public string State { get; } = state;
    }
}

/// <summary>
/// Turns a multi-character plan's supply transfers into an ordinary <see cref="CourierPlan"/> through
/// <see cref="CourierPlanner.Build"/>, so the courier retrieves retainer stock with its own Retrieve step and packs
/// stacks (stack-size-1 sub parts included) into as many trips as the carrier's free slots need.
/// <para>
/// Each (item, quality) is netted per character (one that both gives and receives moves only the difference), and
/// what each receiver gets is split by where it ends up:
/// </para>
/// <list type="bullet">
/// <item>Units it is about to list (<see cref="MultiCharacterSupplyTransfer.ListQuantity"/>) become one courier line
/// into its bags, marked <see cref="CourierListOnArrival"/> on the plan (<see cref="CourierPlan.ListOnArrival"/>): the
/// courier hands them in a bag-sized batch at a time and lists each batch before the next, so they need no bag room
/// and no storage home.</item>
/// <item>Its reserve share is routed over the item's ranked placement homes (<see cref="PlacementRouter"/>): the rule the
/// Listing Plan's owner holds for the item, one chain per plan item with homes on any character. It becomes one courier
/// line per home retainer, delivered by the courier's ordinary hand-in and deposit batches.</item>
/// <item>Reserve units no home has room for are not planned at all: they stay with their source and are recorded in
/// <see cref="CourierPlan.Unplaced"/>, which never blocks the run.</item>
/// </list>
/// <para>
/// Every line is made of exact places: each source container it draws from is bounded to what it keeps (bags first,
/// then retainers in observed order) and the receiving container to what it holds plus what it receives, so a line
/// moves exactly its planned units and nothing outside the plan.
/// </para>
/// </summary>
internal static class MultiCharacterSupplyCourier
{
    /// <param name="placements">The placement catalog. An item's homes are the rule owned by the Listing Plan's owner: one
    /// ranked chain per plan item, whoever receives the units and whichever characters the homes are on.</param>
    /// <param name="retainers">The observed retainer cache the homes' room is read from.</param>
    /// <param name="listingRetainer">Set for a single-retainer restock: the arrivals are listed on that retainer only.</param>
    internal static CourierPlan Build(ListingPlan plan, IReadOnlyList<MultiCharacterSupplyTransfer> transfers,
        IReadOnlyList<CourierLocation> locations, InventoryView? carrier, CourierSettings settings,
        Func<uint, ItemMetadata> metadata, Func<uint, uint>? worldRegion, OwnerScope owner,
        IReadOnlyList<ItemPlacementRule>? placements = null, IReadOnlyDictionary<ulong, CachedRetainer>? retainers = null,
        ulong? listingRetainer = null)
    {
        var stowage = new StowagePlan
        {
            IsEphemeral = true, Id = plan.Id, Revision = plan.Revision, Owner = owner with { }, Name = plan.Name,
        };
        var rules = new List<TargetPlanItem>();
        var marks = new List<CourierListOnArrival>();
        var unplaced = ImmutableArray.CreateBuilder<Refusal>();
        // Home-bound lines by id: one the planner finds no room for leaves its units with the source, and the run goes on.
        var homeLines = new Dictionary<Guid, (string Sources, OwnerScope Home, ulong Retainer, int Units)>();
        var observed = retainers ?? new Dictionary<ulong, CachedRetainer>();
        // One projection across every item, so reserve shares bound for the same retainer share its slots honestly.
        var projected = new Dictionary<ulong, CachedRetainer>();
        foreach (var group in transfers.GroupBy(t => (t.ItemId, t.Quality)))
        {
            var (item, quality) = group.Key;
            var name = group.First().ItemName;
            var isHq = quality == ItemQualityPolicy.HqOnly;
            var stackSize = CourierPlanner.StackSize(metadata(item)) ?? 1;
            var net = new List<(OwnerScope Character, int Units)>();
            void Move(OwnerScope who, int units)
            {
                var index = net.FindIndex(entry => ListingPlanCatalog.SameCharacter(entry.Character, who));
                if (index < 0) net.Add((who, units));
                else net[index] = (net[index].Character, net[index].Units + units);
            }
            foreach (var transfer in group)
            {
                Move(transfer.Destination, transfer.Quantity);
                Move(transfer.Source, -transfer.Quantity);
            }
            // What each source container gives: bags first, then retainers that are not the item's homes, then its homes, so
            // homed reserve stays put, until the character's net units are covered.
            var homeRetainers = (PlacementCatalog.Find(placements ?? [], plan.Owner, item, quality)?.Homes ?? [])
                .Select(home => home.RetainerId).ToHashSet();
            var givers = new List<Giver>();
            foreach (var (who, units) in net.Where(entry => entry.Units < 0))
            {
                var give = -units;
                var held = locations.Where(at => at.Character.Matches(who))
                    .OrderBy(at => at.Retainer is null ? 0 : homeRetainers.Contains(at.Retainer.Value) ? 2 : 1)
                    .Select(at => (At: at, Units: Count(at, item, quality)))
                    .Where(entry => entry.Units > 0);
                foreach (var (at, has) in held)
                {
                    if (give == 0) break;
                    var take = Math.Min(has, give);
                    give -= take;
                    givers.Add(new(at, has, take));
                }
            }
            // One courier line of exact places moving up to `units` from the givers, in order, into one container. Units
            // a giver already holds in that very container are where they belong: they are settled without a move.
            (TargetPlanItem? Rule, OwnerScope Receiver, int Moved, string Sources) Line(int units, OwnerScope to, ulong? retainer, OwnerScope share)
            {
                var target = locations.FirstOrDefault(at => at.Retainer == retainer && PlacementHome.SameCharacter(at.Character, to));
                var receiver = target?.Character ?? to;
                var entries = ImmutableArray.CreateBuilder<CourierPlace>();
                var sources = new List<string>();
                var moved = 0;
                foreach (var giver in givers)
                {
                    if (units == 0) break;
                    var take = Math.Min(giver.Left, units);
                    if (take == 0) continue;
                    giver.Left -= take;
                    units -= take;
                    if (ReferenceEquals(giver.At, target)) continue;
                    // Bounded against what the container holds now: an earlier line's share of it is that line's own.
                    entries.Add(new(giver.At.Character with { }, giver.At.Retainer, giver.Has - take, giver.Has - take));
                    sources.Add(giver.At.Character.CharacterName);
                    moved += take;
                }
                if (moved == 0) return (null, receiver, 0, string.Empty);
                var has = target is null ? 0 : Count(target, item, quality);
                // An unobserved container holds nothing to the planner, which refuses the line as DestinationUnknown.
                entries.Add(new(receiver with { }, retainer, has + moved, has + moved));
                var rule = new TargetPlanItem
                {
                    // Stable per receiver's share and home, so refusals and the Market tab map lines back to the item.
                    Id = LineId(plan.Id, item, quality, retainer is null ? LineKind.List : LineKind.Home, share, retainer),
                    StowagePlanId = stowage.Id,
                    ItemId = item,
                    ItemName = name,
                    Quality = quality,
                    Courier = new CourierLine { Entries = entries.ToImmutable() },
                };
                rules.Add(rule);
                return (rule, receiver, moved, string.Join(", ", sources.Distinct(StringComparer.OrdinalIgnoreCase)));
            }

            var stays = new List<(OwnerScope Receiver, PlacementRoute Route, IReadOnlyList<PlacementHome> Homes)>();
            foreach (var (who, units) in net.Where(entry => entry.Units > 0))
            {
                // Listed on arrival: into the bags a batch at a time, each batch listed before the next.
                var toList = Math.Clamp(group.Where(t => ListingPlanCatalog.SameCharacter(t.Destination, who)).Sum(t => t.ListQuantity), 0, units);
                if (toList > 0 && Line(toList, who, null, who) is { Rule: { } listed } list)
                    marks.Add(new(listed.Id, list.Receiver with { }, list.Moved, listingRetainer));
                // The reserve share is kept: it goes to the item's homes in rank order, wherever they are.
                var reserve = units - toList;
                if (reserve <= 0) continue;
                IReadOnlyList<PlacementHome> homes = PlacementCatalog.Find(placements ?? [], plan.Owner, item, quality)?.Homes ?? [];
                var route = PlacementRouter.RouteOne(new(item, name, isHq, reserve), homes, observed, projected, _ => stackSize);
                foreach (var allocation in route.Allocations.Where(allocation => allocation.Units > 0))
                    if (Line(allocation.Units, allocation.Character, allocation.RetainerId, who) is { Rule: { } homed } home)
                        homeLines[homed.Id] = (home.Sources, home.Receiver, allocation.RetainerId, home.Moved);
                if (route.Unplaced > 0) stays.Add((who, route, homes));
            }
            // Units no home took were never drawn from a giver: they stay in the last source containers.
            var keepers = string.Join(", ", givers.Where(giver => giver.Left > 0).Select(giver => giver.At.Character.CharacterName)
                .Distinct(StringComparer.OrdinalIgnoreCase));
            foreach (var (who, route, homes) in stays)
            {
                var unseen = route.UnobservedHomes.FirstOrDefault();
                var (code, home) = route.UnplacedReason switch
                {
                    PlacementRouter.NoHome => ("HomeMissing", (PlacementHome?)null),
                    PlacementRouter.AtCap => ("HomeAtCap", homes.FirstOrDefault()),
                    _ when unseen is not null => ("HomeUnobserved", unseen),
                    _ => ("HomeFull", homes.FirstOrDefault()),
                };
                unplaced.Add(new(LineId(plan.Id, item, quality, LineKind.Stays, who, null), name, code, keepers.Length == 0 ? null : keepers,
                    home is null ? who.CharacterName : HomeOwner(home, observed),
                    To: home is null ? null : new(home.RetainerId, home.Character.LocalContentId), Units: route.Unplaced));
            }
        }
        var built = CourierPlanner.Build(stowage, rules, locations, carrier, settings, metadata, worldRegion: worldRegion, listOnArrival: marks);
        // A home the courier cannot deliver to keeps its line's units with the source like any other unplaced reserve:
        // one the courier planner finds full or unobserved (the cache and the courier's view can differ), or one it
        // cannot reach at all (no meeting bell, another account or region), which keeps the planner's own refusal with
        // the units that stay. Refusals of listed lines, and those that hold for the whole plan, still block the run.
        bool StaysBehind(Refusal refusal) => homeLines.ContainsKey(refusal.Line) && !CourierSession.IsPlanWide(refusal.Code);
        foreach (var refusal in built.Refusals.Where(StaysBehind))
        {
            var line = homeLines[refusal.Line];
            unplaced.Add(refusal.Code is "DestinationFull" or "DestinationUnknown"
                ? new(refusal.Line, refusal.Name, refusal.Code == "DestinationFull" ? "HomeFull" : "HomeUnobserved",
                    line.Sources.Length == 0 ? null : line.Sources, line.Home.CharacterName,
                    To: new(line.Retainer, line.Home.LocalContentId), Units: line.Units)
                : refusal.Units is null ? refusal with { Units = line.Units } : refusal);
        }
        return built with { Refusals = [.. built.Refusals.Where(refusal => !StaysBehind(refusal))], Unplaced = unplaced.ToImmutable() };
    }

    /// <summary>One source container's part of an item's supply: what it holds and what it has yet to give a line.</summary>
    private sealed class Giver(CourierLocation at, int has, int left)
    {
        public CourierLocation At { get; } = at;
        public int Has { get; } = has;
        public int Left { get; set; } = left;
    }

    private static string HomeOwner(PlacementHome home, IReadOnlyDictionary<ulong, CachedRetainer> observed) =>
        home.Character.CharacterName is { Length: > 0 } named ? named
            : observed.GetValueOrDefault(home.RetainerId)?.Owner.CharacterName is { Length: > 0 } cached ? cached : "another character";

    /// <summary>What a supply line (or a reserve share left unplanned) carries for its receiver.</summary>
    internal enum LineKind : byte { List = 1, Home = 2, Stays = 3 }

    /// <summary>
    /// The courier line id of one line of a listing plan's supply plan: one item variant's list-on-arrival share for a
    /// receiver, its reserve share for one home retainer, or (on <see cref="CourierPlan.Unplaced"/>) the reserve share no
    /// home took. Refusals and unplaced entries carry only their line, so the id is stable per plan, item, quality, kind,
    /// receiver and home, unique within the plan, and <see cref="LineItem"/> reads the item variant back out of it.
    /// </summary>
    internal static Guid LineId(Guid planId, uint item, ItemQualityPolicy quality, LineKind kind, OwnerScope receiver, ulong? retainer)
    {
        Span<byte> bytes = stackalloc byte[16];
        planId.TryWriteBytes(bytes);
        var id = BitConverter.GetBytes(item);
        for (var index = 0; index < id.Length; index++) bytes[index] ^= id[index];
        bytes[4] ^= (byte)(1 + (int)quality);
        bytes[5] ^= (byte)kind;
        // FNV-1a over the receiver and the home: deterministic across sessions, unlike string.GetHashCode.
        var hash = 14695981039346656037UL;
        void Mix(ulong value)
        {
            for (var shift = 0; shift < 64; shift += 8)
                hash = (hash ^ ((value >> shift) & 0xFF)) * 1099511628211UL;
        }
        Mix(receiver.LocalContentId ?? 0);
        if (receiver.LocalContentId is null)
            foreach (var c in $"{receiver.CharacterName}@{receiver.HomeWorldName}".ToUpperInvariant()) Mix(c);
        Mix(retainer ?? 0);
        var mixed = BitConverter.GetBytes(hash);
        for (var index = 0; index < mixed.Length; index++) bytes[6 + index] ^= mixed[index];
        return new Guid(bytes);
    }

    /// <summary>The item variant a <see cref="LineId"/> of <paramref name="planId"/> was made for; null for any other id.</summary>
    internal static (uint ItemId, ItemQualityPolicy Quality)? LineItem(Guid planId, Guid line)
    {
        Span<byte> plan = stackalloc byte[16];
        Span<byte> bytes = stackalloc byte[16];
        planId.TryWriteBytes(plan);
        line.TryWriteBytes(bytes);
        for (var index = 0; index < 16; index++) bytes[index] ^= plan[index];
        var quality = bytes[4] - 1;
        if (line == Guid.Empty || quality < 0 || !Enum.IsDefined(typeof(ItemQualityPolicy), quality)
            || bytes[5] is < (byte)LineKind.List or > (byte)LineKind.Stays)
            return null;
        return (BitConverter.ToUInt32(bytes[..4]), (ItemQualityPolicy)quality);
    }

    private static int Count(CourierLocation at, uint item, ItemQualityPolicy quality) =>
        at.Inventory.Stock.Where(stack => stack.ItemId == item &&
            (quality == ItemQualityPolicy.Any || stack.Hq == (quality == ItemQualityPolicy.HqOnly))).Sum(stack => stack.Units);
}
