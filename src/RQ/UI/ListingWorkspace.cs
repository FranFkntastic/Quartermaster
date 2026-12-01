using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Inputs;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Tables;
using Franthropy.Dalamud.UI.Windows;
using Franthropy.FFXIV.Filtering;
using RQ.Automation;
using RQ.Domain;
using RQ.Planning;
using RQ.Runtime;

namespace RQ.UI;

internal sealed record ListingAddChoice(uint ItemId, string ItemName, ItemQualityPolicy Quality);

internal sealed class ListingWorkspace
{
    private readonly WorkbenchState workbench;
    private readonly ListingNavigationCoordinator navigation;
    private readonly AgentBridgeUiReviewRegistry registry;
    private readonly ListingPlanDraftSession session;
    private readonly Func<QuartermasterRuntimeSnapshot> runtimeSnapshots;
    private readonly Func<string, int, IReadOnlyList<ItemChoice>> searchItems;
    private const float RunPaneMinWidth = 240;
    private const float RunPaneDefaultFraction = .40f;
    private const float RetainerListMinWidth = 540;
    private const float SplitterWidth = 6;
    private const float SlotsColumnWidth = 140;
    private const float StateColumnWidth = 200;
    private const int StateColumn = 2;
    private const float BulkUnitsWidth = 46;
    private const float BulkPriceWidth = 84;
    private const float BulkItemMinWidth = 120;
    private readonly Func<uint, bool?> listability;
    private readonly RetainerRefreshCoordinator refresh;
    private readonly MarketRunPane runPane;
    private readonly PlacementMatrix<(uint ItemId, ItemQualityPolicy Quality)> placement;
    private bool placementView;
    private Guid? renamingPlanId;
    private string renameText = string.Empty;
    private string? renameIssue;
    private bool renameFocusRequested;
    private readonly Dalamud.Plugin.Services.IPluginLog log;
    private bool openFirstRegistered;
    private bool runSelectedRegistered;
    // The snapshot the retainer table draws against, for its per-row restock buttons.
    private QuartermasterRuntimeSnapshot? tableRuntime;
    private string? duplicateRowsWarned;
    private readonly DalamudTableProjection<ListingRetainerRow> retainerTable;
    private readonly DalamudTableProjection<ListingSlotView> slotTable;
    private readonly DalamudTableProjection<ListingSlotView> slotsWithoutMarket;
    internal RQ.Interop.ComplicatedMarketBoardItemClient? ItemClient { get; set; }
    private string? itemOpenStatus;
    private IReadOnlyList<ListingRetainerRow> projection = [];
    /// <summary>The logged-in character when it is not the shared plan's owner: its unlabelled rows list on it, not on the owner.</summary>
    private OwnerScope? hubCharacter;
    private IReadOnlySet<ulong> dirtyRetainers = new HashSet<ulong>();
    private readonly Dictionary<string, IReadOnlyList<ItemChoice>> catalogs = [];
    private readonly Dictionary<ulong, (string Query, long Revision, IReadOnlyList<DalamudSuggestion<ListingAddChoice>> Values)> choiceCache = [];
    private IReadOnlyList<DalamudSuggestion<ListingAddChoice>> choices = [];
    private ulong drawingRetainerId;
    private IReadOnlyList<ListingSlotView> drawingSlots = [];
    private IReadOnlyList<MarketRunPullListing> drawingPulls = [];
    private ListingPlanDraft? previousDraft;
    private bool refreshStartedHere;
    private float? runPaneWidth;
    // Listings this run posts per retainer: from its character's own stock, and courier-fed.
    private Dictionary<ulong, (int Local, int Courier)> toList = [];
    // Character strip filter (null shows every character), collapsed character sections and opened unused retainers.
    private ulong? characterFilter;
    private readonly HashSet<ulong> collapsedCharacters = [];
    private readonly HashSet<ulong> unusedShown = [];
    // True while rows sit under a character header or filter: the row then needs no "Character · " prefix.
    private bool plainRetainerNames;
    // Slot selection belongs to one expanded retainer at a time and is keyed by stable slot identity.
    private readonly TableSelectionModel<ListingSlotKey> slotSelection = new();
    private ulong? slotRetainerId;
    private readonly DalamudSuggestionInputState bulkItemInput = new();
    private string? bulkUnits;
    private string? bulkPrice;
    private ListingMarketView? market;
    internal ListingMarketView? Market
    {
        get => market;
        set { market = value; if (value is not null) value.Registry = registry; }
    }
    private readonly TerraceEditor planTerraceEditor = new("plan", planLevel: true);
    // The Terracing panel's content height last frame (it fits its content up to a cap), and the plan card's derived facts.
    private float terracePanelContent;
    private PlanTerraceFacts? planTerraceFacts;
    private sealed record PlanTerraceFacts(ListingPlanDraft Draft, int Version, IReadOnlyList<(string Name, int Floor, int Slots)> Samples,
        int Inheriting, bool ApplyChanges, bool LayoutApplies);
    private bool TerracingOpen
    {
        get => Market?.TerracingOpen ?? false;
        set { if (Market is { } view) view.TerracingOpen = value; }
    }
    private readonly CourierSession? courier;
    // Other characters opened on a plan before any slot lists there, by plan; a character with planned slots always shows.
    private readonly Dictionary<Guid, List<OwnerScope>> openedCharacters = [];
    private int openedVersion;
    private (long Planning, int Draft, int Opened) projectionKey = (-1, -1, -1);
    // Per retainer row: the projection and roster its character is evaluated against (the owner's live ones, or another
    // character's last observed ones).
    private Dictionary<ulong, (BrowserProjection Browser, IReadOnlySet<ulong> Current)> rowContext = [];
    private void OpenItem(uint id) => itemOpenStatus = ItemClient?.Open(id);

    public ListingWorkspace(WorkbenchState workbench, ListingNavigationCoordinator navigation,
        AgentBridgeUiReviewRegistry registry, ListingPlanDraftSession session,
        Func<string, int, IReadOnlyList<ItemChoice>> searchItems, Func<uint, bool?> listability,
        RetainerRefreshCoordinator refresh, MarketRunPane runPane, Dalamud.Plugin.Services.IPluginLog log,
        Func<QuartermasterRuntimeSnapshot> runtimeSnapshots, CourierSession? courier = null)
    {
        this.log = log;
        this.courier = courier;
        runPane.Courier = courier;
        this.runtimeSnapshots = runtimeSnapshots;
        this.workbench = workbench; this.navigation = navigation; this.registry = registry; this.session = session;
        this.searchItems = searchItems; this.listability = listability; this.refresh = refresh; this.runPane = runPane;
        placement = new("quartermaster.listings.placement", "Spare", registry);
        runPane.OpenItem = OpenItem;
        runPane.OpenPlacement = OpenPlacement;
        runPane.Registry = registry;
        retainerTable = new(
        [
            new("Retainer", 1, r => r.Label, r => r.Label,
                Flags: ImGuiTableColumnFlags.WidthStretch,
                Draw: r => ImGui.TextUnformatted($"{(workbench.IsListingExpanded(r.RetainerId) ? "v" : ">")} {(plainRetainerNames ? r.RetainerName : r.Label)}{(dirtyRetainers.Contains(r.RetainerId) ? " *" : string.Empty)}"), Id: "retainer"),
            new("Slots", SlotsColumnWidth, r => (r.PlannedSlots + r.UnplannedSlots).ToString(),
                r => r.PlannedSlots + r.UnplannedSlots, Draw: DrawSlots, Id: "slots", SelectionTargetFraction: 1),
            // No row target here: the open-in-game icon sits in this cell.
            // Never hideable: the open-in-game icon and its bridge control are drawn here.
            new("State", StateColumnWidth, r => r.State.Text, r => r.State.Rank,
                Flags: ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoHide,
                Draw: DrawRetainerState, Id: "state"),
            new("Market", 145, r => Market?.Summary(r)?.Text ?? "", r => Market?.Summary(r)?.Sort ?? (4, 0, 0m),
                Draw: r => Market?.DrawSummary(r, () => workbench.ExpandListing(r.RetainerId)), Id: "market"),
        ], DalamudTableSelection<ListingRetainerRow>.Single(
            r => r.RetainerId == workbench.SelectedListingRetainerId,
            r => workbench.ToggleListing(r.RetainerId)));
        DalamudTableColumn<ListingSlotView>[] slotColumns =
        [
            new("##select", 22, _ => string.Empty, Flags: ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoHeaderLabel,
                Draw: DrawSlotCheck, Id: "select"),
            new("#", 24, s => s.Number.ToString(), Draw: s => SlotCell(s, () => RightText(s.Number > 0 ? s.Number.ToString() : string.Empty, true)),
                Id: "number", SelectionTargetFraction: 1),
            new("Planned", 1, s => s.Assignment?.ItemName ?? "Free", Flags: ImGuiTableColumnFlags.WidthStretch,
                Draw: s => SlotCell(s, () => DrawSlotItem(s)), Id: "planned", SelectionTargetFraction: 1),
            new("Units", 42, s => s.Assignment?.QuantityPerListing.ToString() ?? string.Empty,
                Draw: s => SlotCell(s, () => RightText(s.Assignment is { } a ? ListingPlanInput.Display(a.QuantityPerListing, false) : string.Empty, Dim(s))),
                Id: "units", SelectionTargetFraction: 1),
            new("Unit price", 84, s => s.Assignment?.UnitPrice.ToString() ?? string.Empty,
                Draw: s => SlotCell(s, () => RightText(s.Assignment is { } a ? ListingPlanInput.Display(a.UnitPrice, true) : string.Empty, Dim(s))),
                Id: "price", SelectionTargetFraction: 1),
            new("Listed", 110, s => s.Listed.ToString(), Draw: s => SlotCell(s, () => DrawSlotListed(s)),
                Id: "listed", SelectionTargetFraction: 1),
            new("Market", 145, s => Market?.Slot(s)?.Text ?? "", Draw: s => Market?.DrawSlot(s), Id: "market"),
        ];
        var selection = DalamudTableSelection<ListingSlotView>.Single(
            s => slotRetainerId == drawingRetainerId && slotSelection.IsSelected(s.Key), ClickSlot);
        slotTable = new(slotColumns, selection);
        slotsWithoutMarket = new(slotColumns[..^1], selection);
    }

    private static Vector4 Color(ListingStateTone tone) => QuartermasterPalette.Tone(tone);

    private IReadOnlyList<ListingRetainerRow> Resolve(QuartermasterRuntimeSnapshot runtime)
    {
        if (session.Draft is not { } draft) return [];
        if (projectionKey != (runtime.PlanningRevision, session.Version, openedVersion))
        {
            var savedIds = ListingPlanCatalog.FindPlan(runtime.State, runtime.Owner, draft.PlanId)?.Assignments.Where(a => a.Enabled).Select(a => a.ItemId).ToHashSet() ?? [];
            var current = session.CurrentRetainerIds(runtime);
            // The logged-in character's retainers lead, unlabelled; on a shared plan it may not be the plan owner.
            hubCharacter = ListingPlanCatalog.SameCharacter(draft.Owner, runtime.Owner) ? null : runtime.Owner with { };
            var rows = (hubCharacter is null
                ? ListingRetainerProjection.Build(draft, runtime.Browser, current, listability, savedIds)
                : ListingRetainerProjection.Build(draft, runtime.Browser, current, listability, savedIds, hubCharacter)
                    .Select(row => row with { Character = null })).ToList();
            rowContext = rows.ToDictionary(r => r.RetainerId, _ => (runtime.Browser, current));
            // Another character's retainers follow the owner's, each labelled with that character; a plan that lists only
            // on its owner, with no other character opened, adds nothing.
            foreach (var character in ShownCharacters(runtime, draft))
            {
                var browser = courier?.Stock(runtime, character) ?? new BrowserProjection { Scopes = [], Items = [], Listings = [], Owner = character };
                var theirs = ListingPlanDraftSession.RetainerIds(runtime, character);
                foreach (var row in ListingRetainerProjection.Build(draft, browser, theirs, listability, savedIds, character,
                             CourierSession.Retainers(runtime, character)))
                {
                    if (!rowContext.TryAdd(row.RetainerId, (browser, theirs))) continue;
                    rows.Add(row);
                }
            }
            projection = rows;
            dirtyRetainers = session.DirtyRetainerIds();
            projectionKey = (runtime.PlanningRevision, session.Version, openedVersion);
        }
        return projection;
    }

