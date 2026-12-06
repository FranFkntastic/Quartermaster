using System.Collections.Immutable;
using RQ.Domain;
using RQ.Inventory;

namespace RQ.Courier;

/// <summary>
/// One carried item stack group an external request asks the courier to move. RetainerId, when set, names the
/// destination's retainer the units are deposited into after the hand-in; otherwise they stay in its bags.
/// FromRetainers (only on a <see cref="CourierTransferPickup"/>'s items) draws the units from the giver's observed
/// retainers instead of its bags.
/// </summary>
public sealed record CourierTransferItem(uint ItemId, string ItemName, bool IsHq, int Quantity, ulong? RetainerId = null, bool FromRetainers = false);

/// <summary>
/// A further character the carrier picks items up from on the same run, every item bound for the order's Destination.
/// SourceRetainerIds, when not empty, are the only retainers of Source its FromRetainers items may be drawn from.
/// </summary>
public sealed record CourierTransferPickup(OwnerScope Source, ImmutableArray<CourierTransferItem> Items, ImmutableArray<ulong> SourceRetainerIds = default);

/// <summary>A further destination of a transfer and the items bound for it (never gil, which goes to the order's Destination).</summary>
public sealed record CourierTransferDelivery(OwnerScope Destination, ImmutableArray<CourierTransferItem> Items);

/// <summary>
/// A direct carried transfer to a roster character: carried gil and bag-held items, never drawn from a retainer.
/// Items may name a destination retainer to be deposited into. Destination is a roster identity; Source is another
/// roster identity or the configured carrier itself. ExtraDeliveries (optional) names further roster destinations the
/// same pickup is dropped off with in one run; Destination, which receives the gil, is always delivered last.
/// ExtraPickups (optional) names further roster characters whose bag- or retainer-held items the same run picks up for
/// Destination; a pickup's giver may also be a further destination.
/// </summary>
public sealed record CourierTransferOrder(OwnerScope Source, OwnerScope Destination, int Gil,
    ImmutableArray<CourierTransferItem> Items, bool ReturnDestinationHome, string RequestId,
    ImmutableArray<CourierTransferDelivery> ExtraDeliveries = default, ImmutableArray<CourierTransferPickup> ExtraPickups = default);

/// <summary>A transfer the planner refused: a stable code and the plain reason.</summary>
public sealed record CourierTransferRefusal(string Code, string Message);

