using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RQ.Courier;
using RQ.Domain;
using RQ.Inventory;
using RQ.UI;

namespace RQ.Interop;

/// <summary>
/// The versioned courier IPC (<c>Quartermaster.v1.*Courier*</c>): status, direct carried transfers between
/// roster characters (gil and bag-held items, across regions through the bridge), stop and resume.
/// Runs start in the background through <see cref="CourierSession"/>, exactly as the UI starts them.
/// </summary>
public sealed class CourierIpcService
{
    public const string StatusSchema = "gooseworks-quartermaster-courier-status/v1";
    public const string TransferSchema = "gooseworks-quartermaster-courier-transfer/v1";
    public const string TransferToRetainerCapability = "courierTransferToRetainer.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string providerInstanceId;
    private readonly CourierSession session;
    private readonly Func<CourierSettings> settings;
    private readonly Func<InventoryView?> localBags;
    private readonly Func<MeetingBell?> bridge;
    private readonly Func<uint, uint> worldRegion;
    private readonly Func<uint, string> worldName;
    private readonly Func<uint, ItemMetadata> metadata;
    private readonly Action<string> warn;
    private readonly Func<IReadOnlyList<CourierLocation>>? locations;
    private readonly Func<ulong, string?>? retainerName;
    private readonly object gate = new();
    private (string RequestId, Guid Run, string Hash)? launched;

    /// <param name="localBags">The logged-in character's latest bags, observed on the framework thread.</param>
    public CourierIpcService(string providerInstanceId, CourierSession session, Func<CourierSettings> settings,
        Func<InventoryView?> localBags, Func<MeetingBell?> bridge, Func<uint, uint> worldRegion, Func<uint, string> worldName,
        Func<uint, ItemMetadata> metadata, Action<string> warn, Func<IReadOnlyList<CourierLocation>>? locations = null,
        Func<ulong, string?>? retainerName = null)
    {
        this.locations = locations;
        this.retainerName = retainerName;
        this.providerInstanceId = providerInstanceId;
        this.session = session;
        this.settings = settings;
        this.localBags = localBags;
        this.bridge = bridge;
        this.worldRegion = worldRegion;
        this.worldName = worldName;
        this.metadata = metadata;
        this.warn = warn;
    }

    internal static string RegionName(uint region) => region switch
    {
        1 => "Japan",
        2 => "North America",
        3 => "Europe",
        4 => "Oceania",
        _ => "",
    };

    private string HomeWorldName(OwnerScope who) =>
        !string.IsNullOrWhiteSpace(who.HomeWorldName) ? who.HomeWorldName : worldName(who.HomeWorldId ?? 0);

    private static MeetingBell? HomeBell(CourierSettings cfg, OwnerScope who) =>
        cfg.Bells.GetValueOrDefault(who.LocalContentId ?? 0) is { } bell && bell.World == who.HomeWorldId ? bell : null;

