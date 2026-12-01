using System.Collections.Immutable;
using System.Text.Json.Serialization;
using RQ.Domain;
using RQ.Inventory;

namespace RQ.Courier;

/// <summary>
/// One container of one character listed on a courier line: its bags (null Retainer) or one retainer.
/// Min and Max bound what it holds once the run is done: below Min it is filled, above Max it gives the
/// excess, and inside the band it is left alone. Min equal to Max holds exactly that many (0 drains it);
/// with neither set the place is a pool that supplies and absorbs whatever the line's other places need
/// (see <see cref="CourierDistribution"/>).
/// </summary>
public sealed record CourierPlace(OwnerScope Character, ulong? Retainer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Min = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Max = null)
{
    /// <summary>The largest bound a place takes.</summary>
    public const int Limit = 999_999_999;

    internal bool Is(OwnerScope character, ulong? retainer) => Retainer == retainer && Character.Matches(character);

    /// <summary>Neither bound set: the place supplies and absorbs whatever the line needs.</summary>
    [JsonIgnore]
    internal bool IsPool => Min is null && Max is null;

    /// <summary>Bounds clamped to [0, <see cref="Limit"/>] and ordered so Min never exceeds Max.</summary>
    internal static (int? Min, int? Max) Normalize(int? min, int? max)
    {
        static int? Clamp(int? value) => value is { } v ? Math.Clamp(v, 0, Limit) : null;
        (min, max) = (Clamp(min), Clamp(max));
        return min is { } lo && max is { } hi && lo > hi ? (hi, lo) : (min, max);
    }
}

/// <summary>
/// A place as written while lines listed sources and destinations apart: Target is what it should hold
/// after the run, null leaving it to the line's other places. Read from older state and converted to
/// <see cref="CourierLine.Entries"/> by <see cref="CourierDistribution.ConvertRoles"/>.
/// </summary>
public sealed record LegacyRoleCourierPlace(OwnerScope Character, ulong? Retainer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Target = null)
{
    internal bool Is(OwnerScope character, ulong? retainer) => Retainer == retainer && Character.Matches(character);
}

/// <summary>
/// A place as written before lines listed their sources and destinations apart: After is what it
/// should hold after the run, Destination marks a place the user added to receive the item. Read from
/// older state and converted by <see cref="CourierDistribution.Resolve"/>.
/// </summary>
public sealed record LegacyCourierPlace(OwnerScope Character, ulong? Retainer, int? After = null, bool Destination = false)
{
    internal bool Is(OwnerScope character, ulong? retainer) => Retainer == retainer && Character.Matches(character);
}

/// <summary>
/// A Courier plan line: one item and the places that take part in moving it, each listed once in
/// order with its bounds. Places not listed are never touched. Everything that moves is derived from
/// these places and observed stock (see <see cref="CourierDistribution"/>).
/// <see cref="Sources"/> and the members after it are older shapes, read and never written: places
/// listed by role (converted on load by <c>StowagePlanMigration.CollapseCourierLines</c> and wherever
/// the line is solved), places written before roles were listed apart (kept until stock is known, then
/// converted by <see cref="CourierDistribution.Resolve"/>), and the per-route shape folded into places on load.
/// </summary>
public sealed record CourierLine
{
    public ImmutableArray<CourierPlace> Entries { get; init; } = [];

    /// <summary>Whether the user dismissed the place this line would otherwise suggest.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuggestionDismissed { get; init; }

    /// <summary>Whether the user dismissed the source a line listed by role would otherwise suggest.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool SourceSuggestionDismissed { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public ImmutableArray<LegacyRoleCourierPlace> Sources { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public ImmutableArray<LegacyRoleCourierPlace> Destinations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public ImmutableArray<LegacyCourierPlace> Places { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public OwnerScope? Character { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public ulong? SourceRetainerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public OwnerScope? SourceCharacter { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public bool KeepInSource { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public ulong? RetainerId { get; init; }

    /// <summary>Whether this line still has the per-route shape and awaits migration.</summary>
    [JsonIgnore]
    internal bool IsLegacy => Character is not null;

    /// <summary>Whether this line still holds places written before roles were listed apart.</summary>
    [JsonIgnore]
    internal bool HasLegacyPlaces => !Places.IsDefaultOrEmpty;

    /// <summary>Whether this line still lists places by role.</summary>
    [JsonIgnore]
    internal bool HasLegacyRoles => !Sources.IsDefaultOrEmpty || !Destinations.IsDefaultOrEmpty;

    /// <summary>Whether this line still holds an older shape that solving converts (<see cref="CourierDistribution.Resolve"/>).</summary>
    [JsonIgnore]
    internal bool NeedsResolve => HasLegacyPlaces || HasLegacyRoles;

    [JsonIgnore]
    internal ImmutableArray<LegacyCourierPlace> LegacyPlaces => Places.IsDefault ? [] : Places;

    [JsonIgnore]
    internal ImmutableArray<LegacyRoleCourierPlace> LegacySources => Sources.IsDefault ? [] : Sources;

    [JsonIgnore]
    internal ImmutableArray<LegacyRoleCourierPlace> LegacyDestinations => Destinations.IsDefault ? [] : Destinations;

    internal bool Lists(OwnerScope who, ulong? retainer) => Entries.Any(place => place.Is(who, retainer));

    /// <summary>Lists a place last with the given bounds; a place already listed is left as it is.</summary>
    internal CourierLine WithPlace(OwnerScope who, ulong? retainer, int? min = null, int? max = null)
    {
        if (Lists(who, retainer))
            return this;
        var (lo, hi) = CourierPlace.Normalize(min, max);
        return this with { Entries = Entries.Add(new(who with { }, retainer, lo, hi)) };
    }

    /// <summary>Sets a listed place's bounds; both null makes it a pool. A place not listed is left off.</summary>
    internal CourierLine WithBounds(OwnerScope who, ulong? retainer, int? min, int? max)
    {
        var (lo, hi) = CourierPlace.Normalize(min, max);
        for (var i = 0; i < Entries.Length; i++)
            if (Entries[i].Is(who, retainer))
                return this with { Entries = Entries.SetItem(i, Entries[i] with { Min = lo, Max = hi }) };
        return this;
    }

