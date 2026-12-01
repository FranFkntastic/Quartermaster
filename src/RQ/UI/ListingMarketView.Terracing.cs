using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Tables;
using RQ.Domain;
using RQ.Interop;
using RQ.Planning;

namespace RQ.UI;

// The docked Terracing panel's item table: every listed or planned item of the plan, across its characters, with its
// Floor, Profile, staircase, board verdict and pending change; its selection bar; and the Board card of the focused row.
internal sealed partial class ListingMarketView
{
    /// <summary>An item at one quality: a Terracing table row's identity, stable across sorts and rebuilds.</summary>
    internal readonly record struct ItemKey(uint ItemId, ItemQualityPolicy Quality)
    {
        public MarketPair Pair => new(ItemId, Quality == ItemQualityPolicy.HqOnly);
        public string Tag => Quality == ItemQualityPolicy.HqOnly ? "hq" : "nq";
        public string Label => Quality == ItemQualityPolicy.HqOnly ? "HQ" : "NQ";
    }

    /// <summary>
    /// One Terracing table row. <see cref="Current"/> is the item's planned Floor, <see cref="Pending"/> a Floor typed but
    /// not yet Set (0 = none); <see cref="Steps"/> the combined staircase of every character at <see cref="Floor"/>, and
    /// <see cref="Change"/> how many planned slot prices Set would rewrite. <see cref="Profile"/> indexes
    /// <see cref="ProfileOptions"/>.
    /// </summary>
    private sealed record TerraceRow(ItemKey Key, string Name, int Planned, int Listed, int Current, int Pending, int Profile,
        PriceTerrace[] Steps, int Change, Figure? Board)
    {
        public int Floor => Pending > 0 ? Pending : Current;
        public int Slots => Planned > 0 ? Planned : Listed;
    }

    private sealed record TerraceRows(ListingPlanDraft Draft, int Version, int Rebuilds, int Pending, TerraceRow[] Rows);

    private static readonly string[] ProfileOptions = ["Default", "Custom", "Flat"];
    private const int ProfileCustom = 1, ProfileFlat = 2;
    /// <summary>Rows the item table shows before it scrolls.</summary>
    private const int TableMaxRows = 10;

    // The focused row (the Board card's subject) and, when focused from a Market cell, that cell's character.
    private ItemKey? focused;
    private ulong? focusedWho;
    private bool scrollToFocused;
    // The row that owns the focused-item bridge aliases this frame: fixed before the rows draw, because a click moves the
    // focus mid-frame and two rows would otherwise both claim the alias.
    private ItemKey? aliasOwner;
    // The bulk Floor field's text while it is being edited.
    private string? bulkFloor;
    private readonly TableSelectionModel<ItemKey> itemSelection = new();
    private readonly DalamudSelectionBar terracingBar = new("RQTerracingSelectionBar");
    // Floors typed into the table but not yet Set, per plan.
    private readonly Dictionary<ItemKey, int> pendingFloors = [];
    private int pendingVersion;
    private Guid? pendingPlan;
    private ItemKey? floorEditing;
    private string floorText = string.Empty;
    private TerraceRows? terraceRows;
    private DalamudTableProjection<TerraceRow>? terraceTable;
    private float terraceTableFont;

    /// <summary>Focuses an item's row (the Board card follows it), optionally selecting only it and scrolling it into view.</summary>
    private void FocusRow(ItemKey key, bool select, bool scroll)
    {
        focused = key;
        if (select) itemSelection.SelectOnly(key);
        scrollToFocused |= scroll;
    }

