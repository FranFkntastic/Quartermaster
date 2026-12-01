using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Tables;
using Franthropy.FFXIV.Filtering;
using RQ.Domain;
using RQ.Interop;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

// A display-only projection. Only DrawToolbar schedules reads; notifications never drive the game.
internal sealed partial class ListingMarketView
{
    /// <summary>One of your listed prices on a character, with the units listed at it.</summary>
    internal readonly record struct Rung(decimal Price, int Units);
    /// <summary>
    /// A Market cell. <see cref="Competitors"/> is every competing listing, ascending; <see cref="Yours"/> the character's
    /// own listed prices of the item (its terraces, Floor first) and <see cref="Home"/> its world; <see cref="Note"/> a
    /// quiet suffix such as <c>· 2 inside</c>.
    /// </summary>
    internal sealed record Figure(string Text, ListingStateTone Tone, (int, int, decimal) Sort,
        ListingRow Mine, MarketListing[] Competitors, long? Timestamp, string? Reason,
        string? Note = null, Rung[]? Yours = null, string? Home = null, ulong Who = 0);
    private readonly ComplicatedMarketBoardCompetitionClient client;
    private readonly PluginConfiguration config;
    private readonly Action save;
    private readonly ListingPlanDraftSession session;
    private readonly Dictionary<ListingSlotView, Figure> slots = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, Figure> summaries = [];
    private readonly HashSet<ulong> aggregate = [];
    private MarketSnapshot? snapshot;
    private Task<MarketSnapshot>? read;
    private int generation, readingGeneration, dirty = 1;
    private bool force;
    private string ownerKey = "";
    private string? preference;
    private long listingsRevision = -1, nextRead, oldest;
    private MarketPair[] pairs = [];
    private IReadOnlyList<ListingRetainerRow>? projected;
    // Each character's verdict per item (its Floor judged on the board), the worst of them per item, and the slots each
    // item is listed on across the plan's characters.
    private readonly Dictionary<(ulong, MarketPair), Figure> figures = [];
    private readonly Dictionary<MarketPair, Figure> worst = [];
    private readonly Dictionary<ItemKey, (string Name, int Slots)> listedItems = [];
    private int rebuilds;
    private ItemState? itemState;
    private string homeWorld = "";
    private readonly TerraceEditor itemEditor = new("item", planLevel: false);
    internal AgentBridgeUiReviewRegistry? Registry { get; set; }
    private sealed record Interest(string? Scope, HashSet<uint> Ids);
    private volatile Interest? interest;

    public ListingMarketView(ComplicatedMarketBoardCompetitionClient client, PluginConfiguration config, Action save,
        ListingPlanDraftSession session)
    {
        this.client = client; this.config = config; this.save = save; this.session = session;
        client.Changed += (key, ids) =>
        {
            if (interest is { } i && (i.Scope == null || i.Scope == key) && ids.Any(i.Ids.Contains))
                Interlocked.Exchange(ref dirty, 1);
        };
    }

    private static MarketPair Pair(ListingRow l) => new(l.ItemId, l.Quality == FfxivItemQuality.HQ);
    private void Invalidate()
    {
        generation++;
        snapshot = null;
        projected = null;
        Interlocked.Exchange(ref dirty, 1);
    }

    /// <summary>Whether the Market tab's docked Terracing panel is open; remembered in the plugin configuration.</summary>
    internal bool TerracingOpen
    {
        get => config.MarketTerracingOpen;
        set
        {
            if (config.MarketTerracingOpen == value) return;
            config.MarketTerracingOpen = value;
            save();
        }
    }