    /// <summary>Removes a place from the line.</summary>
    internal CourierLine Without(OwnerScope who, ulong? retainer) =>
        Lists(who, retainer) ? this with { Entries = [.. Entries.Where(place => !place.Is(who, retainer))] } : this;

    public bool Equals(CourierLine? other) =>
        other is not null && Entries.SequenceEqual(other.Entries) &&
        SuggestionDismissed == other.SuggestionDismissed && SourceSuggestionDismissed == other.SourceSuggestionDismissed &&
        LegacySources.SequenceEqual(other.LegacySources) && LegacyDestinations.SequenceEqual(other.LegacyDestinations) &&
        LegacyPlaces.SequenceEqual(other.LegacyPlaces) &&
        Equals(Character, other.Character) && SourceRetainerId == other.SourceRetainerId && Equals(SourceCharacter, other.SourceCharacter) &&
        KeepInSource == other.KeepInSource && RetainerId == other.RetainerId;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var place in Entries)
            hash.Add(place);
        foreach (var place in LegacySources)
            hash.Add(place);
        foreach (var place in LegacyDestinations)
            hash.Add(place);
        foreach (var place in LegacyPlaces)
            hash.Add(place);
        hash.Add(SuggestionDismissed);
        hash.Add(SourceSuggestionDismissed);
        hash.Add(Character);
        hash.Add(SourceRetainerId);
        return hash.ToHashCode();
    }
}
public readonly record struct WardPoint(float X,float Y,float Z)
{
    internal System.Numerics.Vector3 Position => new(X,Y,Z);
}
public sealed record MeetingBell(uint Territory, uint World, uint ObjectId, float X, float Y, float Z, string Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ward = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Subdivision = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Shard = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WardPoint[]? Trail = null)
{
    internal int ApproachSeconds => Ward.HasValue ? 300 : 150;
    /// <summary>
    /// A rendezvous at a city's main aetheryte rather than a summoning bell (ObjectId 0): used where a
    /// side cannot meet the carrier on its own home world, such as the cross-region Ravana — Ul'dah bridge.
    /// No retainer can be reached there, so only carried stock and gil change hands.
    /// </summary>
    [JsonIgnore]
    internal bool IsPlaza => ObjectId == 0;
    internal bool HasRoute => Ward!=null && Shard is >0 && Trail is {Length:>0};
    public bool SamePlace(MeetingBell other) => this with { Label = "",Shard=null,Trail=null } == other with { Label = "",Shard=null,Trail=null };
}
public sealed record CourierSettings
{
    public OwnerScope? Carrier { get; init; }
    public OwnerScope? PairedOwner { get; init; }
    public ImmutableArray<OwnerScope> PairedOwners { get; init; } = [];
    internal IEnumerable<OwnerScope> Owners => PairedOwners.Concat(PairedOwner is {} one ? [one] : []).DistinctBy(x=>(x.LocalContentId,x.HomeWorldId));
    internal bool IsPaired(OwnerScope who) => Owners.Any(o=>CourierPlanner.Exact(o,who));
    public ImmutableArray<OwnerScope> LocalRoster { get; init; } = [];
    public bool CarrierOptIn { get; init; }
    public bool ReturnOwner { get; init; } = true;
    public bool ReturnCarrier { get; init; } = true;
    /// <summary>A halted run the resume checks would accept is resumed automatically, a bounded number of times.</summary>
    public bool AutoResume { get; init; } = true;
    public ImmutableDictionary<ulong, MeetingBell> Bells { get; init; } = ImmutableDictionary<ulong, MeetingBell>.Empty;
}
public sealed record BagStock(uint ItemId, bool Hq, int Units);
/// <summary>
/// A character's bags: its stacks, free slots and carried gil. Gil is never a stack: it takes no slot and
/// is counted under (<see cref="CourierPlanner.GilItemId"/>, NQ), the same key trades verify it under.
/// </summary>
public sealed record InventoryView(OwnerScope Character, int FreeSlots, ImmutableArray<BagStock> Stock,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Gil = 0)
{
    public int Count(uint item, bool hq) => item == CourierPlanner.GilItemId && !hq ? Gil
        : Stock.Where(x => x.ItemId == item && x.Hq == hq).Sum(x => x.Units);
}
public sealed record CourierLocation(OwnerScope Character, ulong? Retainer, InventoryView Inventory);
public sealed record Shipment(Guid Line, uint Item, string Name, bool Hq, int Units, int StackSize,
    ulong? From, ulong? To, OwnerScope Source, OwnerScope Destination)
{
    /// <summary>Carried gil: one shipment of up to the gil cap, taking no bag slot on any side and never a retainer.</summary>
    [JsonIgnore]
    internal bool IsGil => Item == CourierPlanner.GilItemId;
}
/// <summary>
/// One carrier round from Source to Destination. A Local trip moves between containers of one character:
/// the owner withdraws and deposits at its own bell with no carrier and no trade. A trip whose Source is the
/// run's carrier has no pickup leg: the carrier's own units are claimed into custody and delivered (its Pickup
/// is its Dropoff).
/// </summary>
/// <param name="Deliveries">A trip that drops one pickup off with several destinations: each drop-off in delivery order,
/// its manifest the part of <paramref name="Manifest"/> bound for it. Destination and Dropoff then mirror the last one.
/// Default (and omitted from the journal) for a trip with one destination, which reads exactly as before.</param>
public sealed record CourierTrip(OwnerScope Source, OwnerScope Destination, MeetingBell Pickup, MeetingBell Dropoff,
    ImmutableArray<Shipment> Manifest,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<CourierDropoff> Deliveries = default)
{
    /// <summary>
    /// A trip planned as character visits (<see cref="CourierPlanner.Build"/>): each visit is one login at one bell that
    /// hands the carrier's cargo for that character in, runs its own moves and hands its pickups out. Source/Pickup then
    /// mirror the first visit, Destination/Dropoff the last, and <see cref="Manifest"/> lists every shipment of the trip
    /// once. Default (and omitted from the journal) for a trip written before visits, which reads exactly as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CourierVisit> Visits { get; init; }

    /// <summary>Whether this trip is planned as character visits.</summary>
    [JsonIgnore]
    internal bool Visited => !Visits.IsDefaultOrEmpty;

    /// <summary>
    /// A trip that needs no carrier: one character's own moves, or (planned as visits) visits that hand nothing in or out.
    /// </summary>
    internal bool Local => Visited ? Visits.All(v => !v.Carried) : CourierPlanner.Exact(Source, Destination);

    /// <summary>Every drop-off of the trip in delivery order: <see cref="Deliveries"/>, or the trip's one destination.</summary>
    public ImmutableArray<CourierDropoff> AllDeliveries() =>
        Deliveries.IsDefaultOrEmpty ? [new(Destination, Dropoff, Manifest)] : Deliveries;

    /// <summary>The drop-off a step names (<see cref="CourierStep.Dropoff"/>); the trip's one destination when it has one.</summary>
    internal CourierDropoff DropoffAt(int dropoff)
    {
        var all = AllDeliveries();
        return dropoff >= 0 && dropoff < all.Length ? all[dropoff]
            : throw new CourierFault(CourierOutcome.Failed, "ScheduleShapeMismatch", $"Trip has no drop-off {dropoff} (it has {all.Length}).");
    }

    /// <summary>
    /// This trip carrying only <paramref name="batch"/> (a bag-slot split): each drop-off keeps the stacks bound for its
    /// destination, those left with none are dropped, and a trip left with one destination becomes a plain trip to it.
    /// </summary>
    internal CourierTrip Carrying(ImmutableArray<Shipment> batch)
    {
        if (Deliveries.IsDefaultOrEmpty)
            return this with { Manifest = batch };
        ImmutableArray<CourierDropoff> kept = [.. Deliveries
            .Select(d => d with { Manifest = [.. batch.Where(s => CourierPlanner.Exact(s.Destination, d.Destination))] })
            .Where(d => !d.Manifest.IsEmpty)];
        if (kept.IsEmpty || kept.Sum(d => d.Manifest.Length) != batch.Length)
            throw new CourierFault(CourierOutcome.Failed, "ScheduleShapeMismatch", "A split trip's stacks do not all belong to one of its drop-offs.");
        var last = kept[^1];
        return this with
        {
            Destination = last.Destination, Dropoff = last.Dropoff, Manifest = batch,
            Deliveries = kept.Length == 1 ? default : kept,
        };
    }
}
/// <summary>One drop-off of a trip with several destinations: who receives, where, and the stacks bound for it.</summary>
public sealed record CourierDropoff(OwnerScope Destination, MeetingBell Dropoff, ImmutableArray<Shipment> Manifest);
/// <summary>
/// One login of one character at its meeting bell inside a <see cref="CourierTrip"/>: the carrier's cargo bound for it
/// (HandIn), its own moves between its containers (Local), and what it gives the carrier (HandOut). The conductor runs
/// them in the order that keeps the most bag slots free: bag-to-retainer deposits, the hand-in and its deposit,
/// retainer-to-retainer passes, the retrieval and hand-out, retainer-to-bag stays, then consolidation.
/// </summary>
public sealed record CourierVisit(OwnerScope Character, MeetingBell Bell, ImmutableArray<Shipment> HandIn,
    ImmutableArray<Shipment> Local, ImmutableArray<Shipment> HandOut)
{
    /// <summary>Whether the visit trades with the carrier at all; a visit that does not never touches it.</summary>
    [JsonIgnore]
    internal bool Carried => !HandIn.IsDefaultOrEmpty || !HandOut.IsDefaultOrEmpty;

    /// <summary>Bag stacks deposited into a retainer: they free bag slots, so they run first.</summary>
    internal ImmutableArray<Shipment> Deposits => [.. (Local.IsDefault ? [] : Local).Where(s => s.From == null && s.To != null)];
    /// <summary>Stacks passing from one retainer to another through the bags (net zero bag slots).</summary>
    internal ImmutableArray<Shipment> Passes => [.. (Local.IsDefault ? [] : Local).Where(s => s.From != null && s.To != null)];
    /// <summary>Retainer stacks that stay in the bags: they keep their slots, so they run last.</summary>
    internal ImmutableArray<Shipment> Stays => [.. (Local.IsDefault ? [] : Local).Where(s => s.From != null && s.To == null)];
}
/// <summary>A container a refused move touched: a retainer, or the character's bags when <see cref="Retainer"/> is null.</summary>
public sealed record RefusalContainer(ulong? Retainer, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? Character = null);
/// <summary>
/// Why a courier line cannot run. The optional context says where and by how much, so the refusal can name the container
/// and the tripped limit; refusals journaled before it was recorded carry none.
/// </summary>
/// <param name="From">The source container, when the refused move had one.</param>
/// <param name="To">The destination container, when the refused move had one.</param>
/// <param name="Units">DestinationFull: the units that needed room. SourceShort: the units the source lacked.</param>
/// <param name="SlotsNeeded">DestinationFull: the free slots the units needed after topping up partial stacks.</param>
/// <param name="FreeSlots">DestinationFull: the destination's free slots left when this line was planned.</param>
/// <param name="FreeSlotsObserved">DestinationFull: the destination's free slots as observed, before earlier moves of this plan claimed any.</param>
public sealed record Refusal(Guid Line, string Name, string Code, string? Source=null, string? Destination=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RefusalContainer? From=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RefusalContainer? To=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Units=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SlotsNeeded=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FreeSlots=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FreeSlotsObserved=null);
/// <summary>
/// Destination-side consolidation for one line: once its units are delivered, gather the item's
/// stray stacks on Destination's other retainers into Retainer (the line's rank 1).
/// </summary>
public sealed record CourierConsolidation(OwnerScope Destination, Guid Line, uint Item, string Name,
    ItemQualityPolicy Quality, ulong Retainer, int StackSize);
