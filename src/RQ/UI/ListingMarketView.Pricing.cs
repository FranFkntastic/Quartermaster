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

// The docked Pricing panel's item table: every listed or planned item of the plan, across its characters, with its
// Price, board verdict and pending change; its selection bar; and the Board card of the focused row.
internal sealed partial class ListingMarketView
{
    /// <summary>An item at one quality: a Pricing table row's identity, stable across sorts and rebuilds.</summary>
    internal readonly record struct ItemKey(uint ItemId, ItemQualityPolicy Quality)
    {
        public MarketPair Pair => new(ItemId, Quality == ItemQualityPolicy.HqOnly);
        public string Tag => Quality == ItemQualityPolicy.HqOnly ? "hq" : "nq";
        public string Label => Quality == ItemQualityPolicy.HqOnly ? "HQ" : "NQ";
    }

    /// <summary>
    /// One Pricing table row. <see cref="Current"/> is the item's lowest planned price, <see cref="Pending"/> a price typed
    /// but not yet Set (0 = none), and <see cref="Change"/> how many planned slots are not at <see cref="Price"/>: the
    /// slots Set would reprice.
    /// </summary>
    private sealed record PriceRow(ItemKey Key, string Name, int Planned, int Listed, int Current, int Pending, int Change, Figure? Market)
    {
        public int Price => Pending > 0 ? Pending : Current;
        public int Slots => Planned > 0 ? Planned : Listed;
    }

    private sealed record PriceRows(ListingPlanDraft Draft, int Version, int Rebuilds, int Pending, PriceRow[] Rows);

    /// <summary>Rows the item table shows before it scrolls.</summary>
    private const int TableMaxRows = 10;

    // The focused row (the Board card's subject) and, when focused from a Market cell, that cell's character.
    private ItemKey? focused;
    private ulong? focusedWho;
    private bool scrollToFocused;
    // The row that owns the focused-item bridge aliases this frame: fixed before the rows draw, because a click moves the
    // focus mid-frame and two rows would otherwise both claim the alias.
    private ItemKey? aliasOwner;
    // The bulk Price field's text while it is being edited.
    private string? bulkPrice;
    private readonly TableSelectionModel<ItemKey> itemSelection = new();
    private readonly DalamudSelectionBar pricingBar = new("RQPricingSelectionBar");
    // Prices typed into the table but not yet Set, per plan.
    private readonly Dictionary<ItemKey, int> pendingPrices = [];
    private int pendingVersion;
    private Guid? pendingPlan;
    private ItemKey? priceEditing;
    private string priceText = string.Empty;
    private PriceRows? priceRows;
    private DalamudTableProjection<PriceRow>? priceTable;
    private float priceTableFont;

    /// <summary>Focuses an item's row (the Board card follows it), optionally selecting only it and scrolling it into view.</summary>
    private void FocusRow(ItemKey key, bool select, bool scroll)
    {
        focused = key;
        if (select) itemSelection.SelectOnly(key);
        scrollToFocused |= scroll;
    }

    /// <summary>The table's rows, rebuilt only when the draft, the listings/market cells or a pending price change.</summary>
    private PriceRow[] Rows()
    {
        if (session.Draft is not { } draft) return [];
        if (priceRows is { } known && ReferenceEquals(known.Draft, draft) && known.Version == session.Version &&
            known.Rebuilds == rebuilds && known.Pending == pendingVersion) return known.Rows;
        if (pendingPlan != draft.PlanId)
        {
            pendingPlan = draft.PlanId;
            pendingPrices.Clear();
            priceEditing = null;
            // A selection made in one plan never arms Set in another.
            itemSelection.Clear();
        }
        var planned = draft.Assignments.Where(a => a.Enabled && a.ListingCount > 0)
            .GroupBy(a => new ItemKey(a.ItemId, a.Quality))
            .ToDictionary(g => g.Key, g => (Name: g.First().ItemName, Slots: g.Sum(a => a.ListingCount), Assignments: g.ToArray()));
        var rows = new List<PriceRow>(planned.Count + listedItems.Count);
        foreach (var key in planned.Keys.Union(listedItems.Keys))
        {
            var plan = planned.GetValueOrDefault(key);
            var listed = listedItems.GetValueOrDefault(key);
            var current = ListingPlanCatalog.ItemPrice(draft.Assignments, key.ItemId, key.Quality);
            var pending = pendingPrices.GetValueOrDefault(key);
            // A pending price the plan now holds everywhere (Set elsewhere, or by an agent) is no longer pending.
            var price = pending > 0 ? pending : current;
            var change = price > 0 && plan.Assignments is { } slots ? slots.Where(a => a.UnitPrice != price).Sum(a => a.ListingCount) : 0;
            if (pending > 0 && change == 0 && pendingPrices.Remove(key)) pending = 0;
            rows.Add(new PriceRow(key, plan.Name ?? listed.Name ?? string.Empty, plan.Slots, listed.Slots, current, pending, change,
                worst.GetValueOrDefault(key.Pair)));
        }
        var array = rows.ToArray();
        itemSelection.Retain(array.Select(r => r.Key));
        priceRows = new PriceRows(draft, session.Version, rebuilds, pendingVersion, array);
        return array;
    }

