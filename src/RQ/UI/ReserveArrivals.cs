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
/// <para>The supply plan maps onto the projection member by member:</para>
/// <list type="bullet">
/// <item>Shipments <see cref="CourierPlan.ListsOnArrival(Shipment)"/> marks arrive to be listed (<see cref="Item.ToList"/>):
/// never bag stock, never a home, never unplaced.</item>
/// <item>Every other shipment rests at its <see cref="Shipment.To"/>, a home retainer (<see cref="Item.Homes"/>, and that
/// retainer's <see cref="Room"/>).</item>
/// <item><see cref="CourierPlan.Unplaced"/> is what stays with its source (<see cref="Item.Unplaced"/>): the Unplaced
/// row and the item's exception state.</item>
/// <item><see cref="CourierPlan.Refusals"/> hold the item back under their own reason (<see cref="Item.Blocked"/>).</item>
/// </list>
/// <see cref="Lands"/> is the one place that decides where a delivered shipment ends up: when the supply builder
/// changes where delivered units go, change it there.
/// </remarks>
internal sealed class ReserveArrivals
{
    /// <summary>Where a supply shipment's units end up.</summary>
    internal enum Landing
    {
        /// <summary>Into the destination's bags a batch at a time, each batch listed before the next.</summary>
        List,
        /// <summary>Into a home retainer, where they stay.</summary>
        Home,
        /// <summary>Into the destination's bags, where they stay (the supply builder plans none today).</summary>
        Bags,
    }

    /// <summary>One item's planned movements.</summary>
    internal sealed class Item
    {
        /// <summary>Units arriving in each home retainer, by retainer id.</summary>
        public Dictionary<ulong, int> Homes { get; } = [];

        /// <summary>Units arriving in a character's bags to be listed there on arrival.</summary>
        public List<(OwnerScope Character, int Units)> ToList { get; } = [];

        /// <summary>Units arriving in a character's bags to stay there.</summary>
        public List<(OwnerScope Character, int Units)> ToBags { get; } = [];

        /// <summary>Units leaving a container on another character's behalf (bags when the retainer is null).</summary>
        public List<(OwnerScope Character, ulong? Retainer, int Units)> Departures { get; } = [];

        /// <summary>Units no home takes, which stay where they are: <see cref="CourierPlan.Unplaced"/> and the local stow's remainder.</summary>
        public int Unplaced { get; set; }

        /// <summary>
        /// Some unplaced units would go to another home if there were one: no home, every home full or at its cap. Units
        /// held back only by an unobserved home wait on an observation instead, so no fallback is suggested for them.
        /// </summary>
        public bool SuggestsFallback { get; set; }

        /// <summary>Units the supply courier refuses outright; <see cref="Refusals"/> says why.</summary>
        public int Blocked { get; set; }

        /// <summary>The supply courier's refusals of this item, each surfaced under its own reason.</summary>
        public List<Refusal> Refusals { get; } = [];

        /// <summary>The item is supplied by courier but no supply plan could be built: its arrivals are unknown.</summary>
        public bool Unknown { get; set; }

        /// <summary>Slots a full home retainer would need for the units it cannot take, by retainer id.</summary>
        public Dictionary<ulong, int> Needs { get; } = [];

        public int HomeBound => Homes.Values.Sum();

        public int Arriving(ulong retainerId) => Homes.GetValueOrDefault(retainerId);

        /// <summary>Something the user has to resolve: units with nowhere to go, a full home, or a refused line.</summary>
        public bool Exception => Unplaced > 0 || Blocked > 0 || Refusals.Count > 0 || Needs.Count > 0;
    }

    /// <summary>One local stow route: units moving from the logged-in character's bags to its own retainers.</summary>
    internal sealed record LocalStow(uint ItemId, ItemQualityPolicy Quality, string ItemName, OwnerScope Character,
        IReadOnlyList<(ulong Retainer, int Units)> Allocations, int Remaining, int StackSize);

    public static ReserveArrivals Empty { get; } = new([], [], false);

    /// <summary>Unplaced codes a fallback home would fix (<see cref="Item.SuggestsFallback"/>).</summary>
    internal static bool FallbackFixes(string code) => code is "HomeFull" or "HomeAtCap" or "HomeMissing";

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

    /// <summary>Where a delivered supply shipment's units end up.</summary>
    internal static Landing Lands(CourierPlan plan, Shipment shipment) =>
        plan.ListsOnArrival(shipment) ? Landing.List : shipment.To is not null ? Landing.Home : Landing.Bags;

    /// <param name="stackSize">The item's stack size, to count the slots a full home would need.</param>
    public static ReserveArrivals Build(
        CourierPlan? supply,
        IReadOnlyList<MultiCharacterSupplyTransfer> transfers,
        IReadOnlyList<CourierLocation> locations,
        IReadOnlyList<LocalStow> local,
        Func<uint, int> stackSize)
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
        static void Count(List<(OwnerScope Character, int Units)> into, OwnerScope character, int units)
        {
            var index = into.FindIndex(entry => entry.Character.Matches(character));
            if (index < 0) into.Add((character, units));
            else into[index] = (into[index].Character, into[index].Units + units);
        }

        var keys = transfers.Select(t => (t.ItemId, t.Quality)).Distinct().ToArray();
        (uint, ItemQualityPolicy)? KeyOf(uint item, bool hq)
        {
            var exact = (item, hq ? ItemQualityPolicy.HqOnly : ItemQualityPolicy.NqOnly);
            if (keys.Contains(exact)) return exact;
            var any = (item, ItemQualityPolicy.Any);
            return keys.Contains(any) ? any : null;
        }
        // Refusals and unplaced entries carry only their line, which names its item variant (MultiCharacterSupplyCourier.LineId).
        (uint, ItemQualityPolicy)? LineKey(Guid line) =>
            supply is not null && Operations.MultiCharacterSupplyCourier.LineItem(supply.PlanId, line) is { } found && keys.Contains(found)
                ? found : null;

