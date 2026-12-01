using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Drawing;
using Franthropy.Dalamud.UI.Inputs;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Tables;
using Franthropy.Dalamud.UI.Windows;
using RQ.Courier;
using RQ.Domain;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

/// <summary>
/// The Market tab's reserve list: one row per planned or reserved item, each expanding into the ranked homes its reserve
/// goes to across every character of the plan, with what each holds and receives, each retainer's room before and after
/// the run, the units nothing takes, and where the courier picks units up. Exceptions sort first and open on their own.
/// </summary>
internal sealed partial class MarketRunPane
{
    private const string PickerPopup = "reserve-home-picker";
    private const string MenuPopup = "reserve-item-menu";

    // A multi-character plan's incoming units arrive by courier (teal); a one-character plan only stows its own bags (green).
    private readonly DalamudDestinationList courierDestinations = new("RQReserveHomes", DalamudDestinationListStyle.Default with
    {
        Incoming = QuartermasterPalette.Courier,
        Warning = QuartermasterPalette.Amber,
        Suggest = QuartermasterPalette.Run,
        Source = QuartermasterPalette.Courier,
    });
    private readonly DalamudDestinationList stowDestinations = new("RQReserveHomesLocal", DalamudDestinationListStyle.Default with
    {
        Incoming = QuartermasterPalette.Green,
        Warning = QuartermasterPalette.Amber,
        Suggest = QuartermasterPalette.Run,
        Source = QuartermasterPalette.Courier,
    });
    private DalamudDestinationList destinations => MultiCharacter ? courierDestinations : stowDestinations;
    private Vector4 IncomingColor => MultiCharacter ? QuartermasterPalette.Courier : QuartermasterPalette.Green;
    // D7: the reserve homes the Market tab reads and writes are the placement rule of the active plan's owner, whoever is logged in.
    private OwnerScope placementOwner = new();
    private readonly TableSelectionModel<string> selection = new(StringComparer.Ordinal);
    private readonly DalamudSelectionBar bulkBar = new("RQReserveBulkBar");
    private readonly Dictionary<(uint ItemId, ItemQualityPolicy Quality), string> itemKeys = [];
    private ReserveArrivals arrivals = ReserveArrivals.Empty;
    private CourierPlan? supplyPlan;
    private IReadOnlyList<OwnerScope> planCharacters = [];
    private (OwnerScope Character, ulong Retainer)? bulkHome;
    private int bulkCap;
    private (string Key, int Value)? capEdit;
    private OwnerScope? pickerCharacter;
    private ulong? pickerRetainer;
    // Popups the agent bridge asked to open; each opens on its item's next draw, inside that item's ID scope.
    private string? menuOpenRequest;
    private string? pickerOpenRequest;
    private IReadOnlyList<DalamudDestinationColumn<HomeCell>>? homeColumns;
    private RowContext? drawing;

    /// <summary>The character chip the Market tab filters both panes by (its content id); null shows every character.</summary>
    internal ulong? CharacterFilter { get; set; }

    /// <summary>A plan that lists on, or is supplied by, more than one character; only these show character names.</summary>
    private bool MultiCharacter => multi is { IsMultiCharacter: true };

    /// <summary>A retainer's room before and after the run, for the retainer list; null for a retainer never located.</summary>
    internal DalamudRoom? Room(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong retainerId)
    {
        Update(runtime, session);
        return arrivals.Room(retainerId);
    }

    private string ItemKey(MarketRunItem item)
    {
        if (!itemKeys.TryGetValue((item.ItemId, item.Quality), out var key))
            itemKeys[(item.ItemId, item.Quality)] = key = $"{item.ItemId}-{item.Quality}";
        return key;
    }

    /// <summary>The logged-in character alone for a one-character plan; otherwise every character the plan lists on or draws from.</summary>
    private IReadOnlyList<OwnerScope> PlanCharacters(QuartermasterRuntimeSnapshot runtime, ListingPlan view)
    {
        if (!MultiCharacter) return [runtime.Owner];
        var characters = new List<OwnerScope>();
        foreach (var character in new[] { runtime.Owner, view.Owner }.Concat(ListingPlanCatalog.ParticipatingCharacters(view)).Concat(view.SupplySources))
            if (character.HasStableIdentity && !characters.Any(known => ListingPlanCatalog.SameCharacter(known, character)))
                characters.Add(character);
        return characters;
    }

    private bool Filtered(OwnerScope character) =>
        CharacterFilter is { } filter && (character.LocalContentId ?? 0) != filter;

    /// <summary>The character's name before a home, only when the plan spans characters or the home is another character's.</summary>
    private string? Qualifier(QuartermasterRuntimeSnapshot runtime, OwnerScope character) =>
        MultiCharacter || !ListingPlanCatalog.SameCharacter(character, runtime.Owner) ? ShortName(character.CharacterName) : null;

    private string HomeLabel(QuartermasterRuntimeSnapshot runtime, OwnerScope character, ulong retainer, string name) =>
        Qualifier(runtime, character) is { } who ? $"{who} · {name}" : name;

    private IReadOnlyList<CourierContainer> Containers(QuartermasterRuntimeSnapshot runtime, OwnerScope character, MarketRunItem item) =>
        Courier?.Containers(runtime, character, item.ItemId, item.Quality) ?? [];