/// <summary>
/// Marks one courier line's cross-character, bag-bound deliveries to <see cref="Destination"/> as listed on arrival: the
/// destination is about to put those units on the market board, so they are never given a storage home. The conductor
/// hands them into the bags in batches that fit the free slots and runs a listing pass after each batch
/// (<see cref="CourierPhase.List"/>) before the next hand-in, so the whole share never has to fit the bags at once and
/// the planner reserves no bag room for it. Every other shipment of a plan is home-bound: it rests where its
/// <see cref="Shipment.To"/> says (a retainer, or the bags when null).
/// </summary>
/// <param name="Line">The courier line (<see cref="Shipment.Line"/>) whose deliveries are listed on arrival.</param>
/// <param name="Destination">The character that receives and lists them.</param>
/// <param name="Units">The units of the line planned to be listed by <paramref name="Destination"/>.</param>
/// <param name="Retainer">Set when only this retainer's listings are restocked; otherwise every listing of the
/// character's part of the listing plan may take the units.</param>
public sealed record CourierListOnArrival(Guid Line, OwnerScope Destination, int Units,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? Retainer = null);
/// <param name="ReturnDestinationHome">After the last deposit, a destination left off its home world (at a bridge) returns home.</param>
/// <param name="RequestId">The IPC request that submitted this plan, its idempotency key; null for plans started in the UI.</param>
public sealed record CourierPlan(Guid PlanId, long Revision, ImmutableArray<CourierTrip> Trips, ImmutableArray<Refusal> Refusals,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReturnDestinationHome = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null)
{
    /// <summary>Absent in journals written before destination consolidation, which read as none.</summary>
    public ImmutableArray<CourierConsolidation> Consolidations { get; init; } = [];