/// <summary>
/// Builds a <see cref="CourierPlan"/> for a direct carried transfer. Each side meets the carrier at its own
/// home-world meeting bell when the carrier's region can reach it, otherwise at the cross-region bridge
/// (a plaza every region reaches by data-center travel). Gil takes no bag slot; item stacks are packed
/// into as many trips as the carrier's free slots need. When the source is the carrier itself, one trip delivers
/// stock it already carries, with no pickup leg. Items naming a destination retainer are deposited there after the
/// hand-in, which needs the destination at its own summoning bell (never the bridge plaza), one free bag slot, and
/// room in that retainer, all as last observed (<paramref name="locations"/>).
/// With further destinations, every destination's stacks share each pickup (one hand-out per trip) and are dropped
/// off in turn: destinations met on the carrier's home world first, then the others, the order's Destination last.
/// A carrier-sourced transfer delivers each destination in a trip of its own, in the same order.
/// With further pickups the run is planned as character visits (<see cref="CourierTrip.Visits"/>): the source hands out,
/// each further character (destinations met on the carrier's home world first, then request order) takes its delivery
/// in and hands its pickup out at one visit, and the Destination takes everything bound for it last. When the carrier's
/// free slots cannot hold that in one trip, the source's stacks are packed into trips as without pickups and each pickup
/// folds into the last trip when it fits, otherwise takes trips of its own to the Destination.
/// </summary>
public static class CourierTransferPlanner
{
    public static (CourierPlan? Plan, CourierTransferRefusal? Refusal) Build(CourierTransferOrder order, CourierSettings settings,
        InventoryView? carrier, InventoryView? sourceLive, Func<uint, ItemMetadata> metadata, Func<uint, uint> worldRegion, MeetingBell? bridge,
        IReadOnlyList<CourierLocation>? locations = null, Func<ulong, string?>? retainerName = null)
    {
        static (CourierPlan?, CourierTransferRefusal?) Refuse(string code, string message) => (null, new(code, message));
        var (source, destination) = (order.Source, order.Destination);
        var extras = order.ExtraDeliveries.IsDefault ? [] : order.ExtraDeliveries;
        var pickups = order.ExtraPickups.IsDefault ? [] : order.ExtraPickups;
        if (settings.Carrier is not { HasStableIdentity: true } carrierScope)
            return Refuse("CarrierNotConfigured", "No carrier is chosen.");
        if (carrier == null || !CourierPlanner.Exact(carrier.Character, carrierScope))
            return Refuse("CarrierUnreachable", $"{carrierScope.CharacterName} is not logged in on a linked client.");
        // The carrier may itself be the source: it then delivers stock it already holds, with no pickup leg.
        var fromCarrier = CourierPlanner.Exact(source, carrierScope);
        if (!fromCarrier && !settings.LocalRoster.Any(o => CourierPlanner.Exact(o, source)) || !settings.LocalRoster.Any(o => CourierPlanner.Exact(o, destination)))
            return Refuse("OutsideClientRoster", "The destination, and a source other than the carrier, must be characters of this client's service account.");
        if (CourierPlanner.Exact(source, destination) || CourierPlanner.Exact(destination, carrierScope))
            return Refuse("InvalidParticipants", "The destination must be a different character from the source and from the carrier.");
        if (order.Gil < 0 || order.Items.Any(i => i.Quantity <= 0 || i.ItemId == 0 || i.ItemId == CourierPlanner.GilItemId))
            return Refuse("InvalidManifest", "Gil must not be negative and every item needs a positive quantity.");
        if (order.Gil == 0 && order.Items.IsDefaultOrEmpty)
            return Refuse("NothingToSend", "The transfer names no gil and no items.");
        // Each further destination is held to the same rules as the order's own, and must differ from every other.
        for (var x = 0; x < extras.Length; x++)
        {
            var extra = extras[x].Destination;
            if (extra == null || !settings.LocalRoster.Any(o => CourierPlanner.Exact(o, extra)))
                return Refuse("OutsideClientRoster", $"Every further destination must be a character of this client's service account ({extra?.CharacterName ?? "unnamed"} is not).");
            if (CourierPlanner.Exact(source, extra) || CourierPlanner.Exact(extra, carrierScope))
                return Refuse("InvalidParticipants", $"{extra.CharacterName} must be a different character from the source and from the carrier.");
            if (CourierPlanner.Exact(extra, destination) || extras.Take(x).Any(e => CourierPlanner.Exact(e.Destination, extra)))
                return Refuse("InvalidParticipants", $"{extra.CharacterName} is named as a destination more than once.");
            if (extras[x].Items.IsDefaultOrEmpty)
                return Refuse("NothingToSend", $"The delivery to {extra.CharacterName} names no items.");
            if (extras[x].Items.Any(i => i.Quantity <= 0 || i.ItemId == 0 || i.ItemId == CourierPlanner.GilItemId))
                return Refuse("InvalidManifest", $"The delivery to {extra.CharacterName}: every item needs a positive quantity, and gil goes only to {destination.CharacterName}.");
        }
        // Only a further pickup draws on retainers: the source and every delivery carry bag-held stock.
        if (order.Items.Any(i => i.FromRetainers) || extras.Any(x => x.Items.Any(i => i.FromRetainers)))
            return Refuse("InvalidManifest", $"Only a further pickup's items can be drawn from retainers; {source.CharacterName} hands out bag-held stock.");
        // Each further pickup is from a roster character other than the source, the destination, the carrier and every
        // other pickup. It may be a further destination: that character takes its delivery in and hands its pickup out.
        if (!pickups.IsEmpty && fromCarrier)
            return Refuse("InvalidParticipants", "Further pickups need a source other than the carrier.");
        for (var p = 0; p < pickups.Length; p++)
        {
            var giver = pickups[p].Source;
            if (giver == null || !settings.LocalRoster.Any(o => CourierPlanner.Exact(o, giver)))
                return Refuse("OutsideClientRoster", $"Every further pickup must be from a character of this client's service account ({giver?.CharacterName ?? "unnamed"} is not).");
            if (CourierPlanner.Exact(giver, source) || CourierPlanner.Exact(giver, destination) || CourierPlanner.Exact(giver, carrierScope))
                return Refuse("InvalidParticipants", $"{giver.CharacterName} must be a different character from the source, the destination and the carrier to be picked up from.");
            if (pickups.Take(p).Any(e => CourierPlanner.Exact(e.Source, giver)))
                return Refuse("InvalidParticipants", $"{giver.CharacterName} is named as a pickup more than once.");
            if (pickups[p].Items.IsDefaultOrEmpty)
                return Refuse("NothingToSend", $"The pickup from {giver.CharacterName} names no items.");
            if (pickups[p].Items.Any(i => i.Quantity <= 0 || i.ItemId == 0 || i.ItemId == CourierPlanner.GilItemId))
                return Refuse("InvalidManifest", $"The pickup from {giver.CharacterName}: every item needs a positive quantity, and gil is never picked up.");
        }

        var carrierRegion = worldRegion(carrierScope.HomeWorldId ?? 0);
        (MeetingBell? Bell, CourierTransferRefusal? Refusal) Rendezvous(OwnerScope side)
        {
            var region = worldRegion(side.HomeWorldId ?? 0);
            if (CourierPlanner.CanReachRegion(carrierRegion, region))
                return settings.Bells.GetValueOrDefault(side.LocalContentId ?? 0) is { } own && own.World == side.HomeWorldId
                    ? (own, null)
                    : (null, new("MeetingBellMissing", $"{side.CharacterName} has no meeting bell saved on its home world."));
            // Every region reaches Oceania by data-center travel: the bridge serves a side the carrier cannot visit.
            return bridge != null && CourierPlanner.CanReachRegion(region, 4) && CourierPlanner.CanReachRegion(carrierRegion, 4)
                ? (bridge, null)
                : (null, new("RegionUnreachable", $"{carrierScope.CharacterName} cannot reach {side.CharacterName}'s region and no bridge is available."));
        }
        // Every destination with its drop-off bell and items: the order's own first (it receives the gil), then the rest.
        var drops = new List<(OwnerScope Who, MeetingBell Bell, ImmutableArray<CourierTransferItem> Items, bool Primary)>();
        foreach (var (who, items, primary) in extras.Select(e => (e.Destination, e.Items, false)).Prepend((destination, order.Items, true)))
        {
            var (bell, refusal) = Rendezvous(who);
            if (refusal != null) return (null, refusal);
            drops.Add((who, bell!, items.IsDefault ? [] : items, primary));
        }
        MeetingBell? pickup = drops[0].Bell;
        if (!fromCarrier)
        {
            (pickup, var pickupRefusal) = Rendezvous(source);
            if (pickupRefusal != null) return (null, pickupRefusal);
        }

        // The carrier's own bags are the source's live bags when it sends its own stock.
        var live = fromCarrier ? carrier : sourceLive != null && CourierPlanner.Exact(sourceLive.Character, source) ? sourceLive : null;
        if (fromCarrier && order.Gil > carrier.Gil)
            return Refuse("CarrierGilShort", $"{carrierScope.CharacterName} carries {carrier.Gil:N0} gil; the transfer needs {order.Gil:N0}.");
        if (!fromCarrier && GilRefusal(live?.Gil, carrier.Gil, order.Gil) is { } gilRefusal)
            return (null, gilRefusal);

        // The destination's retainers take the units picked up for them too.
        foreach (var drop in drops)
            if (RetainerRefusal(drop.Who, drop.Primary && !pickups.IsEmpty ? [.. drop.Items, .. pickups.SelectMany(p => p.Items)] : drop.Items,
                    drop.Bell, metadata, locations, retainerName) is { } retainerRefusal)
                return (null, retainerRefusal);

        // Items are checked across every destination and pickup: the source must carry its own, and the carrier can hold
        // a unique item only once at a time.
        foreach (var group in drops.SelectMany(d => d.Items.Select(i => (Item: i, Own: true)))
                     .Concat(pickups.SelectMany(p => p.Items.Select(i => (Item: i, Own: false)))).GroupBy(x => (x.Item.ItemId, x.Item.IsHq)))
        {
            var name = group.First().Item.ItemName;
            var units = group.Where(x => x.Own).Sum(x => (long)x.Item.Quantity);
            var total = group.Sum(x => (long)x.Item.Quantity);
            var meta = metadata(group.Key.ItemId);
            if (meta.IsTradable != true)
                return Refuse("ItemNotTradeable", $"{name} cannot be traded.");
            if (meta.MaxStackSize is not (> 0 and <= int.MaxValue) || meta.IsUnique == null)
                return Refuse("ItemMetadataUnknown", $"{name}: stack size or uniqueness unknown.");
            if (meta.IsUnique == true && total != 1)
                return Refuse("UniqueConflict", $"{name} is unique: one at a time.");
            if (live != null && live.Count(group.Key.ItemId, group.Key.IsHq) < units)
                return Refuse(fromCarrier ? "CarrierStockShort" : "SourceShort",
                    $"{source.CharacterName} carries {live.Count(group.Key.ItemId, group.Key.IsHq):N0} {name}; the transfer needs {units:N0}.");
            if (total > int.MaxValue)
                return Refuse("InvalidManifest", $"{name}: quantity too large.");
        }

        // Each further pickup's stacks, drawn from its giver's bags or (as last observed) its retainers.
        var picked = new List<(OwnerScope Who, MeetingBell Bell, List<Shipment> Stacks)>();
        foreach (var further in pickups)
        {
            var (bell, refusal) = Rendezvous(further.Source);
            if (refusal != null) return (null, refusal);
            var (stacks, pickupRefusal) = PickupStacks(further, destination, bell!, sourceLive, metadata, locations);
            if (pickupRefusal != null) return (null, pickupRefusal);
            picked.Add((further.Source, bell!, stacks!));
        }

        // Drop-off order: the carrier's home world first (it passes there on its way back), then the others in request
        // order, and the order's own destination last so the run ends on it.
        var ordered = drops.Select((d, at) => (Drop: d, At: at))
            .OrderBy(x => x.Drop.Primary ? 2 : x.Drop.Bell.World == carrierScope.HomeWorldId ? 0 : 1).ThenBy(x => x.At)
            .Select(x => x.Drop).ToList();
        var stacksFor = new List<List<Shipment>>();
        foreach (var drop in ordered)
        {
            var stacks = new List<Shipment>();
            stacksFor.Add(stacks);
            if (drop.Primary && order.Gil > 0)
                stacks.Add(new(Guid.NewGuid(), CourierPlanner.GilItemId, "Gil", false, order.Gil, CourierPlanner.GilCap, null, null, source, drop.Who));
            foreach (var group in drop.Items.GroupBy(i => (i.ItemId, i.IsHq)))
            {
                var name = group.First().ItemName;
                var size = (int)metadata(group.Key.ItemId).MaxStackSize!.Value;
                // One line per item and destination, so each drop-off's delivery is tallied apart.
                var line = Guid.NewGuid();
                // Bag-bound units first, then each named retainer's, in request order.
                foreach (var part in group.GroupBy(i => i.RetainerId).OrderBy(part => part.Key.HasValue))
                    for (var left = part.Sum(i => i.Quantity); left > 0; left -= Math.Min(size, left))
                        stacks.Add(new(line, group.Key.ItemId, name, group.Key.IsHq, Math.Min(size, left), size, null, part.Key, source, drop.Who));
            }
        }
        // Stock the carrier already holds takes no free slot of its own: one trip per destination delivers all of it.
        if (fromCarrier)
            return (new CourierPlan(Guid.NewGuid(), 0,
                [.. ordered.Select((d, at) => new CourierTrip(source, d.Who, d.Bell, d.Bell, [.. stacksFor[at]]))], [],
                order.ReturnDestinationHome, order.RequestId), null);
        var all = stacksFor.SelectMany(s => s).ToList();
        // Stacks merge into the carrier's partial stacks of the same item first: a manifest that merges entirely needs no free slot.
        if (carrier.FreeSlots <= 0 && CourierPlanner.SlotsAdded(carrier.Stock, all.Concat(picked.SelectMany(p => p.Stacks))) > 0)
            return Refuse("BagSlotLimit", $"{carrierScope.CharacterName} has no free bag slot.");
        if (picked.Count > 0)
        {
            // Every further character in visit order: the carrier's home world first, then request order (deliveries, then
            // pickups not already named as one).
            var named = drops.Where(d => !d.Primary).Select(d => (d.Who, d.Bell)).ToList();
            named.AddRange(picked.Where(p => !named.Any(n => CourierPlanner.Exact(n.Who, p.Who))).Select(p => (p.Who, p.Bell)));
            var stops = named.Select((n, at) => (Stop: n, At: at))
                .OrderBy(x => x.Stop.Bell.World == carrierScope.HomeWorldId ? 0 : 1).ThenBy(x => x.At).Select(x => x.Stop).ToList();
            var gilOnlyPrimary = stacksFor[^1].All(s => s.IsGil);
            return VisitPlan(order, carrier, carrierScope, pickup!, drops[0].Bell, all, gilOnlyPrimary && ordered.Count > 1, stops, picked);
        }
        // One pickup carries every destination's stacks; only a manifest past the carrier's free slots (counted as merged
        // stacks beside its own) takes more trips.
        var last = ordered[^1];
        var whole = new CourierTrip(source, last.Who, pickup!, last.Bell, [.. all],
            ordered.Count == 1 ? default : [.. ordered.Select((d, at) => new CourierDropoff(d.Who, d.Bell, [.. stacksFor[at]]))]);
        var packed = CourierPlanner.Pack(all, Math.Max(1, carrier.FreeSlots), int.MaxValue, carrier.Stock).ToList();
        // Gil takes no bag slot and Pack puts it in batch 0; when the primary only receives gil and extras span
        // multiple trips, keep that gil in the final batch so the run still finishes on the primary destination.
        if (packed.Count > 1 && ordered.Count > 1 && stacksFor[^1].All(s => s.IsGil))
        {
            var primaryGil = packed[0].Where(s => s.IsGil).ToList();
            if (primaryGil.Count > 0 && packed[0].Length > primaryGil.Count)
            {
                packed[0] = [.. packed[0].Where(s => !s.IsGil)];
                packed[^1] = [.. packed[^1], .. primaryGil];
            }
        }
        var trips = packed.Select(whole.Carrying).ToImmutableArray();
        return (new CourierPlan(Guid.NewGuid(), 0, trips, [], order.ReturnDestinationHome, order.RequestId), null);
    }