    /// <summary>The table's rows, rebuilt only when the draft, the listings/market cells or a pending Floor change.</summary>
    private TerraceRow[] Rows()
    {
        if (session.Draft is not { } draft) return [];
        if (terraceRows is { } known && ReferenceEquals(known.Draft, draft) && known.Version == session.Version &&
            known.Rebuilds == rebuilds && known.Pending == pendingVersion) return known.Rows;
        if (pendingPlan != draft.PlanId)
        {
            pendingPlan = draft.PlanId;
            pendingFloors.Clear();
            floorEditing = null;
            // A selection made in one plan never arms Set or Profile in another.
            itemSelection.Clear();
        }
        var planned = draft.Assignments.Where(a => a.Enabled && a.ListingCount > 0)
            .GroupBy(a => new ItemKey(a.ItemId, a.Quality))
            .ToDictionary(g => g.Key, g => (Name: g.First().ItemName, Slots: g.Sum(a => a.ListingCount)));
        var rows = new List<TerraceRow>(planned.Count + listedItems.Count);
        foreach (var key in planned.Keys.Union(listedItems.Keys))
        {
            var plan = planned.GetValueOrDefault(key);
            var listed = listedItems.GetValueOrDefault(key);
            var current = ListingPlanCatalog.ItemFloor(draft.Assignments, key.ItemId, key.Quality);
            var pending = pendingFloors.GetValueOrDefault(key);
            // A pending Floor the plan now holds (Set elsewhere, or by an agent) is no longer pending.
            if (pending == current && pendingFloors.Remove(key)) pending = 0;
            var over = session.ItemTerrace(key.ItemId, key.Quality);
            var profile = over?.Spec is not null ? ProfileCustom : over?.ForceFlat == true ? ProfileFlat : 0;
            var floor = pending > 0 ? pending : current;
            var (steps, change) = plan.Slots > 0 && floor > 0 ? Staircase(draft, key, floor) : (Array.Empty<PriceTerrace>(), 0);
            rows.Add(new TerraceRow(key, plan.Name ?? listed.Name ?? string.Empty, plan.Slots, listed.Slots, current, pending, profile,
                steps, change, worst.GetValueOrDefault(key.Pair)));
        }
        var array = rows.ToArray();
        itemSelection.Retain(array.Select(r => r.Key));
        terraceRows = new TerraceRows(draft, session.Version, rebuilds, pendingVersion, array);
        return array;
    }

    /// <summary>
    /// The item's combined staircase at <paramref name="floor"/> across every character, and how many of its planned slot
    /// prices Set would rewrite: per retainer, its planned prices ascending against its targets, as Set pairs them.
    /// </summary>
    private (PriceTerrace[] Steps, int Change) Staircase(ListingPlanDraft draft, ItemKey key, int floor)
    {
        var surfaces = session.TerraceSurfaces(key.ItemId, key.Quality);
        var prices = PriceTerracePlanner.Materialize(floor, session.EffectiveTerrace(key.ItemId, key.Quality),
            surfaces.Select(s => s.Surface).ToArray());
        var change = 0;
        for (var c = 0; c < surfaces.Count; c++)
            for (var r = 0; r < surfaces[c].Surface.Retainers.Count; r++)
            {
                var target = prices[c][r];
                if (target.Length == 0) continue;
                var retainerId = surfaces[c].Surface.Retainers[r].RetainerId;
                var planned = draft.Assignments
                    .Where(a => a.RetainerId == retainerId && a.ItemId == key.ItemId && a.Quality == key.Quality && a.Enabled)
                    .SelectMany(a => Enumerable.Repeat(a.UnitPrice, Math.Max(0, a.ListingCount))).Order().ToArray();
                for (var i = 0; i < planned.Length; i++)
                    if (planned[i] != target[Math.Min(i, target.Length - 1)]) change++;
            }
        var steps = prices.SelectMany(c => c).SelectMany(r => r).GroupBy(p => p).OrderBy(g => g.Key)
            .Select(g => new PriceTerrace(g.Key, g.Count())).ToArray();
        return (steps, change);
    }

    /// <summary>Stages a typed Floor for a row until Set; empty or the planned Floor clears it.</summary>
    private void StageFloor(TerraceRow row, int value)
    {
        if (value <= 0 || value == row.Current)
        {
            if (pendingFloors.Remove(row.Key)) pendingVersion++;
            return;
        }
        if (pendingFloors.GetValueOrDefault(row.Key) == value) return;
        pendingFloors[row.Key] = value;
        pendingVersion++;
    }

    /// <summary>Sets each row that would change at its Floor (typed or planned); returns the slot prices rewritten.</summary>
    private int SetRows(IEnumerable<TerraceRow> rows)
    {
        var changed = 0;
        foreach (var row in rows.Where(r => r.Change > 0 && r.Floor > 0).ToArray())
        {
            changed += session.SetItemFloorWithTerrace(row.Key.ItemId, row.Key.Quality, row.Floor);
            if (pendingFloors.Remove(row.Key)) pendingVersion++;
        }
        return changed;
    }

    private TerraceRow[] SelectedRows() => Rows().Where(r => itemSelection.IsSelected(r.Key)).ToArray();

    /// <summary>Sets an item's terracing choice: Default inherits the plan default, Custom starts from it, Flat forces one price.</summary>
    private void ChooseProfile(ItemKey key, int profile)
    {
        switch (profile)
        {
            case ProfileCustom:
                if (session.ItemTerrace(key.ItemId, key.Quality)?.Spec is null)
                    session.SetItemTerraceOverride(key.ItemId, key.Quality, session.Draft?.DefaultTerrace?.Copy() ?? new PriceTerraceSpec());
                break;
            case ProfileFlat:
                session.SetItemTerraceOverride(key.ItemId, key.Quality, null, forceFlat: true);
                break;
            default:
                session.SetItemTerraceOverride(key.ItemId, key.Quality, null);
                break;
        }
    }

