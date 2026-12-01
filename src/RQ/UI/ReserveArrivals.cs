using Franthropy.Dalamud.UI.Tables;
using RQ.Courier;
using RQ.Domain;
using RQ.Planning;

namespace RQ.UI;

/// <summary>
/// What the Market tab's reserve list shows a run doing to each item and container, read off the plans the run
/// executes: the supply courier plan (<see cref="Operations.MultiCharacterSupplyCourier"/>) and the logged-in
/// character's own stow routes. Nothing here re-plans; every figure is a projection of those plans.
/// </summary>
/// <remarks>
/// <see cref="HomeBound"/> is the one place that decides whether a courier shipment lands in a home retainer or in a
/// character's bags to be listed: when the supply builder changes where delivered units go, change it there.
/// </remarks>
internal sealed class ReserveArrivals
{
    /// <summary>One item's planned movements.</summary>
    internal sealed class Item
    {
        /// <summary>Units arriving in each home retainer, by retainer id.</summary>
        public Dictionary<ulong, int> Homes { get; } = [];

        /// <summary>Units arriving in a character's bags, to be listed there.</summary>
        public List<(OwnerScope Character, int Units)> ToList { get; } = [];

        /// <summary>Units leaving a container on another character's behalf (bags when the retainer is null).</summary>
        public List<(OwnerScope Character, ulong? Retainer, int Units)> Departures { get; } = [];

        /// <summary>Units the plans move that no container takes: no home, or every home out of room.</summary>
        public int Unplaced { get; set; }

        /// <summary>Units the supply courier refuses for a reason other than room; <see cref="Refusals"/> says why.</summary>
        public int Blocked { get; set; }

        /// <summary>The supply courier's refusals of this item other than room, each surfaced under its own reason.</summary>
        public List<Refusal> Refusals { get; } = [];

        /// <summary>The item is supplied by courier but no supply plan could be built: its arrivals are unknown.</summary>
        public bool Unknown { get; set; }

        /// <summary>Slots a refused home retainer would have needed, by retainer id.</summary>
        public Dictionary<ulong, int> Needs { get; } = [];

        public int HomeBound => Homes.Values.Sum();

        public int Arriving(ulong retainerId) => Homes.GetValueOrDefault(retainerId);

        /// <summary>Something the user has to resolve: units with nowhere to go, or a home without room.</summary>
        public bool Exception => Unplaced > 0 || Blocked > 0 || Needs.Count > 0;
    }

    /// <summary>One local stow route: units moving from the logged-in character's bags to its own retainers.</summary>
    internal sealed record LocalStow(uint ItemId, ItemQualityPolicy Quality, string ItemName, OwnerScope Character,
        IReadOnlyList<(ulong Retainer, int Units)> Allocations, int Remaining, int StackSize);

    public static ReserveArrivals Empty { get; } = new([], [], false);

    /// <summary>Refusal codes that mean no room: those units count as unplaced; any other refusal blocks them.</summary>
    internal static bool RoomRefusal(Refusal refusal) => refusal.Code is "DestinationFull" or "BagSlotLimit";

    private static readonly Item None = new();
    private readonly Dictionary<(uint ItemId, ItemQualityPolicy Quality), Item> items;
    private readonly Dictionary<ulong, DalamudRoom> rooms;

    private ReserveArrivals(Dictionary<(uint, ItemQualityPolicy), Item> items, Dictionary<ulong, DalamudRoom> rooms, bool supplyUnknown)
    {
        this.items = items;
        this.rooms = rooms;
        SupplyUnknown = supplyUnknown;
    }

    /// <summary>The run supplies by courier but no supply plan was built (planning failed, or no courier): totals are unknown.</summary>
    public bool SupplyUnknown { get; }

    public Item For(uint itemId, ItemQualityPolicy quality) => items.GetValueOrDefault((itemId, quality)) ?? None;

    /// <summary>A retainer's room before and after the run; null for a retainer never located.</summary>
    public DalamudRoom? Room(ulong retainerId) => rooms.TryGetValue(retainerId, out var room) ? room : null;

    public int HomeBoundUnits => items.Values.Sum(item => item.HomeBound);

    public int UnplacedUnits => items.Values.Sum(item => item.Unplaced);

    /// <summary>Whether a delivered shipment lands in a home retainer rather than in the destination's bags to be listed.</summary>
    internal static bool HomeBound(Shipment shipment) => shipment.To is not null;