    private string RetainerName(QuartermasterRuntimeSnapshot runtime, OwnerScope character, ulong retainer, MarketRunItem item) =>
        Containers(runtime, character, item).FirstOrDefault(c => c.Retainer == retainer)?.Name ?? CourierSession.ContainerLabel(runtime, retainer);

    /// <summary>The item's ranked homes: the plan owner's rule (D7), each home on its own character.</summary>
    private IReadOnlyList<PlacementHome> Homes(QuartermasterRuntimeSnapshot runtime, MarketRunItem item) =>
        PlacementCatalog.Find(runtime.State, placementOwner, item.ItemId, item.Quality)?.Homes ?? [];

    /// <summary>Applies one placement operation to the item's homes and saves it when it changed anything.</summary>
    private void Place(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, MarketRunItem item,
        PlacementOperation operation, OwnerScope? character = null, ulong retainer = 0, int? cap = null)
    {
        var current = Homes(runtime, item);
        var holdings = operation == PlacementOperation.UseCurrentHolders ? Holdings(runtime, item) : null;
        var next = ReservePlacement.Operate(operation, current, character, retainer, cap, holdings);
        if (!ReservePlacement.Same(current, next))
            session.SavePlacement(placementOwner, item.ItemId, item.ItemName, item.Quality, next);
    }

    private List<PlacementHolding> Holdings(QuartermasterRuntimeSnapshot runtime, MarketRunItem item) =>
        planCharacters.SelectMany(character => Containers(runtime, character, item)
                .Where(c => c is { Retainer: not null, Has: > 0 })
                .Select(c => new PlacementHolding(character, c.Retainer!.Value, c.Has!.Value)))
            .ToList();

    private bool Involves(ListingPlanDraft draft, QuartermasterRuntimeSnapshot runtime, MarketRunItem item, ulong character)
    {
        bool Is(OwnerScope owner) => (owner.LocalContentId ?? 0) == character;
        if (draft.Assignments.Any(a => a.Enabled && a.ItemId == item.ItemId && a.Quality == item.Quality && Is(a.EffectiveOwner(draft.Owner))))
            return true;
        if (Homes(runtime, item).Any(home => Is(home.Character))) return true;
        var flow = arrivals.For(item.ItemId, item.Quality);
        return flow.ToList.Any(entry => Is(entry.Character)) || flow.Departures.Any(entry => Is(entry.Character)) ||
            !MultiCharacter && Is(runtime.Owner);
    }

    // ---- Table -----------------------------------------------------------------------------------

    private sealed record RowContext(QuartermasterRuntimeSnapshot Runtime, ListingPlanDraftSession Session, ListingPlanDraft Draft,
        ListingRetainerRow? Selected, HashSet<(uint ItemId, ItemQualityPolicy Quality)> NoProject, RowLayout Layout,
        float ListedBar, bool ShowListed, bool ShowHomes, float MenuLeft)
    {
        public MarketRunItem? Item { get; set; }
    }