    /// <summary>Stages a typed price for a row until Set; empty or the planned price clears it.</summary>
    private void StagePrice(PriceRow row, int value)
    {
        if (value <= 0 || value == row.Current)
        {
            if (pendingPrices.Remove(row.Key)) pendingVersion++;
            return;
        }
        if (pendingPrices.GetValueOrDefault(row.Key) == value) return;
        pendingPrices[row.Key] = value;
        pendingVersion++;
    }

    /// <summary>Sets every planned slot of each row that would change to its Price (typed or planned); returns the slots repriced.</summary>
    private int SetRows(IEnumerable<PriceRow> rows)
    {
        var changed = 0;
        foreach (var row in rows.Where(r => r.Change > 0 && r.Price > 0).ToArray())
        {
            changed += session.SetItemPrice(row.Key.ItemId, row.Key.Quality, row.Price);
            if (pendingPrices.Remove(row.Key)) pendingVersion++;
        }
        return changed;
    }

    private PriceRow[] SelectedRows() => Rows().Where(r => itemSelection.IsSelected(r.Key)).ToArray();

    private static float SlotsWidth => 44 * ImGuiHelpers.GlobalScale;
    private static float PriceWidth => 94 * ImGuiHelpers.GlobalScale;
    private static float MarketWidth => 130 * ImGuiHelpers.GlobalScale;
    private static float ChangeWidth => ImGui.CalcTextSize("999 to reprice").X + (4 * ImGuiHelpers.GlobalScale);
    private static float ItemMinWidth => 150 * ImGuiHelpers.GlobalScale;

    /// <summary>The narrowest item zone whose columns all fit: the Item column at its least, the fixed ones, padding and scrollbar.</summary>
    internal float ItemZoneMinWidth()
    {
        var style = ImGui.GetStyle();
        return ItemMinWidth + SlotsWidth + PriceWidth + MarketWidth + ChangeWidth +
            (5 * 2 * style.CellPadding.X) + (2 * MarketCards.CardPadding.X) + style.ScrollbarSize;
    }

    /// <summary>The item zone's height with its table showing up to <see cref="TableMaxRows"/> rows.</summary>
    internal float ItemZoneNaturalHeight()
    {
        var style = ImGui.GetStyle();
        var rows = Math.Clamp(Rows().Length, 1, TableMaxRows);
        var row = ImGui.GetFrameHeight() + (2 * style.CellPadding.Y);
        var header = ImGui.GetTextLineHeight() + (2 * style.CellPadding.Y);
        // The selection bar's own padding (5 px a side) is unscaled.
        var bar = (ImGui.GetFrameHeightWithSpacing() * pricingBar.LineCount) + 10;
        return (2 * MarketCards.CardPadding.Y) + bar + style.ItemSpacing.Y + header + (rows * row) + (4 * ImGuiHelpers.GlobalScale);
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
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, MarketCards.CardPadding);
        var open = ImGui.BeginChild("RQPricingItems", new Vector2(width, height), true,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(2);
        if (open)
        {
            DrawPricingSelectionBar();
            DrawItemTable(Math.Max(ImGui.GetFrameHeight() * 3, ImGui.GetContentRegionAvail().Y));
        }
        ImGui.EndChild();
    }