    /// <summary>
    /// The canonical payload hash of the IPC request behind <see cref="RequestId"/>; a later request under the same id
    /// with another payload is a conflict. Absent for UI plans and in journals written before it was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestHash { get; init; }

    /// <summary>
    /// The deliveries the destination lists on the market board as they arrive (see <see cref="CourierListOnArrival"/>).
    /// A shipment is list-on-arrival when <see cref="ListsOnArrival(Shipment)"/> says so; every other shipment is
    /// home-bound and rests in the container its <see cref="Shipment.To"/> names. The marker lives here, not on
    /// <see cref="Shipment"/>: shipments are compared whole against the carrier's ledger, which an older carrier build
    /// would return without it. Absent in journals written before list-on-arrival, which read as none.
    /// </summary>
    public ImmutableArray<CourierListOnArrival> ListOnArrival { get; init; } = [];

    /// <summary>
    /// Units the plan leaves with their source because no storage home had room for them. Each entry says how many
    /// (<see cref="Refusal.Units"/>), who keeps them (<see cref="Refusal.Source"/>) and the home that could not take
    /// them (<see cref="Refusal.To"/>). Unlike <see cref="Refusals"/> these never block the run; they are reported.
    /// Absent in journals written before list-on-arrival, which read as none.
    /// </summary>
    public ImmutableArray<Refusal> Unplaced { get; init; } = [];

    /// <summary>
    /// Whether <paramref name="shipment"/> is listed on arrival: a cross-character delivery into the bags of a
    /// destination its line is marked for in <see cref="ListOnArrival"/>. False for every home-bound shipment.
    /// </summary>
    public bool ListsOnArrival(Shipment shipment) => !ListOnArrival.IsDefaultOrEmpty && ListsOnArrival(ListOnArrival, shipment);

    internal static bool ListsOnArrival(IReadOnlyCollection<CourierListOnArrival>? marks, Shipment shipment) =>
        marks is { Count: > 0 } && shipment.To == null && !shipment.IsGil && !CourierPlanner.Exact(shipment.Source, shipment.Destination)
        && marks.Any(mark => mark.Line == shipment.Line && CourierPlanner.Exact(mark.Destination, shipment.Destination));
}

public static class CourierPlanner
{
    /// <summary>The trade key carried gil is verified under (Franthropy's <c>TradePlanner.GilItemId</c>).</summary>
    public const uint GilItemId = Franthropy.Dalamud.Automation.Trades.TradePlanner.GilItemId;
    /// <summary>The most gil a character can carry.</summary>
    public const int GilCap = 999_999_999;

