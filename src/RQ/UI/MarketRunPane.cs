using Franthropy.Dalamud.UI.Drawing;
using Franthropy.Dalamud.UI.Inputs;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Windows;
using Franthropy.FFXIV.Filtering;
using Franthropy.Filtering.Evaluation;
using RQ.Domain;
using RQ.Interop;
using RQ.Planning;
using RQ.Runtime;
using RQ.Operations;

namespace RQ.UI;

/// <summary>
/// Side pane of the Market tab: the run bar, one row per planned or reserved item, and the craft export.
/// </summary>
internal sealed class MarketRunPane(Func<uint, uint?> resolveWorkshopProject, string configDirectory,
    MarketMafiosoSavedJobClient importer)
{
    // Pane widths at which the Listed and Goes to columns join Item | Reserve | Craft.
    private const float ListedColumnWidth = 470;
    private const float GoesToColumnWidth = 620;
    // Below this the Reserve cell drops its bar and over-reserve figure so the Item column keeps room.
    private const float ReserveBarWidth = 360;
    private const string AcknowledgePopup = "Acknowledge market receipt";
    private static readonly TimeSpan StartAfterSaveTimeout = TimeSpan.FromSeconds(10);

    private (long Runtime, int Draft, DateTime Date, bool Reorganize) cacheKey = (-1, -1, default, false);
    private ListingPlanDraft? cachedDraft;
    private MarketRunEvaluation run = new(null, 0, [], [], []);
    private MarketRunCraftExportResult export = new(null, [], []);
    private Dictionary<(uint ItemId, ItemQualityPolicy Quality), int> stowByItem = [];
    private bool stowKnown;
    private string? status;
    private bool reorganizeRetainers;
    private DateTime? startAfterSave;
    // Set when the pending save-then-start restocks one retainer instead of running the whole plan.
    private ulong? startAfterSaveRetainer;
    // Set when the pending save-then-start restocks one character instead of running the whole plan.
    private OwnerScope? startAfterSaveCharacter;
    // Each planned retainer's own slice, evaluated over the logged-in character's live projection; reset with the cache.
    private readonly Dictionary<ulong, MarketRunEvaluation> retainerRuns = [];
    private IReadOnlyList<MarketRunItem> items = [];
    // Set only for a plan that lists on another character or names a supply source; null keeps the single-character pane.
    private MultiCharacterMarketRunPlan? multi;
    // Every character's run once the supply leg lands; set with multi. Every figure the pane shows comes from it.
    private MultiCharacterPostSupply? post;
    private Dictionary<(uint ItemId, ItemQualityPolicy Quality), ItemFlow> flows = [];
    private bool ownerComplete;
    private bool multiHasWork;
    private HashSet<(uint ItemId, ItemQualityPolicy Quality)> unobservedItems = [];
    internal MarketRunExecutor? Executor { get; set; }
    /// <summary>Starts, stops and clears every run: a single-character plan goes straight through to <see cref="Executor"/>.</summary>
    internal MultiCharacterMarketRunExecutor? MultiCharacterRuns { get; set; }
    /// <summary>Other characters' last observed stock, for plans that list on or are supplied by them.</summary>
    internal CourierSession? Courier { get; set; }
    internal MarketRunHistoryWindow? History { get; set; }
    /// <summary>Opens the Market Placement view, filtered to the named item when given.</summary>
    internal Action<uint>? OpenItem { get; set; }
    internal Action<string?>? OpenPlacement { get; set; }
    internal AgentBridgeUiReviewRegistry? Registry { get; set; }

    internal IReadOnlyList<MarketRunItem> Items(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session)
    {
        Update(runtime, session);
        return items;
    }
    internal MarketRunRetainer? Retainer(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong id)
    {
        Update(runtime, session);
        return run.Retainers.FirstOrDefault(r => r.RetainerId == id);
    }

    private void Update(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session)
    {
        if (session.Draft is not { } draft) return;
        var key = (runtime.Revision, session.Version, DateTime.Today, reorganizeRetainers);
        if (cacheKey == key && ReferenceEquals(cachedDraft, draft)) return;
        cacheKey = key; cachedDraft = draft;
        retainerRuns.Clear();
        var view = MarketRunPresentation.PlanView(draft);
        var plan = view;
        var local = view.Owner;
        multi = null;
        post = null;
        flows = [];
        unobservedItems = [];
        if (MultiCharacterMarketRunExecutor.RequiresOrchestration(view))
        {
            // Every character is planned over its own projection; the logged-in character's slice (the owner's, unless a
            // participant opened a shared plan) keeps the stow and move figures below, over its live projection.
            local = runtime.Owner.HasStableIdentity ? runtime.Owner : view.Owner;
            var projections = MarketRunPresentation.Projections(runtime, Courier, view);
            multi = MultiCharacterMarketRunPlanner.Evaluate(view, projections);
            post = MultiCharacterMarketRunPlanner.PostSupply(multi, projections);
            plan = multi.RunFor(local)?.Plan ?? ListingPlanCatalog.ForCharacter(view, local);
            run = multi.RunFor(local)?.Run ?? MarketRunPlanner.Evaluate(plan, runtime.Browser);
        }
        else run = MarketRunPlanner.Evaluate(plan, runtime.Browser);
        stowByItem = [];
        // Only this plan's items stow or relocate; placement for other items is never the run's business.
        var placements = MarketRunPlanner.PlanPlacements(plan, PlacementCatalog.OwnerPlacements(runtime.State, runtime.Owner));
        var bags = MarketRunPlanner.ProjectedStowRequests(plan.Id, placements, run, runtime.Browser.Items
            .SelectMany(i => i.Stacks).Where(s => s.ScopeKind == BrowserScopeKind.Player)
            .Select(s => (s.ItemId, s.Quality == FfxivItemQuality.HQ, s.Quantity)), runtime.Owner);
        stowKnown = bags is not null;
        if (bags is not null)
        {
            IReadOnlyList<StowageDepositRequest> moves = reorganizeRetainers
                ? MarketRunPlanner.RelocationRequests(plan.Id, placements, runtime.Retainers, runtime.Owner) : [];
            // Bag requests route first so relocation only gets the room stowing leaves (one projection for both):
            // the bag share is the same with or without the moves behind it.
            int Stack(uint id) => session.MaxStack(runtime.Browser, id);
            var stowed = PlacementRouter.LocalBatch(bags, runtime.Retainers, runtime.Owner, Stack, DateTime.UtcNow);
            var moved = moves.Count == 0 ? 0
                : PlacementRouter.LocalBatch(bags.Concat(moves), runtime.Retainers, runtime.Owner, Stack, DateTime.UtcNow).PlannedQuantity - stowed.PlannedQuantity;
            foreach (var route in stowed.Routes.Where(r => r.RoutedQuantity > 0))
            {
                if (placements.FirstOrDefault(r => r.Id == route.Request.SourceRuleId) is not { } rule) continue;
                var itemKey = (rule.ItemId, rule.Quality);
                stowByItem[itemKey] = stowByItem.GetValueOrDefault(itemKey) + route.RoutedQuantity;
            }
            // Units the courier carries away from this character are not also stowed here.
            if (post is not null)
                foreach (var itemKey in stowByItem.Keys.ToArray())
                    if (post.Outbound(local, itemKey.ItemId, itemKey.Quality).Sum(t => t.Quantity) is var outbound and > 0)
                        stowByItem[itemKey] = Math.Max(0, stowByItem[itemKey] - outbound);
            run = run with
            {
                StowUnits = stowByItem.Values.Sum(),
                MoveUnits = Math.Max(0, moved),
            };
        }
        ownerComplete = run.IsComplete;
        if (multi is not null)
        {
            var owner = run;
            multiHasWork = multi.SupplyTransfers.Count > 0 || multi.UnobservedCharacters.Count > 0 ||
                MarketRunExecutor.HasWork(owner, reorganizeRetainers) ||
                multi.PerCharacterRuns.Any(r => !ListingPlanCatalog.SameCharacter(r.Character, local) &&
                    (!r.Run.IsComplete || MarketRunExecutor.HasWork(r.Run, false)));
            run = MarketRunPresentation.Combine(view, multi, post!, owner, local);
            unobservedItems = run.Items.Where(i => !i.ListedUnits.IsKnown).Select(i => (i.ItemId, i.Quality)).ToHashSet();
            foreach (var item in run.Items)
            {
                var routes = multi.SupplyTransfers.Where(t => t.ItemId == item.ItemId && t.Quality == item.Quality).ToArray();
                flows[(item.ItemId, item.Quality)] = new ItemFlow(
                    post!.Runs.Sum(r => r.LocalUnits(item.ItemId, item.Quality)),
                    post.Runs.Sum(r => r.CourierUnits(item.ItemId, item.Quality)),
                    // Only a participating source's stock is counted in the plan's reserves.
                    routes.Where(t => post.RunFor(t.Source) is not null).Sum(t => t.Quantity),
                    routes);
            }
        }
        items = MarketRunPresentation.DisplayItems(run, draft);
        export = MarketRunCraftExport.Export($"Market run {DateTime.Today:yyyy-MM-dd}", run.CraftQueue,
            resolveWorkshopProject, DateTime.UtcNow);
    }

    /// <param name="runtime">Current runtime snapshot.</param>
    /// <param name="session">Shared Listing Plan draft session (its draft is non-null when this is called).</param>
    /// <param name="retainers">Projection of every retainer row, unfiltered by the Market search box.</param>
    /// <param name="selectedRetainerId">Retainer currently expanded in the list, if any.</param>
    public void Draw(
        QuartermasterRuntimeSnapshot runtime,
        ListingPlanDraftSession session,
        IReadOnlyList<ListingRetainerRow> retainers,
        ulong? selectedRetainerId)
    {
        if (session.Draft is not { } draft) return;
        Update(runtime, session);
        StartAfterSave(runtime, session);
        DrawRunBar(runtime, session);
        DrawTable(runtime, session, draft, retainers, selectedRetainerId);
        DrawFooter();
    }

    // ---- Run bar ---------------------------------------------------------------------------------

    private static float BarHeight => (ImGui.GetTextLineHeight() * 2.4f) + 4;

    private void DrawRunBar(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session)
    {
        var executor = Executor;
        var runs = MultiCharacterRuns;
        var result = executor?.Result;
        var foreign = result is not null && !result.Owner.Matches(runtime.Owner);
        if (runs is { IsRunning: true }) DrawMultiRunning(runs, executor);
        else if (executor is { IsRunning: true }) DrawRunning(executor);
        else if (executor is not null && result is { RequiresAcknowledgement: true } && !foreign) DrawReview(executor, result);
        else DrawReady(runtime, session, executor);
        // A completed multi-character run lives in Last run; only one that needs attention stays inline.
        if (runs is { IsRunning: false, Result: { State: not "Completed" } outcome }) DrawMultiResult(runs, outcome);

        if (foreign && result!.RequiresAcknowledgement)
            Notice(ResultOwnerLabel(result.Owner) + " requires review on that character.");
        if (executor?.PersistenceError is { } persistence) Notice(persistence);
        if (runs?.PersistenceError is { } multiPersistence) Notice(multiPersistence);
        if (History?.Warning is { } historyWarning) Notice(historyWarning);
    }

    private static void Notice(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Amber);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    private void DrawReady(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, MarketRunExecutor? executor)
    {
        var origin = ImGui.GetCursorScreenPos();
        var right = origin.X + ImGui.GetContentRegionAvail().X;
        // Another character's figures are its last observation: each character is evaluated afresh once logged in on it,
        // so only the logged-in character's own observations gate the start.
        var reason = executor is null ? "Market runs are unavailable." :
            multi is not null && MultiCharacterRuns is null ? "Multi-character runs are unavailable." :
            !(multi is null ? run.IsComplete : ownerComplete) ? "Observations incomplete." :
            session.IsDirty && session.Issues(runtime).Count > 0 ? "The Listing Plan has problems to fix before it can be saved." :
            !(multi is null ? MarketRunExecutor.HasWork(run, reorganizeRetainers) : multiHasWork) ? "Nothing to do." :
            !(MultiCharacterRuns?.CanStart ?? executor.CanStart) ? "Automation busy." : null;
        var s = ImGuiHelpers.GlobalScale;
        var gap = 14 * s;
        ImGui.BeginDisabled(reason is not null || startAfterSave is not null);
        if (UiLayout.PrimaryButton("Start run##RQMarketRunStart", new Vector2(ImGui.CalcTextSize("Start run").X + (28 * s), 0)))
            Start(runtime, session);
        ImGui.EndDisabled();
        if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(reason);

        ImGui.SameLine(0, gap);
        DrawStat(ToList(out var listTooltip), "to list", QuartermasterPalette.Run, listTooltip);
        if (multi is { SupplyTransfers.Count: > 0 })
        {
            ImGui.SameLine(0, gap);
            DrawStat(run.IsComplete ? multi.SupplyTransfers.Sum(t => (long)t.Quantity).ToString("N0") : "—", "via courier",
                QuartermasterPalette.Courier, CourierTooltip());
        }
        ImGui.SameLine(0, gap);
        DrawStat(stowKnown && run.IsComplete ? run.StowUnits.ToString("N0") : "—", "to stow", QuartermasterPalette.Green, null);
        ImGui.SameLine(0, gap);
        DrawStat(run.IsComplete ? run.CraftQueue.Sum(l => (long)l.Quantity).ToString("N0") : "—", "to craft",
            QuartermasterPalette.Amber, null);
        if (reorganizeRetainers && stowKnown && run.MoveUnits > 0)
        {
            ImGui.SameLine(0, gap);
            DrawStat(run.MoveUnits.ToString("N0"), "to move", QuartermasterPalette.Info, null);
        }
        var statsRight = ImGui.GetItemRectMax().X;

        // One frame-height row: Start run, the counts, Last run, then Reorganize retainers at the right edge. What
        // doesn't fit wraps below so the table still starts on a clean line.
        var (link, linkTooltip) = LastRun(runtime);
        var linkWidth = link is null ? 0 : ImGui.CalcTextSize("Last run ").X + ImGui.CalcTextSize(link).X;
        const string checkLabel = "Reorganize retainers";
        var checkWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(checkLabel).X;
        var spacing = ImGui.GetStyle().ItemSpacing.Y;
        var textOffset = ImGui.GetStyle().FramePadding.Y;
        var below = origin.Y + ImGui.GetFrameHeight() + spacing;
        if (right - statsRight >= checkWidth + gap)
        {
            ImGui.SetCursorScreenPos(new Vector2(right - checkWidth, origin.Y));
            DrawReorganize();
            if (link is not null)
            {
                if (right - checkWidth - statsRight >= linkWidth + (2 * gap))
                    DrawLastRun(link, linkTooltip, new Vector2(right - checkWidth - gap - linkWidth, origin.Y + textOffset));
                else
                {
                    DrawLastRun(link, linkTooltip, new Vector2(origin.X, below));
                    below += ImGui.GetTextLineHeight() + spacing;
                }
            }
        }
        else
        {
            ImGui.SetCursorScreenPos(new Vector2(origin.X, below));
            DrawReorganize();
            var checkTop = below;
            below += ImGui.GetFrameHeight() + spacing;
            if (link is not null)
            {
                var x = Math.Max(ImGui.GetItemRectMax().X + gap, right - linkWidth);
                if (x + linkWidth <= right) DrawLastRun(link, linkTooltip, new Vector2(x, checkTop + textOffset));
                else
                {
                    DrawLastRun(link, linkTooltip, new Vector2(origin.X, below));
                    below += ImGui.GetTextLineHeight() + spacing;
                }
            }
        }
        // Lands the cursor exactly on the next row's top, level with the retainer list beside this pane.
        ImGui.SetCursorScreenPos(new Vector2(origin.X, below - spacing));
        ImGui.Dummy(Vector2.Zero);
    }

    private string ToList(out string? tooltip)
    {
        tooltip = null;
        if (!run.IsComplete || run.Retainers.Any(r => !r.RefillListings.IsKnown)) return "—";
        int Total(Func<MarketRunRetainer, FieldEvidence<int>> pick) => run.Retainers.Sum(r => pick(r) is { IsKnown: true } v ? v.Value : 0);
        var reprice = run.Retainers.SelectMany(r => r.Assignments).Sum(a => a.RepriceListings is { IsKnown: true } v ? v.Value : 0);
        var parts = new[]
        {
            (Total(r => r.RefillListings), "listings to post"),
            (reprice, "to reprice"),
            (Total(r => r.PullListings), "to pull for room"),
            (Total(r => r.BlockedBySlotsListings), "with no free slot"),
            (Total(r => r.UnfilledListings), "short of stock"),
        };
        var lines = new List<string>();
        // Each character's share, with what the courier feeds it, when more than one character lists.
        if (post is { } supplied && (supplied.Runs.Count > 1 || supplied.Transfers.Count > 0))
        {
            var shares = new List<string>();
            foreach (var character in supplied.Runs)
            {
                var courier = character.CourierToListListings;
                var own = character.ToListListings - courier;
                if (own > 0) shares.Add($"{own:N0} {character.Character.CharacterName}");
                if (courier > 0) shares.Add($"{courier:N0} {character.Character.CharacterName} (via courier)");
            }
            if (shares.Count > 0) lines.Add(string.Join(" · ", shares));
        }
        if (parts.Skip(1).Any(p => p.Item1 > 0))
            lines.AddRange(parts.Where(p => p.Item1 > 0).Select(p => $"{p.Item1:N0} {p.Item2}"));
        if (lines.Count > 0) tooltip = string.Join("\n", lines);
        return parts[0].Item1.ToString("N0");
    }

    /// <summary>"Wei Ning → Dredgen Hope: 10 Shark-class Bow NQ · …" per route, then anything no character's surplus covers.</summary>
    private string? CourierTooltip()
    {
        if (multi is null) return null;
        var lines = multi.SupplyTransfers
            .GroupBy(t => (Source: t.Source.CharacterName, Destination: t.Destination.CharacterName))
            .Select(g => $"{g.Key.Source} → {g.Key.Destination}: {string.Join(" · ", g.Select(t => $"{t.Quantity:N0} {Label(t.ItemName, t.Quality)}"))}")
            .ToList();
        var shortfalls = multi.Needs.Where(n => n.UncoveredUnits is { IsKnown: true, Value: > 0 }).ToArray();
        if (shortfalls.Length > 0)
            lines.Add("Still short: " + string.Join(" · ", shortfalls.Select(n => $"{n.UncoveredUnits.Value:N0} {Label(n.ItemName, n.Quality)} on {n.Character.CharacterName}")));
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>An inline count: the number slightly larger in <paramref name="color"/>, then its dim label, sharing a baseline.</summary>
    private static void DrawStat(string value, string label, Vector4 color, string? tooltip)
    {
        var top = ImGui.GetCursorPosY() + ImGui.GetStyle().FramePadding.Y;
        var line = ImGui.GetTextLineHeight();
        ImGui.BeginGroup();
        ImGui.SetWindowFontScale(1.15f);
        ImGui.SetCursorPosY(top + ((line - ImGui.GetTextLineHeight()) * .8f));
        ImGui.TextColored(color, value);
        ImGui.SetWindowFontScale(1f);
        ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
        ImGui.SetCursorPosY(top);
        ImGui.TextDisabled(label);
        ImGui.EndGroup();
        if (tooltip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
    }

    private void DrawReorganize()
    {
        ImGui.Checkbox("Reorganize retainers##RQMarketRunReorganize", ref reorganizeRetainers);
        Registry?.RegisterLastItem("quartermaster.listings.market-run.reorganize-retainers", "Reorganize retainers",
            AgentBridgeUiControlKind.Toggle, true, reorganizeRetainers, reorganizeRetainers ? "on" : "off",
            () => reorganizeRetainers = !reorganizeRetainers);
    }

    /// <summary>
    /// The newest run for the Last run link: a completed multi-character run (its per-character summary in the tooltip)
    /// when it ended after this character's latest market run, else that market run. Null when neither exists.
    /// </summary>
    private (string? Value, string Tooltip) LastRun(QuartermasterRuntimeSnapshot runtime)
    {
        var latest = History?.Latest(runtime.Owner);
        if (MultiCharacterRuns is { IsRunning: false, Result: { State: "Completed" } done } &&
            (latest is null || (done.FinishedAtUtc ?? done.StartedAtUtc ?? default) >= (latest.StartedAtUtc ?? default)))
        {
            var scope = !string.IsNullOrEmpty(done.RetainerName) ? $" · {done.RetainerName}" :
                !string.IsNullOrEmpty(done.CharacterName) ? $" · {done.CharacterName}" : string.Empty;
            var lines = new List<string> { $"{done.PlanName}{scope} · {done.State}" };
            if (done.SupplyUnits > 0) lines.Add($"Supply: {done.SupplyUnits:N0} units via courier");
            foreach (var character in done.Characters)
                lines.Add(character.State is "Completed" or "NothingToDo"
                    ? $"{character.CharacterName}: Listed {character.Listed:N0} · Repriced {character.Repriced:N0}" +
                      (character.StillShort > 0 ? $" · {character.StillShort:N0} short" : string.Empty)
                    : $"{character.CharacterName}: {(character.State == "NotRun" ? "Not run" : character.State)}");
            return ($"{When(done.StartedAtUtc)} · {done.State}", string.Join("\n", lines));
        }
        if (latest is null) return (null, string.Empty);
        var reason = string.IsNullOrWhiteSpace(latest.Reason) ? string.Empty : latest.Reason + "\n";
        return ($"{When(latest.StartedAtUtc)} · {latest.State}", reason + MarketRunHistoryWindow.Summary(latest));
    }

    private static string When(DateTime? utc) => utc is { } value
        ? value.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture)
        : "unknown time";

    /// <summary>"Last run &lt;time · state&gt;"; the value opens Market run history.</summary>
    private void DrawLastRun(string value, string tooltip, Vector2 position)
    {
        ImGui.SetCursorScreenPos(position);
        ImGui.TextDisabled("Last run");
        ImGui.SameLine(0, ImGui.CalcTextSize(" ").X);
        var at = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(value);
        if (ImGui.InvisibleButton("##RQMarketRunLastRun", size)) History?.Open();
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        draw.AddText(at, ImGui.GetColorU32(ImGuiCol.Text), value);
        var dim = ImGui.GetColorU32(hovered ? ImGuiCol.Text : ImGuiCol.TextDisabled);
        for (var x = at.X; x < at.X + size.X; x += 3)
            draw.AddLine(new Vector2(x, at.Y + size.Y), new Vector2(Math.Min(x + 1, at.X + size.X), at.Y + size.Y), dim);
        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip(tooltip);
        }
        Registry?.RegisterLastButton("quartermaster.listings.market-run.last-run", "Open market run history", History is not null,
            () => History?.Open(), value);
    }

    private void DrawRunning(MarketRunExecutor executor)
    {
        if (ImGui.Button("Cancel##RQMarketRunCancel", new Vector2(ImGui.CalcTextSize("Cancel").X + 40, BarHeight))) executor.Cancel();
        ImGui.SameLine(0, 16);
        DrawProgress(executor.Status, executor.PostedListings, executor.ListingTarget);
    }

    /// <summary>A multi-character run: its phase, the active character's listing progress while it lists, and Stop.</summary>
    private void DrawMultiRunning(MultiCharacterMarketRunExecutor runs, MarketRunExecutor? markets)
    {
        ImGui.BeginDisabled(runs.IsStopping);
        if (ImGui.Button("Stop##RQMultiMarketRunStop", new Vector2(ImGui.CalcTextSize("Stop").X + 40, BarHeight))) runs.Stop();
        ImGui.EndDisabled();
        if (runs.IsStopping && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Stopping");
        Registry?.RegisterLastButton("quartermaster.listings.market-run.multi.stop", "Stop the multi-character market run", !runs.IsStopping,
            runs.Stop, MarketRunPresentation.PhaseLabel(runs.Phase, runs.ActiveCharacter));
        ImGui.SameLine(0, 16);
        var phase = MarketRunPresentation.PhaseLabel(runs.Phase, runs.ActiveCharacter);
        var listing = runs.Phase == MultiCharacterRunPhase.Listing && markets is { IsRunning: true };
        var detail = listing ? markets!.Status : runs.Status;
        var status = runs.IsStopping ? $"{phase} · Stopping" : string.IsNullOrWhiteSpace(detail) ? phase : $"{phase} · {detail}";
        DrawProgress(status, listing ? markets!.PostedListings : 0, listing ? markets!.ListingTarget : 0);
    }

    private static void DrawProgress(string status, int posted, int target)
    {
        var height = BarHeight;
        var origin = ImGui.GetCursorScreenPos();
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        var counts = target > 0 && posted <= target ? $"{posted:N0} of {target:N0} listed" :
            posted > 0 ? $"{posted:N0} listed" : string.Empty;
        var countsWidth = counts.Length == 0 ? 0 : ImGui.CalcTextSize(counts).X;
        var line = ImGui.GetTextLineHeight();
        var top = origin.Y + ((height - line - 10) / 2);
        var draw = ImGui.GetWindowDrawList();
        ImGui.PushClipRect(origin, new Vector2(origin.X + width - countsWidth - 12, origin.Y + height), true);
        draw.AddText(new Vector2(origin.X, top), ImGui.GetColorU32(ImGuiCol.Text), status);
        ImGui.PopClipRect();
        if (counts.Length > 0)
            draw.AddText(new Vector2(origin.X + width - countsWidth, top), ImGui.GetColorU32(ImGuiCol.TextDisabled), counts);
        if (target > 0)
        {
            var barTop = top + line + 4;
            draw.AddRectFilled(new Vector2(origin.X, barTop), new Vector2(origin.X + width, barTop + 6), ImGui.GetColorU32(DalamudSegmentBarStyle.Default.Empty));
            var fraction = Math.Clamp((float)posted / target, 0, 1);
            if (fraction > 0)
                draw.AddRectFilled(new Vector2(origin.X, barTop), new Vector2(origin.X + (width * fraction), barTop + 6),
                    ImGui.GetColorU32(UiLayout.PrimaryActive));
        }
        ImGui.Dummy(new Vector2(width, height));
    }

    /// <summary>
    /// The last multi-character run's outcome: its state, the supply leg, and one line per character, until cleared.
    /// Clear waits only for a courier run still going: custody stays with the courier pane.
    /// </summary>
    private void DrawMultiResult(MultiCharacterMarketRunExecutor runs, MultiCharacterMarketRunRecord outcome)
    {
        ImGui.Dummy(new Vector2(0, 2));
        var good = outcome.State is "Completed";
        ImGui.AlignTextToFramePadding();
        var scope = !string.IsNullOrEmpty(outcome.RetainerName) ? outcome.RetainerName : outcome.CharacterName;
        var title = string.IsNullOrEmpty(scope) ? outcome.PlanName : $"{outcome.PlanName} · {scope}";
        ImGui.TextColored(good ? QuartermasterPalette.Green : QuartermasterPalette.Amber, $"{title} · {outcome.State}");
        if (!string.IsNullOrWhiteSpace(outcome.Reason) && ImGui.IsItemHovered()) ImGui.SetTooltip(outcome.Reason);
        ImGui.SameLine();
        ImGui.TextDisabled(When(outcome.StartedAtUtc));
        DalamudUiLayout.SameLineIfFits("Clear");
        ImGui.BeginDisabled(!runs.CanClear);
        if (ImGui.SmallButton("Clear##RQMultiMarketRunClear")) runs.Clear();
        ImGui.EndDisabled();
        if (!runs.CanClear && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Courier run in progress");
        Registry?.RegisterLastButton("quartermaster.listings.market-run.multi.clear", "Clear the multi-character run result", runs.CanClear,
            runs.Clear, $"{outcome.PlanName} · {outcome.State}");
        if (outcome.SupplyUnits > 0 || outcome.SupplyState is not ("" or "NothingToMove"))
        {
            var supplied = outcome.SupplyState == "Completed";
            ImGui.TextDisabled("Supply:");
            ImGui.SameLine(0, 4);
            var text = $"{(string.IsNullOrWhiteSpace(outcome.SupplyState) ? "Pending" : outcome.SupplyState)} · {outcome.SupplyUnits:N0} units";
            if (supplied) ImGui.TextUnformatted(text); else ImGui.TextColored(QuartermasterPalette.Amber, text);
            if (!string.IsNullOrWhiteSpace(outcome.SupplyDetail) && ImGui.IsItemHovered()) ImGui.SetTooltip(outcome.SupplyDetail);
        }
        foreach (var character in outcome.Characters)
        {
            ImGui.TextDisabled($"{character.CharacterName}:");
            ImGui.SameLine(0, 4);
            switch (character.State)
            {
                case "Completed" or "NothingToDo":
                    ImGui.TextUnformatted($"Listed {character.Listed:N0} · Repriced {character.Repriced:N0}");
                    if (character.StillShort > 0)
                    {
                        ImGui.SameLine(0, 6);
                        ImGui.TextColored(QuartermasterPalette.Amber, $"{character.StillShort:N0} short");
                    }
                    break;
                case "Pending" or "NotRun":
                    ImGui.TextDisabled(character.State == "NotRun" ? "Not run" : "Pending");
                    break;
                default:
                    ImGui.TextColored(QuartermasterPalette.Amber, string.IsNullOrWhiteSpace(character.Reason) ? character.State : $"{character.State} · {character.Reason}");
                    if (ImGui.IsItemHovered() && !string.IsNullOrWhiteSpace(character.Reason)) ImGui.SetTooltip(character.Reason);
                    break;
            }
        }
    }

    private void DrawReview(MarketRunExecutor executor, MarketRunRecord result)
    {
        var height = BarHeight;
        if (UiLayout.PrimaryButton("Review…##RQMarketRunReview", new Vector2(ImGui.CalcTextSize("Review…").X + 40, height)))
            ImGui.OpenPopup(AcknowledgePopup);
        ImGui.SameLine(0, 16);
        var unconfirmed = MarketRunHistoryWindow.Unconfirmed(result);
        var headline = unconfirmed.Length == 1
            ? Capitalize(unconfirmed[0].Label)
            : $"{unconfirmed.Length} moves: {string.Join(", ", unconfirmed.Select(m => m.Label))}";
        ImGui.BeginGroup();
        var top = ImGui.GetCursorPosY();
        var line = ImGui.GetTextLineHeightWithSpacing();
        ImGui.SetCursorPosY(top + Math.Max(0, (height - line - ImGui.GetTextLineHeight()) / 2));
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(QuartermasterPalette.Amber, headline);
        ImGui.PopTextWrapPos();
        ImGui.TextDisabled($"Last run stopped here · {When(result.StartedAtUtc)}");
        ImGui.EndGroup();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join("\n", unconfirmed.Select(m => $"{m.Label}: {m.Detail}")));

        if (DalamudOwnedPopup.BeginOpaquePopup(AcknowledgePopup))
        {
            ImGui.TextWrapped($"Quartermaster couldn't confirm {unconfirmed.Length} item move(s). Check your retainer and inventory in game. New runs stay blocked until you confirm. Nothing will be retried automatically; the summary stays in Market run history.");
            foreach (var move in unconfirmed) ImGui.TextWrapped($"{move.Label}: {move.Detail}");
            if (ImGui.Button("Checked, unblock runs")) { executor.Clear(); ImGui.CloseCurrentPopup(); }
            ImGui.SameLine(); if (ImGui.Button("Not yet")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// Why one retainer's on-the-fly restock cannot start now, as its button's tooltip; null when it can. A retainer of
    /// the logged-in character is gated on its own slice's observations and work; another character's retainer is
    /// evaluated once logged in on it, as Start run does.
    /// </summary>
    internal string? RetainerRunBlockReason(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong retainerId)
    {
        if (session.Draft is not { } draft) return "No Listing Plan is open.";
        Update(runtime, session);
        if (Executor is null || MultiCharacterRuns is null) return "Market runs are unavailable.";
        var view = MarketRunPresentation.PlanView(draft);
        if (ListingPlanCatalog.RetainerOwner(view, retainerId) is not { } owner) return "Nothing planned on this retainer.";
        if (runtime.Owner.HasStableIdentity && ListingPlanCatalog.SameCharacter(owner, runtime.Owner))
        {
            if (!retainerRuns.TryGetValue(retainerId, out var slice))
                retainerRuns[retainerId] = slice = MarketRunPlanner.Evaluate(
                    MultiCharacterMarketRunExecutor.LocalRetainerSlice(view, retainerId, runtime.Owner), runtime.Browser);
            if (!slice.IsComplete) return "Observations incomplete.";
            if (session.IsDirty && session.Issues(runtime).Count > 0) return "The Listing Plan has problems to fix before it can be saved.";
            var hasSupply = multi is not null && multi.SupplyTransfers.Any(t =>
                ListingPlanCatalog.SameCharacter(t.Destination, runtime.Owner) &&
                MultiCharacterMarketRunPlanner.ListingNeed(slice, new ListingItemKey(t.ItemId, t.Quality)) > 0);
            if (!MarketRunExecutor.HasWork(slice, false) && !hasSupply) return "Nothing to do.";
        }
        else if (session.IsDirty && session.Issues(runtime).Count > 0) return "The Listing Plan has problems to fix before it can be saved.";
        if (startAfterSave is not null || !MultiCharacterRuns.CanStart) return "Automation busy.";
        return null;
    }

    /// <summary>
    /// Why one character's on-the-fly restock cannot start now, as its button's tooltip; null when it can. The
    /// logged-in character is gated on its own slice's observations and work; another character is evaluated once
    /// logged in on it, as Start run does.
    /// </summary>
    internal string? CharacterRunBlockReason(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, OwnerScope character)
    {
        if (session.Draft is not { } draft) return "No Listing Plan is open.";
        Update(runtime, session);
        if (Executor is null || MultiCharacterRuns is null) return "Market runs are unavailable.";
        if (!draft.Assignments.Any(a => a.Enabled && ListingPlanCatalog.SameCharacter(a.EffectiveOwner(draft.Owner), character)))
            return "Nothing planned on this character.";
        if (runtime.Owner.HasStableIdentity && ListingPlanCatalog.SameCharacter(character, runtime.Owner))
        {
            var slice = multi is null ? run : multi.RunFor(character)?.Run;
            if (slice is null || !slice.IsComplete) return "Observations incomplete.";
            if (session.IsDirty && session.Issues(runtime).Count > 0) return "The Listing Plan has problems to fix before it can be saved.";
            var hasSupply = multi is not null && multi.SupplyTransfers.Any(t => ListingPlanCatalog.SameCharacter(t.Destination, character));
            if (!MarketRunExecutor.HasWork(slice, false) && !hasSupply) return "Nothing to do.";
        }
        else if (session.IsDirty && session.Issues(runtime).Count > 0) return "The Listing Plan has problems to fix before it can be saved.";
        if (startAfterSave is not null || !MultiCharacterRuns.CanStart) return "Automation busy.";
        return null;
    }

    /// <summary>Restocks every retainer of one character on the fly without changing the plan; pending edits are saved first.</summary>
    internal void StartCharacter(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, OwnerScope character)
    {
        status = null;
        if (!session.IsDirty)
        {
            if (MultiCharacterRuns is { } runs && session.Draft is { } draft &&
                ListingPlanCatalog.FindPlan(runtime.State, runtime.Owner, draft.PlanId) is { } plan)
                _ = runs.RunCharacterAsync(plan, character, session.IsDirty);
            return;
        }
        session.Save(runtime);
        if (session.IsDirty || session.Error is not null) return;
        startAfterSave = DateTime.UtcNow;
        startAfterSaveRetainer = null;
        startAfterSaveCharacter = character with { };
    }

    /// <summary>The retainer's listings this run posts, split into the character's own stock and courier-fed units.</summary>
    internal (int Local, int Courier) RetainerToList(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong retainerId)
    {
        Update(runtime, session);
        if (post?.RunForRetainer(retainerId) is { } character)
            return (character.LocalListings(retainerId), character.CourierListings(retainerId));
        return (run.Retainers.FirstOrDefault(r => r.RetainerId == retainerId)?.RefillListings is { IsKnown: true, Value: > 0 } refill
            ? refill.Value : 0, 0);
    }

    /// <summary>Where a retainer's courier-fed listings come from, and what stays short after supply; null without courier supply.</summary>
    internal string? RetainerCourierDetail(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong retainerId)
    {
        Update(runtime, session);
        if (post?.RunForRetainer(retainerId) is not { } character || character.CourierListings(retainerId) is not (var courier and > 0))
            return null;
        var sources = post.Inbound(character.Character).Select(t => t.Source.CharacterName).Distinct().ToArray();
        var local = character.LocalListings(retainerId);
        var text = $"{courier:N0} via courier from {string.Join(", ", sources)}" + (local > 0 ? $" · {local:N0} from own stock" : string.Empty);
        if (character.After.Retainers.FirstOrDefault(r => r.RetainerId == retainerId)?.UnfilledListings is { IsKnown: true, Value: > 0 } unfilled)
            text += $"\n{unfilled.Value:N0} still short after supply";
        return text;
    }

    /// <summary>The character's listings this run posts, split into its own stock and courier-fed units.</summary>
    internal (int Local, int Courier) CharacterToList(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, OwnerScope character)
    {
        Update(runtime, session);
        if (post?.RunFor(character) is { } supplied)
            return (supplied.ToListListings - supplied.CourierToListListings, supplied.CourierToListListings);
        if (multi is null && runtime.Owner.HasStableIdentity && ListingPlanCatalog.SameCharacter(character, runtime.Owner))
            return (run.Retainers.Sum(r => r.RefillListings is { IsKnown: true } refill ? refill.Value : 0), 0);
        return (0, 0);
    }

    /// <summary>
    /// Restocks one retainer of the active plan on the fly without changing the plan; pending edits are saved first,
    /// as Start run saves them.
    /// </summary>
    internal void StartRetainer(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ulong retainerId)
    {
        status = null;
        if (!session.IsDirty)
        {
            if (MultiCharacterRuns is { } runs && session.Draft is { } draft &&
                ListingPlanCatalog.FindPlan(runtime.State, runtime.Owner, draft.PlanId) is { } plan)
                _ = runs.RunRetainerAsync(plan, retainerId, session.IsDirty);
            return;
        }
        session.Save(runtime);
        if (session.IsDirty || session.Error is not null) return;
        startAfterSave = DateTime.UtcNow;
        startAfterSaveRetainer = retainerId;
        startAfterSaveCharacter = null;
    }

    /// <summary>Start run saves the active plan's pending edits, then runs against that saved plan.</summary>
    private void Start(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session)
    {
        status = null;
        if (!session.IsDirty)
        {
            if (Executor is { } executor && session.Draft is { } draft &&
                ListingPlanCatalog.FindPlan(runtime.State, runtime.Owner, draft.PlanId) is { } plan)
                _ = Run(executor, plan, session.IsDirty, runtime);
            return;
        }
        session.Save(runtime);
        // A refused or conflicting save leaves the draft dirty and its error on the save bar.
        if (session.IsDirty || session.Error is not null) return;
        startAfterSave = DateTime.UtcNow;
        startAfterSaveRetainer = null;
        startAfterSaveCharacter = null;
    }

    /// <summary>Runs once the runtime snapshot carries the plan revision Start run just saved.</summary>
    private void StartAfterSave(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session)
    {
        if (startAfterSave is not { } since) return;
        var retainer = startAfterSaveRetainer;
        var character = startAfterSaveCharacter;
        void Reset()
        {
            startAfterSave = null;
            startAfterSaveRetainer = null;
            startAfterSaveCharacter = null;
        }
        if (Executor is not { } executor || executor.IsRunning || MultiCharacterRuns is { IsRunning: true } || session.IsDirty || session.Error is not null)
        {
            Reset();
            return;
        }
        if (DateTime.UtcNow - since > StartAfterSaveTimeout)
        {
            Reset();
            status = retainer is null && character is null
                ? "Plan saved; the run did not start. Press Start run again."
                : "Plan saved; the restock did not start. Press it again.";
            return;
        }
        if (session.Draft is not { } draft || ListingPlanCatalog.FindPlan(runtime.State, runtime.Owner, draft.PlanId) is not { } plan ||
            plan.Revision != draft.SourceRevision) return;
        Reset();
        Update(runtime, session);
        if (retainer is { } id)
        {
            if (MultiCharacterRuns is { } runs) _ = runs.RunRetainerAsync(plan, id, session.IsDirty);
            return;
        }
        if (character is not null)
        {
            if (MultiCharacterRuns is { } runs) _ = runs.RunCharacterAsync(plan, character, session.IsDirty);
            return;
        }
        _ = Run(executor, plan, session.IsDirty, runtime);
    }

    /// <summary>Every run starts through the multi-character executor, which hands a single-character plan straight to the market executor.</summary>
    private Task Run(MarketRunExecutor executor, ListingPlan plan, bool dirty, QuartermasterRuntimeSnapshot runtime) =>
        MultiCharacterRuns is { } runs
            ? runs.RunAsync(plan, run, dirty, reorganizeRetainers, OwnerPlacements(runtime))
            : executor.RunAsync(plan, run, dirty, reorganizeRetainers, OwnerPlacements(runtime));

    /// <summary>The owner's placements, copied; the executor scopes them to the plan itself.</summary>
    private static IReadOnlyList<ItemPlacementRule> OwnerPlacements(QuartermasterRuntimeSnapshot runtime) =>
        PlacementCatalog.OwnerPlacements(runtime.State, runtime.Owner).Select(PlacementCatalog.Copy).ToArray();

    internal static string ResultOwnerLabel(OwnerScope owner) => string.IsNullOrWhiteSpace(owner.CharacterName)
        ? "Previous character's market run"
        : $"Market run: {owner.CharacterName} @ {owner.HomeWorldName}";

    // ---- Item table ------------------------------------------------------------------------------

    private void DrawTable(QuartermasterRuntimeSnapshot runtime, ListingPlanDraftSession session, ListingPlanDraft draft,
        IReadOnlyList<ListingRetainerRow> retainers, ulong? selectedRetainerId)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var paneClipMin = ImGui.GetWindowDrawList().GetClipRectMin();
        var paneClipMax = ImGui.GetWindowDrawList().GetClipRectMax();
        var showGoesTo = width >= GoesToColumnWidth;
        var showListed = width >= ListedColumnWidth;
        var layout = new RowLayout(showGoesTo ? 80 : 60, width < ReserveBarWidth);
        var listedBar = DalamudSegmentBar.MeasureWidth(40);
        var listedWidth = listedBar + 6 + ImGui.CalcTextSize("000/000").X;
        var craftWidth = Math.Max(ImGui.CalcTextSize("Craft").X, ImGui.CalcTextSize("0,000").X);
        if (!ImGui.BeginTable("RQMarketRunItems", 3 + (showListed ? 1 : 0) + (showGoesTo ? 1 : 0),
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH)) return;
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 1);
        if (showListed) ImGui.TableSetupColumn("Listed", ImGuiTableColumnFlags.WidthFixed, listedWidth);
        ImGui.TableSetupColumn("Reserve", ImGuiTableColumnFlags.WidthFixed, layout.Width);
        ImGui.TableSetupColumn("Craft", ImGuiTableColumnFlags.WidthFixed, craftWidth);
        if (showGoesTo) ImGui.TableSetupColumn("Goes to", ImGuiTableColumnFlags.WidthStretch, .8f);
        DrawHeaders(showListed, showGoesTo);
        var selected = retainers.FirstOrDefault(r => r.RetainerId == selectedRetainerId);
        var noProject = export.WithoutWorkshopProject.Select(l => (l.ItemId, l.Quality)).ToHashSet();
        var rows = new TableRows(runtime, session, draft, selected, noProject, layout, listedBar, showListed, showGoesTo,
            width, paneClipMin, paneClipMax);
        foreach (var item in items)
            DrawRow(item, rows);
        ImGui.EndTable();
    }

    private sealed record TableRows(QuartermasterRuntimeSnapshot Runtime, ListingPlanDraftSession Session, ListingPlanDraft Draft,
        ListingRetainerRow? Selected, HashSet<(uint ItemId, ItemQualityPolicy Quality)> NoProject, RowLayout Layout,
        float ListedBar, bool ShowListed, bool ShowGoesTo, float Width, Vector2 PaneClipMin, Vector2 PaneClipMax);

    /// <summary>
    /// A terraced item's planned price span, <c>800,000–920,000 · 4 terraces</c> (terraces per character); null when the
    /// item has one planned price.
    /// </summary>
    private static string? PriceSpan(ListingPlanDraft draft, MarketRunItem item)
    {
        var planned = draft.Assignments.Where(a => a.ItemId == item.ItemId && a.Quality == item.Quality && a.Enabled &&
            a.ListingCount > 0 && a.UnitPrice > 0).ToArray();
        if (planned.Select(a => a.UnitPrice).Distinct().Skip(1).FirstOrDefault() == 0) return null;
        var terraces = planned.GroupBy(a => a.EffectiveOwner(draft.Owner).LocalContentId ?? 0)
            .Max(c => c.Select(a => a.UnitPrice).Distinct().Count());
        return $"{planned.Min(a => a.UnitPrice):N0}–{planned.Max(a => a.UnitPrice):N0}" + (terraces > 1 ? $" · {terraces} terraces" : "");
    }

    private void DrawRow(MarketRunItem item, TableRows rows)
    {
        var (runtime, session, draft, selected, noProject, layout, listedBar, showListed, showGoesTo, width, paneClipMin, paneClipMax) = rows;
        ImGui.PushID($"{item.ItemId}:{item.Quality}");
        ImGui.TableNextRow(); ImGui.TableNextColumn();
        var sells = selected?.PlanRows.Any(r => r.Assignment.Enabled && r.Assignment.ItemId == item.ItemId && r.Assignment.Quality == item.Quality) == true ||
            selected?.ObservedGroups.Any(g => g.ItemId == item.ItemId && g.Quality == item.Quality) == true;
        if (sells) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(new Vector4(.12f, .18f, .24f, .65f)));
        var label = Label(item.ItemName, item.Quality);
        ImGui.AlignTextToFramePadding();
        var open = ImGui.TreeNodeEx(label + "###item", ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) OpenItem?.Invoke(item.ItemId);
        if (ImGui.IsItemHovered())
        {
            var truncated = ImGui.CalcTextSize(label).X + ImGui.GetTreeNodeToLabelSpacing() > ImGui.GetItemRectSize().X;
            var span = PriceSpan(draft, item);
            if (truncated || span is not null)
                ImGui.SetTooltip(truncated && span is not null ? $"{label}\n{span}" : span ?? label);
        }
        if (showListed) { ImGui.TableNextColumn(); DrawListed(item, listedBar); }
        ImGui.TableNextColumn();
        var reserve = draft.Reserves.FirstOrDefault(r => r.ItemId == item.ItemId && r.Quality == item.Quality);
        DrawReserve(item, Flow(item), reserve, session, layout);
        ImGui.TableNextColumn();
        DrawCraft(item, noProject.Contains((item.ItemId, item.Quality)));
        // The ranked homes across characters, in the order they take units.
        var goesTo = PlacementCatalog.Find(runtime.State, runtime.Owner, item.ItemId, item.Quality) is { } placement
            ? PlacementMatrixData.HomesSummary(runtime, placement.Homes, runtime.Owner)
            : string.Empty;
        if (showGoesTo) { ImGui.TableNextColumn(); DrawGoesTo(item, goesTo, "column"); }
        if (open)
        {
            // A multi-character plan breaks the item down per character, as rows under it.
            DrawCharacterRows(CharacterBreakdown(item), showListed, showGoesTo);
            var frames = (showGoesTo ? 0 : 1) + (reserve is null ? 0 : 1) + (showListed ? 0 : 1);
            if (frames == 0) { ImGui.PopID(); return; }
            ImGui.TableNextRow(); ImGui.TableSetColumnIndex(0);
            // Span columns without escaping the run pane's scrolling clip rectangle.
            ImGui.PushClipRect(paneClipMin, paneClipMax, false);
            if (ImGui.BeginChild("detail", new Vector2(width - 8, (ImGui.GetFrameHeightWithSpacing() * frames) + 4), false))
            {
                if (!showListed)
                {
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextDisabled("Listed");
                    ImGui.SameLine();
                    DrawListed(item, listedBar);
                }
                if (!showGoesTo) DrawGoesTo(item, goesTo, "detail");
                if (reserve is not null)
                {
                    var enabled = reserve.Enabled;
                    if (ImGui.Checkbox("Reserve enabled", ref enabled)) session.SetReserveEnabled(reserve.Id, enabled);
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Remove reserve rule")) session.RemoveReserve(reserve.Id);
                }
            }
            ImGui.EndChild(); ImGui.PopClipRect();
        }
        ImGui.PopID();
    }

    private void DrawHeaders(bool showListed, bool showGoesTo)
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        var column = 0;
        ImGui.TableSetColumnIndex(column++);
        var cell = Header("Item");
        if (!showGoesTo) DrawPlacementButton(cell);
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
        ImGui.TableHeader("Craft");
        if (showGoesTo)
        {
            ImGui.TableSetColumnIndex(column);
            DrawPlacementButton(Header("Goes to"));
        }
    }

    private readonly record struct HeaderCell(float X, float Width, float Label);

    /// <summary>A header cell; ImGui's header item has zero layout width, so followers position from this.</summary>
    private static HeaderCell Header(string label)
    {
        var cell = new HeaderCell(ImGui.GetCursorPosX(), ImGui.GetContentRegionAvail().X, ImGui.CalcTextSize(label).X);
        ImGui.TableHeader(label);
        return cell;
    }

    private static void AfterHeader(HeaderCell cell, float gap)
    {
        ImGui.SameLine();
        ImGui.SetCursorPosX(cell.X + cell.Label + gap);
    }

    private static void Swatch(Vector4 color)
    {
        var size = ImGui.GetTextLineHeight() * .6f;
        var pos = ImGui.GetCursorScreenPos();
        var y = pos.Y + ((ImGui.GetTextLineHeight() - size) / 2);
        ImGui.GetWindowDrawList().AddRectFilled(new Vector2(pos.X, y), new Vector2(pos.X + size, y + size), ImGui.GetColorU32(color));
        ImGui.Dummy(new Vector2(size, ImGui.GetTextLineHeight()));
    }

    private void DrawPlacementButton(HeaderCell cell)
    {
        if (OpenPlacement is not { } openPlacement) return;
        AfterHeader(cell, 8);
        if (ImGui.SmallButton("Placement##RQReservePlacement")) openPlacement(null);
        Registry?.RegisterLastButton("quartermaster.listings.reserves.placement", "Open the Market placement view", true,
            () => openPlacement(null), $"items={items.Count:N0}");
    }

    /// <summary>Listed bar: green already in place, blue listed from the lister's own stock, teal listed from courier units.</summary>
    private void DrawListed(MarketRunItem item, float barWidth)
    {
        var inPlace = unobservedItems.Contains((item.ItemId, item.Quality)) ? null : MarketRunPresentation.InPlaceUnits(run, item);
        var flow = Flow(item);
        DalamudSegmentBar.Draw(barWidth, item.PlannedUnits,
            (inPlace ?? 0, QuartermasterPalette.Green),
            (inPlace is null ? 0 : flow.Local, QuartermasterPalette.Run),
            (inPlace is null ? 0 : flow.Courier, QuartermasterPalette.Courier));
        if (flow.Courier > 0 && ImGui.IsItemHovered())
            ImGui.SetTooltip($"{flow.Local:N0} from own stock · {flow.Courier:N0} via courier");
        ImGui.SameLine(0, 6);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{(inPlace is { } units ? units.ToString("N0") : "—")}/{item.PlannedUnits:N0}");
    }

    /// <summary>How a run moves one item: listed from each lister's own stock, listed from courier units, and shipped out of reserves.</summary>
    private readonly record struct ItemFlow(int Local, int Courier, int Outbound, IReadOnlyList<MultiCharacterSupplyTransfer> Routes);

    private ItemFlow Flow(MarketRunItem item) => flows.TryGetValue((item.ItemId, item.Quality), out var flow)
        ? flow
        : new ItemFlow(item.RefillUnits is { IsKnown: true } refill ? refill.Value : 0, 0, 0, []);

    /// <summary>One character's part of an item in a multi-character plan, after supply.</summary>
    private sealed record CharacterItemRow(string Name, int? InPlace, int Planned, int Local, int Courier, int? Stays,
        IReadOnlyList<(string Destination, int Units)> Outbound, int Short, bool Observed);

    /// <summary>Each participating character's share of the item; empty for a single-character plan.</summary>
    private IReadOnlyList<CharacterItemRow> CharacterBreakdown(MarketRunItem item)
    {
        if (multi is null || post is null || cachedDraft is not { } draft) return [];
        var rows = new List<CharacterItemRow>();
        foreach (var character in post.Runs)
        {
            var after = character.After.Find(item.ItemId, item.Quality);
            var outbound = post.Outbound(character.Character, item.ItemId, item.Quality)
                .GroupBy(t => t.Destination.CharacterName)
                .Select(g => (g.Key, g.Sum(t => t.Quantity))).ToArray();
            if (after is null && outbound.Length == 0) continue;
            var before = character.Before.Find(item.ItemId, item.Quality);
            rows.Add(new CharacterItemRow(character.Character.CharacterName,
                before is null ? 0 : MarketRunPresentation.InPlaceUnits(character.Before, before),
                after?.PlannedUnits ?? 0,
                character.LocalUnits(item.ItemId, item.Quality),
                character.CourierUnits(item.ItemId, item.Quality),
                after?.ReserveAfterRun is { IsKnown: true } stays ? stays.Value : null,
                outbound,
                after?.UnfilledUnits is { IsKnown: true } unfilled ? unfilled.Value : 0,
                true));
        }
        foreach (var character in multi.UnobservedCharacters)
        {
            var planned = draft.Assignments.Where(a => a.Enabled && a.ItemId == item.ItemId && a.Quality == item.Quality &&
                ListingPlanCatalog.SameCharacter(a.EffectiveOwner(draft.Owner), character)).Sum(a => a.DesiredUnits);
            if (planned > 0) rows.Add(new CharacterItemRow(character.CharacterName, null, planned, 0, 0, null, [], 0, false));
        }
        return rows;
    }

    /// <summary>One sub-row per character under an expanded item: listed and to list, then what its reserve keeps, ships and lacks.</summary>
    private static void DrawCharacterRows(IReadOnlyList<CharacterItemRow> characters, bool showListed, bool showGoesTo)
    {
        var background = ImGui.GetColorU32(new Vector4(.07f, .08f, .10f, .55f));
        foreach (var character in characters)
        {
            ImGui.TableNextRow();
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, background);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetTreeNodeToLabelSpacing());
            ImGui.TextUnformatted(character.Name);
            if (!character.Observed && ImGui.IsItemHovered()) ImGui.SetTooltip($"{character.Name} has not been observed on this client.");
            if (showListed)
            {
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled($"{(character.InPlace is { } units ? units.ToString("N0") : "—")}/{character.Planned:N0}");
                if (character.Local > 0) { ImGui.SameLine(0, 6); ImGui.TextColored(QuartermasterPalette.Run, $"+{character.Local:N0}"); }
                if (character.Courier > 0)
                {
                    ImGui.SameLine(0, 6);
                    ImGui.TextColored(QuartermasterPalette.Courier, $"+{character.Courier:N0}");
                    ImGui.SameLine(0, 3);
                    CourierGlyph.Draw();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{character.Courier:N0} listed from courier-delivered units");
                }
            }
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if (character.Stays is { } stays && (stays > 0 || character.Outbound.Count > 0))
            {
                ImGui.TextDisabled($"{stays:N0} stays");
                foreach (var (destination, units) in character.Outbound)
                {
                    ImGui.SameLine(0, 5); ImGui.TextDisabled("·"); ImGui.SameLine(0, 5);
                    ImGui.TextColored(QuartermasterPalette.Courier, $"{units:N0} → {destination}");
                }
            }
            else if (character.Outbound.Count > 0)
                ImGui.TextColored(QuartermasterPalette.Courier, string.Join(" · ", character.Outbound.Select(o => $"{o.Units:N0} → {o.Destination}")));
            if (character.Short > 0)
            {
                if (character.Stays is not null || character.Outbound.Count > 0) { ImGui.SameLine(0, 5); ImGui.TextDisabled("·"); ImGui.SameLine(0, 5); }
                ImGui.TextColored(QuartermasterPalette.Amber, $"{character.Short:N0} short");
            }
            ImGui.TableNextColumn();
            if (showGoesTo) ImGui.TableNextColumn();
        }
    }

    private sealed class RowLayout
    {
        public RowLayout(float bar, bool compact)
        {
            Compact = compact;
            Bar = DalamudSegmentBar.MeasureWidth(bar);
            Number = ImGui.CalcTextSize("0,000").X;
            Of = ImGui.CalcTextSize("of").X;
            Input = DalamudUiLayout.ButtonWidth("00,000");
            Over = ImGui.CalcTextSize("+0,000").X;
            Width = compact ? Number + 4 + Of + 4 + Input : Bar + 7 + Number + 4 + Of + 4 + Input + 5 + Over;
        }
        public bool Compact { get; }
        public float Bar { get; }
        public float Number { get; }
        public float Of { get; }
        public float Input { get; }
        public float Over { get; }
        public float Width { get; }
    }

    /// <summary>
    /// Bar (green stays, blue to the lister's own listings, teal shipped by courier, empty shortfall), after-run units,
    /// "of", the editable reserve, "+N" over. Units listed from courier deliveries are counted once, as shipped.
    /// </summary>
    private static void DrawReserve(MarketRunItem item, ItemFlow flow, ListingReserveRule? reserve, ListingPlanDraftSession session, RowLayout layout)
    {
        var units = reserve?.ReserveUnits ?? 0;
        var known = item.ReserveAfterRun.IsKnown && item.RefillUnits.IsKnown;
        var stays = known ? Math.Max(0, item.ReserveAfterRun.Value) : 0;
        var listing = known ? flow.Local : 0;
        var shipped = known ? flow.Outbound : 0;
        var total = units > 0 ? units : stays + listing + shipped;
        if (!layout.Compact)
        {
            var greenPart = Math.Min(stays, total);
            var bluePart = Math.Min(listing, Math.Max(0, total - greenPart));
            DalamudSegmentBar.Draw(layout.Bar, known ? total : 0,
                (greenPart, QuartermasterPalette.Green),
                (bluePart, QuartermasterPalette.Run),
                (Math.Min(shipped, Math.Max(0, total - greenPart - bluePart)), QuartermasterPalette.Courier));
            if (known && shipped > 0 && ImGui.IsItemHovered())
                ImGui.SetTooltip($"{stays:N0} stays · {listing:N0} to listings · {shipped:N0} by courier");
            ImGui.SameLine(0, 7);
        }
        var number = known ? stays.ToString("N0") : "—";
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, layout.Number - ImGui.CalcTextSize(number).X));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(number);
        if (!known && ImGui.IsItemHovered() && item.ReserveAfterRun.UnknownReason is { } why) ImGui.SetTooltip(why);
        ImGui.SameLine(0, 4);
        ImGui.TextDisabled("of");
        ImGui.SameLine(0, 4);
        ImGui.SetNextItemWidth(layout.Input);
        if (DalamudGroupedIntegerInput.InputGroupedInt("##reserve", ref units, 0, 0))
        {
            // No reserve is no rule: zero removes it rather than leaving an empty stub in the plan.
            if (units <= 0)
            {
                if (reserve is not null) session.RemoveReserve(reserve.Id);
            }
            else
            {
                reserve ??= session.AddReserve(item.ItemId, item.ItemName, item.Quality);
                session.SetReserveUnits(reserve.Id, Math.Min(units, ListingReserveRule.MaxReserveUnits).ToString());
            }
        }
        if (!layout.Compact && known && stays > units)
        {
            ImGui.SameLine(0, 5);
            ImGui.TextColored(QuartermasterPalette.Green, $"+{stays - units:N0}");
        }
    }

    private void DrawCraft(MarketRunItem item, bool noProject)
    {
        var known = item.CraftUnits.IsKnown;
        var text = !known ? "—" : item.CraftUnits.Value > 0 ? item.CraftUnits.Value.ToString("N0") : string.Empty;
        if (text.Length == 0) return;
        ImGui.AlignTextToFramePadding();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));
        if (!known || noProject) ImGui.TextDisabled(text);
        else ImGui.TextColored(QuartermasterPalette.Amber, text);
        if (!ImGui.IsItemHovered()) return;
        if (!known) { if (item.CraftUnits.UnknownReason is { } why) ImGui.SetTooltip(why); }
        else if (noProject) ImGui.SetTooltip("No workshop project; not included in the export.");
        else if (export.Capped.Any(l => l.ItemId == item.ItemId && l.Quality == item.Quality))
            ImGui.SetTooltip($"Export capped at {MarketRunCraftExport.MaxQuantity:N0}.");
    }

    /// <summary>
    /// Where the run sends the item: units the courier ships to another character first ("17 ⇄ Dredgen"), then "N →"
    /// and the local homes when the run stows here too, or the homes alone when nothing ships. Activating opens
    /// Placement filtered to this item.
    /// </summary>
    private void DrawGoesTo(MarketRunItem item, string summary, string where)
    {
        ImGui.AlignTextToFramePadding();
        var stow = run.IsComplete ? stowByItem.GetValueOrDefault((item.ItemId, item.Quality)) : 0;
        var routes = run.IsComplete ? Flow(item).Routes : [];
        if (routes.Count > 0)
        {
            ImGui.BeginGroup();
            var first = true;
            foreach (var destination in routes.GroupBy(t => t.Destination.CharacterName))
            {
                if (!first) { ImGui.SameLine(0, 4); ImGui.TextDisabled(","); ImGui.SameLine(0, 4); }
                first = false;
                ImGui.TextColored(QuartermasterPalette.Courier, destination.Sum(t => t.Quantity).ToString("N0"));
                ImGui.SameLine(0, 3);
                CourierGlyph.Draw();
                ImGui.SameLine(0, 3);
                ImGui.TextColored(QuartermasterPalette.Courier, ShortName(destination.Key));
            }
            ImGui.EndGroup();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", routes.GroupBy(t => (t.Source.CharacterName, t.Destination.CharacterName))
                    .Select(g => $"{g.Key.Item1} → {g.Key.Item2}: {g.Sum(t => t.Quantity):N0} {Label(item.ItemName, item.Quality)}")));
            if (OpenPlacement is { } openFromRoute && ImGui.IsItemClicked()) openFromRoute(item.ItemName);
            // Shipping is the whole story unless the run also stows some here.
            if (stow <= 0)
            {
                if (OpenPlacement is { } open)
                    Registry?.RegisterLastButton($"quartermaster.listings.reserves.goes-to.{where}.{item.ItemId}-{item.Quality}",
                        $"Open placement for {Label(item.ItemName, item.Quality)}", true, () => open(item.ItemName),
                        summary.Length == 0 ? "none" : summary);
                return;
            }
            ImGui.SameLine(0, 5);
            ImGui.TextDisabled("·");
            ImGui.SameLine(0, 5);
        }
        if (stow > 0)
        {
            ImGui.TextColored(QuartermasterPalette.Run, $"{stow:N0} →");
            ImGui.SameLine(0, 5);
        }
        if (OpenPlacement is not { } openPlacement)
        {
            ImGui.TextDisabled(summary);
            return;
        }
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        var clicked = ImGui.Selectable($"{(summary.Length == 0 && where == "detail" ? "—" : summary)}##goes-to-{where}");
        ImGui.PopStyleColor();
        if (clicked) openPlacement(item.ItemName);
        if (ImGui.IsItemHovered() && summary.Length > 0 && ImGui.CalcTextSize(summary).X > ImGui.GetItemRectSize().X)
            ImGui.SetTooltip(summary);
        Registry?.RegisterLastButton($"quartermaster.listings.reserves.goes-to.{where}.{item.ItemId}-{item.Quality}",
            $"Open placement for {Label(item.ItemName, item.Quality)}", true, () => openPlacement(item.ItemName),
            summary.Length == 0 ? "none" : summary);
    }

    // ---- Footer ----------------------------------------------------------------------------------

    private void DrawFooter()
    {
        ImGui.Dummy(new Vector2(0, 4));
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var wide = width >= ListedColumnWidth;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(QuartermasterPalette.Amber,
            run.IsComplete ? run.CraftQueue.Sum(l => (long)l.Quantity).ToString("N0") : "—");
        ImGui.SameLine(0, 4);
        ImGui.TextDisabled(wide ? $"to craft · {run.CraftQueue.Count:N0} items" : "to craft");
        var leftEnd = ImGui.GetItemRectMax().X;

        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttons = DalamudUiLayout.ButtonWidth("Copy") + spacing + (wide ? DalamudUiLayout.ButtonWidth("Save…") + spacing : 0) +
                      DalamudUiLayout.ButtonWidth("Send to MarketMafioso");
        if (origin.X + width - buttons >= leftEnd + 12) ImGui.SameLine(origin.X + width - buttons - ImGui.GetWindowPos().X + ImGui.GetScrollX());
        ImGui.BeginDisabled(!run.IsComplete || export.Json is null);
        if (ImGui.Button("Copy##RQMarketRunCopy")) { ImGui.SetClipboardText(export.Json!); status = "Craft queue copied."; }
        if (wide)
        {
            ImGui.SameLine();
            if (ImGui.Button("Save…##RQMarketRunSave")) Save();
        }
        ImGui.SameLine();
        if (UiLayout.PrimaryButton("Send to MarketMafioso##RQMarketRunSend")) status = importer.Send(export.Json!).Message;
        ImGui.EndDisabled();
        if (!string.IsNullOrEmpty(status)) { ImGui.PushTextWrapPos(0); ImGui.TextDisabled(status); ImGui.PopTextWrapPos(); }
    }

    private void Save()
    {
        try
        {
            var folder = Path.Combine(configDirectory, "craft-queues");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"Market run {DateTime.Now:yyyy-MM-dd HH-mm-ss}-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, export.Json!);
            status = $"Saved {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { status = $"Could not save craft queue: {ex.Message}"; }
    }

    /// <summary>"Dredgen" for "Dredgen Hope": a character's first name, for dense cells.</summary>
    private static string ShortName(string characterName) =>
        characterName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) is [var first, ..] ? first : characterName;

    private static string Label(string name, ItemQualityPolicy quality) => $"{name} {TransferPresentation.QualityLabel(quality, anyLabel: "NQ")}";
}