    private void DrawTable(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ListingPlanDraft draft,
        IReadOnlyList<ListingRetainerRow> retainers, ulong? selectedRetainerId)
    {
        var visible = CharacterFilter is { } filter ? items.Where(item => Involves(draft, runtime, item, filter)).ToList() : items.ToList();
        var ordered = destinations.Order(visible, ItemKey, item => arrivals.For(item.ItemId, item.Quality).Exception);
        var keys = ordered.Select(ItemKey).ToArray();
        DrawBulkBar(runtime, session, ordered);

        var width = ImGui.GetContentRegionAvail().X;
        var showHomes = width >= GoesToColumnWidth;
        var showListed = width >= ListedColumnWidth;
        var layout = new RowLayout(showHomes ? 80 : 60, width < ReserveBarWidth);
        var listedBar = DalamudSegmentBar.MeasureWidth(40);
        var listedWidth = listedBar + 6 + ImGui.CalcTextSize("000/000").X;
        var craftWidth = Math.Max(ImGui.CalcTextSize("Craft").X, ImGui.CalcTextSize("0,000").X);
        var arrivesWidth = Math.Max(ImGui.CalcTextSize("Arrives").X, ImGui.CalcTextSize("+0,000").X);
        var menuWidth = DalamudUiLayout.ButtonWidth("…");
        var columns = 5 + (showListed ? 1 : 0) + (showHomes ? 1 : 0);
        if (!ImGui.BeginTable("RQMarketRunItems", columns, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
            return;
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 1);
        if (showListed) ImGui.TableSetupColumn("Listed", ImGuiTableColumnFlags.WidthFixed, listedWidth);
        ImGui.TableSetupColumn("Reserve", ImGuiTableColumnFlags.WidthFixed, layout.Width);
        ImGui.TableSetupColumn("Arrives", ImGuiTableColumnFlags.WidthFixed, arrivesWidth);
        ImGui.TableSetupColumn("Craft", ImGuiTableColumnFlags.WidthFixed, craftWidth);
        if (showHomes) ImGui.TableSetupColumn("Homes", ImGuiTableColumnFlags.WidthStretch, .8f);
        ImGui.TableSetupColumn("##menu", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoHeaderLabel, menuWidth);
        DrawHeaders(showListed, showHomes, columns);
        var menuLeft = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X - menuWidth - ImGui.GetStyle().CellPadding.X * 2f;
        var context = new RowContext(runtime, session, draft, retainers.FirstOrDefault(r => r.RetainerId == selectedRetainerId),
            export.WithoutWorkshopProject.Select(l => (l.ItemId, l.Quality)).ToHashSet(), layout, listedBar, showListed, showHomes, menuLeft);
        drawing = context;
        try
        {
            for (var index = 0; index < ordered.Count; index++)
                DrawRow(ordered[index], keys, index, context);
        }
        finally
        {
            drawing = null;
        }
        DalamudTableSelectionRenderer.EndRows(selection);
        ImGui.EndTable();
    }

    private void DrawHeaders(bool showListed, bool showHomes, int columns)
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        var column = 0;
        ImGui.TableSetColumnIndex(column++);
        ImGui.TableHeader("Item");
        if (showListed) { ImGui.TableSetColumnIndex(column++); ImGui.TableHeader("Listed"); }
        ImGui.TableSetColumnIndex(column++);
        var reserveCell = Header("Reserve");
        var stays = QuartermasterPalette.Green;
        var listings = QuartermasterPalette.Run;
        // The courier key appears only when the run ships reserve units to another character.
        var courier = flows.Values.Any(f => f.Outbound > 0);
        var keyWidth = ImGui.CalcTextSize("stays").X + ImGui.CalcTextSize("to listings").X + 44 +
                       (courier ? ImGui.CalcTextSize("courier").X + 22 : 0);
        if (reserveCell.Width - reserveCell.Label >= keyWidth)
        {
            AfterHeader(reserveCell, 12); Swatch(stays); ImGui.SameLine(0, 4); ImGui.TextDisabled("stays");
            ImGui.SameLine(0, 10); Swatch(listings); ImGui.SameLine(0, 4); ImGui.TextDisabled("to listings");
            if (courier) { ImGui.SameLine(0, 10); Swatch(QuartermasterPalette.Courier); ImGui.SameLine(0, 4); ImGui.TextDisabled("courier"); }
        }
        else if (ImGui.IsItemHovered())
            ImGui.SetTooltip(courier
                ? "Green stays in reserve · blue goes to listings · teal goes by courier"
                : "Green stays in reserve · blue goes to listings");
        ImGui.TableSetColumnIndex(column++);
        ImGui.TableHeader("Arrives");
        ImGui.TableSetColumnIndex(column++);
        ImGui.TableHeader("Craft");
        if (showHomes) { ImGui.TableSetColumnIndex(column++); ImGui.TableHeader("Homes"); }
        ImGui.TableSetColumnIndex(columns - 1);
        ImGui.TableHeader("##menu");
    }

    /// <summary>
    /// One item: expander (amber-edged for an exception), the selectable name, Listed, Reserve, Arrives, Craft, the first
    /// home, and the menu; its homes under it while expanded.
    /// </summary>
    private void DrawRow(MarketRunItem item, IReadOnlyList<string> keys, int index, RowContext context)
    {
        var (runtime, session, draft, selected, noProject, layout, listedBar, showListed, showHomes, menuLeft) = context;
        var key = keys[index];
        var flow = arrivals.For(item.ItemId, item.Quality);
        var label = Label(item.ItemName, item.Quality);
        ImGui.PushID(key);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var sells = selected?.PlanRows.Any(r => r.Assignment.Enabled && r.Assignment.ItemId == item.ItemId && r.Assignment.Quality == item.Quality) == true ||
            selected?.ObservedGroups.Any(g => g.ItemId == item.ItemId && g.Quality == item.Quality) == true;
        if (sells) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(new Vector4(.12f, .18f, .24f, .65f)));