    internal static bool Exact(OwnerScope? a, OwnerScope? b) => a is { HasStableIdentity: true }
        && b is { HasStableIdentity: true } && a.Matches(b) && !string.IsNullOrWhiteSpace(a.CharacterName)
        && string.Equals(a.CharacterName, b.CharacterName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// FFXIV DC Travel allows visiting any world in the carrier's own region or OCE (Materia, region 4).
    /// JP (1) and EU (3) are unreachable from an NA (2) carrier. Zero means region unknown (do not block).
    /// </summary>
    internal static bool CanReachRegion(uint carrierRegion, uint targetRegion) =>
        carrierRegion == 0 || targetRegion == 0 || targetRegion == carrierRegion || targetRegion == 4;

    /// <summary>
    /// Whether a character's stock may be listed on a courier line without the user adding it:
    /// never the carrier, and never a character whose region the carrier cannot reach.
    /// </summary>
    internal static bool Listable(OwnerScope who, CourierSettings settings, Func<uint, uint>? worldRegion)
    {
        if (Exact(who, settings.Carrier))
            return false;
        var carrierRegion = CarrierRegion(settings, worldRegion);
        return carrierRegion == 0 || CanReachRegion(carrierRegion, worldRegion!(who.HomeWorldId ?? 0));
    }

    private static uint CarrierRegion(CourierSettings settings, Func<uint, uint>? worldRegion) =>
        worldRegion != null && settings.Carrier is { HasStableIdentity: true } ? worldRegion(settings.Carrier.HomeWorldId ?? 0) : 0u;

    /// <summary>An item's stack size when known, so a line can spill surplus across pools by their room.</summary>
    internal static int? StackSize(ItemMetadata meta) => meta.MaxStackSize is { } size and > 0 and <= int.MaxValue ? (int)size : null;

    /// <summary>
    /// The bag slots <paramref name="incoming"/> takes once it lands next to <paramref name="existing"/>: per item and
    /// quality, the units first fill the room left in existing partial stacks and every shipment of the group, then
    /// take one slot per full stack of what is left. Gil takes no slot.
    /// </summary>
    internal static int SlotsAdded(IEnumerable<BagStock>? existing, IEnumerable<Shipment> incoming)
    {
        IReadOnlyCollection<BagStock> held = existing is null or ImmutableArray<BagStock> { IsDefault: true } ? Array.Empty<BagStock>()
            : existing as IReadOnlyCollection<BagStock> ?? existing.ToArray();
        var slots = 0L;
        foreach (var group in incoming.Where(s => !s.IsGil && s.Units > 0).GroupBy(s => (s.Item, s.Hq)))
        {
            long size = Math.Max(1, group.Max(s => s.StackSize));
            var units = group.Sum(s => (long)s.Units);
            var room = held.Where(b => b.ItemId == group.Key.Item && b.Hq == group.Key.Hq && b.Units > 0).Sum(b => (size - b.Units % size) % size);
            slots += (Math.Max(0L, units - room) + size - 1) / size;
        }
        return (int)Math.Min(int.MaxValue, slots);
    }

    // Owner locations must belong to the authenticated service-account roster; omit unknown containers.
    // Each line's moves come from its distribution (see CourierDistribution); the first refusal of any
    // of a line's moves refuses the whole line, so a line runs every move it solved or none of them.
    // currentOwner, when known, is the character logged in now: the run starts there whenever it has work ready.
    // listOnArrival marks deliveries the destination lists as they arrive (CourierListOnArrival): they claim no
    // destination bag room, because each hand-in batch is listed before the next.
    public static CourierPlan Build(StowagePlan plan, IEnumerable<TargetPlanItem> rules,
        IReadOnlyList<CourierLocation> locations, InventoryView? carrier, CourierSettings settings,
        Func<uint, ItemMetadata> metadata, int? testSlotCap = null, Func<uint, uint>? worldRegion = null, OwnerScope? currentOwner = null,
        IReadOnlyCollection<CourierListOnArrival>? listOnArrival = null)
    {
        var refusals = ImmutableArray.CreateBuilder<Refusal>();
        var uniqueDestinations = new HashSet<(ulong?, uint)>();
        var stock = locations.ToDictionary(x => (x.Character.LocalContentId, x.Retainer), x => x.Inventory.Stock.ToList());
        var space = locations.ToDictionary(x => (x.Character.LocalContentId, x.Retainer), x => x.Inventory.FreeSlots);
        var observedSpace = new Dictionary<(ulong?, ulong?), int>(space);
        var groups = new List<(OwnerScope Src, OwnerScope Dst, List<Shipment> Stacks)>();
        var carrierRegion = CarrierRegion(settings, worldRegion);
        bool Reachable(OwnerScope who) => carrierRegion == 0 || CanReachRegion(carrierRegion, worldRegion!(who.HomeWorldId ?? 0));
        CourierLocation? At(OwnerScope who, ulong? ret) => locations.FirstOrDefault(x =>
            Exact(x.Character, who) && Exact(x.Inventory.Character, who) && x.Retainer == ret);
        List<Shipment> Group(OwnerScope src, OwnerScope dst)
        {
            foreach (var group in groups)
                if (group.Src.Matches(src) && group.Dst.Matches(dst))
                    return group.Stacks;
            groups.Add((src, dst, []));
            return groups[^1].Stacks;
        }

        foreach (var r in rules.Where(r => r.Enabled && r.StowagePlanId == plan.Id && r.Courier is { IsLegacy: false }))
        {
            var meta = metadata(r.ItemId);
            var allocation = CourierDistribution.Allocate(r.Courier!, r.ItemId, r.Quality, plan.Owner, locations,
                who => Listable(who, settings, worldRegion), StackSize(meta));
            // Best effort: every unit the line can move runs, even while targets stay short or surplus has
            // nowhere listed to go; the plan table reports what is left. A line with nothing to move is skipped.
            if (allocation.Moving == 0)
                continue;
            string? code = null, srcName = null, dstName = null;
            RefusalContainer? fromSpot = null, toSpot = null;
            int? refusedUnits = null, slotsNeeded = null, freeSlots = null, freeObserved = null;
            // Only observed places give, so an unobserved place shows up here only as a receiver.
            if (allocation.Flows.Select(flow => allocation.Places[flow.To]).FirstOrDefault(spot => spot.Has == null) is { } unseen)
            {
                code = "DestinationUnknown";
                dstName = unseen.Character.CharacterName;
                toSpot = new(unseen.Retainer, unseen.Character.LocalContentId);
            }
            var lineStacks = new List<(List<Shipment> Group, Shipment Stack)>();
            var lineUnique = new List<(ulong?, uint)>();
            var saved = new Dictionary<(ulong?, ulong?), (List<BagStock> Stock, int Space)>();
            void Save((ulong?, ulong?) key)
            {
                if (!saved.ContainsKey(key))
                    saved[key] = ([.. stock[key]], space[key]);
            }
            foreach (var flow in allocation.Flows)
            {
                if (code != null) break;
                var from = allocation.Places[flow.From];
                var to = allocation.Places[flow.To];
                var src = from.Character;
                var dst = to.Character;
                // Between containers of one character the owner withdraws and deposits itself: nothing is traded.
                var local = Exact(src, dst);
                (srcName, dstName) = (src.CharacterName, dst.CharacterName);
                (fromSpot, toSpot) = (new(from.Retainer, src.LocalContentId), new(to.Retainer, dst.LocalContentId));
                var pickup = settings.Bells.GetValueOrDefault(src.LocalContentId ?? 0);
                var drop = settings.Bells.GetValueOrDefault(dst.LocalContentId ?? 0);
                // A local move involves no carrier: it needs none chosen, running or able to reach the character.
                code = !local && settings.Carrier is not { HasStableIdentity: true } ? "CarrierNotConfigured"
                    : !local && !Exact(carrier?.Character, settings.Carrier) ? "CarrierUnreachable"
                    : !settings.LocalRoster.Any(o => Exact(o, src)) || !settings.LocalRoster.Any(o => Exact(o, dst)) ? "OutsideClientRoster"
                    : !local && (!Reachable(src) || !Reachable(dst)) ? "RegionUnreachable"
                    : At(src, null) == null || At(dst, null) == null || !local && src.Matches(dst) || Exact(src, settings.Carrier) || Exact(dst, settings.Carrier) ? "CharacterNotKnown"
                    : pickup?.World != src.HomeWorldId || drop?.World != dst.HomeWorldId || pickup == null || drop == null ? "MeetingBellMissing"
                    : !local && meta.IsTradable != true ? "ItemNotTradeable"
                    : At(src, from.Retainer) == null ? "SourceUnknown" : At(dst, to.Retainer) == null ? "DestinationUnknown"
                    : meta.MaxStackSize is not (> 0 and <= int.MaxValue) || meta.IsUnique == null ? "ItemMetadataUnknown" : null;
                if (code != null) break;
                if (!local && meta.IsUnique == true && (flow.Units != 1 || uniqueDestinations.Contains((dst.LocalContentId, r.ItemId)) || lineUnique.Contains((dst.LocalContentId, r.ItemId))
                    || carrier!.Stock.Any(s => s.ItemId == r.ItemId && s.Units > 0)
                    || locations.Where(l => Exact(l.Character, dst)).Any(l => stock[(dst.LocalContentId, l.Retainer)].Any(s => s.ItemId == r.ItemId && s.Units > 0))))
                { code = "UniqueConflict"; break; }
                var size = (int)meta.MaxStackSize!.Value;
                var sourceKey = (src.LocalContentId, from.Retainer);
                var destKey = (dst.LocalContentId, to.Retainer);
                Save(sourceKey);
                Save(destKey);
                var group = Group(src, dst);
                var remaining = flow.Units;
                // Listed on arrival: the batches pass through the bags and leave for the board, so the delivery
                // neither needs nor claims room there (the group check below still wants one free slot).
                var listed = !local && to.Retainer == null && listOnArrival?.Any(mark => mark.Line == r.Id && Exact(mark.Destination, dst)) == true;
                foreach (var hq in new[] { false, true })
                {
                    if (remaining == 0 || (r.Quality != ItemQualityPolicy.Any && hq != (r.Quality == ItemQualityPolicy.HqOnly))) continue;
                    var inventory = stock[sourceKey];
                    var supply = inventory.Where(s => s.ItemId == r.ItemId && s.Hq == hq).Sum(s => s.Units);
                    var units = Math.Min(supply, remaining);
                    if (units == 0) continue;
                    var dest = stock[destKey];
                    var partial = dest.Where(s => s.ItemId == r.ItemId && s.Hq == hq && s.Units > 0).Sum(s => (size - s.Units % size) % size);
                    if (!listed && partial + (long)Math.Max(0, space[destKey]) * size < units)
                    {
                        code = "DestinationFull";
                        (refusedUnits, freeSlots, freeObserved) = (units, Math.Max(0, space[destKey]), observedSpace.GetValueOrDefault(destKey));
                        slotsNeeded = (int)Math.Min(int.MaxValue, (Math.Max(0L, (long)units - partial) + size - 1) / size);
                        break;
                    }
                    if (!listed) space[destKey] -= (int)((Math.Max(0L, (long)units - partial) + size - 1) / size);
                    // Preserve physical stack boundaries when consuming partial-stack room.
                    var add = listed ? 0 : units;
                    for (var i = 0; i < dest.Count && add > 0; i++)
                        if (dest[i].ItemId == r.ItemId && dest[i].Hq == hq && dest[i].Units > 0)
                        {
                            var n = Math.Min(add, (size - dest[i].Units % size) % size);
                            dest[i] = dest[i] with { Units = dest[i].Units + n }; add -= n;
                        }
                    if (add > 0) dest.Add(new(r.ItemId, hq, add));
                    for (var slice = units; slice > 0;)
                    {
                        var n = Math.Min(size, slice);
                        lineStacks.Add((group, new(r.Id, r.ItemId, r.ItemName, hq, n, size, from.Retainer, to.Retainer, src, dst))); slice -= n;
                    }
                    inventory.RemoveAll(s => s.ItemId == r.ItemId && s.Hq == hq);
                    inventory.Add(new(r.ItemId, hq, supply - units));
                    remaining -= units;
                }
                if (code == null && remaining > 0) (code, refusedUnits) = ("SourceShort", remaining);
                if (!local && meta.IsUnique == true) lineUnique.Add((dst.LocalContentId, r.ItemId));
            }
            if (code != null)
            {
                refusals.Add(new(r.Id, r.ItemName, code, srcName, dstName, fromSpot, toSpot, refusedUnits, slotsNeeded, freeSlots, freeObserved));
                foreach (var (key, (kept, free)) in saved)
                {
                    stock[key] = kept;
                    space[key] = free;
                }
                continue;
            }
            foreach (var (group, stack) in lineStacks)
                group.Add(stack);
            uniqueDestinations.UnionWith(lineUnique);
        }

        // Bag slots count merged stacks: units first fill the room partial stacks of the same item leave (SlotsAdded).
        // Destination bag slots do not shorten a trip: the conductor splits the hand-in into batches that each fit and
        // are stowed before the next, which beats an extra round trip. It still needs room for one. Source bag slots
        // do not shorten one either: the conductor retrieves and hands out in batches at the source's bell. Stacks
        // already in the source's bags take no source slot; only retainer-sourced ones are retrieved into it.
        var carrierFree = Math.Min(testSlotCap ?? int.MaxValue, carrier?.FreeSlots ?? 0);
        InventoryView? Bags(OwnerScope who) => At(who, null)?.Inventory;
        static bool Stays(Shipment s) => s.From != null && s.To == null;
        static bool Passes(Shipment s) => s.From != null && s.To != null;
        foreach (var (src, dst, stacks) in groups)
        {
            var source = Bags(src);
            var sourceFree = source?.FreeSlots ?? 0;
            IEnumerable<Shipment> full;
            if (Exact(src, dst))
            {
                // A same-character group has no carrier: retainer stacks bound for the bags keep their slots, and each
                // stack passing from one retainer to another needs room for itself while it passes through the bags.
                var tight = SlotsAdded(source?.Stock, stacks.Where(Stays)) > sourceFree
                    || stacks.Where(Passes).Any(s => SlotsAdded(source?.Stock, [s]) > sourceFree);
                full = tight ? stacks.Where(s => s.From != null) : [];
            }
            else
            {
                var target = Bags(dst);
                var items = stacks.Where(s => !s.IsGil).ToList();
                var destinationRoom = (target?.FreeSlots ?? 0) > 0 || SlotsAdded(target?.Stock, items) == 0;
                var carrierRoom = carrierFree > 0 || SlotsAdded(carrier?.Stock, items) == 0;
                var sourceRoom = sourceFree > 0 || SlotsAdded(source?.Stock, items.Where(s => s.From != null)) == 0;
                full = items.Where(s => !destinationRoom || !carrierRoom || s.From != null && !sourceRoom);
            }
            foreach (var s in full.DistinctBy(s => s.Line))
                if (refusals.All(f => f.Line != s.Line))
                    refusals.Add(new(s.Line, s.Name, "BagSlotLimit", src.CharacterName, dst.CharacterName));
        }
        // A relay visit hands in bag-bound cargo before retrieving local moves or outgoing retainer stacks: ensure those
        // retained bag-bound stacks leave room for any local stays, passes, or outgoing retrievals on the same character.
        var preRefused = refusals.Select(f => f.Line).ToHashSet();
        var preLive = groups.SelectMany(g => g.Stacks).Where(s => !preRefused.Contains(s.Line)).ToList();
        foreach (var who in preLive.Select(s => s.Destination).DistinctBy(c => c.LocalContentId))
        {
            var inboundToBags = preLive.Where(s => !s.IsGil && !Exact(s.Source, s.Destination) && Exact(s.Destination, who) && s.To == null
                && !CourierPlan.ListsOnArrival(listOnArrival, s)).ToList();
            if (inboundToBags.Count == 0) continue;
            var bags = Bags(who);
            var free = bags?.FreeSlots ?? 0;
            var localMoves = preLive.Where(s => Exact(s.Source, who) && Exact(s.Destination, who)).ToList();
            var outgoingRetainer = preLive.Where(s => !s.IsGil && Exact(s.Source, who) && !Exact(s.Destination, who) && s.From != null).ToList();
            var stays = localMoves.Where(Stays).ToList();
            var passes = localMoves.Where(Passes).ToList();
            var afterInbound = free - SlotsAdded(bags?.Stock, inboundToBags);
            var badLines = new List<Shipment>();
            if (SlotsAdded(bags?.Stock, inboundToBags.Concat(stays)) > free)
                badLines.AddRange(stays);
            if (afterInbound <= 0)
            {
                badLines.AddRange(passes.Where(s => SlotsAdded(bags?.Stock, inboundToBags.Append(s)) > free));
                badLines.AddRange(outgoingRetainer.Where(s => SlotsAdded(bags?.Stock, inboundToBags.Append(s)) > free));
            }
            foreach (var s in badLines.DistinctBy(s => s.Line))
                if (refusals.All(f => f.Line != s.Line))
                    refusals.Add(new(s.Line, s.Name, "BagSlotLimit", s.Source.CharacterName, s.Destination.CharacterName));
        }
        var refused = refusals.Select(f => f.Line).ToHashSet();
        var live = groups.SelectMany(g => g.Stacks).Where(s => !refused.Contains(s.Line)).ToList();
        var unique = live.Select(s => s.Item).Distinct().Where(item => item != GilItemId && metadata(item).IsUnique == true).ToHashSet();
        var trips = Schedule(live, carrier, carrierFree, unique, who => settings.Bells[who.LocalContentId ?? 0], currentOwner);
        return new(plan.Id, plan.Revision, [.. trips], refusals.ToImmutable())
        {
            ListOnArrival = [.. (listOnArrival ?? []).Where(mark => !refused.Contains(mark.Line))],
        };
    }

    /// <summary>
    /// Orders shipments into character visits (<see cref="CourierVisit"/>) and the visits into trips. The run starts on
    /// <paramref name="currentOwner"/> whenever it has work ready, then loads the carrier as early as it can: while a
    /// remaining pickup fits beside the carrier's cargo it visits a giver, otherwise it unloads at a receiver. Characters
    /// whose own inbound is already all loaded go first, so a relay receives, reorganizes and gives in one visit. Each
    /// character's own moves join its last receiving visit (its first visit when it receives nothing); characters with
    /// only their own moves share one carrierless trip at the end. A trip closes once the carrier's cargo is all
    /// delivered. The carrier never holds more merged stacks than its free slots, a unique item twice, or more gil than
    /// the cap; the source's bags never split a trip (the conductor batches the retrieval at its bell).
    /// </summary>
    private static List<CourierTrip> Schedule(List<Shipment> live, InventoryView? carrier, int carrierFree, HashSet<uint> unique,
        Func<OwnerScope, MeetingBell> bell, OwnerScope? currentOwner)
    {
        // Characters by first appearance: the deterministic plan order every remaining tie falls back on.
        var people = new List<OwnerScope>();
        int Person(OwnerScope who)
        {
            for (var i = 0; i < people.Count; i++)
                if (Exact(people[i], who)) return i;
            people.Add(who);
            return people.Count - 1;
        }
        var carried = new List<(Shipment Stack, int From, int To)>();
        var locals = new Dictionary<int, List<Shipment>>();
        foreach (var s in live)
        {
            int from = Person(s.Source), to = Person(s.Destination);
            if (from != to) carried.Add((s, from, to));
            else if (locals.TryGetValue(from, out var own)) own.Add(s);
            else locals[from] = [s];
        }
        var receivers = carried.Select(c => c.To).ToHashSet();
        var pending = Enumerable.Range(0, carried.Count).ToList();
        var custody = new List<int>();
        var trips = new List<CourierTrip>();
        var visits = new List<CourierVisit>();
        var visited = new HashSet<int>();
        int? start = currentOwner is null ? null : people.FindIndex(p => Exact(p, currentOwner)) is var found and >= 0 ? found : null;
        var active = start;
        ImmutableArray<BagStock> stock = carrier is { Stock.IsDefault: false } ? carrier.Stock : [];
        var carrierGil = (long)(carrier?.Gil ?? 0);
        // Why a cargo does not fit the carrier: 0 it fits, 1 merged stacks past its free slots, 2 a unique item twice or past the gil cap.
        int Misfit(IEnumerable<int> load)
        {
            var stacks = load.Select(i => carried[i].Stack).ToList();
            if (SlotsAdded(stock, stacks) > carrierFree) return 1;
            if (carrierGil + stacks.Where(s => s.IsGil).Sum(s => (long)s.Units) > GilCap) return 2;
            return stacks.Where(s => unique.Contains(s.Item)).GroupBy(s => s.Item)
                .Any(g => g.Sum(s => (long)s.Units) + stock.Where(b => b.ItemId == g.Key).Sum(b => (long)b.Units) > 1) ? 2 : 0;
        }
        // What a visit to `who` loads once its own cargo is unloaded: its pickups in plan order, stopping at the first
        // that needs a slot the carrier lacks and skipping one that collides on a unique item or the gil cap.
        List<int> Load(int who, bool force)
        {
            var kept = custody.Where(i => carried[i].To != who).ToList();
            var load = new List<int>();
            foreach (var i in pending)
            {
                if (carried[i].From != who) continue;
                var misfit = Misfit(kept.Concat(load).Append(i));
                if (misfit == 1) break;
                if (misfit == 0) load.Add(i);
            }
            // An empty carrier still takes one: the conductor's fresh checks refuse it there when it truly cannot.
            if (load.Count == 0 && force && kept.Count == 0 && pending.FirstOrDefault(i => carried[i].From == who, -1) is var first and >= 0)
                load.Add(first);
            return load;
        }
        bool Inbound(int who) => pending.Any(i => carried[i].To == who);
        bool Holding(int who) => custody.Any(i => carried[i].To == who);
        bool Gives(int who) => pending.Any(i => carried[i].From == who);
        void Visit(int who, bool force)
        {
            var handIn = custody.Where(i => carried[i].To == who).ToList();
            var handOut = Load(who, force);
            custody.RemoveAll(handIn.Contains);
            pending.RemoveAll(handOut.Contains);
            custody.AddRange(handOut);
            ImmutableArray<Shipment> own = [];
            if (locals.TryGetValue(who, out var moves) && (receivers.Contains(who) ? !Inbound(who) && !Holding(who) : !visited.Contains(who)))
            {
                own = [.. moves];
                locals.Remove(who);
            }
            visited.Add(who);
            active = who;
            visits.Add(new(people[who], bell(people[who]), [.. handIn.Select(i => carried[i].Stack)], own, [.. handOut.Select(i => carried[i].Stack)]));
        }
        void Close()
        {
            if (visits.Count == 0) return;
            // Every shipment once: a carried one is handed out and in within the same trip, so its hand-out lists it.
            trips.Add(new(visits[0].Character, visits[^1].Character, visits[0].Bell, visits[^1].Bell,
                [.. visits.SelectMany(v => v.HandOut.Concat(v.Local))]) { Visits = [.. visits] });
            visits.Clear();
        }
        // The character logged in now goes first when it gives, or when it has only its own moves and nothing coming in.
        if (start is { } here && (Gives(here) || locals.ContainsKey(here) && !receivers.Contains(here)))
            Visit(here, force: true);
        while (pending.Count > 0 || custody.Count > 0)
        {
            int? next = null;
            var givers = Enumerable.Range(0, people.Count).Where(p => Load(p, false).Count > 0).ToList();
            if (givers.Count > 0)
                next = givers.OrderBy(p => Inbound(p) ? 1 : 0).ThenBy(p => p == active ? 0 : 1).ThenBy(p => Holding(p) ? 0 : 1).ThenBy(p => p).First();
            else if (custody.Count > 0)
                next = custody.Select(i => carried[i].To).Distinct().OrderBy(p => Inbound(p) ? 1 : 0).ThenBy(p => Gives(p) ? 0 : 1).ThenBy(p => p).First();
            Visit(next ?? carried[pending[0]].From, force: next == null);
            if (custody.Count == 0) Close();
        }
        // Characters with only their own moves: one carrierless trip (with the logged-in one's own visit when it is still open).
        foreach (var who in locals.Keys.OrderBy(p => p == start ? 0 : 1).ThenBy(p => p).ToList())
            Visit(who, force: false);
        Close();
        return trips;
    }

    /// <summary>
    /// Packs stacks into trips whose stacks take at most <paramref name="carrierCap"/> new carrier slots, of which the
    /// retainer stacks take at most <paramref name="sourceCap"/> new source slots (stacks already in the source's bags
    /// take none). Slots count merged stacks beside <paramref name="carrierStock"/> and <paramref name="sourceStock"/>
    /// (see <see cref="SlotsAdded"/>). Each trip takes retainer stacks first, then fills with bag stacks; stacks keep
    /// their order within a trip. Each cap must be positive when some stack needs a new slot on that side. Gil takes
    /// no slot on any side: it rides with the first trip, and a gil-only manifest needs no free slot at all.
    /// </summary>
    internal static IEnumerable<ImmutableArray<Shipment>> Pack(IReadOnlyList<Shipment> stacks, int carrierCap, int sourceCap,
        IReadOnlyCollection<BagStock>? carrierStock = null, IReadOnlyCollection<BagStock>? sourceStock = null)
    {
        if (stacks.Count == 0) yield break;
        var gil = Enumerable.Range(0, stacks.Count).Where(i => stacks[i].IsGil).ToList();
        if (gil.Count == stacks.Count)
        {
            yield return [.. stacks];
            yield break;
        }
        // A side with no free slot is only a problem when some stack needs a new slot there (merging into a partial
        // stack needs none).
        if (carrierCap <= 0 && SlotsAdded(carrierStock, stacks) > 0 || sourceCap <= 0 && SlotsAdded(sourceStock, stacks.Where(s => s.From != null)) > 0)
            throw new ArgumentOutOfRangeException(nameof(carrierCap), "No bag slot for the stacks.");
        var retained = new Queue<int>(Enumerable.Range(0, stacks.Count).Where(i => !stacks[i].IsGil && stacks[i].From != null));
        var bagged = new Queue<int>(Enumerable.Range(0, stacks.Count).Where(i => !stacks[i].IsGil && stacks[i].From == null));
        while (retained.Count + bagged.Count > 0)
        {
            var take = new List<int>(gil);
            gil.Clear();
            var items = new List<Shipment>();
            var fromRetainers = new List<Shipment>();
            bool CarrierFits(Shipment s) => SlotsAdded(carrierStock, items.Append(s)) <= carrierCap;
            // A single stack always fits empty bags with a slot free; it is taken even if a stack's size were misreported.
            while (retained.Count > 0 && (items.Count == 0 ||
                       CarrierFits(stacks[retained.Peek()]) && SlotsAdded(sourceStock, fromRetainers.Append(stacks[retained.Peek()])) <= sourceCap))
            {
                var i = retained.Dequeue();
                take.Add(i); items.Add(stacks[i]); fromRetainers.Add(stacks[i]);
            }
            while (bagged.Count > 0 && (items.Count == 0 || CarrierFits(stacks[bagged.Peek()])))
            {
                var i = bagged.Dequeue();
                take.Add(i); items.Add(stacks[i]);
            }
            take.Sort();
            yield return [.. take.Select(i => stacks[i])];
        }
    }
}