    /// <summary>Other characters whose retainers this plan can list on: identified, not the courier carrier, with retainers.</summary>
    private IReadOnlyList<OwnerScope> ListableCharacters(QuartermasterRuntimeSnapshot runtime) => courier is null ? [] :
        courier.Characters(runtime).Where(c => !ListingPlanCatalog.SameCharacter(c, runtime.Owner) && !CourierSession.IsCarrier(runtime, c) &&
            CourierSession.Retainers(runtime, c).Count > 0).ToArray();

    /// <summary>Other characters whose stock may supply this plan: every other identified, non-carrier character.</summary>
    private IReadOnlyList<OwnerScope> SupplyCharacters(QuartermasterRuntimeSnapshot runtime) => courier is null ? [] :
        courier.Characters(runtime).Where(c => !ListingPlanCatalog.SameCharacter(c, session.Draft?.Owner ?? runtime.Owner) &&
            !CourierSession.IsCarrier(runtime, c)).ToArray();

    /// <summary>Characters other than the owner the draft has slots on, then those opened on it, each once.</summary>
    private IReadOnlyList<OwnerScope> ShownCharacters(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft)
    {
        var shown = new List<OwnerScope>();
        foreach (var character in draft.Assignments.Select(a => a.EffectiveOwner(draft.Owner))
                     .Concat(openedCharacters.GetValueOrDefault(draft.PlanId) ?? []))
            if (!ListingPlanCatalog.SameCharacter(character, runtime.Owner) && !shown.Any(known => ListingPlanCatalog.SameCharacter(known, character)))
                shown.Add(character);
        return shown;
    }

    private bool HasSlotsOn(ListingPlanDraft draft, OwnerScope character) =>
        draft.Assignments.Any(a => ListingPlanCatalog.SameCharacter(a.EffectiveOwner(draft.Owner), character));

    private void ToggleOpened(ListingPlanDraft draft, OwnerScope character)
    {
        if (!openedCharacters.TryGetValue(draft.PlanId, out var opened)) openedCharacters[draft.PlanId] = opened = [];
        if (opened.RemoveAll(known => ListingPlanCatalog.SameCharacter(known, character)) == 0) opened.Add(character with { });
        openedVersion++;
    }

    private (BrowserProjection Browser, IReadOnlySet<ulong> Current) Context(QuartermasterRuntimeSnapshot runtime, ListingRetainerRow row) =>
        rowContext.TryGetValue(row.RetainerId, out var context) ? context : (runtime.Browser, session.CurrentRetainerIds(runtime));

    public void Focus(QuartermasterRuntimeSnapshot runtime, ListingItemKey key)
    {
        session.Ensure(runtime);
        workbench.EnsureListingOwner(runtime.Owner);
        var rows = Resolve(runtime);
        var target = rows.FirstOrDefault(r => r.PlanRows.Any(a => a.Assignment.ItemId == key.ItemId && a.Assignment.Quality == key.Quality))
            ?? rows.FirstOrDefault(r => runtime.Browser.GetListings(BrowserScope.RetainerKey(r.RetainerId)).Any(l => l.ItemId == key.ItemId && ListingRetainerProjection.Quality(l) == key.Quality));
        if (target is null) return;
        // A focused retainer is never left behind a character filter or a collapsed section.
        var character = CharacterKey(RowCharacter(runtime, target));
        if (characterFilter is { } filter && filter != character) characterFilter = null;
        collapsedCharacters.Remove(character);
        Select(target.RetainerId);
        workbench.ExpandListing(target.RetainerId);
        workbench.ListingFilterState.SetExpression(string.Empty);
        workbench.HighlightedListingItem = key;
        workbench.ScrollToListingRetainer = true;
        workbench.ScrollToListingDetail = key;
    }

    private void Select(ulong? id)
    {
        workbench.SelectedListingRetainerId = id;
        workbench.HighlightedListingItem = null;
    }