    /// <summary>
    /// The stacks one further pickup hands the carrier, each bound for <paramref name="destination"/>: bag-held items
    /// checked against the giver's bags when they are known (its live bags, else as last observed), and retainer-held ones
    /// allocated over its observed retainers (only the named ones when SourceRetainerIds is set), each item's units taken
    /// from the retainer holding the most first, then by retainer id. Refused when a retainer pickup meets the carrier at a
    /// plaza, the giver's bags were never observed or have no free slot for the withdrawal, or the stock falls short.
    /// </summary>
    private static (List<Shipment>? Stacks, CourierTransferRefusal? Refusal) PickupStacks(CourierTransferPickup pickup, OwnerScope destination,
        MeetingBell bell, InventoryView? sourceLive, Func<uint, ItemMetadata> metadata, IReadOnlyList<CourierLocation>? locations)
    {
        var giver = pickup.Source;
        var observed = locations ?? [];
        var bags = sourceLive != null && CourierPlanner.Exact(sourceLive.Character, giver) ? sourceLive
            : observed.FirstOrDefault(l => l.Retainer == null && CourierPlanner.Exact(l.Character, giver))?.Inventory;
        var stacks = new List<Shipment>();
        var fromRetainers = pickup.Items.Where(i => i.FromRetainers).ToArray();
        List<CourierLocation> retainers = [];
        if (fromRetainers.Length > 0)
        {
            if (bell.IsPlaza)
                return (null, new("SourceRetainerUnreachableAtPlaza",
                    $"{giver.CharacterName} meets the carrier at {bell.Label}, where no retainer can be reached; pick up from its bags instead."));
            if (bags == null)
                return (null, new("SourceBagsUnobserved", $"{giver.CharacterName}'s bags have not been observed on this client."));
            if (bags.FreeSlots <= 0)
                return (null, new("SourceBagsFull", $"{giver.CharacterName} has no free bag slot to withdraw from its retainers."));
            var only = pickup.SourceRetainerIds.IsDefaultOrEmpty ? null : pickup.SourceRetainerIds.ToHashSet();
            retainers = [.. observed.Where(l => l.Retainer is { } id && CourierPlanner.Exact(l.Character, giver) && (only == null || only.Contains(id)))
                .GroupBy(l => l.Retainer!.Value).Select(g => g.First())];
        }
        // Destination-bag-bound units first, then each named destination retainer's, in request order (as the source's are).
        foreach (var group in pickup.Items.GroupBy(i => (i.ItemId, i.IsHq, i.FromRetainers)))
        {
            var name = group.First().ItemName;
            var size = (int)metadata(group.Key.ItemId).MaxStackSize!.Value;
            var need = group.Sum(i => (long)i.Quantity);
            var line = Guid.NewGuid();
            if (!group.Key.FromRetainers)
            {
                if (bags != null && bags.Count(group.Key.ItemId, group.Key.IsHq) < need)
                    return (null, new("SourceShort",
                        $"{giver.CharacterName} carries {bags.Count(group.Key.ItemId, group.Key.IsHq):N0} {name}; the pickup needs {need:N0}."));
                foreach (var part in group.GroupBy(i => i.RetainerId).OrderBy(part => part.Key.HasValue))
                    for (var left = part.Sum(i => i.Quantity); left > 0; left -= Math.Min(size, left))
                        stacks.Add(new(line, group.Key.ItemId, name, group.Key.IsHq, Math.Min(size, left), size, null, part.Key, giver, destination));
                continue;
            }
            // Each retainer's units are spent once across every entry of the item.
            var holders = retainers.Select(l => (Id: l.Retainer!.Value, Units: (long)l.Inventory.Count(group.Key.ItemId, group.Key.IsHq)))
                .Where(h => h.Units > 0).OrderByDescending(h => h.Units).ThenBy(h => h.Id).ToList();
            var have = holders.Sum(h => h.Units);
            if (have < need)
                return (null, new("SourceRetainerShort",
                    $"{giver.CharacterName}'s {(pickup.SourceRetainerIds.IsDefaultOrEmpty ? "" : "named ")}retainers hold {have:N0} {name} as last observed; the pickup needs {need:N0}."));
            var at = 0;
            foreach (var part in group.GroupBy(i => i.RetainerId).OrderBy(part => part.Key.HasValue))
                for (long left = part.Sum(i => (long)i.Quantity); left > 0;)
                {
                    while (holders[at].Units == 0) at++;
                    var take = (int)Math.Min(Math.Min(size, left), holders[at].Units);
                    stacks.Add(new(line, group.Key.ItemId, name, group.Key.IsHq, take, size, holders[at].Id, part.Key, giver, destination));
                    holders[at] = holders[at] with { Units = holders[at].Units - take };
                    left -= take;
                }
        }
        return (stacks, null);
    }