        var cell = ImGui.GetCursorPos();
        var style = ImGui.GetStyle();
        var rowTop = ImGui.GetCursorScreenPos().Y - style.CellPadding.Y;
        var open = destinations.DrawLead(key, flow.Exception);
        var leadHovered = ImGui.IsItemHovered();
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.expand.{key}", $"{(open ? "Collapse" : "Expand")} the homes of {label}",
            true, () => destinations.Toggle(key), open ? "Expanded" : "Collapsed");
        ImGui.SetCursorPos(cell);
        // The selection target goes after the expander, which keeps its clicks.
        DalamudTableSelectionRenderer.DrawRow(selection, keys, index, "##select", new Vector2(0, ImGui.GetFrameHeight()));
        var targetHovered = ImGui.IsItemHovered();
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) OpenItem?.Invoke(item.ItemId);
        Registry?.RegisterLastSelectable($"quartermaster.listings.reserves.select.{key}", $"Select {label}", true,
            selection.IsSelected(key), () => selection.SetSelected(key, !selection.IsSelected(key)));
        if (!leadHovered)
            destinations.ToggleOnDoubleClick(key, rowTop, ImGui.GetFrameHeight() + (style.CellPadding.Y * 2f), menuLeft, targetHovered);
        ImGui.SetCursorPos(new Vector2(cell.X + DalamudDestinationList.LeadWidth(), cell.Y));
        ImGui.AlignTextToFramePadding();
        var shown = DalamudUiLayout.ElideText(label, ImGui.GetContentRegionAvail().X);
        ImGui.TextUnformatted(shown);
        if (targetHovered && (shown != label || PriceSpan(draft, item) is not null))
        {
            var span = PriceSpan(draft, item);
            ImGui.SetTooltip(shown != label && span is not null ? $"{label}\n{span}" : span ?? label);
        }

        if (showListed) { ImGui.TableNextColumn(); DrawListed(item, listedBar); }
        ImGui.TableNextColumn();
        var reserve = draft.Reserves.FirstOrDefault(r => r.ItemId == item.ItemId && r.Quality == item.Quality);
        DrawReserve(item, Flow(item), reserve, session, layout);
        ImGui.TableNextColumn();
        DrawArrives(runtime, flow);
        ImGui.TableNextColumn();
        DrawCraft(item, noProject.Contains((item.ItemId, item.Quality)));
        var homes = Homes(runtime, item);
        if (showHomes) { ImGui.TableNextColumn(); DrawHomesCell(runtime, item, homes); }
        ImGui.TableNextColumn();
        DrawItemMenu(runtime, session, item, reserve, key, label, open);

        if (open)
        {
            context.Item = item;
            destinations.DrawNested(key, HomeRows(runtime, item, homes, flow), HomeColumns(),
                () => DrawHomesFooter(context, item, homes, flow));
            context.Item = null;
        }
        ImGui.PopID();
    }

    /// <summary>
    /// Units the run lands in the item's homes ("+N"), else what stays unplaced or held back, else what arrives to be
    /// listed; the tooltip itemizes all of them and the courier's refusals. Unknown ("—") when the item's supply plan
    /// could not be built.
    /// </summary>
    private void DrawArrives(QuartermasterRuntimeSnapshot runtime, ReserveArrivals.Item flow)
    {
        if (!run.IsComplete || flow.Unknown)
        {
            RightAligned("—", null);
            if (flow.Unknown && ImGui.IsItemHovered()) ImGui.SetTooltip("No courier plan for this run's supply; arrivals unknown");
            return;
        }
        var lines = new List<string>();
        if (flow.HomeBound > 0) lines.Add($"{flow.HomeBound:N0} into homes");
        lines.AddRange(flow.ToList.Select(entry => $"{entry.Units:N0} to list on {entry.Character.CharacterName} as they arrive"));
        lines.AddRange(flow.ToBags.Select(entry => $"{entry.Units:N0} into {entry.Character.CharacterName}'s bags"));
        if (flow.Unplaced > 0) lines.Add($"{flow.Unplaced:N0} unplaced, staying with the source");
        if (flow.Blocked > 0) lines.Add($"{flow.Blocked:N0} held back");
        lines.AddRange(RefusalLines(runtime, flow));
        if (flow.HomeBound > 0) RightAligned($"+{flow.HomeBound:N0}", IncomingColor);
        else if (flow.Unplaced + flow.Blocked > 0) RightAligned((flow.Unplaced + flow.Blocked).ToString("N0"), QuartermasterPalette.Amber);
        // Units listed as they arrive never rest anywhere: shown in the "to list" colour, never as stock or unplaced.
        else if (flow.ToList.Sum(entry => entry.Units) is var listing and > 0) RightAligned($"+{listing:N0}", QuartermasterPalette.Run);
        else return;
        if (lines.Count > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join("\n", lines));
    }

    private IEnumerable<string> RefusalLines(QuartermasterRuntimeSnapshot runtime, ReserveArrivals.Item flow) =>
        Courier is { } courier ? flow.Refusals.Select(refusal => courier.RefusalDetail(runtime, refusal)).Distinct() : [];

    /// <summary>The first home with its rank badge, then "+N" for the rest.</summary>
    private void DrawHomesCell(QuartermasterRuntimeSnapshot runtime, MarketRunItem item, IReadOnlyList<PlacementHome> homes)
    {
        ImGui.AlignTextToFramePadding();
        if (homes.Count == 0)
        {
            ImGui.TextDisabled("—");
            return;
        }
        var first = homes[0];
        DalamudDestinationList.DrawRank(1, destinations.Style);
        ImGui.SameLine(0, 5);
        var more = homes.Count > 1 ? $"+{homes.Count - 1:N0}" : string.Empty;
        var text = HomeLabel(runtime, first.Character, first.RetainerId, RetainerName(runtime, first.Character, first.RetainerId, item));
        var room = ImGui.GetContentRegionAvail().X - (more.Length == 0 ? 0 : ImGui.CalcTextSize(more).X + 6);
        var shown = DalamudUiLayout.ElideText(text, Math.Max(0, room));
        ImGui.TextUnformatted(shown);
        if (more.Length > 0) { ImGui.SameLine(0, 6); ImGui.TextDisabled(more); }
        if (ImGui.IsItemHovered() || shown != text && ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()))
            ImGui.SetTooltip(string.Join("\n", homes.Select((home, rank) =>
                $"{rank + 1}. {HomeLabel(runtime, home.Character, home.RetainerId, RetainerName(runtime, home.Character, home.RetainerId, item))}" +
                (home.MaxUnits is { } cap ? $" · cap {cap:N0}" : string.Empty))));
    }

    /// <summary>"…": reserve on/off, remove the reserve rule, open the item on the market board.</summary>
    private void DrawItemMenu(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, MarketRunItem item,
        ListingReserveRule? reserve, string key, string label, bool open)
    {
        if (ImGui.SmallButton("…##menu") || menuOpenRequest == key)
        {
            menuOpenRequest = null;
            ImGui.OpenPopup(MenuPopup);
        }
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.menu.{key}", $"Open the menu of {label}", true,
            () => menuOpenRequest = key, reserve is null ? "no reserve" : reserve.Enabled ? "reserve on" : "reserve off");
        if (!DalamudOwnedPopup.BeginOpaquePopup(MenuPopup)) return;
        if (ImGui.MenuItem(open ? "Collapse" : "Expand")) destinations.Toggle(key);
        if (reserve is not null)
        {
            var enabled = reserve.Enabled;
            if (ImGui.MenuItem("Reserve enabled", string.Empty, enabled)) session.SetReserveEnabled(reserve.Id, !enabled);
            if (ImGui.MenuItem("Remove reserve rule")) session.RemoveReserve(reserve.Id);
        }
        if (Homes(runtime, item).Count > 0 && ImGui.MenuItem("Clear homes")) Place(runtime, session, item, PlacementOperation.ClearDestinations);
        if (OpenItem is { } openItem && ImGui.MenuItem("Open in market board")) openItem(item.ItemId);
        ImGui.EndPopup();
    }

    // ---- Homes under an item ---------------------------------------------------------------------

    /// <summary>One row under an item: a ranked home, the unplaced remainder, or a container the courier picks up from.</summary>
    private sealed record HomeCell(OwnerScope? Character, ulong? Retainer, int? Holds, int? Cap, int Units);

    private List<DalamudDestinationRow<HomeCell>> HomeRows(QuartermasterRuntimeSnapshot runtime, MarketRunItem item,
        IReadOnlyList<PlacementHome> homes, ReserveArrivals.Item flow)
    {
        var rows = new List<DalamudDestinationRow<HomeCell>>();
        for (var index = 0; index < homes.Count; index++)
        {
            var home = homes[index];
            if (Filtered(home.Character)) continue;
            var container = Containers(runtime, home.Character, item).FirstOrDefault(c => c.Retainer == home.RetainerId);
            rows.Add(new(DalamudDestinationRowKind.Destination, $"home:{home.Character.LocalContentId}:{home.RetainerId}",
                container?.Name ?? CourierSession.ContainerLabel(runtime, home.RetainerId),
                new HomeCell(home.Character, home.RetainerId, container?.Has, home.MaxUnits, flow.Arriving(home.RetainerId)))
            {
                Rank = index + 1,
                Qualifier = Qualifier(runtime, home.Character),
                Room = arrivals.Room(home.RetainerId) ?? (container is null ? null : new DalamudRoom(container.Capacity, container.Free)),
                Exceeded = flow.Needs.ContainsKey(home.RetainerId),
            });
        }
        if (flow.Unplaced > 0 && CharacterFilter is null)
            rows.Add(new(DalamudDestinationRowKind.Unplaced, "unplaced", "Unplaced", new HomeCell(null, null, null, null, flow.Unplaced))
            {
                Units = flow.Unplaced,
            });
        if (MultiCharacter)
            foreach (var (character, retainer, units) in flow.Departures)
            {
                if (Filtered(character)) continue;
                var container = Containers(runtime, character, item).FirstOrDefault(c => c.Retainer == retainer);
                rows.Add(new(DalamudDestinationRowKind.Source, $"source:{character.LocalContentId}:{retainer}",
                    container?.Name ?? CourierSession.ContainerLabel(runtime, retainer),
                    new HomeCell(character, retainer, container?.Has, null, -units))
                {
                    Qualifier = ShortName(character.CharacterName),
                    Room = retainer is { } id ? arrivals.Room(id) : null,
                });
            }
        return rows;
    }

    private IReadOnlyList<DalamudDestinationColumn<HomeCell>> HomeColumns() => homeColumns ??=
    [
        new("#", DalamudDestinationCell.Rank, 26),
        new("Home", DalamudDestinationCell.Label),
        new("Holds", DalamudDestinationCell.Custom, 54, row => RightAligned(row.Value.Holds is { } holds ? holds.ToString("N0") : "—", null)),
        new("Cap", DalamudDestinationCell.Custom, 70, DrawCapCell),
        new("Arrives", DalamudDestinationCell.Custom, 58, row =>
        {
            if (row.Value.Units > 0) RightAligned($"+{row.Value.Units:N0}", row.Exceeded ? QuartermasterPalette.Amber : IncomingColor);
            else if (row.Value.Units < 0) RightAligned($"−{-row.Value.Units:N0}", null);
        }) { CarriesUnplaced = true },
        new("Room", DalamudDestinationCell.Room, DalamudDestinationList.RoomWidth() / ImGuiHelpers.GlobalScale),
        new("##remove", DalamudDestinationCell.Custom, 22, DrawRemoveCell),
    ];

    /// <summary>A home's cap: blank is no cap. Saved when the input is left, so typing does not rewrite the placement per key.</summary>
    private void DrawCapCell(DalamudDestinationRow<HomeCell> row)
    {
        if (row.Kind != DalamudDestinationRowKind.Destination || drawing is not { Item: { } item } context ||
            row.Value is not { Character: { } character, Retainer: { } retainer }) return;
        var cap = row.Value.Cap ?? 0;
        ImGui.SetNextItemWidth(-1);
        if (DalamudGroupedIntegerInput.InputGroupedInt("##cap", ref cap, 0, 0))
            capEdit = (row.Key, Math.Max(0, cap));
        if (ImGui.IsItemDeactivated() && capEdit is { } edit && edit.Key == row.Key)
        {
            capEdit = null;
            Place(context.Runtime, context.Session, item, PlacementOperation.SetCap, character, retainer, edit.Value > 0 ? edit.Value : null);
        }
        if (ImGui.IsItemHovered() && row.Value.Cap is null) ImGui.SetTooltip("No cap");
        var itemKey = ItemKey(item);
        var runtime = context.Runtime;
        var session = context.Session;
        Registry?.RegisterLastAction($"quartermaster.listings.reserves.home.cap.{itemKey}.{character.LocalContentId}.{retainer}",
            $"Set the most units {row.Label} keeps of {Label(item.ItemName, item.Quality)}; omit cap (or 0) for no cap",
            AgentBridgeUiControlKind.Input, true, false, row.Value.Cap?.ToString() ?? "none",
            new AgentBridgeActionArgumentSchema([new("cap", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 0)]),
            arguments =>
            {
                int? value = null;
                if (arguments is { ValueKind: System.Text.Json.JsonValueKind.Object } body && body.TryGetProperty("cap", out var element) &&
                    element.ValueKind != System.Text.Json.JsonValueKind.Null)
                {
                    if (!element.TryGetInt32(out var number) || number < 0)
                        return AgentBridgeUiActionResult.Fail("cap must be a whole number of at least 0.");
                    value = number > 0 ? number : null;
                }
                Place(runtime, session, item, PlacementOperation.SetCap, character, retainer, value);
                return AgentBridgeUiActionResult.Ok(value is { } set ? $"Cap {set:N0}." : "No cap.");
            });
    }

    private void DrawRemoveCell(DalamudDestinationRow<HomeCell> row)
    {
        if (row.Kind != DalamudDestinationRowKind.Destination || drawing is not { Item: { } item } context ||
            row.Value is not { Character: { } character, Retainer: { } retainer }) return;
        void Remove() => Place(context.Runtime, context.Session, item, PlacementOperation.Remove, character, retainer);
        var text = $"Remove {row.Label} from the homes of {Label(item.ItemName, item.Quality)}";
        if (DalamudRowRemoveButton.Draw("##remove", true)) Remove();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.home.remove.{ItemKey(item)}.{character.LocalContentId}.{retainer}",
            text, true, Remove);
    }

    /// <summary>
    /// Under the homes: the suggested fix when the item has units with nowhere to go, then a chip per retainer already
    /// holding the item (each adds it as the next fallback), then the picker for any other retainer.
    /// </summary>
    private void DrawHomesFooter(RowContext context, MarketRunItem item, IReadOnlyList<PlacementHome> homes, ReserveArrivals.Item flow)
    {
        var (runtime, session, _, _, _, _, listedBar, showListed, _, _) = context;
        var key = ItemKey(item);
        if (!showListed)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Listed");
            ImGui.SameLine();
            DrawListed(item, listedBar);
        }
        foreach (var reason in RefusalLines(runtime, flow))
            ImGui.TextColored(QuartermasterPalette.Amber, reason);
        var chips = new DalamudChipFlow(ImGui.GetCursorPosX());
        if (flow.SuggestsFallback && Fix(runtime, item, homes, flow) is { } fix)
        {
            var text = $"Add {HomeLabel(runtime, fix.Character, fix.Retainer, fix.Name)} as fallback";
            chips.Next(DalamudUiLayout.ButtonWidth(text));
            if (destinations.DrawSuggestedFix("fix", text))
                Place(runtime, session, item, PlacementOperation.AddFallback, fix.Character, fix.Retainer);
            Registry?.RegisterLastButton($"quartermaster.listings.reserves.fix.{key}", text, true,
                () => Place(runtime, session, item, PlacementOperation.AddFallback, fix.Character, fix.Retainer));
        }
        foreach (var character in planCharacters.Where(c => !Filtered(c)))
            foreach (var holder in Containers(runtime, character, item).Where(c => c is { Retainer: not null, Has: > 0 }))
            {
                var retainer = holder.Retainer!.Value;
                if (homes.Any(home => home.SameHome(character, retainer))) continue;
                var name = HomeLabel(runtime, character, retainer, holder.Name);
                var count = holder.Has!.Value.ToString("N0");
                chips.Next(DalamudDestinationList.ChipWidth(name, count));
                if (DalamudDestinationList.DrawChip($"holder:{character.LocalContentId}:{retainer}", name, count, QuartermasterPalette.Run))
                    Place(runtime, session, item, PlacementOperation.AddFallback, character, retainer);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Holds {count} · add as #{homes.Count + 1:N0}");
                Registry?.RegisterLastButton($"quartermaster.listings.reserves.chip.{key}.{character.LocalContentId}.{retainer}",
                    $"Add {name} as a home of {Label(item.ItemName, item.Quality)}", true,
                    () => Place(runtime, session, item, PlacementOperation.AddFallback, character, retainer), count);
            }
        const string other = "+ Other retainer…";
        chips.Next(DalamudDestinationList.ChipWidth(other, string.Empty));
        if (DalamudDestinationList.DrawChip("other", other, string.Empty, QuartermasterPalette.Run) || pickerOpenRequest == key)
        {
            pickerOpenRequest = null;
            OpenPicker(runtime);
        }
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.picker.{key}", $"Pick another retainer for {Label(item.ItemName, item.Quality)}",
            true, () => pickerOpenRequest = key);
        DrawPicker(runtime, session, item, homes);
    }

    private void OpenPicker(QuartermasterRuntimeSnapshot runtime)
    {
        pickerCharacter = CharacterFilter is { } filter ? planCharacters.FirstOrDefault(c => (c.LocalContentId ?? 0) == filter) ?? runtime.Owner : runtime.Owner;
        pickerRetainer = null;
        ImGui.OpenPopup(PickerPopup);
    }

    /// <summary>
    /// The one suggested fix: the plan character's retainer, not yet a home, with the most room for what has nowhere to go
    /// (a retainer already holding the item first); null when none has room.
    /// </summary>
    private (OwnerScope Character, ulong Retainer, string Name)? Fix(QuartermasterRuntimeSnapshot runtime, MarketRunItem item,
        IReadOnlyList<PlacementHome> homes, ReserveArrivals.Item flow)
    {
        var stack = drawing is { } context ? context.Session.MaxStack(runtime.Browser, item.ItemId) : 1;
        var needed = Math.Max(1, Math.Max(flow.Needs.Values.DefaultIfEmpty().Max(), (flow.Unplaced + stack - 1) / stack));
        return planCharacters
            .SelectMany(character => Containers(runtime, character, item)
                .Where(c => c.Retainer is { } retainer && !homes.Any(home => home.SameHome(character, retainer)) &&
                            (arrivals.Room(retainer)?.After ?? c.Free) is { } free && free >= needed)
                .Select(c => (Character: character, Retainer: c.Retainer!.Value, c.Name, Holds: c.Has ?? 0,
                    Free: arrivals.Room(c.Retainer!.Value)?.After ?? c.Free ?? 0)))
            .OrderByDescending(c => c.Holds > 0)
            .ThenByDescending(c => c.Free)
            .Select(c => ((OwnerScope Character, ulong Retainer, string Name)?)(c.Character, c.Retainer, c.Name))
            .FirstOrDefault();
    }

    /// <summary>Any retainer on a plan character, with its room, what it holds of the item and everything else in it.</summary>
    private void DrawPicker(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, MarketRunItem item, IReadOnlyList<PlacementHome> homes)
    {
        if (!DalamudOwnedPopup.BeginOpaquePopup(PickerPopup)) return;
        var key = ItemKey(item);
        var character = pickerCharacter ?? runtime.Owner;
        if (MultiCharacter)
        {
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            if (ImGui.BeginCombo("##picker-character", character.CharacterName))
            {
                foreach (var candidate in planCharacters)
                    if (ImGui.Selectable(candidate.CharacterName, ListingPlanCatalog.SameCharacter(candidate, character)))
                    {
                        pickerCharacter = candidate;
                        pickerRetainer = null;
                    }
                ImGui.EndCombo();
            }
        }
        var containers = Containers(runtime, character, item).Where(c => c.Retainer is not null).ToArray();
        var scale = ImGuiHelpers.GlobalScale;
        if (ImGui.BeginTable("##picker-retainers", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit,
                new Vector2(Math.Max(360 * scale, DalamudDestinationList.RoomWidth() + (260 * scale)), 0)))
        {
            ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Room", ImGuiTableColumnFlags.WidthFixed, DalamudDestinationList.RoomWidth());
            ImGui.TableSetupColumn("Holds", ImGuiTableColumnFlags.WidthFixed, 54 * scale);
            ImGui.TableHeadersRow();
            foreach (var container in containers)
            {
                var retainer = container.Retainer!.Value;
                var isHome = homes.Any(home => home.SameHome(character, retainer));
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.BeginDisabled(isHome);
                if (ImGui.Selectable($"{container.Name}{(isHome ? " · home" : string.Empty)}##picker-{retainer}", pickerRetainer == retainer,
                        ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.DontClosePopups))
                    pickerRetainer = retainer;
                ImGui.EndDisabled();
                Registry?.RegisterLastSelectable($"quartermaster.listings.reserves.picker.{key}.{character.LocalContentId}.{retainer}",
                    container.Name, !isHome, pickerRetainer == retainer, () => pickerRetainer = retainer);
                ImGui.TableNextColumn();
                DalamudDestinationList.DrawRoom(arrivals.Room(retainer) ?? new DalamudRoom(container.Capacity, container.Free), destinations.Style);
                ImGui.TableNextColumn();
                RightAligned(container.Has is { } has ? has.ToString("N0") : "—", null);
            }
            ImGui.EndTable();
        }
        if (containers.FirstOrDefault(c => c.Retainer == pickerRetainer) is { } chosen && chosen.Contents.Count > 0)
        {
            ImGui.TextDisabled($"{chosen.Name} holds");
            foreach (var (name, quantity) in chosen.Contents.Take(8))
                ImGui.TextUnformatted($"{name} ×{quantity:N0}");
            if (chosen.Contents.Count > 8) ImGui.TextDisabled($"+{chosen.Contents.Count - 8:N0} more");
        }
        var add = $"Add as #{homes.Count + 1:N0}";
        ImGui.BeginDisabled(pickerRetainer is null);
        void Add()
        {
            if (pickerRetainer is not { } retainer) return;
            Place(runtime, session, item, PlacementOperation.AddFallback, character, retainer);
            pickerRetainer = null;
        }
        if (UiLayout.PrimaryButton($"{add}##picker-add"))
        {
            Add();
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.picker.add.{key}", add, pickerRetainer is not null, Add);
        ImGui.SameLine();
        if (ImGui.Button("Cancel##picker-cancel")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    // ---- Bulk ------------------------------------------------------------------------------------

    /// <summary>With items selected: pick a home, then make it first or add it as a fallback, or work the homes in bulk.</summary>
    private void DrawBulkBar(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, IReadOnlyList<MarketRunItem> visible)
    {
        if (selection.Count == 0) return;
        var chosen = visible.Where(item => selection.IsSelected(ItemKey(item))).ToArray();
        void Each(PlacementOperation operation, OwnerScope? character = null, ulong retainer = 0, int? cap = null)
        {
            foreach (var item in chosen)
                Place(runtime, session, item, operation, character, retainer, cap);
        }
        bulkBar.Draw(chosen.Length, QuartermasterPalette.Info, _ =>
        {
            var preview = bulkHome is { } home
                ? HomeLabel(runtime, home.Character, home.Retainer, CourierSession.ContainerLabel(runtime, home.Retainer))
                : "Home…";
            ImGui.SameLine();
            ImGui.SetNextItemWidth(180 * ImGuiHelpers.GlobalScale);
            if (ImGui.BeginCombo("##bulk-home", preview))
            {
                foreach (var character in planCharacters)
                    foreach (var retainer in CourierSession.Retainers(runtime, character))
                    {
                        var label = HomeLabel(runtime, character, retainer.RetainerId, retainer.RetainerName);
                        var picked = bulkHome is { } current && current.Retainer == retainer.RetainerId;
                        if (ImGui.Selectable($"{label}##bulk-home-{retainer.RetainerId}", picked))
                            bulkHome = (character, retainer.RetainerId);
                    }
                ImGui.EndCombo();
            }
            var hasHome = bulkHome is not null;
            Bulk("Make first", "make-first", hasHome, () => Each(PlacementOperation.MakeFirst, bulkHome!.Value.Character, bulkHome.Value.Retainer));
            Bulk("Add as fallback", "add-fallback", hasHome, () => Each(PlacementOperation.AddFallback, bulkHome!.Value.Character, bulkHome.Value.Retainer));
            Bulk("Use current holders", "use-holders", true, () => Each(PlacementOperation.UseCurrentHolders));
            DalamudUiLayout.SameLineIfFits(DalamudUiLayout.ButtonWidth("00,000") + DalamudUiLayout.ButtonWidth("Set cap"));
            ImGui.SetNextItemWidth(DalamudUiLayout.ButtonWidth("00,000"));
            DalamudGroupedIntegerInput.InputGroupedInt("##bulk-cap", ref bulkCap, 0, 0);
            bulkCap = Math.Max(0, bulkCap);
            ImGui.SameLine();
            if (ImGui.Button("Set cap##bulk-cap-set") && hasHome) Each(PlacementOperation.SetCap, bulkHome!.Value.Character, bulkHome.Value.Retainer, bulkCap > 0 ? bulkCap : null);
            if (!hasHome && ImGui.IsItemHovered()) ImGui.SetTooltip("Pick a home first");
            Registry?.RegisterLastButton("quartermaster.listings.reserves.bulk.cap", "Set the picked home's cap on the selected items", hasHome,
                () => Each(PlacementOperation.SetCap, bulkHome!.Value.Character, bulkHome.Value.Retainer, bulkCap > 0 ? bulkCap : null),
                bulkCap > 0 ? bulkCap.ToString() : "none");
            Bulk("Clear homes", "clear-homes", true, () => Each(PlacementOperation.ClearDestinations));
            Bulk("Clear", "clear-selection", true, selection.Clear);
        });

        void Bulk(string label, string id, bool enabled, Action action)
        {
            DalamudUiLayout.SameLineIfFits(label);
            ImGui.BeginDisabled(!enabled);
            if (ImGui.Button($"{label}##bulk-{id}")) action();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton($"quartermaster.listings.reserves.bulk.{id}", $"{label} for the selected items", enabled, action,
                $"selected={chosen.Length:N0}");
        }
    }

    private static void RightAligned(string text, Vector4? color)
    {
        ImGui.AlignTextToFramePadding();
        var offset = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        if (offset > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);
        if (color is { } tint) ImGui.TextColored(tint, text);
        else ImGui.TextUnformatted(text);
    }
}