    private CourierPeer? CarrierPeer(CourierSettings cfg)
    {
        if (cfg.Carrier is not { HasStableIdentity: true } carrier)
            return null;
        var matches = session.Link.Peers.Where(p => CourierPlanner.Exact(p.Character, carrier)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // ---- GetCourierStatus ---------------------------------------------------------------------

    public string GetStatus()
    {
        try
        {
            var cfg = settings();
            var bags = localBags();
            var carrierPeer = CarrierPeer(cfg);
            var carrierBags = carrierPeer?.Bags;
            bool? IsPaired(OwnerScope who) =>
                carrierPeer?.PairedOwners is { } paired ? paired.Any(p => CourierPlanner.Exact(p, who)) : null;
            object? loggedIn = bags is { Character.HasStableIdentity: true } live ? new
            {
                localContentId = live.Character.LocalContentId,
                homeWorldId = live.Character.HomeWorldId,
                characterName = live.Character.CharacterName,
                homeWorldName = HomeWorldName(live.Character),
                regionId = worldRegion(live.Character.HomeWorldId ?? 0),
                regionName = RegionName(worldRegion(live.Character.HomeWorldId ?? 0)),
                carriedGil = live.Gil,
                freeBagSlots = live.FreeSlots,
                hasMeetingBell = HomeBell(cfg, live.Character) != null,
                meetingBellLabel = HomeBell(cfg, live.Character)?.Label,
                isPairedWithCarrier = IsPaired(live.Character),
            } : null;
            var carrierScope = cfg.Carrier is { HasStableIdentity: true } c ? c : null;
            var carrier = new
            {
                configured = carrierScope != null,
                online = carrierBags != null,
                localContentId = carrierScope?.LocalContentId,
                homeWorldId = carrierScope?.HomeWorldId,
                characterName = carrierScope?.CharacterName,
                homeWorldName = carrierScope == null ? null : HomeWorldName(carrierScope),
                regionId = carrierScope == null ? (uint?)null : worldRegion(carrierScope.HomeWorldId ?? 0),
                regionName = carrierScope == null ? null : RegionName(worldRegion(carrierScope.HomeWorldId ?? 0)),
                carriedGil = carrierBags?.Gil,
                freeBagSlots = carrierBags?.FreeSlots,
                carrierOptIn = carrierPeer?.CarrierOptIn,
                // Whether a transfer may name the carrier itself as its source (sending stock it already holds).
                canSendOwnStock = carrierPeer?.CarrierSourcing == true,
            };
            var bridgeBell = bridge();
            object? bridgeView = bridgeBell == null ? null : new
            {
                worldId = bridgeBell.World,
                worldName = worldName(bridgeBell.World),
                territoryId = bridgeBell.Territory,
                label = bridgeBell.Label,
            };
            var roster = cfg.LocalRoster.Where(o => o.HasStableIdentity).Select(o => new
            {
                localContentId = o.LocalContentId,
                homeWorldId = o.HomeWorldId,
                characterName = o.CharacterName,
                homeWorldName = HomeWorldName(o),
                regionId = worldRegion(o.HomeWorldId ?? 0),
                regionName = RegionName(worldRegion(o.HomeWorldId ?? 0)),
                hasMeetingBell = HomeBell(cfg, o) != null,
                meetingBellLabel = HomeBell(cfg, o)?.Label,
                isCarrier = CourierPlanner.Exact(o, cfg.Carrier),
                isPairedWithCarrier = IsPaired(o),
            }).ToArray();
            object? run = null;
            if (session.Conductor is { } conductor)
            {
                var journal = conductor.Journal();
                var snapshot = conductor.Snapshot();
                run = new
                {
                    runId = journal.Run == Guid.Empty ? null : journal.Run.ToString(),
                    requestId = journal.RequestId,
                    state = snapshot.State,
                    ownerPhase = snapshot.OwnerPhase,
                    carrierPhase = snapshot.CarrierPhase,
                    trip = snapshot.Trip,
                    trips = snapshot.Trips,
                    code = snapshot.Code,
                    detail = snapshot.Detail,
                    active = snapshot.State == "Running" || session.IsStarting,
                    canResume = snapshot.CanResume,
                    canClear = snapshot.CanClear,
                    custodyUnits = journal.Custody.Where(s => !s.IsGil).Sum(s => (long)s.Units),
                    custodyGil = journal.Custody.Where(s => s.IsGil).Sum(s => (long)s.Units),
                    // The carrier itself is the source: one delivery leg, no pickup.
                    fromCarrier = journal.Plan.Trips.Any(t => CourierConductor.FromCarrier(journal, t)),
                    // Additive: the run resumes itself under the same runId. Null when no automatic resume applies to it.
                    autoResume = session.AutoResume is { } auto && auto.Run == journal.Run ? new
                    {
                        pending = auto.Pending,
                        attempt = auto.Attempt,
                        maxAttempts = auto.MaxAttempts,
                        dueInSeconds = auto.Pending ? auto.DueInSeconds : (int?)null,
                        code = auto.Pending ? auto.Code : null,
                        exhausted = auto.Exhausted is { } last ? new { code = last.Code, detail = last.Detail } : null,
                        history = auto.History.Select(a => new { attempt = a.Attempt, at = a.At, state = a.State, code = a.Code, detail = a.Detail }),
                    } : null,
                };
            }
            return JsonSerializer.Serialize(new
            {
                schema = StatusSchema,
                providerInstanceId,
                // SubmitCourierTransfer accepts extraDeliveries: one pickup dropped off with several destinations in one run.
                supportsMultiDropoff = true,
                // SubmitCourierTransfer accepts extraPickups: further roster characters' bag or retainer stock picked up
                // for the destination in the same run.
                supportsExtraPickups = true,
                loggedIn,
                carrier,
                bridge = bridgeView,
                roster,
                run,
            }, JsonOptions);
        }
        catch (Exception e)
        {
            warn("CourierIpcStatus: " + e);
            return JsonSerializer.Serialize(new { schema = StatusSchema, providerInstanceId, error = "StatusUnavailable" }, JsonOptions);
        }
    }

    // ---- SubmitCourierTransfer ----------------------------------------------------------------

    private string Ack(string requestId, Guid? run, string status, string? code, string message)
        => Ack(requestId, run, status, code, message, null);

    /// <param name="blocking">The courier journal of the run that blocks this request: its request id and source are named.</param>
    private string Ack(string requestId, Guid? run, string status, string? code, string message, CourierJournal? blocking)
    {
        var (blockingId, blockingSource) = blocking is { Run: var held } && held != Guid.Empty ? Blocking(blocking.RequestId) : (null, null);
        if (code != null)
            warn($"CourierIpcTransfer {requestId}: {status} {code}: {message}" +
                 (blockingSource is null ? "" : $" Blocking run {blocking!.Run}: {blockingSource}{(blockingId is null ? "" : $" {blockingId}")}."));
        return JsonSerializer.Serialize(new CourierTransferAcknowledgement
        {
            ProviderInstanceId = providerInstanceId,
            RequestId = requestId,
            RunId = run is { } id && id != Guid.Empty ? id.ToString() : null,
            Status = status,
            ErrorCode = code,
            Message = message,
            BlockingRequestId = blockingId,
            BlockingSource = blockingSource,
        }, JsonOptions);
    }

    /// <summary>The prefix a delivered-stow forward's courier request id carries before the delivered-stow request id.</summary>
    internal const string DeliveredStowRequestPrefix = "delivered-stow:";

    /// <summary>
    /// Who started a run, from the courier request id it was started under: a delivered-stow forward (its delivered-stow
    /// request id), another plugin over this IPC (its courier request id), or the Courier pane (no request id).
    /// </summary>
    internal static (string? RequestId, string Source) Blocking(string? courierRequestId) => courierRequestId switch
    {
        null or "" => (null, "manual"),
        _ when courierRequestId.StartsWith(DeliveredStowRequestPrefix, StringComparison.Ordinal) =>
            (courierRequestId[DeliveredStowRequestPrefix.Length..], "delivered-stow"),
        _ => (courierRequestId, "ipc"),
    };

    /// <summary>"run X (delivered-stow Y)": the blocking run and what started it, for refusal messages.</summary>
    internal static string DescribeRun(CourierJournal journal)
    {
        var (id, source) = Blocking(journal.RequestId);
        return $"run {journal.Run} ({source}{(id is null ? "" : $" {id}")})";
    }

    /// <summary>
    /// The previous run a new one may archive and replace: a finished one, or an unresolved one holding no custody and no
    /// pending step (or started under this same request id, whose own retry this is). An unresolved run with a pending,
    /// unverified step may have moved goods, so it is never archived silently; it is resumed or cleared explicitly.
    /// </summary>
    internal static Guid? Replaceable(CourierJournal journal, string? requestId)
    {
        if (journal.Run == Guid.Empty)
            return null;
        if (journal.State is "Completed" or "Refused")
            return journal.Run;
        var unresolved = journal.State is "Failed" or "Interrupted" or "Indeterminate";
        return unresolved && journal.Custody.IsEmpty && (journal.Pending is null || requestId is { Length: > 0 } && journal.RequestId == requestId)
            ? journal.Run
            : null;
    }

    public string Submit(string json)
    {
        CourierTransferRequest? request;
        try { request = JsonSerializer.Deserialize<CourierTransferRequest>(json, JsonOptions); }
        catch (JsonException e) { return Ack("", null, "rejected", "InvalidRequest", e.Message); }
        if (request == null)
            return Ack("", null, "rejected", "InvalidRequest", "Empty request.");
        var requestId = request.RequestId?.Trim() ?? "";
        if (request.Schema != TransferSchema)
            return Ack(requestId, null, "rejected", "UnsupportedSchema", $"Expected {TransferSchema}.");
        if (requestId.Length == 0)
            return Ack("", null, "rejected", "RequestIdRequired", "Every transfer needs a requestId.");
        try
        {
            lock (gate)
                return SubmitLocked(request, requestId);
        }
        catch (Exception e)
        {
            warn($"CourierIpcTransfer {requestId}: {e}");
            return Ack(requestId, null, "rejected", "SubmissionFailed", e.Message);
        }
    }

    /// <summary>
    /// The request's identity-relevant payload: participants by id, gil, items merged by item and quality, and the
    /// return flags. A later request under the same id must hash the same or it is a conflict.
    /// </summary>
    internal static string CanonicalHash(CourierTransferRequest request, string requestId)
    {
        static string N(long value) => value.ToString(CultureInfo.InvariantCulture);
        var canonical = new StringBuilder().Append(TransferSchema).Append('|').Append(requestId)
            .Append('|').Append(N((long)(request.Source?.LocalContentId ?? 0))).Append('|').Append(N(request.Source?.HomeWorldId ?? 0))
            .Append('|').Append(N((long)(request.Destination?.LocalContentId ?? 0))).Append('|').Append(N(request.Destination?.HomeWorldId ?? 0))
            .Append('|').Append(N(request.GilAmount))
            .Append('|').Append(request.ReturnOwner ? '1' : '0').Append(request.ReturnDestinationHome ? '1' : '0').Append(request.ReturnCarrier ? '1' : '0');
        void Items(IReadOnlyList<CourierTransferRequestItem>? items)
        {
            foreach (var item in (items ?? []).GroupBy(i => (i.ItemId, i.IsHq, i.RetainerId, i.FromRetainers))
                         .OrderBy(g => g.Key.ItemId).ThenBy(g => g.Key.IsHq).ThenBy(g => g.Key.RetainerId).ThenBy(g => g.Key.FromRetainers))
            {
                canonical.Append('|').Append(N(item.Key.ItemId)).Append('|').Append(item.Key.IsHq ? '1' : '0').Append('|').Append(N(item.Sum(i => (long)i.Quantity)));
                // Absent before retainer targets existed: a request without them hashes exactly as it always did.
                if (item.Key.RetainerId is { } retainer)
                    canonical.Append("|r").Append(retainer.ToString(CultureInfo.InvariantCulture));
                // Absent before retainer pickups existed: a request without them hashes exactly as it always did.
                if (item.Key.FromRetainers)
                    canonical.Append("|fr");
            }
        }
        Items(request.Items);
        // Absent before further destinations existed: a single-destination request hashes exactly as it always did.
        foreach (var extra in (request.ExtraDeliveries ?? []).OrderBy(x => x.Destination?.LocalContentId ?? 0).ThenBy(x => x.Destination?.HomeWorldId ?? 0))
        {
            canonical.Append("|d").Append(N((long)(extra.Destination?.LocalContentId ?? 0))).Append('|').Append(N(extra.Destination?.HomeWorldId ?? 0));
            Items(extra.Items);
        }
        // Absent before further pickups existed: a request without them hashes exactly as it always did.
        foreach (var pickup in (request.ExtraPickups ?? []).OrderBy(x => x.Source?.LocalContentId ?? 0).ThenBy(x => x.Source?.HomeWorldId ?? 0))
        {
            canonical.Append("|p").Append(N((long)(pickup.Source?.LocalContentId ?? 0))).Append('|').Append(N(pickup.Source?.HomeWorldId ?? 0));
            foreach (var retainer in (pickup.SourceRetainerIds ?? []).Distinct().Order())
                canonical.Append("|sr").Append(retainer.ToString(CultureInfo.InvariantCulture));
            Items(pickup.Items);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }

    private string SubmitLocked(CourierTransferRequest request, string requestId)
    {
        if (session.Conductor is not { } conductor)
            return Ack(requestId, null, "rejected", "CourierNotLoaded", "The courier is not loaded.");
        var hash = CanonicalHash(request, requestId);
        var journal = conductor.Journal();
        // Idempotency covers every persisted run this request started (the current journal and the request index of closed
        // runs), so a request resubmitted after other runs never starts a second transfer. A different payload conflicts.
        if (conductor.RunsFor(requestId) is not { } known)
            return Ack(requestId, null, "rejected", "CourierHistoryIndexing", "The courier's request history is still loading; retry shortly.");
        if (known.FirstOrDefault(j => j.Hash is { } stored && stored != hash) is { } conflicting)
            return Ack(requestId, conflicting.Run, "rejected", "RequestConflict", "Request ID was already used with a different canonical payload.");
        if (launched is { } starting && starting.RequestId == requestId && starting.Hash != hash)
            return Ack(requestId, starting.Run, "rejected", "RequestConflict", "Request ID is starting with a different canonical payload.");
        // A run that provably moved nothing (refused, or stopped before any hand-in) runs again under the same id;
        // the current one is archived by the new run below.
        if (known.FirstOrDefault(j => j.Run == journal.Run) is { } current)
        {
            var answer = current.State switch
            {
                "Running" => Ack(requestId, current.Run, "already_running", null, "This request's run is in progress."),
                "Completed" => Ack(requestId, current.Run, "already_completed", null, "This request's run completed."),
                _ when session.IsStarting => Ack(requestId, current.Run, "already_running", null, "This request's run is starting."),
                _ when current.Untouched => null,
                _ => Ack(requestId, current.Run, "rejected", "CourierRunUnresolved", $"This request's run is {current.State} ({current.Code}); resume or clear it.", journal),
            };
            if (answer != null)
                return answer;
        }
        if (known.FirstOrDefault(j => j.State == "Completed") is { } completed)
            return Ack(requestId, completed.Run, "already_completed", null, "This request's run completed.");
        // A cleared run that may have moved anything could have delivered part of the transfer: sending it again could repeat that.
        if (known.FirstOrDefault(j => !j.Untouched) is { } cleared)
            return Ack(requestId, cleared.Run, "rejected", "CourierRunCleared",
                $"This request's run ended {cleared.State} ({cleared.Code}) and was cleared; it may have delivered part of the transfer. Submit what remains under a new request id.");
        if (launched is { } pending && pending.RequestId == requestId && session.IsStarting)
            return Ack(requestId, pending.Run, "already_running", null, "This request's run is starting.");
        if (session.IsActive)
            return Ack(requestId, journal.Run, "rejected", "CourierAlreadyRunning", $"Another courier run is active: {DescribeRun(journal)}.", journal);
        if (conductor.IsBusy)
            return Ack(requestId, journal.Run, "stopping", null, "Previous run is still finishing cleanup; retry shortly.", journal);
        // An unresolved previous run blocks while it holds custody or a pending step whose outcome is unverified; one with
        // neither is archived by the new run below, so starting again acknowledges it.
        var unresolved = journal.Run != Guid.Empty && journal.State is "Failed" or "Interrupted" or "Indeterminate";
        if (unresolved && Replaceable(journal, requestId) is null)
            return Ack(requestId, journal.Run, "rejected", "CourierRunUnresolved",
                $"The previous {DescribeRun(journal)} is {journal.State} ({journal.Code})" +
                (!journal.Custody.IsEmpty ? $" holding {journal.Custody.Sum(s => (long)s.Units):N0} unit(s) in custody"
                    : journal.Pending is { } unverified ? $" with its {unverified.Action.Phase} step unverified" : "") +
                "; resume or clear it first.", journal);

        var cfg = settings();
        static OwnerScope? Named(CourierTransferCharacter? who) => who == null ? null :
            new OwnerScope { LocalContentId = who.LocalContentId, HomeWorldId = who.HomeWorldId, CharacterName = who.CharacterName, HomeWorldName = who.HomeWorldName };
        static CourierTransferItem Item(CourierTransferRequestItem i) => new(i.ItemId, i.ItemName, i.IsHq, i.Quantity, i.RetainerId, i.FromRetainers);
        OwnerScope? Roster(CourierTransferCharacter? who) => Named(who) is { } named ? cfg.LocalRoster.FirstOrDefault(o => CourierPlanner.Exact(o, named)) : null;
        // The configured carrier may be the source: it then delivers stock it already holds.
        var fromCarrier = cfg.Carrier is { HasStableIdentity: true } && CourierPlanner.Exact(Named(request.Source), cfg.Carrier);
        var source = fromCarrier ? cfg.Carrier : Roster(request.Source);
        var destination = Roster(request.Destination);
        if (source == null || destination == null)
            return Ack(requestId, null, "rejected", "OutsideClientRoster",
                "The destination, and a source other than the carrier, must be characters of this client's service account.");
        var extras = ImmutableArray.CreateBuilder<CourierTransferDelivery>();
        foreach (var extra in request.ExtraDeliveries ?? [])
        {
            if (Roster(extra.Destination) is not { } further)
                return Ack(requestId, null, "rejected", "OutsideClientRoster",
                    $"Every further destination must be a character of this client's service account ({extra.Destination?.CharacterName ?? "unknown"} is not).");
            extras.Add(new(further, [.. (extra.Items ?? []).Select(Item)]));
        }
        var pickups = ImmutableArray.CreateBuilder<CourierTransferPickup>();
        foreach (var pickup in request.ExtraPickups ?? [])
        {
            if (Roster(pickup.Source) is not { } giver)
                return Ack(requestId, null, "rejected", "OutsideClientRoster",
                    $"Every further pickup must be from a character of this client's service account ({pickup.Source?.CharacterName ?? "unknown"} is not).");
            pickups.Add(new(giver, [.. (pickup.Items ?? []).Select(Item)],
                pickup.SourceRetainerIds is { Count: > 0 } only ? [.. only.Distinct()] : default));
        }
        var live = localBags();
        var carrierPeer = CarrierPeer(cfg);
        if (carrierPeer?.CarrierOptIn == false)
            return Ack(requestId, null, "rejected", "CarrierOptInOff",
                $"{cfg.Carrier!.CharacterName} does not have 'Carry for another character' enabled in Quartermaster.");
        if (fromCarrier && carrierPeer != null && carrierPeer.CarrierSourcing != true)
            return Ack(requestId, null, "rejected", "CarrierSourceUnsupported",
                $"{cfg.Carrier!.CharacterName}'s Quartermaster cannot send stock it holds; it needs the version this client runs.");
        var initiator = live?.Character is { HasStableIdentity: true } logged ? logged : fromCarrier ? destination : source;
        if (carrierPeer?.PairedOwners is { } paired && !paired.Any(p => CourierPlanner.Exact(p, initiator)))
            return Ack(requestId, null, "rejected", "OwnerNotPaired",
                $"{initiator.CharacterName} is not paired as an owner on {cfg.Carrier!.CharacterName}'s Quartermaster Courier settings.");
        var order = new CourierTransferOrder(source, destination, request.GilAmount,
            [.. (request.Items ?? []).Select(Item)],
            request.ReturnDestinationHome, requestId, extras.Count == 0 ? default : extras.ToImmutable(),
            pickups.Count == 0 ? default : pickups.ToImmutable());
        var named = order.Items.Any(i => i.RetainerId != null) || extras.Any(x => x.Items.Any(i => i.RetainerId != null));
        // Pickups are checked against the givers' observed bags and retainers, so they need the observed locations too.
        var (plan, refusal) = CourierTransferPlanner.Build(order, cfg, carrierPeer?.Bags, live, metadata, worldRegion, bridge(),
            named || extras.Count > 0 || pickups.Count > 0 ? locations?.Invoke() : null, retainerName);
        if (refusal != null || plan == null)
            return Ack(requestId, null, "rejected", refusal?.Code ?? "PlanningFailed", refusal?.Message ?? "No plan.");
        plan = plan with { RequestHash = hash };
        // A finished, or unresolved but provably idle, previous run is archived first; any other was refused above.
        var clear = Replaceable(journal, requestId);
        var run = Guid.NewGuid();
        var runSettings = cfg with { ReturnOwner = request.ReturnOwner, ReturnCarrier = request.ReturnCarrier };
        if (!session.StartPlan(plan, runSettings, clear, run))
            return Ack(requestId, null, "rejected", "CourierAlreadyRunning", "Another courier run is active.", conductor.Journal());
        launched = (requestId, run, hash);
        var gil = plan.Trips.SelectMany(t => t.Manifest).Where(s => s.IsGil).Sum(s => (long)s.Units);
        var stacks = plan.Trips.SelectMany(t => t.Manifest).Count(s => !s.IsGil);
        // Every destination in delivery order (the first trip's drop-offs; the order's own destination is last). A trip
        // planned as visits delivers to each visit that takes a hand-in.
        var receivers = extras.Count == 0 ? destination.CharacterName
            : string.Join(", ", plan.Trips.SelectMany(t => t.Visited
                    ? t.Visits.Where(v => !v.HandIn.IsDefaultOrEmpty).Select(v => v.Character)
                    : t.AllDeliveries().Select(d => d.Destination))
                .Select(who => who.CharacterName).Distinct(StringComparer.Ordinal));
        // Every giver: the source, then each further pickup.
        var givers = pickups.Count == 0 ? source.CharacterName
            : string.Join(" + ", pickups.Select(p => p.Source.CharacterName).Prepend(source.CharacterName).Distinct(StringComparer.Ordinal));
        return Ack(requestId, run, "accepted", null, fromCarrier
            ? $"{source.CharacterName} → {receivers}: {gil:N0} gil, {stacks} stack(s) from the carrier's bags via {plan.Trips[^1].Dropoff.Label}."
            : $"{givers} → {receivers}: {gil:N0} gil, {stacks} stack(s) in {plan.Trips.Length} trip(s) via " +
              $"{plan.Trips[0].Pickup.Label} / {plan.Trips[^1].Dropoff.Label}.");
    }

    // ---- PairCourierOwner ---------------------------------------------------------------------

    /// <summary>
    /// Pairs another character of this client's roster on the configured carrier. The carrier accepts it only
    /// from a client that already has a paired character, and only while its carrier opt-in is on.
    /// </summary>
    public string PairOwner(string json)
    {
        CourierTransferCharacter? who;
        try { who = JsonSerializer.Deserialize<CourierTransferCharacter>(json, JsonOptions); }
        catch (JsonException e) { return Ack("", null, "rejected", "InvalidRequest", e.Message); }
        if (who == null || who.LocalContentId == 0 || who.HomeWorldId == 0)
            return Ack("", null, "rejected", "InvalidRequest", "A character with localContentId and homeWorldId is required.");
        try
        {
            var cfg = settings();
            if (cfg.Carrier is not { HasStableIdentity: true } carrierScope)
                return Ack("", null, "rejected", "CarrierNotConfigured", "No carrier is configured on this client.");
            var named = new OwnerScope { LocalContentId = who.LocalContentId, HomeWorldId = who.HomeWorldId, CharacterName = who.CharacterName, HomeWorldName = who.HomeWorldName };
            if (cfg.LocalRoster.FirstOrDefault(o => CourierPlanner.Exact(o, named)) is not { } target)
                return Ack("", null, "rejected", "OutsideClientRoster", $"{who.CharacterName} is not a character of this client's service account.");
            var carrierPeer = CarrierPeer(cfg);
            if (carrierPeer == null)
                return Ack("", null, "rejected", "CarrierUnreachable", $"{carrierScope.CharacterName} is not online on a linked client.");
            if (carrierPeer.CarrierOptIn == false)
                return Ack("", null, "rejected", "CarrierOptInOff",
                    $"{carrierScope.CharacterName} does not have 'Carry for another character' enabled in Quartermaster.");
            var live = localBags()?.Character;
            if (carrierPeer.PairedOwners is { } paired && (live is not { HasStableIdentity: true } || !paired.Any(p => CourierPlanner.Exact(p, live))))
                return Ack("", null, "rejected", "OwnerNotPaired",
                    $"{live?.CharacterName ?? "The logged-in character"} is not paired on {carrierScope.CharacterName}.");
            if (carrierPeer.PairedOwners?.Any(p => CourierPlanner.Exact(p, target)) == true)
                return Ack("", null, "accepted", null, $"{target.CharacterName} is already paired on {carrierScope.CharacterName}.");
            // Never block the IPC callback thread (which may be the framework thread) on a peer round-trip;
            // callers observe confirmation through GetCourierStatus once the carrier republishes presence.
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var result = await session.Link.PairOwnerAsync(carrierScope, target, cts.Token).ConfigureAwait(false);
                    if (result.Outcome != CourierOutcome.Succeeded)
                        warn($"CourierIpcPair {target.CharacterName}: {result.Code}: {result.Detail}");
                }
                catch (Exception ex) { warn($"CourierIpcPair {target.CharacterName}: {ex.Message}"); }
            });
            return Ack("", null, "accepted", null, $"Pairing {target.CharacterName} on {carrierScope.CharacterName}...");
        }
        catch (Exception e)
        {
            warn("CourierIpcPair: " + e);
            return Ack("", null, "rejected", "PairFailed", e.Message);
        }
    }