    /// <summary>Follows the listings, lands finished reads, schedules the next one and rebuilds the cells; draws nothing.</summary>
    internal void Update(QuartermasterRuntimeSnapshot runtime, IReadOnlyList<ListingRetainerRow> rows)
    {
        if (listingsRevision != runtime.ListingsRevision || !ReferenceEquals(projected, rows))
        {
            listingsRevision = runtime.ListingsRevision;
            var owner = $"{runtime.Owner.LocalContentId}:{runtime.Owner.HomeWorldId}";
            // The plan's other characters' listings are judged on the board too, so their items are read as well.
            var listed = runtime.Browser.Listings.Concat(rows.SelectMany(r => r.Slots).Select(s => s.Listing).OfType<ListingRow>())
                .Select(Pair).Distinct().OrderBy(p => p.ItemId).ThenBy(p => p.Hq).ToArray();
            if (owner != ownerKey || !pairs.SequenceEqual(listed))
            {
                ownerKey = owner;
                preference = config.MarketScopesByOwner.GetValueOrDefault(ownerKey);
                pairs = listed;
                interest = new(preference, pairs.Select(p => p.ItemId).ToHashSet());
                force = false;
                Invalidate();
            }
        }
        if (read is { IsCompletedSuccessfully: true })
        {
            if (readingGeneration == generation)
            {
                snapshot = read.Result;
                interest = new(snapshot.Key, interest!.Ids);
                projected = null;
            }
            read = null;
        }
        var now = Environment.TickCount64;
        if (read == null && (Interlocked.Exchange(ref dirty, 0) != 0 || now >= nextRead))
        {
            var batch = pairs; var key = preference; var bypass = force;
            readingGeneration = generation;
            read = Task.Run(() => client.Read(key, batch, bypass));
            force = false;
            nextRead = now + 60_000;
        }
        if (!ReferenceEquals(projected, rows))
        {
            Rebuild(runtime, rows);
            projected = rows;
        }
        homeWorld = runtime.Owner.HomeWorldName;
    }

    private void Refresh() { force = true; Interlocked.Exchange(ref dirty, 1); }

    private static float ScopeWidth => 145 * ImGuiHelpers.GlobalScale;

    private static string RefreshGlyph => FontAwesomeIcon.Sync.ToIconString();