    /// <summary>
    /// A transfer with further pickups, planned as character visits. One trip when the carrier's free slots hold its cargo
    /// after every visit: the source hands everything out, each of <paramref name="stops"/> takes its delivery in and hands
    /// its pickup out, and the destination takes the rest. Otherwise the source's stacks are packed into trips as without
    /// pickups, and each pickup folds into the last trip when it still fits, else takes packed trips of its own to the
    /// destination. No visit ever leaves the carrier holding more than its free slots, and every stack is carried once.
    /// </summary>
    private static (CourierPlan? Plan, CourierTransferRefusal? Refusal) VisitPlan(CourierTransferOrder order, InventoryView carrier, OwnerScope carrierScope,
        MeetingBell pickupBell, MeetingBell dropoff, List<Shipment> own, bool gilLast, List<(OwnerScope Who, MeetingBell Bell)> stops,
        List<(OwnerScope Who, MeetingBell Bell, List<Shipment> Stacks)> picked)
    {
        var (source, destination) = (order.Source, order.Destination);
        // One trip's visits: the source's hand-out, each further character in visit order, the destination last; a
        // character with nothing to take in or hand out is not visited.
        CourierTrip Trip(IReadOnlyList<Shipment> handed, IReadOnlyList<Shipment> pickedUp)
        {
            var visits = new List<CourierVisit>();
            var carried = handed.Concat(pickedUp).ToList();
            if (handed.Count > 0)
                visits.Add(new(source, pickupBell, [], [], [.. handed]));
            foreach (var (who, bell) in stops)
            {
                ImmutableArray<Shipment> handIn = [.. carried.Where(s => CourierPlanner.Exact(s.Destination, who))],
                    handOut = [.. pickedUp.Where(s => CourierPlanner.Exact(s.Source, who))];
                if (!handIn.IsEmpty || !handOut.IsEmpty)
                    visits.Add(new(who, bell, handIn, [], handOut));
            }
            ImmutableArray<Shipment> last = [.. carried.Where(s => CourierPlanner.Exact(s.Destination, destination))];
            if (!last.IsEmpty)
                visits.Add(new(destination, dropoff, last, [], []));
            return new CourierTrip(visits[0].Character, visits[^1].Character, visits[0].Bell, visits[^1].Bell, [.. carried]) { Visits = [.. visits] };
        }
        // The carrier's cargo after each visit (hand-in before hand-out, as the conductor runs them) must fit its free slots,
        // counted as merged stacks beside its own; and every stack it takes on is handed in by the end of the trip.
        bool Fits(CourierTrip trip)
        {
            var cargo = new List<Shipment>();
            foreach (var visit in trip.Visits)
            {
                foreach (var s in visit.HandIn)
                    if (!cargo.Remove(s)) return false;
                cargo.AddRange(visit.HandOut);
                if (CourierPlanner.SlotsAdded(carrier.Stock, cargo) > carrier.FreeSlots) return false;
            }
            return cargo.Count == 0;
        }
        var everything = own.Concat(picked.SelectMany(p => p.Stacks)).ToList();
        var whole = Trip(own, [.. picked.SelectMany(p => p.Stacks)]);
        var trips = new List<(List<Shipment> Handed, List<Shipment> PickedUp)>();
        if (Fits(whole))
            trips.Add((own, [.. picked.SelectMany(p => p.Stacks)]));
        else
        {
            var packed = CourierPlanner.Pack(own, Math.Max(1, carrier.FreeSlots), int.MaxValue, carrier.Stock).ToList();
            // Gil takes no bag slot and Pack puts it in batch 0; when the destination only receives gil from the source and
            // further destinations span several trips, it rides the last of them, as without pickups.
            if (gilLast && packed.Count > 1 && packed[0].Where(s => s.IsGil).ToList() is { Count: > 0 } gil && packed[0].Length > gil.Count)
            {
                packed[0] = [.. packed[0].Where(s => !s.IsGil)];
                packed[^1] = [.. packed[^1], .. gil];
            }
            trips.AddRange(packed.Select(batch => (batch.ToList(), new List<Shipment>())));
            // Pickups in visit order, so a pickup folded into the last trip keeps the trip's visit order.
            foreach (var (who, _, stacks) in picked.OrderBy(p => stops.FindIndex(s => CourierPlanner.Exact(s.Who, p.Who))))
            {
                var (handed, pickedUp) = trips[^1];
                if (Fits(Trip(handed, [.. pickedUp, .. stacks])))
                {
                    pickedUp.AddRange(stacks);
                    continue;
                }
                trips.AddRange(CourierPlanner.Pack(stacks, Math.Max(1, carrier.FreeSlots), int.MaxValue, carrier.Stock)
                    .Select(batch => (new List<Shipment>(), batch.ToList())));
            }
        }
        var planned = trips.Select(t => Trip(t.Handed, t.PickedUp)).ToImmutableArray();
        // Every trip is checked again as planned, and every stack must be carried exactly once.
        if (planned.FirstOrDefault(t => !Fits(t)) is { } tight)
            return (null, new("BagSlotLimit",
                $"{carrierScope.CharacterName} has {carrier.FreeSlots} free bag slot(s); a trip through {string.Join(", ", tight.Visits.Select(v => v.Character.CharacterName))} needs more."));
        var carriedOnce = planned.SelectMany(t => t.Manifest).ToList();
        if (carriedOnce.Count != everything.Count || everything.Any(s => !carriedOnce.Remove(s)))
            return (null, new("PlanningFailed", "The pickup plan did not carry every stack exactly once."));
        return (new CourierPlan(Guid.NewGuid(), 0, planned, [], order.ReturnDestinationHome, order.RequestId), null);
    }