    private static AgentBridgeActionArgumentSchema ProfileSchema =>
        new([new("profile", AgentBridgeActionArgumentKind.Enum, AllowedValues: ProfileOptions)]);

    /// <summary>The profile an agent named, accepting the old "Plan default" label for Default.</summary>
    private static int? ProfileArgument(JsonElement? arguments)
    {
        var name = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("profile", out var p) ? p.GetString() : null;
        if (string.Equals(name, "Plan default", StringComparison.OrdinalIgnoreCase)) return 0;
        var at = Array.FindIndex(ProfileOptions, o => string.Equals(o, name, StringComparison.OrdinalIgnoreCase));
        return at >= 0 ? at : null;
    }

    private static string ProfileValue(int selected) =>
        string.Join(" | ", ProfileOptions.Select((o, i) => i == selected ? $"[{o}]" : o));

    private static float SlotsWidth => 44 * ImGuiHelpers.GlobalScale;
    private static float FloorWidth => 94 * ImGuiHelpers.GlobalScale;
    private static float ProfileWidth => TerraceEditor.SegmentWidth(ProfileOptions) + (2 * ImGuiHelpers.GlobalScale);
    private static float StairWidth => 200 * ImGuiHelpers.GlobalScale;
    private static float BoardWidth => 130 * ImGuiHelpers.GlobalScale;
    private static float ChangeWidth => ImGui.CalcTextSize("999 to reprice").X + (4 * ImGuiHelpers.GlobalScale);
    private static float ItemMinWidth => 150 * ImGuiHelpers.GlobalScale;

    /// <summary>The narrowest item zone whose columns all fit: the Item column at its least, the fixed ones, padding and scrollbar.</summary>
    internal float ItemZoneMinWidth()
    {
        var style = ImGui.GetStyle();
        return ItemMinWidth + SlotsWidth + FloorWidth + ProfileWidth + StairWidth + BoardWidth + ChangeWidth +
            (7 * 2 * style.CellPadding.X) + (2 * TerraceEditor.CardPadding.X) + style.ScrollbarSize;
    }

    /// <summary>The item zone's height with its table showing up to <see cref="TableMaxRows"/> rows.</summary>
    internal float ItemZoneNaturalHeight()
    {
        var style = ImGui.GetStyle();
        var rows = Math.Clamp(Rows().Length, 1, TableMaxRows);
        var row = ImGui.GetFrameHeight() + (2 * style.CellPadding.Y);
        var header = ImGui.GetTextLineHeight() + (2 * style.CellPadding.Y);
        // The selection bar's own padding (5 px a side) is unscaled.
        var bar = (ImGui.GetFrameHeightWithSpacing() * terracingBar.LineCount) + 10;
        return (2 * TerraceEditor.CardPadding.Y) + bar + style.ItemSpacing.Y + header + (rows * row) + (4 * ImGuiHelpers.GlobalScale);
    }

    /// <summary>
    /// The item zone, <paramref name="width"/> × <paramref name="height"/>, styled as a card: the selection bar, then the
    /// item table filling the rest.
    /// </summary>
    internal void DrawItemZone(float width, float height)
    {
        var style = ImGui.GetStyle();
        var frame = style.Colors[(int)ImGuiCol.FrameBg];
        ImGui.PushStyleColor(ImGuiCol.ChildBg, frame with { W = frame.W * .5f });
        ImGui.PushStyleColor(ImGuiCol.Border, style.Colors[(int)ImGuiCol.Border]);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, style.FrameRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, TerraceEditor.CardPadding);
        var open = ImGui.BeginChild("RQTerracingItems", new Vector2(width, height), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
        if (open)
        {
            DrawTerracingSelectionBar();
            DrawItemTable(Math.Max(ImGui.GetFrameHeight() * 3, ImGui.GetContentRegionAvail().Y));
        }
        ImGui.EndChild();
    }