    /// <summary>The refresh half's width: the data age (when known), the refresh glyph, and frame padding.</summary>
    private float RefreshWidth()
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var glyph = ImGui.CalcTextSize(RefreshGlyph).X;
        ImGui.PopFont();
        var age = oldest > 0 ? ImGui.CalcTextSize(Age(oldest)).X + (5 * ImGuiHelpers.GlobalScale) : 0;
        return age + glyph + (ImGui.GetStyle().FramePadding.X * 2);
    }

    /// <summary>Width of <see cref="DrawScopeControl"/>.</summary>
    internal float ScopeControlWidth() => ScopeWidth + ImGuiHelpers.GlobalScale + RefreshWidth();

    /// <summary>
    /// The market scope combo with the refresh button joined to its right: the data age and a refresh glyph. One frame
    /// high, so it shares a row with the search box.
    /// </summary>
    internal void DrawScopeControl()
    {
        var s = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var height = ImGui.GetFrameHeight();
        var origin = ImGui.GetCursorScreenPos();
        var refreshWidth = RefreshWidth();
        var right = origin + new Vector2(ScopeWidth + s, 0);
        var hoverable = ImGui.IsWindowHovered();
        var scopeHovered = hoverable && ImGui.IsMouseHoveringRect(origin, origin + new Vector2(ScopeWidth, height));
        var refreshHovered = hoverable && ImGui.IsMouseHoveringRect(right, right + new Vector2(refreshWidth, height));
        // Both halves share one frame: rounded on the outer corners only, split by a hairline of the window background.
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + new Vector2(ScopeWidth, height),
            ImGui.GetColorU32(scopeHovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), style.FrameRounding, ImDrawFlags.RoundCornersLeft);
        draw.AddRectFilled(right, right + new Vector2(refreshWidth, height),
            ImGui.GetColorU32(refreshHovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), style.FrameRounding, ImDrawFlags.RoundCornersRight);

        ImGui.PushStyleColor(ImGuiCol.FrameBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Vector4.Zero);
        ImGui.SetNextItemWidth(ScopeWidth);
        var open = ImGui.BeginCombo("##market-scope", snapshot?.Scopes.FirstOrDefault(scope => scope.Key == snapshot.Key)?.Label
            ?? preference ?? (snapshot?.Error == null ? "…" : "No data"));
        ImGui.PopStyleColor(5);
        if (open)
        {
            foreach (var scope in snapshot?.Scopes ?? [])
                if (ImGui.Selectable(scope.Label + "###" + scope.Key, scope.Key == snapshot?.Key))
                {
                    config.MarketScopesByOwner[ownerKey] = preference = scope.Key;
                    save();
                    interest = new(preference, interest!.Ids);
                    Invalidate();
                }
            ImGui.EndCombo();
        }
        if (snapshot?.Error is { } error && ImGui.IsItemHovered()) ImGui.SetTooltip(error);

        // The age and glyph are drawn first; the hit target last, so the tooltip and bridge registration bind to it.
        var color = ImGui.GetColorU32(refreshHovered ? ImGuiCol.Text : ImGuiCol.TextDisabled);
        var x = right.X + style.FramePadding.X;
        var y = right.Y + style.FramePadding.Y;
        if (oldest > 0)
        {
            var age = Age(oldest);
            draw.AddText(new Vector2(x, y), color, age);
            x += ImGui.CalcTextSize(age).X + (5 * s);
        }
        ImGui.PushFont(UiBuilder.IconFont);
        draw.AddText(new Vector2(x, right.Y + ((height - ImGui.GetTextLineHeight()) / 2)), color, RefreshGlyph);
        ImGui.PopFont();
        ImGui.SetCursorScreenPos(right);
        if (ImGui.InvisibleButton("##market-refresh", new Vector2(refreshWidth, height))) Refresh();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Refresh market");
        Registry?.RegisterLastButton("quartermaster.listings.market.refresh", "Refresh market", true, Refresh,
            oldest > 0 ? Age(oldest) + " ago" : "No data");
    }

    private static string Age(long stamp)
    {
        var mins = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp) / 60000);
        return mins < 60 ? $"{mins}m" : $"{mins / 60}h";
    }

    private static ulong Who(OwnerScope character) => character.LocalContentId ?? 0;

    private void Rebuild(QuartermasterRuntimeSnapshot runtime, IReadOnlyList<ListingRetainerRow> rows)
    {
        slots.Clear(); summaries.Clear(); aggregate.Clear(); figures.Clear(); worst.Clear(); listedItems.Clear();
        var own = runtime.Retainers.Values.Select(r => r.RetainerName + "@" + r.Owner.HomeWorldName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Every character of the plan is the user's own storefront: its listings are never competitors, under any scope.
        foreach (var row in rows) own.Add(row.RetainerName + "@" + (row.Character ?? runtime.Owner).HomeWorldName);
        if (session.Draft is { } draft)
            foreach (var a in draft.Assignments) own.Add(a.RetainerName + "@" + a.EffectiveOwner(draft.Owner).HomeWorldName);
        var filtered = snapshot?.Items.ToDictionary(p => p.Key, p => p.Value.Listings
            .Where(l => l.Hq == p.Key.Hq && !own.Contains(l.RetainerName + "@" + l.WorldName))
            .OrderBy(l => l.PricePerUnit).ToArray());
        // Each character's listed prices of an item, lowest first: its terraces, T1 being the Floor the board judges.
        var ladders = new Dictionary<(ulong, MarketPair), SortedDictionary<decimal, int>>();
        var seen = new HashSet<ListingRow>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            var who = Who(row.Character ?? runtime.Owner);
            foreach (var slot in row.Slots)
            {
                if (slot.Listing is not { } listed || !seen.Add(listed)) continue;
                var item = new ItemKey(listed.ItemId, ListingRetainerProjection.Quality(listed));
                listedItems[item] = (listed.ItemName, listedItems.GetValueOrDefault(item).Slots + 1);
                if (!listed.UnitPrice.IsKnown) continue;
                var pair = Pair(listed);
                if (!ladders.TryGetValue((who, pair), out var ladder)) ladders[(who, pair)] = ladder = [];
                ladder[listed.UnitPrice.Value] = ladder.GetValueOrDefault(listed.UnitPrice.Value) + listed.Quantity;
            }
        }
        var verdicts = figures;
        Figure Verdict(ulong who, MarketPair pair, ListingRow mine, string home)
        {
            if (verdicts.TryGetValue((who, pair), out var known)) return known;
            var yours = ladders[(who, pair)].Select(p => new Rung(p.Key, p.Value)).ToArray();
            var floor = yours[0].Price;
            var top = yours[^1].Price;
            var item = snapshot?.Items.GetValueOrDefault(pair);
            var listings = filtered?.GetValueOrDefault(pair) ?? [];
            var stamp = item?.LastUploadUtcMs is > 0 ? item.LastUploadUtcMs : item?.FetchedUtcMs;
            var below = listings.Count(l => l.PricePerUnit < floor);
            var tied = listings.Count(l => l.PricePerUnit == floor);
            var inside = listings.Count(l => l.PricePerUnit > floor && l.PricePerUnit < top);
            var delta = below > 0 ? floor - listings[0].PricePerUnit : 0;
            var reason = snapshot?.Error ?? (item?.Status == "unavailable" ? item.Reason ?? "Unavailable" : null);
            var rank = reason != null || item?.Status is null or "pending" ? 3 : below > 0 ? 0 : tied > 0 ? 1 : 2;
            var label = rank switch { 0 => $"−{delta:N0} · {(item!.Truncated && below == item.Listings.Length ? "≥" : "")}{below} below",
                1 => $"Tied · {tied}", 2 => "Lowest", _ => reason == null ? "…" : "No data" };
            // Competitors wedged between your own terraces are expected, not an undercut: a quiet note beside Lowest.
            var fig = new Figure(label, rank < 2 ? ListingStateTone.Amber : rank == 2 ? ListingStateTone.Green : ListingStateTone.Dim,
                (rank, -below, -delta), mine, listings, stamp, reason, rank == 2 && inside > 0 ? $"· {inside} inside" : null, yours, home, who);
            verdicts[(who, pair)] = fig;
            return fig;
        }
        oldest = 0;
        foreach (var row in rows)
        {
            var character = row.Character ?? runtime.Owner;
            var who = Who(character);
            (MarketPair, decimal)? previous = null;
            var items = new Dictionary<MarketPair, Figure>();
            foreach (var slot in row.Slots)
            {
                if (slot.Listing is not { } mine) { previous = null; continue; }
                if (!mine.UnitPrice.IsKnown)
                {
                    previous = null;
                    var unknown = new Figure("No data", ListingStateTone.Dim, (3, 0, 0), mine, [], null, "Listed price unknown");
                    slots[slot] = unknown;
                    items.TryAdd(Pair(mine), unknown);
                    continue;
                }
                var pair = Pair(mine);
                var price = mine.UnitPrice.Value;
                var key = (pair, price);
                var verdict = Verdict(who, pair, mine, character.HomeWorldName);
                var terrace = Array.FindIndex(verdict.Yours!, r => r.Price == price);
                // The Floor carries the board verdict; an upper terrace is calm: its number, and how many sit below it.
                var fig = terrace <= 0 || verdict.Sort.Item1 == 3 ? verdict with { Mine = mine } : verdict with
                {
                    Text = $"T{terrace + 1}", Tone = ListingStateTone.Dim, Mine = mine,
                    Note = verdict.Competitors.Count(l => l.PricePerUnit > verdict.Yours![0].Price && l.PricePerUnit < price) is > 0 and var inside
                        ? $"· {inside} inside" : null,
                };
                if (fig.Timestamp is > 0 && (oldest == 0 || fig.Timestamp < oldest)) oldest = fig.Timestamp.Value;
                if (previous != key) slots.Add(slot, fig);
                previous = key;
                if (!items.TryGetValue(pair, out var prior) || verdict.Sort.CompareTo(prior.Sort) < 0) items[pair] = verdict with { Mine = mine };
            }
            if (items.Count == 0) continue;
            var worst = items.Values.MinBy(f => f.Sort)!;
            if (items.Count > 1)
            {
                aggregate.Add(row.RetainerId);
                // An item counts as undercut only when its Floor is undercut or tied.
                var count = items.Values.Count(f => f.Sort.Item1 < 2);
                // An unknown item prevents a truthful count (it isn't evidence of Lowest).
                var missing = items.Values.FirstOrDefault(f => f.Sort.Item1 == 3);
                worst = missing ?? worst with { Text = $"{count} of {items.Count} undercut", Note = null, Timestamp = items.Values.Min(f => f.Timestamp) };
            }
            summaries[row.RetainerId] = worst;
        }
        foreach (var ((_, pair), figure) in figures)
            if (!worst.TryGetValue(pair, out var known) || figure.Sort.CompareTo(known.Sort) < 0) worst[pair] = figure;
        rebuilds++;
    }

    internal Figure? Summary(ListingRetainerRow r) => summaries.GetValueOrDefault(r.RetainerId);
    internal Figure? Slot(ListingSlotView s) => slots.GetValueOrDefault(s);
    internal void DrawSlot(ListingSlotView s) =>
        DrawCell(Slot(s), null, null, $"slot:{s.Key.Source}:{s.Key.AssignmentId:N}:{s.Key.Index}");
    internal void DrawSummary(ListingRetainerRow r, Action expand) =>
        DrawCell(Summary(r), aggregate.Contains(r.RetainerId) ? expand : null, $"quartermaster.listings.market.retainer.{r.RetainerId}",
            $"retainer:{r.RetainerId}");

    /// <summary>
    /// A Market cell: the whole cell is the click target (hover lit), focusing its item in the Terracing panel; the cell
    /// of the focused item carries an outline.
    /// </summary>
    private void DrawCell(Figure? f, Action? expand, string? bridgeId, string id)
    {
        if (f == null) return;
        var s = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), ImGui.GetTextLineHeightWithSpacing());
        void Open()
        {
            expand?.Invoke();
            Focus(f);
        }
        ImGui.PushID(id);
        if (ImGui.InvisibleButton("##market-cell", size)) Open();
        ImGui.PopID();
        var hovered = ImGui.IsItemHovered();
        if (bridgeId is not null && f.Mine.UnitPrice.IsKnown)
            Registry?.RegisterLastItem(bridgeId, $"Focus {f.Mine.ItemName} in the Terracing panel (opens it)",
                AgentBridgeUiControlKind.Reveal, true, IsFocused(f), f.Note is null ? f.Text : $"{f.Text} {f.Note}", Open);
        if (hovered)
        {
            ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            if (f.Reason != null) ImGui.SetTooltip(f.Reason);
            else if (f.Mine.UnitPrice.IsKnown)
            {
                // The game theme's translucent popup background lets the panes behind bleed through the ladder.
                ImGui.SetNextWindowBgAlpha(1f);
                ImGui.BeginTooltip();
                DrawLadderTooltip(f);
                ImGui.EndTooltip();
            }
        }
        if (f.Mine.UnitPrice.IsKnown && IsFocused(f))
        {
            // The outline hugs the cell, padding included; drawn unclipped so its edges survive the column's clip rect.
            var pad = ImGui.GetStyle().CellPadding;
            var draw = ImGui.GetWindowDrawList();
            draw.PushClipRectFullScreen();
            draw.AddRect(origin - pad + new Vector2(1, 1), origin + size + new Vector2(pad.X - 1, pad.Y - (2 * s)),
                ImGui.GetColorU32(QuartermasterPalette.Run), ImGui.GetStyle().FrameRounding, ImDrawFlags.None, 1.5f * s);
            draw.PopClipRect();
        }
        ImGui.SetCursorScreenPos(origin);
        ImGui.TextColored(QuartermasterPalette.Tone(f.Tone), f.Text);
        if (f.Note is { } note)
        {
            ImGui.SameLine(0, 4);
            ImGui.TextColored(QuartermasterPalette.Info, note);
        }
        if (f.Timestamp is > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - f.Timestamp > 600000)
        { ImGui.SameLine(); ImGui.TextDisabled(Age(f.Timestamp.Value)); }
    }

    // Identical competing listings (same unit price, world and seller) read as one line with their summed count.
    private readonly Dictionary<Figure, MarketListing[]> collapsed = new(ReferenceEqualityComparer.Instance);

    private MarketListing[] Collapsed(Figure f)
    {
        if (collapsed.TryGetValue(f, out var known)) return known;
        if (collapsed.Count > 256) collapsed.Clear();
        return collapsed[f] = f.Competitors
            .GroupBy(l => (l.PricePerUnit, l.WorldName, l.RetainerName))
            .Select(g => g.First() with { Quantity = g.Sum(l => l.Quantity) })
            .OrderBy(l => l.PricePerUnit).ToArray();
    }

    private bool WorldColumn => snapshot?.Scopes.FirstOrDefault(s => s.Key == snapshot.Key)?.Kind != "world";

    /// <summary>
    /// The Market cell's hover ladder: competitors in price order (identical ones collapsed) with every one of your terraces
    /// on that character interleaved (blue), a competitor at one of your prices above it; up to eleven at or under your
    /// Floor, up to eleven inside your span, and up to two above your top terrace.
    /// </summary>
    private void DrawLadderTooltip(Figure f)
    {
        var mine = f.Mine;
        var pair = Pair(mine);
        var age = f.Timestamp is > 0 ? " · " + Age(f.Timestamp.Value) + " ago" : "";
        ImGui.TextDisabled($"{mine.ItemName} {(pair.Hq ? "HQ" : "NQ")} · {snapshot?.Label}{age}");
        var world = WorldColumn;
        if (!ImGui.BeginTable("ladder", world ? 4 : 3, ImGuiTableFlags.None)) return;
        void Row(string price, string qty, string where, string who)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(price);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(qty);
            if (world) { ImGui.TableNextColumn(); ImGui.TextUnformatted(where); }
            ImGui.TableNextColumn(); ImGui.TextUnformatted(who);
        }
        void Competitor(MarketListing l) => Row($"{l.PricePerUnit:N0}", $"×{l.Quantity}", l.WorldName, l.RetainerName);
        var competitors = Collapsed(f);
        Rung[] yours = f.Yours is { Length: > 0 } rungs ? rungs : [new Rung(mine.UnitPrice.Value, mine.Quantity)];
        var terraced = yours.Length > 1;
        var floor = yours[0].Price;
        var top = yours[^1].Price;
        var below = competitors.Where(l => l.PricePerUnit <= floor).Take(11).ToArray();
        var inside = terraced ? competitors.Where(l => l.PricePerUnit > floor && l.PricePerUnit <= top).ToArray() : [];
        var hidden = Math.Max(0, inside.Length - 11);
        var queue = below.Concat(inside.Take(11)).ToArray();
        var next = 0;
        var home = f.Home ?? homeWorld;
        for (var t = 0; t < yours.Length; t++)
        {
            while (next < queue.Length && queue[next].PricePerUnit <= yours[t].Price)
            {
                Competitor(queue[next++]);
                if (next == queue.Length && hidden > 0)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Dim);
                    Row("…", $"+{hidden}", "", "more inside");
                    ImGui.PopStyleColor();
                }
            }
            ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Info);
            // A flat item keeps today's per-listing quantity; a terrace shows the units it holds.
            Row($"{yours[t].Price:N0}", $"×{(terraced ? yours[t].Units : mine.Quantity)}", home, terraced ? $"yours · T{t + 1}" : "yours");
            ImGui.PopStyleColor();
        }
        foreach (var l in competitors.Where(l => l.PricePerUnit > top).Take(terraced ? 2 : Math.Min(2, 11 - below.Length)))
            Competitor(l);
        ImGui.EndTable();
    }

    /// <summary>One line of the Board card's ladder: a (collapsed) competitor, or one of your terraces (1-based).</summary>
    private readonly record struct LadderLine(MarketListing? Them, int Terrace);

    /// <summary>How many ladder lines the Board card shows before it scrolls: the half line hints at more.</summary>
    private const float LadderVisibleLines = 7.5f;
    private const float LadderCustomLines = 3.5f;

    /// <summary>
    /// The Board card's ladder, <paramref name="width"/> wide: every competitor in price order (identical ones collapsed,
    /// those under your Floor in amber) with your terraces interleaved on a subtle fill and their terrace as a chip.
    /// Scrolls past <see cref="LadderVisibleLines"/> lines.
    /// </summary>
    private void DrawBoardLadder(Figure f, float width, float maxLines)
    {
        var mine = f.Mine;
        var competitors = Collapsed(f);
        Rung[] yours = f.Yours is { Length: > 0 } rungs ? rungs : [new Rung(mine.UnitPrice.Value, mine.Quantity)];
        var terraced = yours.Length > 1;
        var floor = yours[0].Price;
        var lines = new List<LadderLine>(competitors.Length + yours.Length);
        var next = 0;
        for (var t = 0; t < yours.Length; t++)
        {
            while (next < competitors.Length && competitors[next].PricePerUnit <= yours[t].Price) lines.Add(new(competitors[next++], 0));
            lines.Add(new(null, t + 1));
        }
        while (next < competitors.Length) lines.Add(new(competitors[next++], 0));

        var s = ImGuiHelpers.GlobalScale;
        var world = WorldColumn;
        var row = ImGui.GetTextLineHeight() + (2 * ImGui.GetStyle().CellPadding.Y);
        var shown = lines.Count > maxLines ? maxLines : lines.Count;
        if (!ImGui.BeginTable("board-ladder", world ? 4 : 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY,
                new Vector2(width, (shown * row) + (2 * s)))) return;
        ImGui.TableSetupColumn("price", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("qty", ImGuiTableColumnFlags.WidthFixed);
        if (world) ImGui.TableSetupColumn("world", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("who", ImGuiTableColumnFlags.WidthStretch);
        var home = f.Home ?? homeWorld;
        DalamudVirtualizedRows.Draw(lines, (line, _) =>
        {
            ImGui.TableNextRow();
            var them = line.Them;
            var price = them is null ? yours[line.Terrace - 1].Price : them.PricePerUnit;
            if (them is null)
            {
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(QuartermasterPalette.Run with { W = .11f }));
                ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Info);
            }
            ImGui.TableNextColumn();
            var text = $"{price:N0}";
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
            if (them is not null && price < floor) ImGui.TextColored(QuartermasterPalette.Amber, text);
            else ImGui.TextUnformatted(text);
            ImGui.TableNextColumn();
            var qty = $"×{(them?.Quantity ?? (terraced ? yours[line.Terrace - 1].Units : mine.Quantity))}";
            if (them is null) ImGui.TextUnformatted(qty); else ImGui.TextDisabled(qty);
            if (world)
            {
                ImGui.TableNextColumn();
                if (them is null) ImGui.TextUnformatted(home); else ImGui.TextDisabled(them.WorldName);
            }
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(them?.RetainerName ?? "yours");
            if (them is null)
            {
                if (terraced) Chip($"T{line.Terrace}");
                ImGui.PopStyleColor();
            }
        });
        ImGui.EndTable();
    }

    /// <summary>A small filled tag after the last item, such as a terrace number.</summary>
    private static void Chip(string label)
    {
        var s = ImGuiHelpers.GlobalScale;
        ImGui.SameLine(0, 4 * s);
        var origin = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(label);
        var pad = 3 * s;
        ImGui.Dummy(new Vector2(size.X + (2 * pad), size.Y));
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + new Vector2(size.X + (2 * pad), size.Y), ImGui.GetColorU32(QuartermasterPalette.Run with { W = .22f }), 2 * s);
        draw.AddText(origin + new Vector2(pad, 0), ImGui.GetColorU32(QuartermasterPalette.Info), label);
    }

    /// <summary>Whether a Market cell shows the item focused in the Terracing panel.</summary>
    private bool IsFocused(Figure f) => focused == new ItemKey(f.Mine.ItemId, ListingRetainerProjection.Quality(f.Mine));

    /// <summary>Focuses and selects a Market cell's item in the Terracing panel's item table and opens the panel.</summary>
    private void Focus(Figure f)
    {
        if (!f.Mine.UnitPrice.IsKnown) return;
        focusedWho = f.Who;
        FocusRow(new ItemKey(f.Mine.ItemId, ListingRetainerProjection.Quality(f.Mine)), select: true, scroll: true);
        TerracingOpen = true;
    }

    /// <summary>The draft-derived facts of the focused item, recomputed only when the draft changes.</summary>
    private sealed record ItemState(ListingPlanDraft Draft, int Version, uint ItemId, ItemQualityPolicy Quality, int Largest,
        bool LayoutApplies, ListingItemTerraceOverride? Override);

    private ItemState State(uint itemId, ItemQualityPolicy quality)
    {
        var draft = session.Draft!;
        if (itemState is { } known && ReferenceEquals(known.Draft, draft) && known.Version == session.Version &&
            known.ItemId == itemId && known.Quality == quality) return known;
        var surfaces = session.TerraceSurfaces(itemId, quality);
        return itemState = new ItemState(draft, session.Version, itemId, quality,
            surfaces.Count == 0 ? 0 : surfaces.Max(s => s.Surface.Slots),
            surfaces.Any(s => s.Surface.Retainers.Count(r => r.Slots > 0) > 1),
            session.ItemTerrace(itemId, quality));
    }

    /// <summary>A thin rule across a card's inner width.</summary>
    internal static void Divider(float width)
    {
        var s = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, 7 * s));
        ImGui.GetWindowDrawList().AddLine(origin + new Vector2(0, 3 * s), origin + new Vector2(width, 3 * s), TerraceEditor.InsetBorder);
    }
}
