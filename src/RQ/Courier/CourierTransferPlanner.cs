using System.Collections.Immutable;
using RQ.Domain;
using RQ.Inventory;

namespace RQ.Courier;

/// <summary>
/// One carried item stack group an external request asks the courier to move. RetainerId, when set, names the
/// destination's retainer the units are deposited into after the hand-in; otherwise they stay in its bags.
/// </summary>
public sealed record CourierTransferItem(uint ItemId, string ItemName, bool IsHq, int Quantity, ulong? RetainerId = null);

/// <summary>A further destination of a transfer and the items bound for it (never gil, which goes to the order's Destination).</summary>
public sealed record CourierTransferDelivery(OwnerScope Destination, ImmutableArray<CourierTransferItem> Items);

/// <summary>
/// A direct carried transfer to a roster character: carried gil and bag-held items, never drawn from a retainer.
/// Items may name a destination retainer to be deposited into. Destination is a roster identity; Source is another
/// roster identity or the configured carrier itself. ExtraDeliveries (optional) names further roster destinations the
/// same pickup is dropped off with in one run; Destination, which receives the gil, is always delivered last.
/// </summary>
public sealed record CourierTransferOrder(OwnerScope Source, OwnerScope Destination, int Gil,
    ImmutableArray<CourierTransferItem> Items, bool ReturnDestinationHome, string RequestId,
    ImmutableArray<CourierTransferDelivery> ExtraDeliveries = default);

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

        foreach (var drop in drops)
            if (RetainerRefusal(drop.Who, drop.Items, drop.Bell, metadata, locations, retainerName) is { } retainerRefusal)
                return (null, retainerRefusal);

        // Items are checked across every destination: the source must carry them all, and the carrier can hold a
        // unique item only once at a time.
        foreach (var group in drops.SelectMany(d => d.Items).GroupBy(i => (i.ItemId, i.IsHq)))
        {
            var name = group.First().ItemName;
            var units = group.Sum(i => (long)i.Quantity);
            var meta = metadata(group.Key.ItemId);
            if (meta.IsTradable != true)
                return Refuse("ItemNotTradeable", $"{name} cannot be traded.");
            if (meta.MaxStackSize is not (> 0 and <= int.MaxValue) || meta.IsUnique == null)
                return Refuse("ItemMetadataUnknown", $"{name}: stack size or uniqueness unknown.");
            if (meta.IsUnique == true && units != 1)
                return Refuse("UniqueConflict", $"{name} is unique: one at a time.");
            if (live != null && live.Count(group.Key.ItemId, group.Key.IsHq) < units)
                return Refuse(fromCarrier ? "CarrierStockShort" : "SourceShort",
                    $"{source.CharacterName} carries {live.Count(group.Key.ItemId, group.Key.IsHq):N0} {name}; the transfer needs {units:N0}.");
            if (units > int.MaxValue)
                return Refuse("InvalidManifest", $"{name}: quantity too large.");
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
        if (carrier.FreeSlots <= 0 && CourierPlanner.SlotsAdded(carrier.Stock, all) > 0)
            return Refuse("BagSlotLimit", $"{carrierScope.CharacterName} has no free bag slot.");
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