    public static ReserveArrivals Build(
        CourierPlan? supply,
        IReadOnlyList<MultiCharacterSupplyTransfer> transfers,
        IReadOnlyList<CourierLocation> locations,
        IReadOnlyList<LocalStow> local)
    {
        var items = new Dictionary<(uint, ItemQualityPolicy), Item>();
        Item At((uint, ItemQualityPolicy) key) => items.TryGetValue(key, out var item) ? item : items[key] = new Item();
        // Pseudo-shipments into and out of each retainer, so room is measured the way the courier planner measures it.
        var incoming = new Dictionary<ulong, List<Shipment>>();
        var outgoing = new Dictionary<ulong, List<Shipment>>();
        void Add(Dictionary<ulong, List<Shipment>> into, ulong retainer, Shipment shipment)
        {
            if (!into.TryGetValue(retainer, out var list)) into[retainer] = list = [];
            list.Add(shipment);
        }

        var keys = transfers.Select(t => (t.ItemId, t.Quality)).Distinct().ToArray();
        (uint, ItemQualityPolicy)? KeyOf(uint item, bool hq)
        {
            var exact = (item, hq ? ItemQualityPolicy.HqOnly : ItemQualityPolicy.NqOnly);
            if (keys.Contains(exact)) return exact;
            var any = (item, ItemQualityPolicy.Any);
            return keys.Contains(any) ? any : null;
        }

        var shipped = new Dictionary<(uint, ItemQualityPolicy), int>();
        var supplyUnknown = supply is null && transfers.Count > 0;
        // Refusals carry only their line; each supply line names its item variant (MultiCharacterSupplyCourier.LineId).
        bool LineKey(Guid line, out (uint, ItemQualityPolicy) key)
        {
            key = default;
            if (supply is null || Operations.MultiCharacterSupplyCourier.LineItem(supply.PlanId, line) is not { } found || !keys.Contains(found)) return false;
            key = found;
            return true;
        }
        var blocked = new HashSet<(uint, ItemQualityPolicy)>();
        if (supply is not null)
        {
            foreach (var shipment in supply.Trips.SelectMany(trip => trip.Manifest))
            {
                if (shipment.IsGil || shipment.Units <= 0 || KeyOf(shipment.Item, shipment.Hq) is not { } key) continue;
                var item = At(key);
                shipped[key] = shipped.GetValueOrDefault(key) + shipment.Units;
                if (HomeBound(shipment))
                {
                    item.Homes[shipment.To!.Value] = item.Arriving(shipment.To.Value) + shipment.Units;
                    Add(incoming, shipment.To.Value, shipment);
                }
                else
                {
                    var index = item.ToList.FindIndex(entry => entry.Character.Matches(shipment.Destination));
                    if (index < 0) item.ToList.Add((shipment.Destination, shipment.Units));
                    else item.ToList[index] = (item.ToList[index].Character, item.ToList[index].Units + shipment.Units);
                }
                var from = item.Departures.FindIndex(entry => entry.Retainer == shipment.From && entry.Character.Matches(shipment.Source));
                if (from < 0) item.Departures.Add((shipment.Source, shipment.From, shipment.Units));
                else item.Departures[from] = (item.Departures[from].Character, shipment.From, item.Departures[from].Units + shipment.Units);
                if (shipment.From is { } source) Add(outgoing, source, shipment);
            }
            foreach (var refusal in supply.Refusals)
            {
                if (!LineKey(refusal.Line, out var key)) continue;
                var item = At(key);
                if (!RoomRefusal(refusal))
                {
                    item.Refusals.Add(refusal);
                    blocked.Add(key);
                }
                else if (refusal is { Code: "DestinationFull", To.Retainer: { } retainer })
                    item.Needs[retainer] = Math.Max(item.Needs.GetValueOrDefault(retainer), refusal.SlotsNeeded ?? 1);
            }
        }
        foreach (var group in transfers.GroupBy(t => (t.ItemId, t.Quality)))
        {
            var item = At(group.Key);
            if (supplyUnknown)
            {
                item.Unknown = true;
                continue;
            }
            if (group.Sum(t => t.Quantity) - shipped.GetValueOrDefault(group.Key) is not (var left and > 0)) continue;
            // Units a line refuses for any reason but room are not unplaced: they wait on that reason.
            if (blocked.Contains(group.Key)) item.Blocked += left;
            else item.Unplaced += left;
        }

        foreach (var stow in local)
        {
            var item = At((stow.ItemId, stow.Quality));
            var hq = stow.Quality == ItemQualityPolicy.HqOnly;
            foreach (var (retainer, units) in stow.Allocations.Where(a => a.Units > 0))
            {
                item.Homes[retainer] = item.Arriving(retainer) + units;
                Add(incoming, retainer, new Shipment(Guid.Empty, stow.ItemId, stow.ItemName, hq, units, stow.StackSize, null, retainer,
                    stow.Character, stow.Character));
            }
            item.Unplaced += Math.Max(0, stow.Remaining);
        }

        var rooms = new Dictionary<ulong, DalamudRoom>();
        foreach (var location in locations)
        {
            if (location.Retainer is not { } retainer) continue;
            BagStock[] stock = location.Inventory.Stock.IsDefault ? [] : [.. location.Inventory.Stock];
            var taken = incoming.TryGetValue(retainer, out var into) ? CourierPlanner.SlotsAdded(stock, into) : 0;
            var freed = outgoing.TryGetValue(retainer, out var away) ? SlotsFreed(stock, away) : 0;
            int? needs = items.Values.Select(item => item.Needs.GetValueOrDefault(retainer)).DefaultIfEmpty().Max() is var n and > 0 ? n : null;
            rooms[retainer] = new DalamudRoom(CourierSession.RetainerSlots, location.Inventory.FreeSlots, taken, freed, needs);
        }
        return new ReserveArrivals(items, rooms, supplyUnknown);
    }

    /// <summary>Stacks emptied when the shipments leave: each item's remaining units packed into full stacks.</summary>
    private static int SlotsFreed(IReadOnlyCollection<BagStock> stock, IEnumerable<Shipment> away)
    {
        var freed = 0;
        foreach (var group in away.Where(s => !s.IsGil && s.Units > 0).GroupBy(s => (s.Item, s.Hq)))
        {
            var held = stock.Where(b => b.ItemId == group.Key.Item && b.Hq == group.Key.Hq && b.Units > 0).ToArray();
            var size = Math.Max(1, group.Max(s => s.StackSize));
            var left = Math.Max(0L, held.Sum(b => (long)b.Units) - group.Sum(s => (long)s.Units));
            freed += Math.Max(0, held.Length - (int)Math.Min(held.Length, (left + size - 1) / size));
        }
        return freed;
    }
}