    public unsafe void Draw(QuartermasterRuntimeSnapshot runtime, FrameTimings timings)
    {
        workbench.EnsureListingOwner(runtime.Owner);
        if (!runtime.Owner.HasStableIdentity || session.Draft is null) return;
        if (!ReferenceEquals(previousDraft, session.Draft))
        { catalogs.Clear(); choiceCache.Clear(); itemOpenStatus = null; ResetSlots(null); }
        previousDraft = session.Draft;
        DrawPlanHeader(runtime, session.Draft);
        // Expansion moving to another retainer, or collapsing this one, ends the slot selection.
        if (slotRetainerId is { } slotRetainer && (!workbench.IsListingExpanded(slotRetainer) || workbench.SelectedListingRetainerId != slotRetainer))
            ResetSlots(null);
        // Statuses span both panes above them, so the panes' first rows stay level.
        // Only a failed item open speaks; a successful one is visible in CMB itself.
        if (itemOpenStatus is not null)
        {
            ImGui.PushTextWrapPos();
            ImGui.TextColored(Color(ListingStateTone.Amber), itemOpenStatus);
            ImGui.PopTextWrapPos();
        }
        timings.Section("listing projection");
        var all = Resolve(runtime);
        // Listings this run will post per retainer, drawn in the run pane's blue on the slot bar and State.
        toList = all.ToDictionary(r => r.RetainerId, r => runPane.RetainerToList(runtime, session, r.RetainerId));
        timings.Section("listing table");
        DrawRefresh(all.Count == 0);
        DrawNavigationStatus();
        if (placementView)
        {
            timings.Section("listing placement");
            DrawPlacement(runtime, DrawSearch(ImGui.GetContentRegionAvail().X));
            return;
        }
        Market?.Update(runtime, all);

        // The Terracing dock spans the window under both panes; the panes keep the rest.
        var avail = ImGui.GetContentRegionAvail();
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var dock = TerracingOpen ? TerracePanelHeight(avail.Y) : 0;
        var height = Math.Max(1, avail.Y - (dock > 0 ? dock + spacing : 0));
        var maxRunWidth = Math.Max(RunPaneMinWidth, avail.X - RetainerListMinWidth - SplitterWidth);
        var runWidth = Math.Clamp(runPaneWidth ?? avail.X * RunPaneDefaultFraction, RunPaneMinWidth, maxRunWidth);
        var listWidth = Math.Max(1, avail.X - runWidth - SplitterWidth);

        // Each pane opens with one frame-high control row, so the two tables' headers sit level.
        if (ImGui.BeginChild("RQMarketRetainers", new Vector2(listWidth, height), false))
        {
            var search = DrawRetainerToolbar();
            var visible = all.Where(r => characterFilter is null || CharacterKey(RowCharacter(runtime, r)) == characterFilter).Where(r => string.IsNullOrWhiteSpace(search) ||
                r.PlanRows.Any(a => a.Assignment.ItemName.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                Context(runtime, r).Browser.GetListings(BrowserScope.RetainerKey(r.RetainerId)).Any(l => l.ItemName.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
            // Filtering hides rows, not intent: neither focus nor expansions follow display indexes.
            if (ImGui.BeginChild("RQMarketRetainerList", Vector2.Zero, false))
                DrawRetainerList(runtime, all, visible, search);
            ImGui.EndChild();
        }
        ImGui.EndChild();

        ImGui.SameLine(0, 0);
        ImGui.InvisibleButton("##RQMarketSplitter", new Vector2(SplitterWidth, height));
        if (ImGui.IsItemHovered() || ImGui.IsItemActive()) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
        if (ImGui.IsItemActive()) runPaneWidth = Math.Clamp(runWidth - ImGui.GetIO().MouseDelta.X, RunPaneMinWidth, maxRunWidth);
        var splitterMin = ImGui.GetItemRectMin();
        var splitterMax = ImGui.GetItemRectMax();
        var splitterX = (splitterMin.X + splitterMax.X) / 2;
        ImGui.GetWindowDrawList().AddLine(new Vector2(splitterX, splitterMin.Y), new Vector2(splitterX, splitterMax.Y),
            ImGui.GetColorU32(ImGuiCol.Separator), 1);

        ImGui.SameLine(0, 0);
        timings.Section("market run pane");
        if (ImGui.BeginChild("RQMarketRun", new Vector2(runWidth, height), false))
            runPane.Draw(runtime, session, all, workbench.SelectedListingRetainerId);
        ImGui.EndChild();
        if (dock <= 0) return;

        timings.Section("terracing panel");
        var top = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(new Vector2(top.X, top.Y - (spacing / 2)), new Vector2(top.X + avail.X, top.Y - (spacing / 2)),
            ImGui.GetColorU32(ImGuiCol.Separator));
        if (ImGui.BeginChild("RQMarketTerracing", new Vector2(0, dock), false))
        {
            DrawTerracingPanel(session.Draft!);
            terracePanelContent = ImGui.GetCursorPosY() - spacing;
        }
        ImGui.EndChild();
    }

    /// <summary>The name search over planned and observed listings, <paramref name="width"/> wide; returns its text.</summary>
    private string DrawSearch(float width)
    {
        // Name-only search applies equally to drafts and observed items.
        var search = workbench.ListingFilterState.Expression;
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputTextWithHint("##ListingNameSearch", "Search listed or planned items", ref search, 160))
            workbench.ListingFilterState.SetExpression(search);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Search item names in both planned and observed listings.");
        return workbench.ListingFilterState.Expression;
    }

    /// <summary>The retainer pane's control row: the search box across it and the market scope at its right. Returns the search.</summary>
    private string DrawRetainerToolbar()
    {
        var scope = Market?.ScopeControlWidth() ?? 0;
        var search = DrawSearch(Math.Max(1, ImGui.GetContentRegionAvail().X - (scope > 0 ? scope + ImGui.GetStyle().ItemSpacing.X : 0)));
        if (Market is { } view)
        {
            ImGui.SameLine();
            view.DrawScopeControl();
        }
        return search;
    }

    /// <summary>
    /// The Terracing dock's height under both panes: its content's (as last drawn), never squeezing the panes below their
    /// control row, table header and about eight rows; scrolls beyond that.
    /// </summary>
    private float TerracePanelHeight(float available)
    {
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var cap = Math.Max(available - (ImGui.GetFrameHeightWithSpacing() * 10) - spacing, ImGui.GetFrameHeightWithSpacing() * 3);
        var wanted = terracePanelContent > 0 ? terracePanelContent : cap;
        return Math.Max(1, MathF.Floor(Math.Min(wanted, cap)));
    }

    /// <summary>The retainer table, grouped per character, with its detail rows.</summary>
    private void DrawRetainerList(QuartermasterRuntimeSnapshot runtime, IReadOnlyList<ListingRetainerRow> all,
        ListingRetainerRow[] visible, string search)
    {
        if (all.Count == 0) ImGui.TextDisabled("No retainers observed yet.");
        else if (visible.Length == 0) ImGui.TextDisabled($"No retainers match \"{search}\".");
        var spanRight = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        var clipMin = ImGui.GetWindowDrawList().GetClipRectMin();
        var clipMax = ImGui.GetWindowDrawList().GetClipRectMax();
        if (visible.Length > 0 && retainerTable.Begin("RQMarketRetainerTable",
            DalamudTableLayout.FitContent(DalamudTableLayout.DefaultFlags)))
        {
            try
            {
                DrawRetainerHeaderActions(runtime);
                var sections = Sections(runtime, session.Draft!, DistinctRetainers(retainerTable.Apply(visible, ImGui.TableGetSortSpecs())));
                // Character headers only once two or more characters are on screen; a single character stays a plain list.
                var grouped = sections.Count > 1;
                plainRetainerNames = grouped || characterFilter is not null;
                openFirstRegistered = false;
                runSelectedRegistered = false;
                tableRuntime = runtime;
                foreach (var section in sections)
                {
                    var key = CharacterKey(section.Character);
                    if (grouped)
                    {
                        DrawCharacterHeader(runtime, section, spanRight, clipMin, clipMax);
                        if (collapsedCharacters.Contains(key)) continue;
                    }
                    var rows = unusedShown.Contains(key) ? section.Used.Concat(section.Unused).ToArray() : section.Used;
                    for (var index = 0; index < rows.Count; index++)
                    {
                        var row = rows[index];
                        retainerTable.DrawSaneRow(rows, index, $"retainer:{row.RetainerId}");
                        if (!workbench.IsListingExpanded(row.RetainerId)) continue;
                        if (row.RetainerId == workbench.SelectedListingRetainerId && workbench.ScrollToListingRetainer)
                        { ImGui.SetScrollHereY(.1f); workbench.ScrollToListingRetainer = false; }
                        retainerTable.DrawDetailRow($"retainer:{row.RetainerId}", () => DrawDetail(runtime, row));
                    }
                    if (section.Unused.Count > 0) DrawUnusedToggle(section);
                }
            }
            finally { retainerTable.End(); }
        }
    }

    /// <summary>
    /// The retainer table header's own controls, drawn over its header row: Replan all as listed as a quiet link at the
    /// right of the State header (only while it would change something), and the column picker glyph at the right of the
    /// rightmost header.
    /// </summary>
    private void DrawRetainerHeaderActions(QuartermasterRuntimeSnapshot runtime)
    {
        var s = ImGuiHelpers.GlobalScale;
        var draw = ImGui.GetWindowDrawList();
        // The rightmost shown column, whatever order the columns were dragged into.
        var last = -1;
        var lastX = float.MinValue;
        for (var i = 0; i < retainerTable.ColumnCount; i++)
        {
            if ((ImGui.TableGetColumnFlags(i) & ImGuiTableColumnFlags.IsEnabled) == 0 || !ImGui.TableSetColumnIndex(i)) continue;
            if (ImGui.GetCursorScreenPos().X <= lastX) continue;
            lastX = ImGui.GetCursorScreenPos().X;
            last = i;
        }
        var glyph = FontAwesomeIcon.Columns.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var glyphSize = ImGui.CalcTextSize(glyph);
        ImGui.PopFont();
        var gap = 8 * s;

        var current = session.CurrentRetainerIds(runtime);
        if (session.CanReplanAll(runtime.Browser, current) && ImGui.TableSetColumnIndex(StateColumn))
        {
            const string label = "Replan all as listed";
            var at = ImGui.GetCursorScreenPos();
            var right = at.X + ImGui.GetContentRegionAvail().X - (last == StateColumn ? glyphSize.X + gap : 0);
            var size = ImGui.CalcTextSize(label);
            var position = new Vector2(Math.Max(at.X + ImGui.CalcTextSize("State").X + gap, right - size.X), at.Y);
            ImGui.SetCursorScreenPos(position);
            if (ImGui.InvisibleButton("##RQReplanAll", size)) session.ReplanAll(runtime.Browser, current);
            var color = ImGui.GetColorU32(QuartermasterPalette.Info);
            draw.AddText(position, color, label);
            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                draw.AddLine(position + new Vector2(0, size.Y), position + size, color);
            }
            registry.RegisterLastButton("quartermaster.listings.replan-all", label, true, () =>
            {
                var now = runtimeSnapshots();
                session.ReplanAll(now.Browser, session.CurrentRetainerIds(now));
            }, "Available");
        }

        if (last < 0 || !ImGui.TableSetColumnIndex(last)) return;
        var cell = ImGui.GetCursorScreenPos();
        var origin = new Vector2(cell.X + ImGui.GetContentRegionAvail().X - glyphSize.X,
            cell.Y + ((ImGui.GetTextLineHeight() - glyphSize.Y) / 2));
        ImGui.SetCursorScreenPos(origin);
        if (ImGui.InvisibleButton("##RQMarketRetainerColumns", glyphSize)) retainerTable.RequestColumnMenu();
        var hovered = ImGui.IsItemHovered();
        ImGui.PushFont(UiBuilder.IconFont);
        draw.AddText(origin, ImGui.GetColorU32(hovered ? ImGuiCol.Text : ImGuiCol.TextDisabled), glyph);
        ImGui.PopFont();
        if (hovered) ImGui.SetTooltip("Columns");
        registry.RegisterLastButton("quartermaster.listings.columns", "Show, hide, reorder, or reset retainer table columns", true,
            retainerTable.RequestColumnMenu, "Available");
    }

    /// <summary>
    /// The active Listing Plan's selector (or its inline rename), the plan menu, and, on an account with other
    /// characters, the character strip: a filter pill per participating character and + Character.
    /// </summary>
    private void DrawPlanHeader(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft)
    {
        const string menuLabel = "…##RQListingPlanMenu";
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var strip = ListableCharacters(runtime).Count > 0 || SupplyCharacters(runtime).Count > 0;
        var samples = PlanFacts(draft).Samples;
        var terracing = "Terracing: " + (samples.Count > 0
            ? TerraceEditor.Summary(draft.DefaultTerrace, samples[0].Floor, samples[0].Slots)
            : TerraceEditor.Summary(draft.DefaultTerrace, 0, 0));
        var avail = ImGui.GetContentRegionAvail().X - DalamudUiLayout.ButtonWidth(menuLabel) - spacing
            - TerraceEditor.TerracePillWidth(terracing) - spacing;
        var width = strip ? Math.Clamp(avail * .3f, 120f, 240f) : Math.Max(120f, avail);
        if (renamingPlanId == draft.PlanId)
            DrawPlanRename(runtime, width);
        else
            DrawPlanSelector(runtime, draft, width);
        ImGui.SameLine();
        DrawPlanMenu(runtime, draft, menuLabel);
        if (strip) DrawCharacterStrip(runtime, draft);
        else characterFilter = null;
        DrawPlanTerracing(draft, terracing, samples);
    }

    /// <summary>The plan card's derived facts, recomputed only when the draft changes.</summary>
    private PlanTerraceFacts PlanFacts(ListingPlanDraft draft)
    {
        if (planTerraceFacts is { } known && ReferenceEquals(known.Draft, draft) && known.Version == session.Version) return known;
        var inheriting = session.InheritingItems();
        // Apply shows only when it would change a price: an inheriting item whose slots differ from the default at its Floor.
        return planTerraceFacts = new PlanTerraceFacts(draft, session.Version, TerraceSamples(draft), inheriting.Count,
            inheriting.Any(key => session.TerraceDiverges(key.ItemId, key.Quality)), LayoutApplies(draft));
    }

    /// <summary>
    /// The items the plan default's preview shows: the two highest-Floor planned items with the largest per-character
    /// Surface each. Empty while the plan prices nothing.
    /// </summary>
    private static IReadOnlyList<(string Name, int Floor, int Slots)> TerraceSamples(ListingPlanDraft draft)
    {
        var items = draft.Assignments.Where(a => a.Enabled && a.ListingCount > 0 && a.UnitPrice > 0)
            .GroupBy(a => (a.ItemId, a.Quality))
            .Select(g => (Name: g.First().ItemName, Floor: g.Min(a => a.UnitPrice),
                Slots: g.GroupBy(a => a.EffectiveOwner(draft.Owner).LocalContentId ?? 0).Max(c => c.Sum(a => a.ListingCount))))
            .OrderByDescending(item => item.Floor).Take(2).ToArray();
        return items;
    }

    /// <summary>Whether any character of the plan lists one item on two or more retainers (Layout applies).</summary>
    private static bool LayoutApplies(ListingPlanDraft draft) =>
        draft.Assignments.Where(a => a.Enabled && a.ListingCount > 0)
            .GroupBy(a => (a.ItemId, a.Quality, a.EffectiveOwner(draft.Owner).LocalContentId ?? 0))
            .Any(g => g.Select(a => a.RetainerId).Distinct().Skip(1).Any());

    /// <summary>
    /// The right-aligned Terracing pill: the plan default's summary, toggling the docked Terracing panel under the
    /// retainer and run panes.
    /// </summary>
    private void DrawPlanTerracing(ListingPlanDraft draft, string label, IReadOnlyList<(string Name, int Floor, int Slots)> samples)
    {
        DalamudUiLayout.SameLineRight(TerraceEditor.TerracePillWidth(label));
        var open = TerracingOpen;
        var terraced = samples.Count > 0
            ? !PriceTerracePlanner.Resolve(samples[0].Floor, draft.DefaultTerrace, samples[0].Slots).IsFlat
            : draft.DefaultTerrace is { IsFlat: false };
        if (TerraceEditor.TerracePill("##RQPlanTerracingPill", label, open, terraced)) TerracingOpen = !open;
        registry.RegisterLastItem("quartermaster.listings.plan.terracing", "Show or hide the Terracing panel under the retainer and run panes",
            AgentBridgeUiControlKind.Reveal, Market is not null, open, label, () => TerracingOpen = !TerracingOpen);
    }

    private const float PlanFieldsEm = 15, PlanSideEm = 20;
    private float itemCardHeight, planCardHeight;

    private static string ApplyLabel(int inheriting) => $"Apply to {inheriting} inheriting item{(inheriting == 1 ? "" : "s")}";

    /// <summary>The Plan Default card's right column: Rounding, Layout, samples and the Set flat / Apply footer.</summary>
    private float PlanSideWidth(ListingPlanDraft draft)
    {
        var layout = ImGui.CalcTextSize("Multi-retainer layout").X + (8 * ImGuiHelpers.GlobalScale) + TerraceEditor.SegmentWidth(["Sequential", "Mirrored"]);
        var footer = TerraceEditor.SmallButtonWidth("Set flat") + ImGui.GetStyle().ItemSpacing.X
            + TerraceEditor.SmallButtonWidth(ApplyLabel(PlanFacts(draft).Inheriting));
        return Math.Max(PlanSideEm * ImGui.GetFontSize(), Math.Max(layout, footer));
    }

    /// <summary>
    /// The docked Terracing panel: the selected Market item's card and the plan default's card side by side (wider item
    /// card while its Custom column shows) at a shared height, else stacked when the dock is too narrow for both.
    /// </summary>
    private void DrawTerracingPanel(ListingPlanDraft draft)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var em = ImGui.GetFontSize();
        var gap = .75f * em;
        var pads = 2 * TerraceEditor.CardPadding.X;
        var itemMin = (Market?.ItemCardMinWidth() ?? 0) + pads;
        var planMin = ((PlanFieldsEm + 1) * em) + PlanSideWidth(draft) + pads;
        if (itemMin + gap + planMin <= width)
        {
            var share = Market?.SelectedCustom == true ? 1.6f / 2.6f : 1.15f / 2.15f;
            var left = Math.Clamp(MathF.Floor((width - gap) * share), itemMin, width - gap - planMin);
            var target = Math.Max(itemCardHeight, planCardHeight);
            var pin = ImGui.GetCursorScreenPos().Y + target - TerraceEditor.CardPadding.Y;
            var needed = TerraceEditor.Card("item", left, inner => Market?.DrawSelectedItem(inner, pin), target);
            itemCardHeight = Market is { SelectedNaturalHeight: > 0 } market ? market.SelectedNaturalHeight : needed;
            ImGui.SameLine(0, gap);
            TerraceEditor.Card("plan", width - gap - left, inner => DrawPlanDefaultCard(draft, inner, pin), target);
        }
        else
        {
            TerraceEditor.Card("item", width, inner => Market?.DrawSelectedItem(inner));
            TerraceEditor.Card("plan", width, inner => DrawPlanDefaultCard(draft, inner));
            itemCardHeight = planCardHeight = 0;
        }
    }