        var shipped = new Dictionary<(uint, ItemQualityPolicy), int>();
        var stays = new Dictionary<(uint, ItemQualityPolicy), int>();
        // Slots each full home would need for the units it cannot take, per item.
        var fullHomes = new Dictionary<(uint, ItemQualityPolicy), Dictionary<ulong, int>>();
        var supplyUnknown = supply is null && transfers.Count > 0;
        if (supply is not null)
        {
            foreach (var shipment in supply.Trips.SelectMany(trip => trip.Manifest))
            {
                if (shipment.IsGil || shipment.Units <= 0 || KeyOf(shipment.Item, shipment.Hq) is not { } key) continue;
                var item = At(key);
                shipped[key] = shipped.GetValueOrDefault(key) + shipment.Units;
                switch (Lands(supply, shipment))
                {
                    case Landing.List:
                        Count(item.ToList, shipment.Destination, shipment.Units);
                        break;
                    case Landing.Home:
                        item.Homes[shipment.To!.Value] = item.Arriving(shipment.To.Value) + shipment.Units;
                        Add(incoming, shipment.To.Value, shipment);
                        break;
                    default:
                        Count(item.ToBags, shipment.Destination, shipment.Units);
                        break;
                }
                var from = item.Departures.FindIndex(entry => entry.Retainer == shipment.From && entry.Character.Matches(shipment.Source));
                if (from < 0) item.Departures.Add((shipment.Source, shipment.From, shipment.Units));
                else item.Departures[from] = (item.Departures[from].Character, shipment.From, item.Departures[from].Units + shipment.Units);
                if (shipment.From is { } source) Add(outgoing, source, shipment);
            }
            foreach (var entry in supply.Unplaced)
            {
                if (LineKey(entry.Line) is not { } key || entry.Units is not { } units || units <= 0) continue;
                var item = At(key);
                item.Unplaced += units;
                stays[key] = stays.GetValueOrDefault(key) + units;
                if (FallbackFixes(entry.Code)) item.SuggestsFallback = true;
                // A full home carries the math: the slots it would need for what it cannot take.
                if (entry is { Code: "HomeFull", To.Retainer: { } retainer })
                {
                    if (!fullHomes.TryGetValue(key, out var homes)) fullHomes[key] = homes = [];
                    homes[retainer] = homes.GetValueOrDefault(retainer) + ((units + Math.Max(1, stackSize(key.Item1)) - 1) / Math.Max(1, stackSize(key.Item1)));
                }
            }
            foreach (var refusal in supply.Refusals)
                if (LineKey(refusal.Line) is { } key)
                    At(key).Refusals.Add(refusal);
        }
        foreach (var group in transfers.GroupBy(t => (t.ItemId, t.Quality)))
        {
            var item = At(group.Key);
            if (supplyUnknown)
            {
                item.Unknown = true;
                continue;
            }
            if (item.Refusals.Count == 0) continue;
            // A refused line moves nothing: the units its item receives that are neither shipped nor staying are held back.
            var received = group.SelectMany(t => new[] { (t.Destination, t.Quantity), (t.Source, -t.Quantity) })
                .GroupBy(move => (move.Item1.LocalContentId, move.Item1.CharacterName.ToUpperInvariant()))
                .Sum(character => Math.Max(0, character.Sum(move => move.Item2)));
            item.Blocked += Math.Max(0, received - shipped.GetValueOrDefault(group.Key) - stays.GetValueOrDefault(group.Key));
        }

        foreach (var stow in local)
        {
            var key = (stow.ItemId, stow.Quality);
            var item = At(key);
            var hq = stow.Quality == ItemQualityPolicy.HqOnly;
            foreach (var (retainer, units) in stow.Allocations.Where(a => a.Units > 0))
            {
                item.Homes[retainer] = item.Arriving(retainer) + units;
                Add(incoming, retainer, new Shipment(Guid.Empty, stow.ItemId, stow.ItemName, hq, units, stow.StackSize, null, retainer,
                    stow.Character, stow.Character));
            }
            // Bag units the stow finds no home room for stay in the bags: no home, or every home full.
            if (stow.Remaining > 0)
            {
                item.Unplaced += stow.Remaining;
                item.SuggestsFallback = true;
            }
        }

        var rooms = new Dictionary<ulong, DalamudRoom>();
        foreach (var location in locations)
        {
            if (location.Retainer is not { } retainer) continue;
            BagStock[] stock = location.Inventory.Stock.IsDefault ? [] : [.. location.Inventory.Stock];
            var taken = incoming.TryGetValue(retainer, out var into) ? CourierPlanner.SlotsAdded(stock, into) : 0;
            var freed = outgoing.TryGetValue(retainer, out var away) ? SlotsFreed(stock, away) : 0;
            var wanted = fullHomes.Values.Sum(homes => homes.GetValueOrDefault(retainer));
            rooms[retainer] = new DalamudRoom(CourierSession.RetainerSlots, location.Inventory.FreeSlots, taken, freed,
                wanted > 0 ? taken + wanted : null);
        }
        foreach (var (key, homes) in fullHomes)
            foreach (var (retainer, slots) in homes)
                At(key).Needs[retainer] = slots;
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