    /// <summary>
    /// Why the units naming a retainer of <paramref name="destination"/> cannot be deposited there: the destination meets
    /// the carrier at a plaza (no retainer can be reached), the retainer or the destination's bags were never observed, its
    /// bags have no free slot for the hand-in, or the retainer lacks room for what is named for it. Null when nothing names one.
    /// </summary>
    internal static CourierTransferRefusal? RetainerRefusal(OwnerScope destination, ImmutableArray<CourierTransferItem> wanted, MeetingBell dropoff,
        Func<uint, ItemMetadata> metadata, IReadOnlyList<CourierLocation>? locations, Func<ulong, string?>? retainerName = null)
    {
        var named = (wanted.IsDefault ? [] : wanted).Where(i => i.RetainerId != null).ToArray();
        if (named.Length == 0)
            return null;
        if (dropoff.IsPlaza)
            return new("RetainerUnreachableAtPlaza",
                $"{destination.CharacterName} meets the carrier at {dropoff.Label}, where no retainer can be reached; deliver to its bags instead.");
        var observed = locations ?? [];
        if (observed.FirstOrDefault(l => l.Retainer == null && CourierPlanner.Exact(l.Character, destination)) is not { } bags)
            return new("DestinationBagsUnobserved", $"{destination.CharacterName}'s bags have not been observed on this client.");
        if (bags.Inventory.FreeSlots <= 0)
            return new("DestinationBagsFull", $"{destination.CharacterName} has no free bag slot to receive the goods.");
        foreach (var retainer in named.GroupBy(i => i.RetainerId!.Value))
        {
            // The cached name when there is one; the id only for a retainer this client never saw.
            var label = retainerName?.Invoke(retainer.Key) is { Length: > 0 } name ? name : $"Retainer {retainer.Key}";
            var items = string.Join(", ", retainer.Select(i => i.ItemName).Distinct(StringComparer.Ordinal));
            if (observed.FirstOrDefault(l => l.Retainer == retainer.Key && CourierPlanner.Exact(l.Character, destination)) is not { } place)
                return new("DestinationRetainerUnknown", $"{label} is not an observed retainer of {destination.CharacterName}, so {items} cannot be deposited there.");
            // Partial stacks of the item take units first; the rest needs empty slots, as the courier planner counts room.
            var slots = 0L;
            foreach (var item in retainer.GroupBy(i => (i.ItemId, i.IsHq)))
            {
                // An item without a known stack size is refused as ItemMetadataUnknown by the item checks.
                if (metadata(item.Key.ItemId).MaxStackSize is not { } max || max is <= 0 or > int.MaxValue)
                    continue;
                var size = (long)max;
                var partial = place.Inventory.Stock.Where(s => s.ItemId == item.Key.ItemId && s.Hq == item.Key.IsHq && s.Units > 0)
                    .Sum(s => (size - s.Units % size) % size);
                slots += (Math.Max(0L, item.Sum(i => (long)i.Quantity) - partial) + size - 1) / size;
            }
            if (slots > place.Inventory.FreeSlots)
                return new("DestinationRetainerFull",
                    $"{destination.CharacterName}'s retainer {label} has {place.Inventory.FreeSlots} free slot(s) as last observed; {items} need {slots}.");
        }
        return null;
    }

    /// <summary>
    /// Why carried gil cannot move: the source (when its live bags are known) carries too little, or the
    /// carrier would pass the carried-gil cap. Retainer gil is never drawn on.
    /// </summary>
    public static CourierTransferRefusal? GilRefusal(int? sourceGil, int carrierGil, int amount) =>
        amount <= 0 ? null
        : sourceGil is { } held && held < amount ? new("SourceGilShort", $"The source carries {held:N0} gil; the transfer needs {amount:N0}.")
        : (long)carrierGil + amount > CourierPlanner.GilCap ? new("CarrierGilCapExceeded", $"The carrier carries {carrierGil:N0} gil; {amount:N0} more passes the {CourierPlanner.GilCap:N0} cap.")
        : null;
}