    /// <summary>The selection bar in the Stock tab's convention: Select visible, Select changed, Floor, Set, the Profile, Clear.</summary>
    private void DrawTerracingSelectionBar()
    {
        var rows = Rows();
        terracingBar.Draw(itemSelection.Count, QuartermasterPalette.Info, hasSelection =>
        {
            void SelectVisible()
            {
                foreach (var row in Rows()) itemSelection.SetSelected(row.Key, true);
            }
            DalamudUiLayout.SameLineIfFits("Select visible");
            ImGui.BeginDisabled(rows.Length == 0);
            if (ImGui.Button("Select visible")) SelectVisible();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton("quartermaster.listings.market.terracing.select-visible", "Select every item in the Terracing table",
                rows.Length > 0, SelectVisible, $"visible={rows.Length:N0}; selected={itemSelection.Count:N0}");

            var changed = rows.Count(r => r.Change > 0);
            void SelectChanged()
            {
                itemSelection.Clear();
                foreach (var row in Rows().Where(r => r.Change > 0)) itemSelection.SetSelected(row.Key, true);
            }
            DalamudUiLayout.SameLineIfFits("Select changed");
            ImGui.BeginDisabled(changed == 0);
            if (ImGui.Button("Select changed")) SelectChanged();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton("quartermaster.listings.market.terracing.select-changed", "Select every item Set would reprice",
                changed > 0, SelectChanged, $"changed={changed:N0}");

            var selected = rows.Where(r => itemSelection.IsSelected(r.Key)).ToArray();
            var floored = selected.Where(r => r.Planned > 0).ToArray();
            void StageFloors(int value)
            {
                foreach (var row in SelectedRows().Where(r => r.Planned > 0)) StageFloor(row, value);
            }
            var floors = floored.Select(r => r.Floor).Distinct().ToArray();
            var common = (Text: floors.Length == 1 ? ListingPlanInput.Display(floors[0], true) : string.Empty, Mixed: floors.Length > 1);
            var floorWidth = 84 * ImGuiHelpers.GlobalScale;
            DalamudUiLayout.SameLineIfFits(ImGui.CalcTextSize("Floor").X + ImGui.GetStyle().ItemSpacing.X + floorWidth);
            ImGui.BeginDisabled(floored.Length == 0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Floor");
            ImGui.SameLine();
            if (ListingWorkspace.BulkField("##terracing-bulk-floor", ref bulkFloor, common, floorWidth) is { } typed &&
                ListingPlanInput.Commit(typed, ListingPlanInput.MaxUnitPrice) is > 0 and var floorValue)
                StageFloors(floorValue);
            ImGui.EndDisabled();
            Registry?.RegisterLastAction("quartermaster.listings.market.terracing.floor",
                "Floor price for every selected item (gil); Set writes them into the plan", AgentBridgeUiControlKind.Input,
                floored.Length > 0, false, common.Mixed ? "Mixed" : common.Text,
                new AgentBridgeActionArgumentSchema([new("price", AgentBridgeActionArgumentKind.Integer, Required: true, Minimum: 1,
                    Maximum: ListingPlanInput.MaxUnitPrice)]),
                arguments =>
                {
                    if (arguments is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("price", out var p) || !p.TryGetInt32(out var v) || v < 1)
                        return AgentBridgeUiActionResult.Fail("price is a whole number of gil, at least 1.");
                    var targets = SelectedRows().Count(r => r.Planned > 0);
                    if (targets == 0) return AgentBridgeUiActionResult.Fail("No selected item has planned slots.");
                    StageFloors(Math.Min(v, ListingPlanInput.MaxUnitPrice));
                    return AgentBridgeUiActionResult.Ok($"Floor {Math.Min(v, ListingPlanInput.MaxUnitPrice):N0} staged for {targets:N0} items; Set writes it into the plan.");
                });

            // A bulk Floor committed this frame (by clicking Set itself) restages the rows; Set reads them afresh.
            selected = SelectedRows();
            var settable = selected.Count(r => r.Change > 0);
            DalamudUiLayout.SameLineIfFits("Set");
            ImGui.BeginDisabled(settable == 0);
            if (UiLayout.PrimaryButton("Set##terracing-set")) SetRows(SelectedRows());
            ImGui.EndDisabled();
            if (settable == 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(hasSelection ? "The selected items already match their staircase" : "No items selected");
            Registry?.RegisterLastAction("quartermaster.listings.market.set",
                "Set the selected items' Floors and write their terraced prices into the plan", AgentBridgeUiControlKind.Button,
                settable > 0, false, $"{settable:N0} of {selected.Length:N0} selected would change", null,
                _ =>
                {
                    var now = SelectedRows();
                    if (!now.Any(r => r.Change > 0))
                        return AgentBridgeUiActionResult.Fail(now.Length == 0 ? "No items selected." : "The selected items already match their staircase.");
                    return AgentBridgeUiActionResult.Ok($"{SetRows(now)} slot prices changed.");
                });

            var shared = selected.Length > 0 && selected.All(r => r.Profile == selected[0].Profile) ? selected[0].Profile : -1;
            void Apply(int profile)
            {
                foreach (var row in SelectedRows()) ChooseProfile(row.Key, profile);
            }
            DalamudUiLayout.SameLineIfFits(TerraceEditor.SegmentWidth(ProfileOptions));
            // The joined small buttons sit on the frame-high line's text row, as the buttons beside them do.
            var y = ImGui.GetCursorPosY();
            ImGui.Dummy(new Vector2(0, ImGui.GetFrameHeight()));
            ImGui.SameLine(0, 0);
            ImGui.SetCursorPosY(y + ImGui.GetStyle().FramePadding.Y);
            ImGui.BeginDisabled(!hasSelection);
            if (TerraceEditor.Segment("terracing-selection-profile", ProfileOptions, shared) is { } chosen) Apply(chosen);
            ImGui.EndDisabled();
            Registry?.RegisterLastAction("quartermaster.listings.market.terracing.profile", "How the selected items terrace",
                AgentBridgeUiControlKind.Select, hasSelection, false, ProfileValue(shared), ProfileSchema,
                arguments =>
                {
                    if (ProfileArgument(arguments) is not { } profile)
                        return AgentBridgeUiActionResult.Fail($"Profile is one of {string.Join(", ", ProfileOptions)}.");
                    if (itemSelection.Count == 0) return AgentBridgeUiActionResult.Fail("No items selected.");
                    Apply(profile);
                    return AgentBridgeUiActionResult.Ok($"{ProfileOptions[profile]} chosen for {itemSelection.Count:N0} items; Set writes it into the plan.");
                });

            DalamudUiLayout.SameLineIfFits("Clear");
            ImGui.BeginDisabled(!hasSelection);
            if (ImGui.Button("Clear")) itemSelection.Clear();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton("quartermaster.listings.market.terracing.clear-selection", "Clear the item selection",
                hasSelection, itemSelection.Clear, $"{itemSelection.Count:N0} selected");
        });
    }

    private DalamudTableProjection<TerraceRow> TerraceTable()
    {
        // The fixed widths follow the font (and so the global scale); the table keeps no saved widths to go stale.
        var font = ImGui.GetFontSize();
        if (terraceTable is not null && terraceTableFont == font) return terraceTable;
        terraceTableFont = font;
        const ImGuiTableColumnFlags fixedColumn = ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort;
        return terraceTable = new DalamudTableProjection<TerraceRow>(
        [
            new("Item", 1f, r => r.Name, r => (r.Name, (int)r.Key.Quality),
                ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.NoHide,
                Draw: DrawItemCell, Id: "item"),
            new("Slots", SlotsWidth, r => r.Slots.ToString("N0"), Flags: fixedColumn, Draw: DrawSlotsCell, Id: "slots",
                SelectionTargetFraction: 1),
            new("Floor", FloorWidth, r => r.Floor.ToString("N0"), Flags: fixedColumn, Draw: DrawFloorCell, Id: "floor"),
            new("Profile", ProfileWidth, r => ProfileOptions[r.Profile], Flags: fixedColumn, Draw: DrawProfileCell, Id: "profile"),
            new("Staircase", StairWidth, StairText, Flags: fixedColumn, Draw: DrawStairCell, Id: "staircase", SelectionTargetFraction: 1),
            new("Board", BoardWidth, r => r.Board?.Text ?? "", Flags: fixedColumn, Draw: DrawBoardCell, Id: "board", SelectionTargetFraction: 1),
            new("Change", ChangeWidth, r => r.Change > 0 ? $"{r.Change} to reprice" : "", Flags: fixedColumn, Draw: DrawChangeCell,
                Id: "change", SelectionTargetFraction: 1),
        ], DalamudTableSelection<TerraceRow>.Multi(itemSelection, r => r.Key));
    }

    /// <summary>The item table: sortable by Item, rows virtualised, the focused row scrolled into view once when asked.</summary>
    private void DrawItemTable(float height)
    {
        var rows = Rows();
        var table = TerraceTable();
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Sortable |
            ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings;
        if (!table.Begin("RQTerracingItemTable", new DalamudTableLayout(new Vector2(0, height), flags, FreezeRows: 1))) return;
        IReadOnlyList<TerraceRow> ordered;
        unsafe
        {
            ordered = table.Apply(rows, ImGui.TableGetSortSpecs());
        }
        var style = ImGui.GetStyle();
        var minimum = ImGui.GetFrameHeight();
        aliasOwner = focused;
        if (scrollToFocused)
        {
            scrollToFocused = false;
            var at = -1;
            for (var i = 0; i < ordered.Count && focused is { } key; i++)
                if (ordered[i].Key == key) { at = i; break; }
            if (at >= 0)
            {
                var row = minimum + (2 * style.CellPadding.Y);
                var view = ImGui.GetWindowHeight() - (ImGui.GetTextLineHeight() + (2 * style.CellPadding.Y));
                var top = at * row;
                var scroll = ImGui.GetScrollY();
                if (top < scroll || top + row > scroll + view) ImGui.SetScrollY(Math.Max(0, top - ((view - row) / 2)));
            }
        }
        table.DrawClippedRows(ordered, (row, index) =>
        {
            ImGui.PushID($"{row.Key.ItemId}:{row.Key.Tag}");
            if (table.DrawSaneRow(ordered, index, "##terracing-row", minimumHeight: minimum))
            {
                focused = row.Key;
                focusedWho = null;
            }
            ImGui.PopID();
        });
        table.End();
    }

    private string BridgeId(TerraceRow row, string part) => $"quartermaster.listings.market.terracing.{row.Key.ItemId}.{row.Key.Tag}.{part}";

    /// <summary>Focuses a row from one of its controls, leaving the selection alone.</summary>
    private void Touch(TerraceRow row)
    {
        if (focused == row.Key) return;
        focused = row.Key;
        focusedWho = null;
    }

    private void DrawItemCell(TerraceRow row)
    {
        // The last item is the row's full-cell selection target, drawn by the table before the cell.
        void Toggle()
        {
            itemSelection.SetSelected(row.Key, !itemSelection.IsSelected(row.Key));
            Touch(row);
        }
        Registry?.RegisterLastButton(BridgeId(row, "select"), $"Select {row.Name} {row.Key.Label} for terracing actions", true, Toggle,
            itemSelection.IsSelected(row.Key) ? "Selected" : "Available");
        var s = ImGuiHelpers.GlobalScale;
        if (focused == row.Key)
        {
            // The focused row (the Board card's subject) carries an accent edge on its first cell.
            var origin = ImGui.GetCursorScreenPos();
            var pad = ImGui.GetStyle().CellPadding;
            ImGui.GetWindowDrawList().AddRectFilled(new Vector2(origin.X - pad.X, origin.Y - pad.Y),
                new Vector2(origin.X - pad.X + (2 * s), origin.Y + ImGui.GetFrameHeight() + pad.Y), ImGui.GetColorU32(QuartermasterPalette.Run));
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(row.Name);
        ImGui.SameLine(0, 4 * s);
        ImGui.TextDisabled(row.Key.Label);
    }

    private static void RightAligned(string text, Vector4? color = null)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
        if (color is { } c) ImGui.TextColored(c, text);
        else ImGui.TextUnformatted(text);
    }

    private static void DrawSlotsCell(TerraceRow row) =>
        RightAligned(row.Slots.ToString("N0"), row.Planned > 0 ? null : QuartermasterPalette.Dim);

    /// <summary>
    /// The Floor: a right-aligned numeric input staged until Set; commits on Enter or leaving it, Escape cancels. A row the
    /// plan holds no slots of has no Floor.
    /// </summary>
    private void DrawFloorCell(TerraceRow row)
    {
        if (row.Planned == 0)
        {
            RightAligned("—", QuartermasterPalette.Dim);
            return;
        }
        var editing = floorEditing == row.Key;
        var text = editing ? floorText : row.Floor > 0 ? row.Floor.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X));
        // ImGui has no right-aligned input: while not being edited the value is drawn right-aligned over a blank field.
        if (!editing) ImGui.PushStyleColor(ImGuiCol.Text, Vector4.Zero);
        var enter = ImGui.InputText("##floor", ref text, 16, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        if (!editing)
        {
            ImGui.PopStyleColor();
            if (text.Length > 0)
            {
                var min = ImGui.GetItemRectMin();
                var max = ImGui.GetItemRectMax();
                var size = ImGui.CalcTextSize(text);
                var padding = ImGui.GetStyle().FramePadding;
                var draw = ImGui.GetWindowDrawList();
                draw.PushClipRect(min, max, true);
                draw.AddText(new Vector2(Math.Max(min.X + padding.X, max.X - padding.X - size.X), min.Y + padding.Y),
                    ImGui.GetColorU32(row.Pending > 0 ? QuartermasterPalette.Info : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]), text);
                draw.PopClipRect();
            }
        }
        if (ImGui.IsItemActivated())
        {
            floorEditing = row.Key;
            Touch(row);
        }
        if (floorEditing == row.Key) floorText = text;
        if (enter || ImGui.IsItemDeactivatedAfterEdit()) StageFloor(row, ListingPlanInput.Commit(text, ListingPlanInput.MaxUnitPrice));
        if (ImGui.IsItemDeactivated() && floorEditing == row.Key) floorEditing = null;

        var schema = new AgentBridgeActionArgumentSchema([new("price", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 1,
            Maximum: ListingPlanInput.MaxUnitPrice)]);
        AgentBridgeUiActionResult Type(JsonElement? arguments)
        {
            var value = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("price", out var p) && p.TryGetInt32(out var v)
                ? Math.Clamp(v, 1, ListingPlanInput.MaxUnitPrice) : 0;
            StageFloor(row, value);
            Touch(row);
            return AgentBridgeUiActionResult.Ok(value == 0 ? "Floor reset to the planned Floor." : $"Floor is {value:N0}; Set writes it into the plan.");
        }
        var value = row.Pending > 0 ? $"{row.Floor:N0} (pending)" : row.Floor > 0 ? row.Floor.ToString("N0") : string.Empty;
        Registry?.RegisterLastAction(BridgeId(row, "floor"), $"Floor price to Set for {row.Name} {row.Key.Label} (gil); empty uses the planned Floor",
            AgentBridgeUiControlKind.Input, true, false, value, schema, Type);
        if (aliasOwner == row.Key)
            Registry?.RegisterLastAction("quartermaster.listings.market.floor", "Floor price to Set for the focused item (gil); empty uses the planned Floor",
                AgentBridgeUiControlKind.Input, true, false, value, schema, Type);
    }