    /// <summary>
    /// The plan default's card: the plan-wide Terraces / Rise / Ceiling (+% only) and Shape, then Rounding and Layout,
    /// sample staircases, Set flat, and Apply to inheriting items — in two columns when wide enough, the footer pinned to
    /// <paramref name="pinBottom"/>. Editing the default alone never touches a price; Apply (or an item's Set) writes them.
    /// </summary>
    private void DrawPlanDefaultCard(ListingPlanDraft draft, float width, float pinBottom = 0)
    {
        var s = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var bodyTop = ImGui.GetCursorScreenPos().Y;
        var facts = PlanFacts(draft);
        var samples = facts.Samples;
        TerraceEditor.CardHeader("Plan Default Terracing", draft.Name, width);
        ImGui.Dummy(new Vector2(0, 2 * s));
        // With nothing priced yet the fields still relate to each other (percent of any Floor, no Surface limit),
        // but there are no slots to count under the curve.
        var anchor = samples.Count > 0 ? samples[0] : (Name: string.Empty, Floor: 1_000_000, Slots: PriceTerraceSpec.MaxTerraces);
        planTerraceEditor.Sync(draft.PlanId, draft.DefaultTerrace, spec => session.SetDefaultTerrace(spec), anchor.Floor, anchor.Slots);
        var sideWidth = PlanSideWidth(draft);
        var columns = width >= ((PlanFieldsEm + 1) * ImGui.GetFontSize()) + sideWidth;
        var mainWidth = columns ? width - ImGui.GetFontSize() - sideWidth : width;
        var side = columns ? sideWidth : width;
        var top = ImGui.GetCursorScreenPos();
        if (columns) ImGui.BeginGroup();
        planTerraceEditor.DrawFields(registry, mainWidth);
        var n = planTerraceEditor.Resolution.Terraces;
        planTerraceEditor.DrawShape(n, samples.Count > 0 ? anchor.Slots : 0, mainWidth, registry);
        var mainBottom = 0f;
        if (columns)
        {
            ImGui.EndGroup();
            mainBottom = ImGui.GetItemRectMax().Y;
            ImGui.SetCursorScreenPos(new Vector2(top.X + width - sideWidth, top.Y));
            ImGui.BeginGroup();
        }
        // The anchor sample alone can resolve flat (one slot) while the default still terraces other items.
        var spec = session.Draft?.DefaultTerrace;
        var terraced = spec is { IsFlat: false };
        if (terraced) planTerraceEditor.DrawRoundingAndLayout(facts.LayoutApplies, side, registry);
        facts = PlanFacts(draft);
        spec = session.Draft?.DefaultTerrace;
        terraced = spec is { IsFlat: false };
        if (terraced && samples.Count > 0)
        {
            if (!columns) ListingMarketView.Divider(width);
            foreach (var (name, floor, slots) in samples)
            {
                var steps = PriceTerracePlanner.Staircase(floor, spec, slots, PriceTerracePlanner.Resolve(floor, spec, slots));
                if (steps.Count > 1) DrawSampleCard(name, floor, steps, side);
            }
        }
        var inheriting = facts.ApplyChanges ? facts.Inheriting : 0;
        if (!columns)
        {
            if (terraced || inheriting > 0) DrawPlanFooter(terraced, inheriting, width);
            return;
        }
        ImGui.EndGroup();
        var sideBottom = ImGui.GetItemRectMax().Y;
        var natural = Math.Max(mainBottom, sideBottom);
        if (terraced || inheriting > 0)
        {
            var footer = (7 * s) + spacing + ImGui.GetTextLineHeight();
            var footerTop = Math.Max(sideBottom + spacing, mainBottom - footer);
            natural = footerTop + footer;
            ImGui.SetCursorScreenPos(new Vector2(top.X + width - sideWidth, Math.Max(footerTop, pinBottom - footer)));
            DrawPlanFooter(terraced, inheriting, sideWidth);
        }
        else ImGui.SetCursorScreenPos(new Vector2(top.X, natural));
        planCardHeight = natural - bodyTop + (2 * TerraceEditor.CardPadding.Y);
    }

