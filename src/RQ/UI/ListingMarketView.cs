using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.FFXIV.Filtering;
using RQ.Domain;
using RQ.Interop;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

// A display-only projection. Only DrawToolbar schedules reads; notifications never drive the game.
internal sealed class ListingMarketView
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
    // The Market cell the Terracing panel shows: a character's item, kept across market refreshes while it is still listed.
    private (ulong Who, MarketPair Pair)? selected;
    private Figure? selectedFigure;
    private int rebuilds;
    private ItemState? itemState;
    private ItemPreview? preview;
    private string homeWorld = "";
    private string input = "";
    // Listed unit prices per (retainer, item), for the item card's reprice count.
    private readonly Dictionary<(ulong, MarketPair), List<int>> observed = [];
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

    internal void DrawToolbar(QuartermasterRuntimeSnapshot runtime, IReadOnlyList<ListingRetainerRow> rows)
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
        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh market")) { force = true; Interlocked.Exchange(ref dirty, 1); }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(145);
        if (ImGui.BeginCombo("##market-scope", snapshot?.Scopes.FirstOrDefault(s => s.Key == snapshot.Key)?.Label
            ?? preference ?? (snapshot?.Error == null ? "…" : "No data")))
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
        if (oldest > 0) { ImGui.SameLine(); ImGui.TextDisabled(Age(oldest) + " ago"); }
        homeWorld = runtime.Owner.HomeWorldName;
    }

    private static string Age(long stamp)
    {
        var mins = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp) / 60000);
        return mins < 60 ? $"{mins}m" : $"{mins / 60}h";
    }

    private static ulong Who(OwnerScope character) => character.LocalContentId ?? 0;

    private void Rebuild(QuartermasterRuntimeSnapshot runtime, IReadOnlyList<ListingRetainerRow> rows)
    {
        slots.Clear(); summaries.Clear(); aggregate.Clear(); observed.Clear();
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
                if (slot.Listing is not { UnitPrice.IsKnown: true } listing || !seen.Add(listing)) continue;
                var pair = Pair(listing);
                if (!ladders.TryGetValue((who, pair), out var ladder)) ladders[(who, pair)] = ladder = [];
                ladder[listing.UnitPrice.Value] = ladder.GetValueOrDefault(listing.UnitPrice.Value) + listing.Quantity;
                if (!observed.TryGetValue((row.RetainerId, pair), out var prices)) observed[(row.RetainerId, pair)] = prices = [];
                prices.Add((int)Math.Min(listing.UnitPrice.Value, int.MaxValue));
            }
        }
        var verdicts = new Dictionary<(ulong, MarketPair), Figure>();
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
        rebuilds++;
        // The selection follows the rebuilt figures and clears once its item is no longer listed on that character.
        selectedFigure = selected is { } pick && verdicts.TryGetValue(pick, out var current) ? current : null;
        if (selectedFigure is null) selected = null;
    }

    internal Figure? Summary(ListingRetainerRow r) => summaries.GetValueOrDefault(r.RetainerId);
    internal Figure? Slot(ListingSlotView s) => slots.GetValueOrDefault(s);
    internal void DrawSlot(ListingSlotView s) => DrawCell(Slot(s), null, null);
    internal void DrawSummary(ListingRetainerRow r, Action expand) =>
        DrawCell(Summary(r), aggregate.Contains(r.RetainerId) ? expand : null, $"quartermaster.listings.market.retainer.{r.RetainerId}");
    private void DrawCell(Figure? f, Action? expand, string? bridgeId)
    {
        if (f == null) return;
        ImGui.BeginGroup();
        ImGui.TextColored(QuartermasterPalette.Tone(f.Tone), f.Text);
        if (f.Note is { } note)
        {
            ImGui.SameLine(0, 4);
            ImGui.TextColored(QuartermasterPalette.Info, note);
        }
        ImGui.EndGroup();
        void Open()
        {
            expand?.Invoke();
            Select(f);
        }
        if (ImGui.IsItemClicked()) Open();
        if (bridgeId is not null && f.Mine.UnitPrice.IsKnown)
            Registry?.RegisterLastItem(bridgeId, $"Select {f.Mine.ItemName} in the Terracing panel (opens it)",
                AgentBridgeUiControlKind.Reveal, true, IsSelected(f), f.Note is null ? f.Text : $"{f.Text} {f.Note}", Open);
        if (ImGui.IsItemHovered())
        {
            if (f.Reason != null) ImGui.SetTooltip(f.Reason);
            else if (f.Mine.UnitPrice.IsKnown)
            {
                // The game theme's translucent popup background lets the panes behind bleed through the ladder.
                ImGui.SetNextWindowBgAlpha(1f);
                ImGui.BeginTooltip();
                DrawLadder(f, f.Mine, 0);
                ImGui.EndTooltip();
            }
        }
        if (f.Timestamp is > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - f.Timestamp > 600000)
        { ImGui.SameLine(); ImGui.TextDisabled(Age(f.Timestamp.Value)); }
    }

    /// <summary>
    /// Shared by the hover tooltip and the Terracing panel's item card: competitors in price order with every one of your
    /// terraces on that character interleaved (blue), a competitor at one of your prices above it; up to eleven at or under
    /// your Floor, up to eleven inside your span, and up to two above your top terrace. With a <paramref name="width"/> it
    /// is the card's ladder: no title line, your rows on a subtle fill with their terrace as a chip.
    /// </summary>
    private void DrawLadder(Figure f, ListingRow mine, float width)
    {
        var pair = Pair(mine);
        var card = width > 0;
        if (!card)
        {
            var age = f.Timestamp is > 0 ? " · " + Age(f.Timestamp.Value) + " ago" : "";
            ImGui.TextDisabled($"{mine.ItemName} {(pair.Hq ? "HQ" : "NQ")} · {snapshot?.Label}{age}");
        }
        var world = snapshot?.Scopes.FirstOrDefault(s => s.Key == snapshot.Key)?.Kind != "world";
        if (!ImGui.BeginTable("ladder", world ? 4 : 3, card ? ImGuiTableFlags.SizingFixedFit : ImGuiTableFlags.None,
                card ? new Vector2(width, 0) : Vector2.Zero)) return;
        if (card)
        {
            ImGui.TableSetupColumn("price", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("qty", ImGuiTableColumnFlags.WidthFixed);
            if (world) ImGui.TableSetupColumn("world", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("who", ImGuiTableColumnFlags.WidthStretch);
        }
        void Price(string price)
        {
            ImGui.TableNextColumn();
            if (card) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(price).X));
            ImGui.TextUnformatted(price);
        }
        void Row(string price, string qty, string where, string who)
        {
            ImGui.TableNextRow(); Price(price);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(qty);
            if (world) { ImGui.TableNextColumn(); ImGui.TextUnformatted(where); }
            ImGui.TableNextColumn(); ImGui.TextUnformatted(who);
        }
        void Competitor(MarketListing l) => Row($"{l.PricePerUnit:N0}", $"×{l.Quantity}", l.WorldName, l.RetainerName);
        Rung[] yours = f.Yours is { Length: > 0 } rungs ? rungs : [new Rung(mine.UnitPrice.Value, mine.Quantity)];
        var terraced = yours.Length > 1;
        var floor = yours[0].Price;
        var top = yours[^1].Price;
        var below = f.Competitors.Where(l => l.PricePerUnit <= floor).Take(11).ToArray();
        var inside = terraced ? f.Competitors.Where(l => l.PricePerUnit > floor && l.PricePerUnit <= top).ToArray() : [];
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
            var qty = $"×{(terraced ? yours[t].Units : mine.Quantity)}";
            if (!card) Row($"{yours[t].Price:N0}", qty, home, terraced ? $"yours · T{t + 1}" : "yours");
            else
            {
                Row($"{yours[t].Price:N0}", qty, home, "yours");
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(QuartermasterPalette.Run with { W = .11f }));
                if (terraced) Chip($"T{t + 1}");
            }
            ImGui.PopStyleColor();
        }
        foreach (var l in f.Competitors.Where(l => l.PricePerUnit > top).Take(terraced ? 2 : Math.Min(2, 11 - below.Length)))
            Competitor(l);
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

    private bool IsSelected(Figure f) => selected == (f.Who, Pair(f.Mine));

    /// <summary>Selects a Market cell's item for the Terracing panel and opens the panel.</summary>
    private void Select(Figure f)
    {
        if (!f.Mine.UnitPrice.IsKnown) return;
        var key = (f.Who, Pair(f.Mine));
        if (selected != key) input = "";
        selected = key;
        selectedFigure = f;
        TerracingOpen = true;
    }

    /// <summary>The draft-derived facts of the selected item, recomputed only when the draft changes.</summary>
    private sealed record ItemState(ListingPlanDraft Draft, int Version, uint ItemId, ItemQualityPolicy Quality, int Count, int Current,
        IReadOnlyList<(OwnerScope Character, TerraceCharacterSurface Surface)> Surfaces, int Largest, bool LayoutApplies,
        bool Diverges, ListingItemTerraceOverride? Override, PriceTerraceSpec? Effective, bool PlanTerraced);

    /// <summary>The selected item's preview at one Floor: each character's staircase, and what Set would change.</summary>
    private sealed record ItemPreview(ItemState State, int Rebuilds, int Floor,
        TerraceResolution Resolution, (string Name, PriceTerrace[] Steps)[] Characters, int High, int Reprice, int Listed, int Total);

    private ItemState State(uint itemId, ItemQualityPolicy quality)
    {
        var draft = session.Draft!;
        if (itemState is { } known && ReferenceEquals(known.Draft, draft) && known.Version == session.Version &&
            known.ItemId == itemId && known.Quality == quality) return known;
        var surfaces = session.TerraceSurfaces(itemId, quality);
        return itemState = new ItemState(draft, session.Version, itemId, quality,
            draft.Assignments.Where(a => a.ItemId == itemId && a.Quality == quality).Sum(a => a.ListingCount),
            ListingPlanCatalog.ItemFloor(draft.Assignments, itemId, quality),
            surfaces, surfaces.Count == 0 ? 0 : surfaces.Max(s => s.Surface.Slots),
            surfaces.Any(s => s.Surface.Retainers.Count(r => r.Slots > 0) > 1),
            session.TerraceDiverges(itemId, quality), session.ItemTerrace(itemId, quality),
            session.EffectiveTerrace(itemId, quality), draft.DefaultTerrace is { IsFlat: false });
    }

    private ItemPreview Preview(ItemState state, MarketPair pair, int floor)
    {
        if (preview is { } known && ReferenceEquals(known.State, state) && known.Rebuilds == rebuilds && known.Floor == floor) return known;
        var surfaces = state.Surfaces;
        var resolution = PriceTerracePlanner.Resolve(floor, state.Effective, state.Largest);
        var prices = PriceTerracePlanner.Materialize(floor, state.Effective, surfaces.Select(s => s.Surface).ToArray());
        var characters = new List<(string, PriceTerrace[])>(surfaces.Count);
        for (var c = 0; c < surfaces.Count; c++)
        {
            var steps = prices[c].SelectMany(r => r).GroupBy(p => p).OrderBy(g => g.Key)
                .Select(g => new PriceTerrace(g.Key, g.Count())).ToArray();
            if (steps.Length > 0) characters.Add((surfaces[c].Character.CharacterName, steps));
        }
        var high = prices.SelectMany(c => c).SelectMany(r => r).DefaultIfEmpty(floor).Max();
        // What Set would change against what is listed now: per retainer, listed slots whose price is not among its targets.
        int reprice = 0, listed = 0;
        for (var c = 0; c < surfaces.Count; c++)
            for (var r = 0; r < surfaces[c].Surface.Retainers.Count; r++)
            {
                var listedPrices = observed.GetValueOrDefault((surfaces[c].Surface.Retainers[r].RetainerId, pair)) ?? [];
                var target = prices[c][r].GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
                var matches = listedPrices.GroupBy(p => p).Sum(g => Math.Min(g.Count(), target.GetValueOrDefault(g.Key)));
                listed += listedPrices.Count;
                reprice += Math.Min(listedPrices.Count, prices[c][r].Length) - matches;
            }
        return preview = new ItemPreview(state, rebuilds, floor, resolution, [.. characters], high,
            reprice, listed, surfaces.Sum(s => s.Surface.Slots));
    }

    /// <summary>
    /// The Terracing panel's item card body: the selected item's header and ladder, its Floor with Set, the Profile choice,
    /// the Custom fields and curve, each character's staircase, and what Set would change. Empty without a selection.
    /// </summary>
    internal void DrawSelectedItem(float width)
    {
        if (selectedFigure is not { } f || session.Draft is null)
        {
            ImGui.TextDisabled("Select a Market cell");
            return;
        }
        var s = ImGuiHelpers.GlobalScale;
        var listed = f.Mine;
        var pair = Pair(listed);
        var age = f.Timestamp is > 0 ? Age(f.Timestamp.Value) + " ago" : null;
        TerraceEditor.CardHeader($"{listed.ItemName} {(pair.Hq ? "HQ" : "NQ")}",
            string.Join(" · ", new[] { snapshot?.Label, age }.Where(p => !string.IsNullOrEmpty(p))), width);
        ImGui.Dummy(new Vector2(0, 2 * s));
        DrawLadder(f, listed, width);

        var itemId = pair.ItemId;
        var quality = ListingRetainerProjection.Quality(listed);
        var state = State(itemId, quality);
        var typed = ListingPlanInput.Commit(input, ListingPlanInput.MaxUnitPrice);
        // Previews follow what is typed; an empty input means the item's current Floor.
        var floor = typed > 0 ? typed : state.Current > 0 ? state.Current : (int)Math.Clamp(listed.UnitPrice.Value, 1, ListingPlanInput.MaxUnitPrice);
        var terraced = !PriceTerracePlanner.Resolve(floor, state.Effective, state.Largest).IsFlat;
        Divider(width);
        // An item the plan holds no slots of has no price to set, only its terracing profile to choose ahead of time.
        if (state.Count > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(terraced ? $"Floor ({state.Count} slots)" : $"All {state.Count} slots");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(96 * s);
            var enter = ImGui.InputTextWithHint("##all-slots-price", state.Current > 0 ? state.Current.ToString("N0") : string.Empty, ref input, 16,
                ImGuiInputTextFlags.EnterReturnsTrue);
            Registry?.RegisterLastAction("quartermaster.listings.market.floor", "Floor price to Set for this item (gil); empty uses the current Floor",
                AgentBridgeUiControlKind.Input, true, false, input,
                new AgentBridgeActionArgumentSchema([new("price", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 1, Maximum: ListingPlanInput.MaxUnitPrice)]),
                arguments =>
                {
                    var value = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("price", out var p) && p.TryGetInt32(out var v)
                        ? Math.Clamp(v, 1, ListingPlanInput.MaxUnitPrice) : 0;
                    input = value > 0 ? value.ToString(CultureInfo.InvariantCulture) : string.Empty;
                    return AgentBridgeUiActionResult.Ok(value == 0 ? "Floor input cleared." : $"Floor input is {value:N0}.");
                });
            ImGui.SameLine();
            var set = UiLayout.PrimaryButton("Set##item-floor-set");
            int Apply()
            {
                var value = ListingPlanInput.Commit(input, ListingPlanInput.MaxUnitPrice) is > 0 and var v ? v
                    : ListingPlanCatalog.ItemFloor(session.Draft?.Assignments ?? [], itemId, quality);
                // Every character's slots of the item move together: the Floor and, when terraced, the staircase above it.
                var changed = value > 0 ? session.SetItemFloorWithTerrace(itemId, quality, value) : -1;
                if (changed >= 0) input = string.Empty;
                return changed;
            }
            Registry?.RegisterLastAction("quartermaster.listings.market.set", "Set the item's Floor and write its terraced prices into the plan",
                AgentBridgeUiControlKind.Button, true, false, floor.ToString("N0"), null,
                _ => Apply() is >= 0 and var changed ? AgentBridgeUiActionResult.Ok($"{changed} slot prices changed.")
                    : AgentBridgeUiActionResult.Fail("No Floor to set."));
            if (enter || set)
            {
                Apply();
                state = State(itemId, quality);
                floor = state.Current > 0 ? state.Current : floor;
            }
        }

        string[] options = state.PlanTerraced ? ["Plan default", "Custom", "Flat"] : ["Flat", "Custom"];
        var over = state.Override;
        var choice = over?.Spec is not null ? "Custom" : over?.ForceFlat == true || !state.PlanTerraced ? "Flat" : "Plan default";
        void Choose(string option)
        {
            switch (option)
            {
                case "Custom":
                    if (session.ItemTerrace(itemId, quality)?.Spec is null)
                        session.SetItemTerraceOverride(itemId, quality, session.Draft?.DefaultTerrace?.Copy() ?? new PriceTerraceSpec());
                    break;
                case "Flat":
                    // Flat under a Flat plan default is simply inheriting it.
                    session.SetItemTerraceOverride(itemId, quality, null, forceFlat: session.Draft?.DefaultTerrace is { IsFlat: false });
                    break;
                default:
                    session.SetItemTerraceOverride(itemId, quality, null);
                    break;
            }
        }
        ImGui.Dummy(new Vector2(0, 2 * s));
        TerraceEditor.RowLabel(state.Diverges ? "Profile · custom slots" : "Profile", width, TerraceEditor.SegmentWidth(options));
        if (TerraceEditor.Segment("terrace-profile", options, Array.IndexOf(options, choice)) is { } chosen) Choose(options[chosen]);
        Registry?.RegisterLastAction("quartermaster.listings.market.terrace-profile", "How this item terraces",
            AgentBridgeUiControlKind.Select, true, false, string.Join(" | ", options.Select(o => o == choice ? $"[{o}]" : o)),
            new AgentBridgeActionArgumentSchema([new("profile", AgentBridgeActionArgumentKind.Enum, AllowedValues: options)]),
            arguments =>
            {
                var name = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("profile", out var p) ? p.GetString() : null;
                if (options.FirstOrDefault(o => string.Equals(o, name, StringComparison.OrdinalIgnoreCase)) is not { } option)
                    return AgentBridgeUiActionResult.Fail($"Profile is one of {string.Join(", ", options)}.");
                Choose(option);
                return AgentBridgeUiActionResult.Ok($"{option} chosen; Set writes it into the plan.");
            });

        state = State(itemId, quality);
        if (state.Override?.Spec is { } custom)
        {
            itemEditor.Sync((itemId, quality), custom, spec => session.SetItemTerraceOverride(itemId, quality, spec), floor, state.Largest);
            ImGui.Dummy(new Vector2(0, 2 * s));
            itemEditor.DrawFields(Registry, width);
            var n = itemEditor.Resolution.Terraces;
            itemEditor.DrawShape(n, state.Largest, width, Registry);
            if (n > 1) itemEditor.DrawRoundingAndLayout(state.LayoutApplies, width, Registry);
            state = State(itemId, quality);
        }
        if (state.Surfaces.Count == 0) return;
        var view = Preview(state, pair, floor);
        if (!view.Resolution.IsFlat)
            foreach (var (name, steps) in view.Characters)
            {
                ImGui.Dummy(new Vector2(0, 2 * s));
                if (view.Characters.Length > 1) ImGui.TextDisabled(name);
                TerraceEditor.DrawStairChart(steps, floor, view.High, width);
                TerraceEditor.DrawStepsText(steps, true, width, ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
            }
        if (view.Listed == 0) return;
        if (view.Reprice == 0) ImGui.TextColored(QuartermasterPalette.Green, $"Matches all {view.Listed} listed slots");
        else ImGui.TextColored(QuartermasterPalette.Info, $"Reprices {view.Reprice} of {view.Total} slots");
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