    private void DrawProfileCell(TerraceRow row)
    {
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + ImGui.GetStyle().FramePadding.Y);
        if (TerraceEditor.Segment("profile", ProfileOptions, row.Profile) is { } chosen)
        {
            ChooseProfile(row.Key, chosen);
            Touch(row);
        }
        AgentBridgeUiActionResult Choose(JsonElement? arguments)
        {
            if (ProfileArgument(arguments) is not { } profile)
                return AgentBridgeUiActionResult.Fail($"Profile is one of {string.Join(", ", ProfileOptions)}.");
            ChooseProfile(row.Key, profile);
            Touch(row);
            return AgentBridgeUiActionResult.Ok($"{ProfileOptions[profile]} chosen; Set writes it into the plan.");
        }
        Registry?.RegisterLastAction(BridgeId(row, "profile"), $"How {row.Name} {row.Key.Label} terraces", AgentBridgeUiControlKind.Select,
            true, false, ProfileValue(row.Profile), ProfileSchema, Choose);
        if (aliasOwner == row.Key)
            Registry?.RegisterLastAction("quartermaster.listings.market.terrace-profile", "How the focused item terraces",
                AgentBridgeUiControlKind.Select, true, false, ProfileValue(row.Profile), ProfileSchema, Choose);
    }

    private static string StairText(TerraceRow row) => row.Steps.Length switch
    {
        0 => "",
        1 => TerraceEditor.Short(row.Steps[0].Price),
        var n => $"{n} · {TerraceEditor.Short(row.Steps[0].Price)} – {TerraceEditor.Short(row.Steps[^1].Price)}",
    };

    /// <summary>
    /// The staircase: a mini strip of bars (width by slots, height by price, the Floor lit), then its terrace count and
    /// price span; a flat row shows one bar and its price.
    /// </summary>
    private static void DrawStairCell(TerraceRow row)
    {
        var steps = row.Steps;
        if (steps.Length == 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("—");
            return;
        }
        var s = ImGuiHelpers.GlobalScale;
        var size = new Vector2(86 * s, 16 * s);
        var cell = ImGui.GetCursorScreenPos();
        var origin = cell + new Vector2(0, (ImGui.GetFrameHeight() - size.Y) / 2);
        var draw = ImGui.GetWindowDrawList();
        var gap = 1 * s;
        var total = steps.Sum(t => t.Slots);
        var usable = size.X - (gap * (steps.Length - 1));
        var low = steps[0].Price;
        var high = steps[^1].Price;
        var x = origin.X;
        for (var i = 0; i < steps.Length; i++)
        {
            var width = Math.Max(1, usable * steps[i].Slots / Math.Max(1, total));
            var fraction = steps.Length == 1 ? .45f : .3f + (.7f * (steps[i].Price - low) / Math.Max(1, high - low));
            var color = i == 0 ? QuartermasterPalette.Run : QuartermasterPalette.Run with { W = .5f };
            draw.AddRectFilled(new Vector2(x, origin.Y + (size.Y * (1 - fraction))), new Vector2(x + width, origin.Y + size.Y),
                ImGui.GetColorU32(color), s, ImDrawFlags.RoundCornersTop);
            x += width + gap;
        }
        ImGui.Dummy(new Vector2(size.X, ImGui.GetFrameHeight()));
        ImGui.SameLine(0, 7 * s);
        ImGui.AlignTextToFramePadding();
        if (steps.Length == 1)
        {
            ImGui.TextUnformatted(TerraceEditor.Short(low));
            return;
        }
        ImGui.TextDisabled($"{steps.Length} ·");
        ImGui.SameLine(0, 4 * s);
        ImGui.TextUnformatted(TerraceEditor.Short(low));
        ImGui.SameLine(0, 4 * s);
        ImGui.TextDisabled("–");
        ImGui.SameLine(0, 4 * s);
        ImGui.TextUnformatted(TerraceEditor.Short(high));
    }

    private static void DrawBoardCell(TerraceRow row)
    {
        ImGui.AlignTextToFramePadding();
        if (row.Board is not { } f)
        {
            ImGui.TextDisabled("—");
            return;
        }
        ImGui.TextColored(QuartermasterPalette.Tone(f.Tone), f.Text);
        if (f.Reason is { } reason && ImGui.IsItemHovered()) ImGui.SetTooltip(reason);
        if (f.Note is { } note)
        {
            ImGui.SameLine(0, 4);
            ImGui.TextColored(QuartermasterPalette.Info, note);
        }
    }

    private static void DrawChangeCell(TerraceRow row)
    {
        if (row.Change == 0) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(QuartermasterPalette.Info, $"{row.Change} to reprice");
    }

    /// <summary>The Board card's width (scaled).</summary>
    internal static float BoardCardWidth => 300 * ImGuiHelpers.GlobalScale;

    /// <summary>
    /// The Board card body for the focused row: its header (item, quality; scope · age), its board ladder, and the Custom
    /// editor when its Profile is Custom. Without a focus it takes the first item. Beside the other cards the ladder
    /// fills down to <paramref name="ladderBottom"/> (a screen Y); a Custom item's ladder stays short so its editor fits.
    /// </summary>
    internal void DrawBoardCardBody(float width, float ladderBottom = 0)
    {
        if (session.Draft is null) return;
        if (focused is null && Rows() is { Length: > 0 } all)
        {
            focused = all[0].Key;
            focusedWho = null;
        }
        if (focused is not { } key) return;
        var s = ImGuiHelpers.GlobalScale;
        var row = Rows().FirstOrDefault(r => r.Key == key);
        var pair = key.Pair;
        var figure = focusedWho is { } who && figures.TryGetValue((who, pair), out var mine) ? mine : worst.GetValueOrDefault(pair);
        if (row is null && figure is null) return;
        var name = row?.Name ?? figure!.Mine.ItemName;
        var age = figure?.Timestamp is > 0 ? Age(figure.Timestamp.Value) + " ago" : null;
        TerraceEditor.CardHeader($"{name} {key.Label}", age, width);
        var state = State(key.ItemId, key.Quality);
        if (figure is not null && figure.Mine.UnitPrice.IsKnown)
        {
            ImGui.Dummy(new Vector2(0, 2 * s));
            if (figure.Reason is { } reason) ImGui.TextDisabled(reason);
            else
            {
                var line = ImGui.GetTextLineHeight() + (2 * ImGui.GetStyle().CellPadding.Y);
                var lines = state.Override?.Spec is not null ? LadderCustomLines
                    : ladderBottom > 0 ? Math.Max(LadderCustomLines, (ladderBottom - ImGui.GetCursorScreenPos().Y - (2 * s)) / line)
                    : LadderVisibleLines;
                DrawBoardLadder(figure, width, lines);
            }
        }
        if (state.Override?.Spec is not { } spec) return;
        Divider(width);
        // At full width (the narrow fallback) the editor keeps a card's width rather than stretching across the dock.
        var editorWidth = Math.Min(width, 420 * s);
        itemEditor.Sync(key, spec, next => session.SetItemTerraceOverride(key.ItemId, key.Quality, next),
            row is { Floor: > 0 } ? row.Floor : 1, state.Largest);
        itemEditor.DrawFields(Registry, editorWidth);
        var n = itemEditor.Resolution.Terraces;
        itemEditor.DrawShape(n, state.Largest, editorWidth, Registry);
        if (n > 1) itemEditor.DrawRoundingAndLayout(state.LayoutApplies, editorWidth, Registry);
    }
}