    // ---- StopCourierRun / ResumeCourierRun / ClearCourierRun ----------------------------------------------------

    private static Guid? RunOf(string json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var request = JsonSerializer.Deserialize<CourierRunRequest>(json, JsonOptions);
            if (string.IsNullOrWhiteSpace(request?.RunId))
                return null;
            if (Guid.TryParse(request.RunId, out var run))
                return run;
            error = "runId is not a run id.";
        }
        catch (JsonException e) { error = e.Message; }
        return Guid.Empty;
    }

    public string Stop(string json)
    {
        var wanted = RunOf(json, out var error);
        if (error != null)
            return Ack("", null, "rejected", "InvalidRequest", error);
        if (session.Conductor is not { } conductor)
            return Ack("", null, "rejected", "CourierNotLoaded", "The courier is not loaded.");
        var journal = conductor.Journal();
        if (wanted is { } run && run != journal.Run)
            return Ack("", journal.Run, "rejected", "RunMismatch", "That run is not the current courier run.");
        // Decided under the launch lock, so an automatic resume cannot launch between "not running" and the cancel.
        return session.UnderLaunchGate(() =>
        {
            var current = conductor.Journal();
            if (current.State != "Running" && !session.IsStarting)
            {
                // A halted run is not resumed automatically after a Stop.
                session.CancelAutoResume("IPC Stop");
                return Ack(current.RequestId ?? "", current.Run, "idle", null, $"No run is active ({current.State}).");
            }
            session.Stop();
            return Ack(current.RequestId ?? "", current.Run, "stopping", null, "Stopping at the next verified checkpoint.");
        });
    }

    /// <summary>
    /// The escape hatch over IPC, identical to the run pane's Clear: forgets the named run whatever it holds or awaits.
    /// Refused only when the courier is not loaded, a run is active (stop it first), or the named run is not the
    /// current one (already cleared, or another run). Accepted clears report status "clearing"; GetCourierStatus
    /// shows no run once it lands.
    /// </summary>
    public string Clear(string json)
    {
        string requestId = "";
        Guid run = Guid.Empty;
        try
        {
            var request = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<CourierRunRequest>(json, JsonOptions);
            requestId = request?.RequestId?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(request?.RunId) || !Guid.TryParse(request.RunId, out run) || run == Guid.Empty)
                return Ack(requestId, null, "rejected", "InvalidRequest", "runId must name the run to clear.");
        }
        catch (JsonException e) { return Ack(requestId, null, "rejected", "InvalidRequest", e.Message); }
        if (session.Conductor is not { } conductor)
            return Ack(requestId, run, "rejected", "CourierNotLoaded", "The courier is not loaded.");
        var journal = conductor.Journal();
        if (run != journal.Run)
            return Ack(requestId, journal.Run, "rejected", "RunNotCurrent",
                journal.Run == Guid.Empty ? $"Run {run} is already cleared." : $"Run {run} is not the current courier run.");
        if (session.IsActive)
            return Ack(requestId, run, "rejected", "CourierAlreadyRunning", "The run is active; stop it before clearing.", journal);
        warn($"CourierIpcClear {requestId}: clearing run {run} ({journal.State} {journal.Code}).");
        var launched = session.Clear(run, (_, fault) =>
        {
            if (fault != null)
                warn($"CourierIpcClear {requestId}: run {run} not cleared: {fault.Message}");
        }, CourierClearSource.Ipc);
        return launched
            ? Ack(requestId, run, "clearing", null, $"Clearing run {run}.")
            : Ack(requestId, run, "rejected", "CourierAlreadyRunning", "The run is active; stop it before clearing.", journal);
    }

    public string Resume(string json)
    {
        var wanted = RunOf(json, out var error);
        if (error != null)
            return Ack("", null, "rejected", "InvalidRequest", error);
        if (session.Conductor is not { } conductor)
            return Ack("", null, "rejected", "CourierNotLoaded", "The courier is not loaded.");
        var journal = conductor.Journal();
        if (wanted is { } run && run != journal.Run)
            return Ack("", journal.Run, "rejected", "RunMismatch", "That run is not the current courier run.");
        if (session.IsActive)
            return Ack(journal.RequestId ?? "", journal.Run, "rejected", "CourierAlreadyRunning", "The run is already active.", journal);
        if (conductor.IsBusy)
            return Ack(journal.RequestId ?? "", journal.Run, "stopping", null, "Previous run is still finishing cleanup; retry shortly.", journal);
        if (!conductor.Snapshot().CanResume)
            return Ack(journal.RequestId ?? "", journal.Run, "rejected", "RunNotResumable", $"The run is {journal.State} ({journal.Code}) and cannot resume.");
        if (!session.Resume())
            return session.IsActive
                ? Ack(journal.RequestId ?? "", journal.Run, "rejected", "CourierAlreadyRunning", "The run is already active.", journal)
                : Ack(journal.RequestId ?? "", journal.Run, "rejected", "RunNotResumable", $"The run is {journal.State} ({journal.Code}) and cannot resume.");
        return Ack(journal.RequestId ?? "", journal.Run, "accepted", null, "Resuming from the journal.");
    }
}