    /// <summary>The selection bar in the Stock tab's convention: Select visible, Select changed, Price, Set, Clear.</summary>
    private void DrawPricingSelectionBar()
    {
        var rows = Rows();
        pricingBar.Draw(itemSelection.Count, QuartermasterPalette.Info, hasSelection =>
        {
            void SelectVisible()
            {
                foreach (var row in Rows()) itemSelection.SetSelected(row.Key, true);
            }
            DalamudUiLayout.SameLineIfFits("Select visible");
            ImGui.BeginDisabled(rows.Length == 0);
            if (ImGui.Button("Select visible")) SelectVisible();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton("quartermaster.listings.market.pricing.select-visible", "Select every item in the Pricing table",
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
            Registry?.RegisterLastButton("quartermaster.listings.market.pricing.select-changed", "Select every item Set would reprice",
                changed > 0, SelectChanged, $"changed={changed:N0}");

            var selected = rows.Where(r => itemSelection.IsSelected(r.Key)).ToArray();
            var priced = selected.Where(r => r.Planned > 0).ToArray();
            void StagePrices(int value)
            {
                foreach (var row in SelectedRows().Where(r => r.Planned > 0)) StagePrice(row, value);
            }
            var prices = priced.Select(r => r.Price).Distinct().ToArray();
            var common = (Text: prices.Length == 1 ? ListingPlanInput.Display(prices[0], true) : string.Empty, Mixed: prices.Length > 1);
            var priceWidth = 84 * ImGuiHelpers.GlobalScale;
            DalamudUiLayout.SameLineIfFits(ImGui.CalcTextSize("Price").X + ImGui.GetStyle().ItemSpacing.X + priceWidth);
            ImGui.BeginDisabled(priced.Length == 0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Price");
            ImGui.SameLine();
            if (ListingWorkspace.BulkField("##pricing-bulk-price", ref bulkPrice, common, priceWidth) is { } typed &&
                ListingPlanInput.Commit(typed, ListingPlanInput.MaxUnitPrice) is > 0 and var priceValue)
                StagePrices(priceValue);
            ImGui.EndDisabled();
            Registry?.RegisterLastAction("quartermaster.listings.market.pricing.price",
                "Price for every selected item (gil); Set writes it into every planned slot", AgentBridgeUiControlKind.Input,
                priced.Length > 0, false, common.Mixed ? "Mixed" : common.Text,
                new AgentBridgeActionArgumentSchema([new("price", AgentBridgeActionArgumentKind.Integer, Required: true, Minimum: 1,
                    Maximum: ListingPlanInput.MaxUnitPrice)]),
                arguments =>
                {
                    if (arguments is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty("price", out var p) || !p.TryGetInt32(out var v) || v < 1)
                        return AgentBridgeUiActionResult.Fail("price is a whole number of gil, at least 1.");
                    var targets = SelectedRows().Count(r => r.Planned > 0);
                    if (targets == 0) return AgentBridgeUiActionResult.Fail("No selected item has planned slots.");
                    StagePrices(Math.Min(v, ListingPlanInput.MaxUnitPrice));
                    return AgentBridgeUiActionResult.Ok($"Price {Math.Min(v, ListingPlanInput.MaxUnitPrice):N0} staged for {targets:N0} items; Set writes it into the plan.");
                });

            // A bulk Price committed this frame (by clicking Set itself) restages the rows; Set reads them afresh.
            selected = SelectedRows();
            var settable = selected.Count(r => r.Change > 0);
            DalamudUiLayout.SameLineIfFits("Set");
            ImGui.BeginDisabled(settable == 0);
            if (UiLayout.PrimaryButton("Set##pricing-set")) SetRows(SelectedRows());
            ImGui.EndDisabled();
            if (settable == 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(hasSelection ? "Every slot of the selected items is already at its price" : "No items selected");
            Registry?.RegisterLastAction("quartermaster.listings.market.set",
                "Write each selected item's Price into every one of its planned slots", AgentBridgeUiControlKind.Button,
                settable > 0, false, $"{settable:N0} of {selected.Length:N0} selected would change", null,
                _ =>
                {
                    var now = SelectedRows();
                    if (!now.Any(r => r.Change > 0))
                        return AgentBridgeUiActionResult.Fail(now.Length == 0 ? "No items selected." : "Every slot of the selected items is already at its price.");
                    return AgentBridgeUiActionResult.Ok($"{SetRows(now)} slot prices changed.");
                });

            DalamudUiLayout.SameLineIfFits("Clear");
            ImGui.BeginDisabled(!hasSelection);
            if (ImGui.Button("Clear")) itemSelection.Clear();
            ImGui.EndDisabled();
            Registry?.RegisterLastButton("quartermaster.listings.market.pricing.clear-selection", "Clear the item selection",
                hasSelection, itemSelection.Clear, $"{itemSelection.Count:N0} selected");
        });
    }

    private DalamudTableProjection<PriceRow> PriceTable()
    {
        // The fixed widths follow the font (and so the global scale); the table keeps no saved widths to go stale.
        var font = ImGui.GetFontSize();
        if (priceTable is not null && priceTableFont == font) return priceTable;
        priceTableFont = font;
        const ImGuiTableColumnFlags fixedColumn = ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort;
        return priceTable = new DalamudTableProjection<PriceRow>(
        [
            new("Item", 1f, r => r.Name, r => (r.Name, (int)r.Key.Quality),
                ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.NoHide,
                Draw: DrawItemCell, Id: "item"),
            new("Slots", SlotsWidth, r => r.Slots.ToString("N0"), Flags: fixedColumn, Draw: DrawSlotsCell, Id: "slots",
                SelectionTargetFraction: 1),
            new("Price", PriceWidth, r => r.Price.ToString("N0"), Flags: fixedColumn, Draw: DrawPriceCell, Id: "price"),
            new("Market", MarketWidth, r => r.Market?.Text ?? "", Flags: fixedColumn, Draw: DrawMarketCell, Id: "market",
                SelectionTargetFraction: 1),
            new("Change", ChangeWidth, r => r.Change > 0 ? $"{r.Change} to reprice" : "", Flags: fixedColumn, Draw: DrawChangeCell,
                Id: "change", SelectionTargetFraction: 1),
        ], DalamudTableSelection<PriceRow>.Multi(itemSelection, r => r.Key));
    }

    /// <summary>The item table: sortable by Item, rows virtualised, the focused row scrolled into view once when asked.</summary>
    private void DrawItemTable(float height)
    {
        var rows = Rows();
        var table = PriceTable();
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Sortable |
            ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings;
        if (!table.Begin("RQPricingItemTable", new DalamudTableLayout(new Vector2(0, height), flags, FreezeRows: 1))) return;
        IReadOnlyList<PriceRow> ordered;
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
            if (table.DrawSaneRow(ordered, index, "##pricing-row", minimumHeight: minimum))
            {
                focused = row.Key;
                focusedWho = null;
            }
            ImGui.PopID();
        });
        table.End();
    }

    private string BridgeId(PriceRow row, string part) => $"quartermaster.listings.market.pricing.{row.Key.ItemId}.{row.Key.Tag}.{part}";

    /// <summary>Focuses a row from one of its controls, leaving the selection alone.</summary>
    private void Touch(PriceRow row)
    {
        if (focused == row.Key) return;
        focused = row.Key;
        focusedWho = null;
    }

    private void DrawItemCell(PriceRow row)
    {
        // The last item is the row's full-cell selection target, drawn by the table before the cell.
        void Toggle()
        {
            itemSelection.SetSelected(row.Key, !itemSelection.IsSelected(row.Key));
            Touch(row);
        }
        Registry?.RegisterLastButton(BridgeId(row, "select"), $"Select {row.Name} {row.Key.Label} for pricing actions", true, Toggle,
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

    private static void DrawSlotsCell(PriceRow row) =>
        RightAligned(row.Slots.ToString("N0"), row.Planned > 0 ? null : QuartermasterPalette.Dim);

    /// <summary>
    /// The Price: a right-aligned numeric input staged until Set; commits on Enter or leaving it, Escape cancels. A row the
    /// plan holds no slots of has no Price.
    /// </summary>
    private void DrawPriceCell(PriceRow row)
    {
        if (row.Planned == 0)
        {
            RightAligned("—", QuartermasterPalette.Dim);
            return;
        }
        var editing = priceEditing == row.Key;
        var text = editing ? priceText : row.Price > 0 ? row.Price.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;
        ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X));
        // ImGui has no right-aligned input: while not being edited the value is drawn right-aligned over a blank field.
        if (!editing) ImGui.PushStyleColor(ImGuiCol.Text, Vector4.Zero);
        var enter = ImGui.InputText("##price", ref text, 16, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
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
            priceEditing = row.Key;
            Touch(row);
        }
        if (priceEditing == row.Key) priceText = text;
        if (enter || ImGui.IsItemDeactivatedAfterEdit()) StagePrice(row, ListingPlanInput.Commit(text, ListingPlanInput.MaxUnitPrice));
        if (ImGui.IsItemDeactivated() && priceEditing == row.Key) priceEditing = null;

        var schema = new AgentBridgeActionArgumentSchema([new("price", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 1,
            Maximum: ListingPlanInput.MaxUnitPrice)]);
        AgentBridgeUiActionResult Type(JsonElement? arguments)
        {
            var value = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("price", out var p) && p.TryGetInt32(out var v)
                ? Math.Clamp(v, 1, ListingPlanInput.MaxUnitPrice) : 0;
            StagePrice(row, value);
            Touch(row);
            return AgentBridgeUiActionResult.Ok(value == 0 ? "Price reset to the planned price." : $"Price is {value:N0}; Set writes it into the plan.");
        }
        var value = row.Pending > 0 ? $"{row.Price:N0} (pending)" : row.Price > 0 ? row.Price.ToString("N0") : string.Empty;
        Registry?.RegisterLastAction(BridgeId(row, "price"), $"Price to Set for {row.Name} {row.Key.Label} (gil); empty uses the planned price",
            AgentBridgeUiControlKind.Input, true, false, value, schema, Type);
        if (aliasOwner == row.Key)
            Registry?.RegisterLastAction("quartermaster.listings.market.price", "Price to Set for the focused item (gil); empty uses the planned price",
                AgentBridgeUiControlKind.Input, true, false, value, schema, Type);
    }

    private static void DrawMarketCell(PriceRow row)
    {
        ImGui.AlignTextToFramePadding();
        if (row.Market is not { } f)
        {
            ImGui.TextDisabled("—");
            return;
        }
        ImGui.TextColored(QuartermasterPalette.Tone(f.Tone), f.Text);
        if (f.Reason is { } reason && ImGui.IsItemHovered()) ImGui.SetTooltip(reason);
    }

    private static void DrawChangeCell(PriceRow row)
    {
        if (row.Change == 0) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(QuartermasterPalette.Info, $"{row.Change} to reprice");
    }

    /// <summary>The Board card's width beside the item table (scaled): a share of the dock, within bounds.</summary>
    internal static float BoardCardWidth(float dockWidth) =>
        Math.Clamp(dockWidth * .36f, 300 * ImGuiHelpers.GlobalScale, 480 * ImGuiHelpers.GlobalScale);

    /// <summary>The Board card's height showing <see cref="LadderVisibleLines"/> ladder lines.</summary>
    internal static float BoardCardNaturalHeight()
    {
        var s = ImGuiHelpers.GlobalScale;
        var line = ImGui.GetTextLineHeight() + (2 * ImGui.GetStyle().CellPadding.Y);
        return (2 * MarketCards.CardPadding.Y) + ImGui.GetTextLineHeightWithSpacing() + (2 * s) + ImGui.GetStyle().ItemSpacing.Y +
            (LadderVisibleLines * line) + (2 * s);
    }

    /// <summary>
    /// The Board card body for the focused row: its header (item, quality; scope · age) and its board ladder. Without a
    /// focus it takes the first item. Beside the item table the ladder fills down to <paramref name="ladderBottom"/> (a
    /// screen Y).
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
        MarketCards.CardHeader($"{name} {key.Label}", age, width);
        if (figure is null || !figure.Mine.UnitPrice.IsKnown) return;
        ImGui.Dummy(new Vector2(0, 2 * s));
        if (figure.Reason is { } reason)
        {
            ImGui.TextDisabled(reason);
            return;
        }
        var line = ImGui.GetTextLineHeight() + (2 * ImGui.GetStyle().CellPadding.Y);
        var lines = ladderBottom > 0
            ? Math.Max(LadderMinLines, (ladderBottom - ImGui.GetCursorScreenPos().Y - (2 * s)) / line)
            : LadderVisibleLines;
        DrawBoardLadder(figure, width, lines);
    }
}