    /// <summary>A divider, then Set flat (when terraced) and Apply to <paramref name="inheriting"/> items right-aligned (when any).</summary>
    private void DrawPlanFooter(bool terraced, int inheriting, float width)
    {
        // Grouped so the buttons start under the divider when the footer sits in the card's side column.
        ImGui.BeginGroup();
        ListingMarketView.Divider(width);
        var x = ImGui.GetCursorPosX();
        if (terraced)
        {
            if (ImGui.SmallButton("Set flat")) session.SetDefaultTerrace(null);
            registry.RegisterLastButton("quartermaster.listings.plan.terracing.flat", "Make the plan default Flat", true,
                () => session.SetDefaultTerrace(null), "Set flat");
        }
        if (inheriting > 0)
        {
            var label = ApplyLabel(inheriting);
            if (terraced) ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), x + width - TerraceEditor.SmallButtonWidth(label)));
            if (ImGui.SmallButton(label)) session.ApplyDefaultTerraceToInheriting();
            registry.RegisterLastButton("quartermaster.listings.plan.terracing.apply", "Re-terrace every inheriting item at its current Floor",
                true, () => session.ApplyDefaultTerraceToInheriting(), label);
        }
        ImGui.EndGroup();
    }

    /// <summary>One sample item under the plan default: its name and Floor, then its staircase with prices in the info colour.</summary>
    private static void DrawSampleCard(string name, int floor, IReadOnlyList<PriceTerrace> steps, float width)
    {
        // Sized up front: the enclosing card already holds the draw list's channel split.
        var s = ImGuiHelpers.GlobalScale;
        var pad = new Vector2(7 * s, 5 * s);
        var inner = width - (2 * pad.X);
        var line = ImGui.GetTextLineHeight();
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var lines = 1 + TerraceEditor.StepsTextLines(steps, false, inner);
        var height = (2 * pad.Y) + (lines * line) + ((lines - 1) * spacing);
        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        draw.AddRectFilled(origin, origin + new Vector2(width, height), TerraceEditor.InsetBg, rounding);
        draw.AddRect(origin, origin + new Vector2(width, height), TerraceEditor.InsetBorder, rounding);
        ImGui.SetCursorScreenPos(origin + pad);
        ImGui.BeginGroup();
        TerraceEditor.CardHeader(name, $"Floor {floor:N0}", inner);
        TerraceEditor.DrawStepsText(steps, false, inner, QuartermasterPalette.Info);
        ImGui.EndGroup();
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, height));
    }

    /// <summary>The characters whose retainers the table shows: the logged-in one first, then the others the plan lists on or opened.</summary>
    private IReadOnlyList<OwnerScope> Participants(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft) =>
        ShownCharacters(runtime, draft).Prepend(runtime.Owner).ToArray();

    private static ulong CharacterKey(OwnerScope character) => character.LocalContentId ?? 0;

    /// <summary>The character a retainer row lists on: its labelled character, else the logged-in one.</summary>
    private static OwnerScope RowCharacter(QuartermasterRuntimeSnapshot runtime, ListingRetainerRow row) => row.Character ?? runtime.Owner;

    /// <summary>
    /// Filter pills (All, then each participating character with its to list, teal when the courier feeds it) once two
    /// or more characters take part, then + Character with the List on / Supply only toggles.
    /// </summary>
    private void DrawCharacterStrip(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft)
    {
        ImGui.SameLine(0, 8);
        var divider = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        ImGui.GetWindowDrawList().AddLine(new Vector2(divider.X, divider.Y + 3), new Vector2(divider.X, divider.Y + height - 3),
            ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.Dummy(new Vector2(1, height));
        var participants = Participants(runtime, draft);
        if (characterFilter is { } filter && !participants.Any(c => CharacterKey(c) == filter)) characterFilter = null;
        if (participants.Count > 1)
        {
            var totals = participants.Select(c => (Character: c, ToList: runPane.CharacterToList(runtime, session, c))).ToArray();
            ImGui.SameLine(0, 8);
            var all = totals.Sum(t => t.ToList.Local + t.ToList.Courier);
            if (Pill("RQCharacterPillAll", "All", all > 0 ? all.ToString("N0") : string.Empty, false, characterFilter is null))
                characterFilter = null;
            foreach (var (character, (local, courier)) in totals)
            {
                DalamudUiLayout.SameLineIfFits(character.CharacterName + " 000");
                var total = local + courier;
                if (Pill($"RQCharacterPill{CharacterKey(character)}", character.CharacterName, total > 0 ? total.ToString("N0") : string.Empty,
                        courier > 0, characterFilter == CharacterKey(character)))
                    characterFilter = characterFilter == CharacterKey(character) ? null : CharacterKey(character);
                if (ImGui.IsItemHovered() && courier > 0)
                    ImGui.SetTooltip($"{local:N0} from own stock · {courier:N0} via courier");
            }
            registry.RegisterLastAction("quartermaster.listings.characters.filter", "Show one character's retainers, or All",
                AgentBridgeUiControlKind.Select, true, characterFilter is not null,
                string.Join(" | ", totals.Select(t => characterFilter == CharacterKey(t.Character) ? $"[{t.Character.CharacterName}]" : t.Character.CharacterName)
                    .Prepend(characterFilter is null ? "[All]" : "All")),
                new AgentBridgeActionArgumentSchema([new("character", AgentBridgeActionArgumentKind.String, Required: true)]),
                arguments =>
                {
                    var name = arguments is { ValueKind: System.Text.Json.JsonValueKind.Object } value &&
                               value.TryGetProperty("character", out var nameValue) ? nameValue.GetString()?.Trim() : null;
                    if (string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)) { characterFilter = null; return AgentBridgeUiActionResult.Ok("All characters shown."); }
                    var current = runtimeSnapshots();
                    if (session.Draft is not { } open || Participants(current, open).FirstOrDefault(c =>
                            string.Equals(c.CharacterName, name, StringComparison.OrdinalIgnoreCase)) is not { } character)
                        return AgentBridgeUiActionResult.Fail($"No participating character named \"{name}\".");
                    characterFilter = CharacterKey(character);
                    return AgentBridgeUiActionResult.Ok($"Showing {character.CharacterName}'s retainers.");
                });
        }
        DrawAddCharacter(runtime, draft);
    }

    /// <summary>A filter pill: the name, then its to list badge (teal with the courier mark when couriered). True when clicked.</summary>
    private static bool Pill(string id, string name, string badge, bool courier, bool active)
    {
        var style = ImGui.GetStyle();
        var nameSize = ImGui.CalcTextSize(name);
        var badgeWidth = badge.Length == 0 ? 0 : 6 + ImGui.CalcTextSize(badge).X;
        var glyphWidth = 0f;
        if (courier)
        {
            ImGui.PushFont(UiBuilder.IconFont);
            glyphWidth = 3 + ImGui.CalcTextSize(FontAwesomeIcon.ExchangeAlt.ToIconString()).X;
            ImGui.PopFont();
        }
        var size = new Vector2(nameSize.X + badgeWidth + glyphWidth + (style.FramePadding.X * 2), ImGui.GetFrameHeight());
        var origin = ImGui.GetCursorScreenPos();
        var hovered = ImGui.IsMouseHoveringRect(origin, origin + size) && ImGui.IsWindowHovered();
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + size, ImGui.GetColorU32(active ? new Vector4(.11f, .15f, .20f, 1) :
            style.Colors[(int)(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg)]), style.FrameRounding);
        if (active) draw.AddRect(origin, origin + size, ImGui.GetColorU32(new Vector4(.21f, .35f, .45f, 1)), style.FrameRounding);
        var y = origin.Y + style.FramePadding.Y;
        draw.AddText(new Vector2(origin.X + style.FramePadding.X, y), ImGui.GetColorU32(active || hovered ? ImGuiCol.Text : ImGuiCol.TextDisabled), name);
        if (badge.Length > 0)
        {
            var x = origin.X + style.FramePadding.X + nameSize.X + 6;
            draw.AddText(new Vector2(x, y), ImGui.GetColorU32(courier ? QuartermasterPalette.Courier : QuartermasterPalette.Run), badge);
            if (courier)
            {
                ImGui.SetCursorScreenPos(new Vector2(x + ImGui.CalcTextSize(badge).X + 3, y));
                CourierGlyph.Draw();
            }
        }
        // The hit target is drawn last so the pill is the last item: its tooltip and bridge registration bind to it.
        ImGui.SetCursorScreenPos(origin);
        return ImGui.InvisibleButton(id, size);
    }

    /// <summary>+ Character: which other characters the plan lists on, and which only supply stock by courier.</summary>
    private void DrawAddCharacter(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft)
    {
        var listable = ListableCharacters(runtime);
        var suppliers = SupplyCharacters(runtime);
        if (listable.Count == 0 && suppliers.Count == 0) return;
        const string label = "+ Character##RQListingAddCharacter";
        DalamudUiLayout.SameLineIfFits(label);
        if (ImGui.Button(label)) ImGui.OpenPopup("RQListingCharacterMenu");
        RegisterCharacterActions(runtime, draft);
        if (!DalamudOwnedPopup.BeginOpaquePopup("RQListingCharacterMenu")) return;
        if (listable.Count > 0)
        {
            ImGui.TextDisabled("List on (retainers)");
            ImGui.MenuItem($"{runtime.Owner.CharacterName}##list-on-owner", string.Empty, true, false);
            var shown = ShownCharacters(runtime, draft);
            foreach (var character in listable)
            {
                var planned = HasSlotsOn(draft, character);
                var on = shown.Any(known => ListingPlanCatalog.SameCharacter(known, character));
                if (ImGui.MenuItem($"{character.CharacterName}##list-on-{character.LocalContentId}", string.Empty, on, !planned))
                    ToggleOpened(draft, character);
                if (planned && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Has planned slots");
            }
        }
        if (suppliers.Count > 0)
        {
            if (listable.Count > 0) ImGui.Separator();
            ImGui.TextDisabled("Supply only (warehouse)");
            foreach (var character in suppliers)
            {
                var on = draft.SupplySources.Any(known => ListingPlanCatalog.SameCharacter(known, character));
                if (ImGui.MenuItem($"{character.CharacterName}##supply-{character.LocalContentId}", string.Empty, on))
                    session.ToggleSupplySource(character);
            }
        }
        ImGui.EndPopup();
    }

    private void DrawPlanSelector(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft, float width)
    {
        var plans = ListingPlanCatalog.OwnerPlans(runtime.State, runtime.Owner);
        var preview = draft.IsNew ? $"{draft.Name} (unsaved)" : draft.Name;
        if (session.IsDirty) preview += " *";
        ImGui.SetNextItemWidth(width);
        var open = ImGui.BeginCombo("##RQListingPlan", preview);
        registry.RegisterLastAction(
            "quartermaster.listings.plan.selector",
            "Choose the active Listing Plan",
            AgentBridgeUiControlKind.Select,
            plans.Count > 0,
            false,
            string.Join(" | ", plans.Select(plan => plan.Id == draft.PlanId ? $"[{plan.Name}]" : plan.Name)),
            new AgentBridgeActionArgumentSchema([new("name", AgentBridgeActionArgumentKind.String, Required: true)]),
            arguments =>
            {
                var name = arguments is { ValueKind: System.Text.Json.JsonValueKind.Object } value &&
                           value.TryGetProperty("name", out var nameValue) ? nameValue.GetString()?.Trim() : null;
                var current = runtimeSnapshots();
                var target = ListingPlanCatalog.OwnerPlans(current.State, current.Owner)
                    .FirstOrDefault(plan => string.Equals(plan.Name, name, StringComparison.OrdinalIgnoreCase));
                if (target is null) return AgentBridgeUiActionResult.Fail($"No Listing Plan named \"{name}\".");
                return session.SelectPlan(current, target.Id)
                    ? AgentBridgeUiActionResult.Ok($"Listing Plan \"{target.Name}\" is active.")
                    : AgentBridgeUiActionResult.Fail(session.Error ?? "The Listing Plan could not be opened.");
            });
        if (!open) return;
        if (draft.IsNew)
            ImGui.Selectable($"{draft.Name} (unsaved)##plan:{draft.PlanId}", true);
        foreach (var plan in plans)
            if (ImGui.Selectable($"{plan.Name}##plan:{plan.Id}", plan.Id == draft.PlanId) && plan.Id != draft.PlanId)
                session.SelectPlan(runtime, plan.Id);
        ImGui.EndCombo();
    }

    private void DrawPlanRename(QuartermasterRuntimeSnapshot runtime, float width)
    {
        ImGui.SetNextItemWidth(width);
        if (renameFocusRequested)
        {
            ImGui.SetKeyboardFocusHere();
            renameFocusRequested = false;
        }
        var committed = ImGui.InputTextWithHint("##RQListingPlanRename", "Plan name", ref renameText, ListingPlanCatalog.MaxNameLength,
            ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        if (renameIssue is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(renameIssue);
        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            renamingPlanId = null;
            renameIssue = null;
            return;
        }
        if (committed) CommitRename(runtime);
        else if (ImGui.IsItemDeactivated()) renamingPlanId = null;
        if (renameIssue is not null)
        {
            ImGui.SameLine();
            ImGui.TextColored(QuartermasterPalette.Amber, renameIssue);
        }
    }

    private void StartRename(ListingPlanDraft draft)
    {
        renamingPlanId = draft.PlanId;
        renameText = draft.Name;
        renameIssue = null;
        renameFocusRequested = true;
    }

    private void CommitRename(QuartermasterRuntimeSnapshot runtime)
    {
        renameIssue = session.RenamePlan(runtime, renameText);
        if (renameIssue is null) renamingPlanId = null;
        else renameFocusRequested = true;
    }

    private void DrawPlanMenu(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft, string menuLabel)
    {
        if (ImGui.Button(menuLabel)) ImGui.OpenPopup("RQListingPlanMenu");
        var planName = draft.Name;
        registry.RegisterLastButton("quartermaster.listings.plan.new", "Create a new Listing Plan", true,
            () => session.CreatePlan(runtimeSnapshots()), "Available");
        registry.RegisterLastAction(
            "quartermaster.listings.plan.rename",
            "Rename the active Listing Plan",
            AgentBridgeUiControlKind.Button,
            true,
            false,
            planName,
            new AgentBridgeActionArgumentSchema([new("name", AgentBridgeActionArgumentKind.String, Required: true)]),
            arguments =>
            {
                var name = arguments is { ValueKind: System.Text.Json.JsonValueKind.Object } value &&
                           value.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? string.Empty : string.Empty;
                return session.RenamePlan(runtimeSnapshots(), name) is { } issue
                    ? AgentBridgeUiActionResult.Fail(issue)
                    : AgentBridgeUiActionResult.Ok($"Listing Plan renamed to \"{name.Trim()}\".");
            });
        registry.RegisterLastButton("quartermaster.listings.plan.duplicate", "Duplicate the active Listing Plan", !draft.IsNew,
            () => session.DuplicatePlan(runtimeSnapshots()), draft.IsNew ? "Save the plan first" : planName);
        registry.RegisterLastButton("quartermaster.listings.plan.delete", "Delete the active Listing Plan", true,
            () => session.DeletePlan(runtimeSnapshots()), planName);

        if (!DalamudOwnedPopup.BeginOpaquePopup("RQListingPlanMenu")) return;
        if (ImGui.MenuItem("New plan")) session.CreatePlan(runtime);
        if (ImGui.MenuItem("Rename")) StartRename(draft);
        if (ImGui.MenuItem("Duplicate", string.Empty, false, !draft.IsNew)) session.DuplicatePlan(runtime);
        ImGui.Separator();
        if (ImGui.BeginMenu("Delete"))
        {
            if (ImGui.MenuItem(draft.IsNew ? $"Discard \"{planName}\"" : $"Delete \"{planName}\"")) session.DeletePlan(runtime);
            ImGui.EndMenu();
        }
        ImGui.EndPopup();
    }

    /// <summary>Bridge equivalents of + Character's List on / Supply only toggles, registered only when the menu exists.</summary>
    private void RegisterCharacterActions(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft)
    {
        OwnerScope? Named(IReadOnlyList<OwnerScope> characters, System.Text.Json.JsonElement? arguments)
        {
            var name = arguments is { ValueKind: System.Text.Json.JsonValueKind.Object } value &&
                       value.TryGetProperty("character", out var nameValue) ? nameValue.GetString()?.Trim() : null;
            return characters.FirstOrDefault(c => string.Equals(c.CharacterName, name, StringComparison.OrdinalIgnoreCase));
        }
        var schema = new AgentBridgeActionArgumentSchema([new("character", AgentBridgeActionArgumentKind.String, Required: true)]);
        var listable = ListableCharacters(runtime);
        var shown = listable.Count == 0 ? [] : ShownCharacters(runtime, draft);
        if (listable.Count > 0)
            registry.RegisterLastAction("quartermaster.listings.plan.list-on", "Show or hide another character's retainers in the plan",
                AgentBridgeUiControlKind.Toggle, true, false,
                string.Join(" | ", listable.Select(c => shown.Any(k => ListingPlanCatalog.SameCharacter(k, c)) ? $"[{c.CharacterName}]" : c.CharacterName)),
                schema, arguments =>
                {
                    var current = runtimeSnapshots();
                    if (session.Draft is not { } open || Named(ListableCharacters(current), arguments) is not { } character)
                        return AgentBridgeUiActionResult.Fail("No such character with retainers on this account.");
                    if (HasSlotsOn(open, character)) return AgentBridgeUiActionResult.Fail("Has planned slots");
                    ToggleOpened(open, character);
                    return AgentBridgeUiActionResult.Ok($"{character.CharacterName} toggled.");
                });
        var suppliers = SupplyCharacters(runtime);
        if (suppliers.Count > 0)
            registry.RegisterLastAction("quartermaster.listings.plan.supply-sources", "Toggle a supply source character for the plan",
                AgentBridgeUiControlKind.Toggle, true, draft.SupplySources.Count > 0,
                string.Join(" | ", suppliers.Select(c => draft.SupplySources.Any(k => ListingPlanCatalog.SameCharacter(k, c)) ? $"[{c.CharacterName}]" : c.CharacterName)),
                schema, arguments =>
                {
                    var current = runtimeSnapshots();
                    if (session.Draft is null || Named(SupplyCharacters(current), arguments) is not { } character)
                        return AgentBridgeUiActionResult.Fail("No such character on this account.");
                    session.ToggleSupplySource(character);
                    return AgentBridgeUiActionResult.Ok($"{character.CharacterName} toggled as a supply source.");
                });
    }

    /// <summary>Swaps the retainer list for the placement matrix; an item name filters it to that item.</summary>
    private void OpenPlacement(string? itemName)
    {
        placementView = true;
        placement.ClearSelection();
        if (itemName is not null) workbench.ListingFilterState.SetExpression(itemName);
    }

    private void DrawPlacement(QuartermasterRuntimeSnapshot runtime, string search)
    {
        if (ImGui.SmallButton("Return to retainer list##RQPlacementReturn")) placementView = false;
        registry.RegisterLastButton("quartermaster.listings.placement.return", "Return to retainer list", true,
            () => placementView = false, "Ready");
        if (session.Draft is null) return;
        // The active plan's items; their homes are account-wide placement, shared by every plan.
        var items = runPane.Items(runtime, session);
        var owner = runtime.Owner;
        var placements = PlacementCatalog.OwnerPlacements(runtime.State, owner);
        var rows = items.Select(item =>
        {
            IReadOnlyList<PlacementHome> homes = PlacementCatalog.Find(placements, owner, item.ItemId, item.Quality)?.Homes ?? [];
            var (routing, ranks, caps) = PlacementMatrixData.Homes(homes, owner);
            return new PlacementMatrixRow<(uint, ItemQualityPolicy)>(
                (item.ItemId, item.Quality),
                $"{item.ItemId}-{item.Quality}",
                $"{item.ItemName} {TransferPresentation.QualityLabel(item.Quality, anyLabel: "NQ")}",
                MarketRunPresentation.Number(item.SpareUnits),
                routing,
                PlacementMatrixData.Holdings(runtime, item.ItemId, item.Quality))
            {
                Ranks = ranks,
                Caps = caps,
                NextRank = homes.Count + 1,
                // Homed only on another character: it goes there, not nowhere.
                Elsewhere = ranks.Count == 0 && homes.Count > 0 ? PlacementMatrixData.HomesSummary(runtime, homes, owner) : null,
            };
        }).ToArray();
        var visible = rows.Where(row => string.IsNullOrWhiteSpace(search) ||
            row.Label.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        var columns = PlacementMatrixData.Columns(runtime, rows.Select(row => row.Routing));
        placement.DrawHomes(rows, visible, columns, (operation, retainerId, cap, keys) =>
        {
            foreach (var key in keys)
            {
                var item = items.FirstOrDefault(i => i.ItemId == key.ItemId && i.Quality == key.Quality);
                if (item is null) continue;
                var existing = PlacementCatalog.Find(placements, owner, key.ItemId, key.Quality)?.Homes;
                var holdings = PlacementMatrixData.Holdings(runtime, item.ItemId, item.Quality)
                    .Select(entry => new PlacementHolding(owner, entry.Key, entry.Value));
                var next = ReservePlacement.Operate(operation, existing ?? [], owner, retainerId, cap, holdings);
                if (ReservePlacement.Same(existing, next)) continue;
                // Placement saves at once and never dirties the Listing Plan draft.
                session.SavePlacement(owner, item.ItemId, item.ItemName, item.Quality, next);
            }
            return true;
        });
    }

    /// <summary>One character's retainers in the table, in the table's sort order; <see cref="Unused"/> are tucked behind a toggle.</summary>
    private sealed record RetainerSection(OwnerScope Character, IReadOnlyList<ListingRetainerRow> All,
        IReadOnlyList<ListingRetainerRow> Used, IReadOnlyList<ListingRetainerRow> Unused);

    /// <summary>
    /// The sorted rows split per character, the logged-in character first, then the plan's other characters. Once
    /// characters are told apart (two on screen, or a filter), a character with any planned or listed retainer tucks its
    /// zero-slot ones; a character with none yet keeps them all open so slots can be assigned.
    /// </summary>
    private IReadOnlyList<RetainerSection> Sections(QuartermasterRuntimeSnapshot runtime, ListingPlanDraft draft, IReadOnlyList<ListingRetainerRow> sorted)
    {
        var order = Participants(runtime, draft).Select(CharacterKey).ToList();
        var groups = sorted.GroupBy(row => CharacterKey(RowCharacter(runtime, row)))
            .OrderBy(group => order.IndexOf(group.Key) is var index and >= 0 ? index : int.MaxValue)
            .ToArray();
        var tuck = groups.Length > 1 || characterFilter is not null;
        return groups.Select(group =>
        {
            var rows = group.ToArray();
            var used = rows.Where(r => r.PlannedSlots + r.UnplannedSlots > 0).ToArray();
            return tuck && used.Length > 0
                ? new RetainerSection(RowCharacter(runtime, rows[0]), rows, used, rows.Where(r => !used.Contains(r)).ToArray())
                : new RetainerSection(RowCharacter(runtime, rows[0]), rows, rows, []);
        }).ToArray();
    }

    /// <summary>
    /// A character's section header across the table: collapse toggle, name and world, then its listed and to list
    /// figures and a restock of that character alone.
    /// </summary>
    private void DrawCharacterHeader(QuartermasterRuntimeSnapshot runtime, RetainerSection section, float right, Vector2 clipMin, Vector2 clipMax)
    {
        var character = section.Character;
        var key = CharacterKey(character);
        var style = ImGui.GetStyle();
        var frame = ImGui.GetFrameHeight();
        ImGui.TableNextRow(ImGuiTableRowFlags.None, frame);
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(new Vector4(.09f, .105f, .13f, 1)));
        ImGui.TableSetColumnIndex(0);
        ImGui.PushID($"character:{key}");
        ImGui.PushClipRect(clipMin, clipMax, false);
        var origin = ImGui.GetCursorScreenPos();
        var y = origin.Y + ((frame - ImGui.GetTextLineHeight()) / 2);
        var collapsed = collapsedCharacters.Contains(key);

        var planned = section.All.Sum(r => r.PlannedSlots);
        var listed = section.All.Sum(r => r.Slots.Count(s => s.Assignment is not null &&
            s.Listed is ListingSlotListed.Match or ListingSlotListed.PriceDiffers or ListingSlotListed.UnknownPrice or ListingSlotListed.ShapeDiffers));
        var listedText = $"{listed:N0}/{planned:N0} listed";
        var (local, courier) = runPane.CharacterToList(runtime, session, character);
        var toListText = local + courier > 0 ? $"{local + courier:N0} to list" : string.Empty;
        var size = ImGui.GetTextLineHeight();
        ImGui.PushFont(UiBuilder.IconFont);
        var glyph = courier > 0 ? 3 + ImGui.CalcTextSize(FontAwesomeIcon.ExchangeAlt.ToIconString()).X : 0;
        ImGui.PopFont();
        var metaWidth = ImGui.CalcTextSize(listedText).X + (toListText.Length == 0 ? 0 : 10 + ImGui.CalcTextSize(toListText).X + glyph) + 10 + size;
        var metaX = Math.Max(origin.X + 80, right - style.CellPadding.X - metaWidth);

        if (ImGui.InvisibleButton("##collapse", new Vector2(Math.Max(1, metaX - origin.X - 6), frame)))
            if (!collapsedCharacters.Remove(key)) collapsedCharacters.Add(key);
        var hovered = ImGui.IsItemHovered();
        registry.RegisterLastButton($"quartermaster.listings.character.toggle.{key}",
            $"{(collapsed ? "Expand" : "Collapse")} {character.CharacterName}'s retainers", true,
            () => { if (!collapsedCharacters.Remove(key)) collapsedCharacters.Add(key); }, collapsed ? "collapsed" : "expanded");

        ImGui.SetCursorScreenPos(new Vector2(origin.X, y));
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.TextDisabled((collapsed ? FontAwesomeIcon.AngleRight : FontAwesomeIcon.AngleDown).ToIconString());
        ImGui.PopFont();
        ImGui.SameLine(0, 6);
        if (hovered) ImGui.TextUnformatted(character.CharacterName); else ImGui.TextColored(new Vector4(.92f, .93f, .95f, 1), character.CharacterName);
        if (!string.IsNullOrWhiteSpace(character.HomeWorldName))
        {
            ImGui.SameLine(0, 5);
            ImGui.TextDisabled($"@ {character.HomeWorldName}");
        }

        ImGui.SetCursorScreenPos(new Vector2(metaX, y));
        ImGui.TextDisabled(listedText);
        if (toListText.Length > 0)
        {
            ImGui.SameLine(0, 10);
            ImGui.BeginGroup();
            ImGui.TextColored(courier > 0 ? QuartermasterPalette.Courier : QuartermasterPalette.Run, toListText);
            if (courier > 0) { ImGui.SameLine(0, 3); CourierGlyph.Draw(); }
            ImGui.EndGroup();
            if (courier > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip($"{local:N0} from own stock · {courier:N0} via courier");
        }
        ImGui.SetCursorScreenPos(new Vector2(right - style.CellPadding.X - size, origin.Y + ((frame - size) / 2)));
        var reason = runPane.CharacterRunBlockReason(runtime, session, character);
        var label = $"Restock {character.CharacterName} only";
        void Run() => runPane.StartCharacter(runtimeSnapshots(), session, character);
        ImGui.BeginDisabled(reason is not null);
        var clicked = ImGuiComponents.IconButton($"RQRunCharacter{key}", FontAwesomeIcon.Play,
            Vector4.Zero, null, null, new Vector2(size, size) / ImGuiHelpers.GlobalScale);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(reason ?? label);
        if (clicked && reason is null) Run();
        registry.RegisterLastButton($"quartermaster.listings.character.run.{key}", label, reason is null, Run, reason ?? "Ready");
        ImGui.PopClipRect();
        ImGui.PopID();
    }

    /// <summary>"Show N unused retainers (names)": opens or tucks a character's zero-slot retainers.</summary>
    private void DrawUnusedToggle(RetainerSection section)
    {
        var key = CharacterKey(section.Character);
        var open = unusedShown.Contains(key);
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        var count = section.Unused.Count;
        var text = $"{(open ? "Hide" : "Show")} {count:N0} unused retainer{(count == 1 ? string.Empty : "s")}" +
                   (open ? string.Empty : $" ({string.Join(", ", section.Unused.Select(r => r.RetainerName))})");
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.TextDisabled((open ? FontAwesomeIcon.AngleDown : FontAwesomeIcon.AngleRight).ToIconString());
        ImGui.PopFont();
        ImGui.SameLine(0, 6);
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        var clicked = ImGui.Selectable($"{text}##unused-{key}", false, ImGuiSelectableFlags.SpanAllColumns);
        ImGui.PopStyleColor();
        void Toggle() { if (!unusedShown.Remove(key)) unusedShown.Add(key); }
        if (clicked) Toggle();
        registry.RegisterLastButton($"quartermaster.listings.character.unused.{key}",
            $"{(open ? "Hide" : "Show")} {section.Character.CharacterName}'s unused retainers", true, Toggle, $"{count} unused");
    }

    private void DrawRefresh(bool empty)
    {
        if (!empty && !refreshStartedHere && !refresh.CanCancel) return;
        var canStart = refresh.CanStart;
        ImGui.BeginDisabled(!canStart);
        if (ImGui.SmallButton("Refresh retainers##listings")) { refreshStartedHere = true; refresh.Start(); }
        ImGui.EndDisabled();
        if (refresh.CanCancel) { ImGui.SameLine(); if (ImGui.SmallButton("Cancel refresh##listings")) refresh.Cancel(); }
        if (!string.IsNullOrWhiteSpace(refresh.Status)) { ImGui.SameLine(); ImGui.TextDisabled(refresh.Status); }
    }

    private void DrawSlots(ListingRetainerRow row)
    {
        // Unlisted planned slots this run fills: first from the character's own stock (blue), then from courier units (teal).
        var (local, courier) = toList.GetValueOrDefault(row.RetainerId);
        foreach (var slot in row.Slots.Where(s => s.Number > 0))
        {
            var unlisted = slot.Assignment is not null && slot.Listed is ListingSlotListed.NotListed or ListingSlotListed.None;
            var (color, label) = unlisted && local-- > 0 ? (Color(ListingStateTone.Run), "to list") :
                unlisted && courier-- > 0 ? (QuartermasterPalette.Courier, "to list via courier") : slot.Listed switch
            {
                ListingSlotListed.Match => (Color(ListingStateTone.Green), "listed"),
                ListingSlotListed.UnknownPrice or ListingSlotListed.PriceDiffers or ListingSlotListed.ShapeDiffers => (Color(ListingStateTone.Info), "differs"),
                ListingSlotListed.Other when slot.Assignment is not null => (Color(ListingStateTone.Info), "differs"),
                ListingSlotListed.Other => (new Vector4(.36f, .36f, .36f, 1), "unplanned"),
                ListingSlotListed.NotListed => (new Vector4(.48f, .35f, .14f, 1), "planned"),
                _ when slot.Assignment is not null => (new Vector4(.48f, .35f, .14f, row.ListingsObserved ? 1 : .5f), "planned"),
                _ => (new Vector4(.15f, .15f, .15f, 1), string.Empty),
            };
            var name = slot.Listed == ListingSlotListed.Other && slot.Assignment is null ? slot.Listing?.ItemName : slot.Assignment?.ItemName;
            var pos = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + new Vector2(4, 12), ImGui.GetColorU32(color));
            ImGui.Dummy(new(4, 12));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(name is null ? "Free" : $"{name} · {label}");
            ImGui.SameLine(0, 1);
        }
        ImGui.SameLine(0, 6);
        var total = row.PlannedSlots + row.UnplannedSlots;
        if (total > MarketRunPlanner.ListingCapacity) ImGui.TextColored(Color(ListingStateTone.Amber), total.ToString("N0"));
        else ImGui.TextUnformatted(total.ToString("N0"));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{row.PlannedSlots} planned · {row.UnplannedSlots} listed off-plan");
    }

    private void DrawRetainerState(ListingRetainerRow row)
    {
        var start = ImGui.GetCursorPosX();
        var right = start + ImGui.GetContentRegionAvail().X;
        var (local, courier) = toList.GetValueOrDefault(row.RetainerId);
        if (courier > 0)
        {
            ImGui.BeginGroup();
            ImGui.TextColored(QuartermasterPalette.Courier, $"{local + courier:N0} to list");
            ImGui.SameLine(0, 3);
            CourierGlyph.Draw();
            ImGui.EndGroup();
            if (ImGui.IsItemHovered() && tableRuntime is { } runtime)
                ImGui.SetTooltip(runPane.RetainerCourierDetail(runtime, session, row.RetainerId) ?? row.State.Text);
        }
        else if (local > 0)
        {
            ImGui.TextColored(Color(ListingStateTone.Run), $"{local:N0} to list");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.State.Text);
        }
        else DrawState(row.State);
        if (ImGui.IsItemClicked()) workbench.ToggleListing(row.RetainerId);
        var openable = row.Available && row.Character is null;
        var runnable = row.PlanRows.Count > 0 && tableRuntime is not null;
        if (!openable && !runnable) return;
        var size = ImGui.GetTextLineHeight();
        var width = (openable && runnable) ? (size * 2) + ImGui.GetStyle().ItemSpacing.X : size;
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), right - width));
        if (runnable)
        {
            DrawRetainerRun(row, tableRuntime!, size);
            if (openable) ImGui.SameLine();
        }
        if (!openable) return;
        void Open() => _ = navigation.OpenRetainerListingsAsync(new(row.RetainerId, row.RetainerName));
        ImGui.BeginDisabled(navigation.IsRunning);
        var clicked = ImGuiComponents.IconButton($"RQOpenListings{row.RetainerId}", FontAwesomeIcon.ExternalLinkAlt,
            Vector4.Zero, null, null, new Vector2(size, size) / ImGuiHelpers.GlobalScale);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Open in game");
        if (clicked) Open();
        // One semantic open control per frame, bound to the selected retainer's own button.
        if (row.RetainerId != workbench.SelectedListingRetainerId || openFirstRegistered) return;
        openFirstRegistered = true;
        registry.RegisterLastButton("quartermaster.listings.open-first", "Open in game", !navigation.IsRunning,
            Open, navigation.IsRunning ? navigation.Status : "Ready");
    }

    /// <summary>Restocks this retainer alone from the active plan; disabled with the exact precondition while it cannot start.</summary>
    private void DrawRetainerRun(ListingRetainerRow row, QuartermasterRuntimeSnapshot runtime, float size)
    {
        var reason = runPane.RetainerRunBlockReason(runtime, session, row.RetainerId);
        var label = $"Restock {row.RetainerName} only";
        void Run() => runPane.StartRetainer(runtimeSnapshots(), session, row.RetainerId);
        ImGui.BeginDisabled(reason is not null);
        var clicked = ImGuiComponents.IconButton($"RQRunRetainer{row.RetainerId}", FontAwesomeIcon.Play,
            Vector4.Zero, null, null, new Vector2(size, size) / ImGuiHelpers.GlobalScale);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(reason ?? label);
        if (clicked && reason is null) Run();
        // One semantic restock control per frame, bound to the selected retainer's own button.
        if (row.RetainerId != workbench.SelectedListingRetainerId || runSelectedRegistered) return;
        runSelectedRegistered = true;
        registry.RegisterLastButton("quartermaster.listings.retainer.run-selected", label, reason is null, Run, reason ?? "Ready");
    }

    // A retainer listed twice would draw two detail panels and register the same review
    // control twice in one frame. Keep the first row and say which retainer repeated.
    private IReadOnlyList<ListingRetainerRow> DistinctRetainers(IReadOnlyList<ListingRetainerRow> rows)
    {
        var seen = new HashSet<ulong>();
        List<ListingRetainerRow>? distinct = null;
        List<string>? repeated = null;
        for (var i = 0; i < rows.Count; i++)
        {
            if (seen.Add(rows[i].RetainerId)) { distinct?.Add(rows[i]); continue; }
            distinct ??= rows.Take(i).ToList();
            (repeated ??= []).Add($"{rows[i].RetainerName} ({rows[i].RetainerId})");
        }
        if (repeated is null) { duplicateRowsWarned = null; return rows; }
        var summary = string.Join(", ", repeated);
        if (duplicateRowsWarned != summary)
        {
            duplicateRowsWarned = summary;
            log.Warning("ListingRetainerRowsDuplicated retainers=[{Retainers}] rows={Rows} distinct={Distinct}; duplicates hidden", summary, rows.Count, distinct!.Count);
        }
        return distinct!;
    }

    private void DrawDetail(QuartermasterRuntimeSnapshot runtime, ListingRetainerRow retainer)
    {
        drawingRetainerId = retainer.RetainerId;
        drawingSlots = retainer.Slots;
        drawingPulls = runPane.Retainer(runtime, session, retainer.RetainerId)?.ListingsToPull ?? [];
        if (slotRetainerId == retainer.RetainerId)
        {
            slotSelection.Retain(retainer.Slots.Select(s => s.Key));
            if (ImGui.IsKeyPressed(ImGuiKey.Escape) && !ImGui.IsAnyItemActive() && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
                slotSelection.Clear();
            var picked = retainer.Slots.Where(s => slotSelection.IsSelected(s.Key)).ToArray();
            if (picked.Length > 0) DrawBulkBar(runtime, retainer, picked);
        }

        var table = (ImGui.TableGetColumnFlags(3) & ImGuiTableColumnFlags.IsEnabled) != 0 ? slotTable : slotsWithoutMarket;
        if (table.Begin($"RQSlots{retainer.RetainerId}-{table.ColumnCount}", DalamudTableLayout.FitContent(
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.BordersOuterH)))
        {
            try
            {
                DrawSelectAll(retainer);
                for (var index = 0; index < retainer.Slots.Count; index++)
                {
                    var slot = retainer.Slots[index];
                    var highlighted = workbench.HighlightedListingItem is { } key && (Is(slot.Assignment, key) || Is(slot.Listing, key));
                    table.DrawSaneRow(retainer.Slots, index, $"slot:{SlotId(slot.Key)}",
                        highlighted ? new Vector4(.16f, .2f, .13f, 1) : null);
                }
            }
            finally { table.End(); }
        }

        if (retainer.RetainerId == workbench.SelectedListingRetainerId) workbench.ScrollToListingDetail = null;
    }

    private static bool Is(ListingPlanAssignment? a, ListingItemKey key) => a is not null && a.ItemId == key.ItemId && a.Quality == key.Quality;
    private static bool Is(ListingRow? l, ListingItemKey key) => l is not null && l.ItemId == key.ItemId && ListingRetainerProjection.Quality(l) == key.Quality;
    private static string SlotId(ListingSlotKey key) => $"{key.Source}:{key.AssignmentId:N}:{key.Index}";
    private static bool Dim(ListingSlotView slot) => slot.Continuation || slot.Number == 0;

    private void ResetSlots(ulong? retainerId)
    {
        slotSelection.Clear();
        slotRetainerId = retainerId;
        bulkUnits = bulkPrice = null;
        bulkItemInput.Text = string.Empty;
    }

    private void ClaimSlots()
    {
        if (slotRetainerId == drawingRetainerId) return;
        ResetSlots(drawingRetainerId);
        workbench.SelectedListingRetainerId = drawingRetainerId;
    }

    // Click selects one (or deselects the sole selection), Shift extends from the anchor,
    // Ctrl or the row checkbox toggles.
    private void ClickSlot(ListingSlotView slot)
    {
        ClaimSlots();
        var keys = drawingSlots.Select(s => s.Key).ToArray();
        var index = Array.IndexOf(keys, slot.Key);
        if (index < 0) return;
        var io = ImGui.GetIO();
        var selected = slotSelection.IsSelected(slot.Key);
        if (io.KeyShift) slotSelection.ApplyClick(keys, index, io.KeyCtrl, true);
        else if (io.KeyCtrl || ImGui.TableGetColumnIndex() == 0) slotSelection.ApplyClick(keys, index, !selected, false, selected);
        else if (selected && slotSelection.Count == 1) slotSelection.Clear();
        else slotSelection.ApplyClick(keys, index, false, false);
        slotSelection.EndDrag();
    }

    private void DrawSelectAll(ListingRetainerRow retainer)
    {
        // TableHeader allows overlap, so the checkbox drawn over its cell stays interactive.
        if (!ImGui.TableSetColumnIndex(0)) return;
        var mine = slotRetainerId == retainer.RetainerId;
        var all = mine && retainer.Slots.Count > 0 && retainer.Slots.All(s => slotSelection.IsSelected(s.Key));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(1, 0));
        if (ImGui.Checkbox("##slot-all", ref all))
        {
            ClaimSlots();
            slotSelection.Clear();
            if (all) foreach (var slot in retainer.Slots) slotSelection.SetSelected(slot.Key, true);
        }
        ImGui.PopStyleVar();
    }

    private void SlotCell(ListingSlotView slot, Action draw)
    {
        if (slot.GroupStart)
        {
            var padding = ImGui.GetStyle().CellPadding;
            var cursor = ImGui.GetCursorScreenPos();
            var y = cursor.Y - padding.Y;
            ImGui.GetWindowDrawList().AddLine(new(cursor.X - padding.X, y), new(cursor.X + ImGui.GetContentRegionAvail().X + padding.X, y),
                ImGui.GetColorU32(ImGuiCol.Separator));
        }
        draw();
    }

    private void DrawSlotCheck(ListingSlotView slot) => SlotCell(slot, () =>
    {
        // Visual only: the row's own selection target handles the click as a toggle.
        var on = slotRetainerId == drawingRetainerId && slotSelection.IsSelected(slot.Key);
        ImGui.PushID(SlotId(slot.Key));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(1, 0));
        ImGui.Checkbox("##slot", ref on);
        ImGui.PopStyleVar();
        ImGui.PopID();
    });

    private void DrawSlotItem(ListingSlotView slot)
    {
        if (drawingRetainerId == workbench.SelectedListingRetainerId && workbench.ScrollToListingDetail is { } key &&
            (Is(slot.Assignment, key) || Is(slot.Listing, key)))
        { ImGui.SetScrollHereY(.25f); workbench.ScrollToListingDetail = null; }
        if (slot.Assignment is not { } a) { ImGui.TextDisabled("Free"); return; }
        if (Dim(slot)) ImGui.TextDisabled(a.ItemName); else ImGui.TextUnformatted(a.ItemName);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) OpenItem(a.ItemId);
        ImGui.SameLine(); ImGui.TextDisabled(TransferPresentation.QualityLabel(a.Quality, anyLabel: "NQ"));
    }

    private void DrawSlotListed(ListingSlotView slot)
    {
        var l = slot.Listing;
        string Price(ListingRow row) => row.UnitPrice.IsKnown ? row.UnitPrice.Value.ToString("N0") : "?";
        switch (slot.Listed)
        {
            case ListingSlotListed.Match:
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.TextColored(Color(ListingStateTone.Green), FontAwesomeIcon.Check.ToIconString());
                ImGui.PopFont();
                break;
            case ListingSlotListed.PriceDiffers:
                ImGui.TextColored(Color(ListingStateTone.Info), Price(l!));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Listed at {Price(l!)} · plan {ListingPlanInput.Display(slot.Assignment!.UnitPrice, true)}");
                break;
            case ListingSlotListed.UnknownPrice:
                ImGui.TextDisabled("Price unknown");
                break;
            case ListingSlotListed.ShapeDiffers:
                ImGui.TextColored(Color(ListingStateTone.Info), $"×{l!.Quantity:N0} · {Price(l)}");
                break;
            case ListingSlotListed.NotListed:
                ImGui.TextColored(Color(ListingStateTone.Amber), "Not listed");
                break;
            case ListingSlotListed.Other:
                ImGui.TextDisabled($"{l!.ItemName} · {Price(l)}");
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) OpenItem(l.ItemId);
                break;
            default:
                if (slot.Number == 0) ImGui.TextDisabled("Excluded");
                return;
        }
        if (l is not null && drawingPulls.FirstOrDefault(p => ReferenceEquals(p.Listing, l)) is { } pull && ImGui.IsItemHovered())
            ImGui.SetTooltip(MarketRunPresentation.PullLabel(pull));
    }

    private static void RightText(string text, bool dim)
    {
        if (text.Length == 0) return;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
        if (dim) ImGui.TextDisabled(text); else ImGui.TextUnformatted(text);
    }

    private void DrawBulkBar(QuartermasterRuntimeSnapshot runtime, ListingRetainerRow retainer, IReadOnlyList<ListingSlotView> picked)
    {
        var planned = picked.Where(s => s.Assignment is not null).ToArray();
        var included = planned.Count(s => s.Assignment!.Enabled);
        var excluded = planned.Length - included;
        var editable = retainer.Available;
        var (browser, current) = Context(runtime, retainer);
        var adoptable = editable
            ? picked.Where(s => s.Listing is not null && s.Listed != ListingSlotListed.Match &&
                session.CanAdoptListed(retainer.RetainerId, s.Listing, browser, current)).ToArray()
            : [];
        var canInclude = excluded > 0 && excluded <= session.Free(retainer.RetainerId);
        var buttons = new List<(string Label, Action Apply)>();
        if (adoptable.Length > 0)
            buttons.Add(("Adopt listed", () => Rewrite(retainer, picked, s => adoptable.Contains(s) ? (true, ListingSlotPlan.Of(s.Listing!)) : (false, null))));
        if (included > 0)
            buttons.Add(("Exclude", () => Rewrite(retainer, picked, s => s.Assignment is { Enabled: true } a ? (true, ListingSlotPlan.Of(a) with { Enabled = false }) : (false, null))));
        if (canInclude)
            buttons.Add(("Include", () => Rewrite(retainer, picked, s =>
            {
                if (s.Assignment is not { Enabled: false } a) return (false, null);
                var stack = session.MaxStack(runtime.Browser, a.ItemId);
                return (true, ListingSlotPlan.Of(a) with { Enabled = true, Units = stack == 1 ? 1 : Math.Clamp(a.QuantityPerListing, 0, stack) });
            })));
        if (planned.Length > 0)
            buttons.Add(("Clear", () => Rewrite(retainer, picked, s => s.Assignment is null ? (false, null) : (true, null))));

        var style = ImGui.GetStyle();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(picked.Count == 1 ? "1 slot" : $"{picked.Count:N0} slots");
        if (editable)
        {
            var reserved = buttons.Sum(b => DalamudUiLayout.ButtonWidth(b.Label) + style.ItemSpacing.X) +
                (planned.Length > 0 ? BulkUnitsWidth + BulkPriceWidth + style.ItemSpacing.X * 2 : 0) + style.ItemSpacing.X;
            var itemWidth = Math.Max(BulkItemMinWidth, ImGui.GetContentRegionAvail().X - reserved);
            var items = picked.Select(s => s.Assignment is { } a ? (a.ItemId, a.Quality, a.ItemName) : default).Distinct().ToArray();
            var hint = items.Length == 1 && items[0].ItemId != 0 ? $"{items[0].ItemName} {TransferPresentation.QualityLabel(items[0].Quality, anyLabel: "NQ")}" :
                planned.Length > 0 ? "Mixed" : "Item";
            ImGui.SameLine();
            ResolveChoices(runtime, retainer.RetainerId, browser, bulkItemInput);
            if (DalamudSuggestionInputRenderer.Draw("RQSlotItem", bulkItemInput, choices, itemWidth, hint, 8, out var choice) && choice is not null)
                ApplyItem(runtime, retainer, picked, choice);
            if (planned.Length > 0)
            {
                ImGui.SameLine();
                var stacks = planned.Select(s => session.MaxStack(runtime.Browser, s.Assignment!.ItemId)).ToArray();
                if (stacks.All(stack => stack == 1))
                {
                    var start = ImGui.GetCursorPosX();
                    ImGui.TextDisabled("1");
                    ImGui.SameLine(start + BulkUnitsWidth + style.ItemSpacing.X);
                }
                else
                {
                    var units = BulkField("##slot-units", ref bulkUnits, Common(planned, a => a.QuantityPerListing, false), BulkUnitsWidth);
                    ImGui.SameLine();
                    // Units clamp to each slot's own stack size; non-stackable items stay at 1.
                    if (units is not null)
                        Rewrite(retainer, picked, s =>
                        {
                            if (s.Assignment is not { } a) return (false, null);
                            var stack = session.MaxStack(runtime.Browser, a.ItemId);
                            var value = stack == 1 ? 1 : ListingPlanInput.Commit(units, stack);
                            return value == 0 ? (false, null) : (true, ListingSlotPlan.Of(a) with { Units = value });
                        });
                }
                if (BulkField("##slot-price", ref bulkPrice, Common(planned, a => a.UnitPrice, true), BulkPriceWidth) is { } price)
                {
                    var value = ListingPlanInput.Commit(price, ListingPlanInput.MaxUnitPrice);
                    if (value > 0) Rewrite(retainer, picked, s => s.Assignment is { } a ? (true, ListingSlotPlan.Of(a) with { Price = value }) : (false, null));
                }
            }
        }
        foreach (var (label, apply) in buttons)
        {
            DalamudUiLayout.SameLineIfFits(label);
            if (ImGui.Button(label)) apply();
        }
    }

    private static (string Text, bool Mixed) Common(IReadOnlyList<ListingSlotView> planned, Func<ListingPlanAssignment, int> value, bool grouped)
    {
        var values = planned.Select(s => value(s.Assignment!)).Distinct().ToArray();
        return values.Length == 1 ? (ListingPlanInput.Display(values[0], grouped), false) : (string.Empty, true);
    }

    // Commits on Enter or deactivation after an edit; an untouched field commits nothing.
    private static string? BulkField(string id, ref string? buffer, (string Text, bool Mixed) common, float width)
    {
        var text = buffer ?? common.Text;
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputTextWithHint(id, common.Mixed ? "Mixed" : string.Empty, ref text, 16, ImGuiInputTextFlags.AutoSelectAll))
            buffer = text;
        if (ImGui.IsItemActivated()) buffer = text;
        if (!ImGui.IsItemDeactivated()) return null;
        var commit = ImGui.IsItemDeactivatedAfterEdit() ? buffer : null;
        buffer = null;
        return commit;
    }

    private void ApplyItem(QuartermasterRuntimeSnapshot runtime, ListingRetainerRow retainer,
        IReadOnlyList<ListingSlotView> picked, ListingAddChoice choice)
    {
        var stack = session.MaxStack(runtime.Browser, choice.ItemId);
        // Reuse the price this retainer already plans for the item; never carry another item's price or units over.
        var price = session.Draft?.Assignments.FirstOrDefault(a => a.RetainerId == retainer.RetainerId &&
            a.ItemId == choice.ItemId && a.Quality == choice.Quality && a.UnitPrice > 0)?.UnitPrice ?? 0;
        // Across characters one item keeps one price (unified pricing): another character's slot starts at the plan's.
        if (price == 0 && session.Draft is { } draft && (retainer.Character is not null || hubCharacter is not null || HasOtherCharacter(draft)))
            price = draft.Assignments.FirstOrDefault(a => a.ItemId == choice.ItemId && a.Quality == choice.Quality && a.UnitPrice > 0)?.UnitPrice ?? 0;
        // A terraced item's new slot starts at its Floor; the staircase is rewritten only by the next Set or Apply.
        if (session.Draft is { } terracedDraft && session.EffectiveTerrace(choice.ItemId, choice.Quality) is { IsFlat: false } &&
            ListingPlanCatalog.ItemFloor(terracedDraft.Assignments, choice.ItemId, choice.Quality) is > 0 and var floor)
            price = floor;
        Rewrite(retainer, picked, s => s.Assignment is { } a && a.ItemId == choice.ItemId && a.Quality == choice.Quality
            ? (false, null)
            : (true, new ListingSlotPlan(choice.ItemId, choice.ItemName, choice.Quality,
                stack == 1 ? 1 : 0, price, s.Assignment?.Enabled ?? true)));
    }

    private static bool HasOtherCharacter(ListingPlanDraft draft) =>
        draft.Assignments.Any(a => !ListingPlanCatalog.SameCharacter(a.EffectiveOwner(draft.Owner), draft.Owner));

    /// <summary>
    /// Applies one bulk edit. Every selected planned slot is passed through the rewrite (changed
    /// or not) so the selection follows it through regrouping. Freed slots drop out of the selection.
    /// </summary>
    private void Rewrite(ListingRetainerRow retainer, IReadOnlyList<ListingSlotView> picked,
        Func<ListingSlotView, (bool Change, ListingSlotPlan? Plan)> map)
    {
        var rewrites = new List<(ListingSlotKey Key, ListingSlotPlan? Plan)>();
        var untouched = new List<ListingSlotKey>();
        var changed = false;
        foreach (var slot in picked)
        {
            var (change, plan) = map(slot);
            var currentPlan = slot.Assignment is { } a ? ListingSlotPlan.Of(a) : null;
            if (change && plan != currentPlan)
            {
                changed = true;
                rewrites.Add((slot.Key, plan));
            }
            else if (currentPlan is not null) rewrites.Add((slot.Key, currentPlan));
            else untouched.Add(slot.Key);
        }
        if (!changed || session.RewriteSlots(retainer.RetainerId, retainer.RetainerName, rewrites, retainer.Character ?? hubCharacter) is not { } moved) return;
        slotSelection.Clear();
        foreach (var key in untouched.Concat(moved))
            slotSelection.SetSelected(key, true);
        bulkUnits = bulkPrice = null;
    }

    private static void DrawState(ListingStateView state)
    {
        ImGui.TextColored(Color(state.Tone), state.Text);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(ListingRetainerProjection.Tooltip(state));
    }

    // Navigation speaks only when it failed; a successful open offers the way back.
    private void DrawNavigationStatus()
    {
        if (navigation.IsRunning || string.IsNullOrWhiteSpace(navigation.Status)) return;
        if (navigation.LastFailed)
        {
            ImGui.PushTextWrapPos();
            ImGui.TextColored(Color(ListingStateTone.Amber), navigation.Status);
            ImGui.PopTextWrapPos();
        }
        if (!navigation.Status.StartsWith("Opened ", StringComparison.Ordinal)) return;
        if (ImGui.SmallButton("Return to retainer list")) _ = navigation.ReturnToRetainerListAsync();
        registry.RegisterLastButton("quartermaster.listings.return-to-list", "Return to retainer list", true,
            () => _ = navigation.ReturnToRetainerListAsync(), "Ready");
    }

    private void ResolveChoices(QuartermasterRuntimeSnapshot runtime, ulong retainer, BrowserProjection browser, DalamudSuggestionInputState input)
    {
        var query = input.Text.Trim().ToLowerInvariant();
        if (choiceCache.TryGetValue(retainer, out var cached) && cached.Query == query && cached.Revision == runtime.Revision)
        { choices = cached.Values; return; }
        if (!catalogs.TryGetValue(query, out var catalog))
        {
            // Keep transient search caching bounded while avoiding cross-retainer thrashing.
            if (catalogs.Count >= 32) catalogs.Clear();
            catalogs[query] = catalog = query.Length >= 2 ? searchItems(query, 64) : [];
        }
        choices = BuildAddChoices(query, retainer, browser, catalog, session.CanBeHq, listability);
        choiceCache[retainer] = (query, runtime.Revision, choices);
    }

    internal static IReadOnlyList<DalamudSuggestion<ListingAddChoice>> BuildAddChoices(string query, ulong retainerId,
        BrowserProjection browser, IReadOnlyList<ItemChoice> catalog, Func<uint, bool> canBeHq, Func<uint, bool?> listability)
    {
        query = query.Trim();
        var exactId = query.StartsWith('#') && uint.TryParse(query.AsSpan(1), out var parsed) ? parsed : (uint?)null;
        bool Match(uint id, string name) => exactId.HasValue ? id == exactId : name.Contains(query, StringComparison.OrdinalIgnoreCase);
        var owned = browser.Items.Where(i => listability(i.ItemId) is true && Match(i.ItemId, i.ItemName))
            .SelectMany(i => i.Stacks.GroupBy(s => s.Quality).Select(g => new
            { i.ItemId, i.ItemName, Quality = g.Key == FfxivItemQuality.HQ ? ItemQualityPolicy.HqOnly : ItemQualityPolicy.NqOnly,
                Here = g.Where(s => s.RetainerId == retainerId).Sum(s => s.Quantity), Owned = g.Sum(s => s.Quantity) }))
            .Where(i => i.Quality != ItemQualityPolicy.HqOnly || canBeHq(i.ItemId))
            .OrderByDescending(i => i.Here).ThenByDescending(i => i.Owned).ThenBy(i => i.ItemId)
            .Select(i => new DalamudSuggestion<ListingAddChoice>(new(i.ItemId, i.ItemName, i.Quality),
                $"{i.ItemName} {TransferPresentation.QualityLabel(i.Quality, anyLabel: "NQ")}", i.Here > 0 ? $"{i.Here:N0} here" : $"{i.Owned:N0} owned")).ToList();
        var seen = owned.Select(i => (i.Value.ItemId, i.Value.Quality)).ToHashSet();
        if (query.Length >= 2)
            foreach (var i in catalog.Where(i => listability(i.ItemId) is true && Match(i.ItemId, i.Name)))
                foreach (var q in canBeHq(i.ItemId) ? new[] { ItemQualityPolicy.NqOnly, ItemQualityPolicy.HqOnly } : new[] { ItemQualityPolicy.NqOnly })
                    if (seen.Add((i.ItemId, q))) owned.Add(new(new(i.ItemId, i.Name, q), $"{i.Label} {TransferPresentation.QualityLabel(q, anyLabel: "NQ")}"));
        var duplicateNames = owned.GroupBy(s => s.Value.ItemName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(s => s.Value.ItemId).Distinct().Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return owned.Select(s => duplicateNames.Contains(s.Value.ItemName)
            ? s with { Label = $"{s.Value.ItemName} · #{s.Value.ItemId} {TransferPresentation.QualityLabel(s.Value.Quality, anyLabel: "NQ")}" } : s).Take(64).ToArray();
    }
}
