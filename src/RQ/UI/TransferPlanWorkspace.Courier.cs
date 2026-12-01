using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Tables;
using Franthropy.Dalamud.UI.Windows;
using RQ.Courier;
using RQ.Domain;
using RQ.Runtime;

namespace RQ.UI;

/// <summary>
/// The Courier plan table: one row per item with the places taking part listed under it. Each place
/// may take bounds on what it holds after the run, or none to act as a pool; the moves follow from
/// those bounds (see <see cref="CourierDistribution"/>).
/// </summary>
internal sealed partial class TransferPlanWorkspace
{
    /// <summary>The trailing column: the line menu's … and its always-visible ×.</summary>
    private const float CourierMenuWidth = 60f;
    private float courierWhoWidth;
    private static readonly string ConfirmIcon = FontAwesomeIcon.Check.ToIconString();
    private static readonly string DismissIcon = FontAwesomeIcon.Times.ToIconString();
    /// <summary>
    /// The courier compact list: expansion by line, exception-first ordering, and the place rows' shared parts. A line
    /// that needs the user opens on its own when first shown or when it newly needs the user; otherwise it keeps the
    /// user's choice.
    /// </summary>
    private readonly DalamudDestinationList courierList = new("RQCourierLines", DalamudDestinationListStyle.Default with
    {
        Incoming = QuartermasterPalette.Courier,
        Warning = QuartermasterPalette.Amber,
        Suggest = QuartermasterPalette.Info,
        Source = QuartermasterPalette.Courier,
    });
    private List<TransferWorkbenchRow>? courierOrdered;
    private readonly Dictionary<Guid, string> courierKeys = [];
    /// <summary>The Target input being typed in and its text, so a half-typed value survives redraws.</summary>
    private string? afterEditKey;
    private string afterEditText = string.Empty;
    /// <summary>Target text that did not read as bounds, by place: shown until fixed while the stored bounds stay.</summary>
    private readonly Dictionary<string, string> rejectedTargets = [];
    /// <summary>The list's "+ Other container…" picker; one is open at a time, in its line's ID scope.</summary>
    private readonly DalamudContainerPicker placePicker = new("courier-place-picker");
    /// <summary>A place picker the agent bridge asked to open; it opens on the line's next draw.</summary>
    private Guid? pickerOpenRequest;

    private DalamudTableProjection<TransferWorkbenchRow> CreateCourierTable() => new(
    [
        new(
            "Item",
            1.4f,
            row => row.Rule.ItemName,
            row => row.Rule.ItemName,
            ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoHide,
            Draw: DrawCourierItemCell,
            Id: "item"),
        new(
            "Has",
            76,
            row => (row.Distribution?.Total ?? 0).ToString("N0"),
            row => row.Distribution?.Total ?? 0,
            Draw: row => RightAligned((row.Distribution?.Total ?? 0).ToString("N0"), null),
            Id: "has"),
        new(
            "Target",
            88,
            _ => string.Empty,
            Flags: ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort,
            Draw: _ => { },
            Id: "after"),
        new(
            "Moves",
            168,
            CourierOutcome,
            row => row.Distribution?.Moving ?? 0,
            ImGuiTableColumnFlags.WidthFixed,
            Draw: DrawCourierMoves,
            Id: "moves"),
        new(
            "##line-menu",
            CourierMenuWidth,
            _ => string.Empty,
            Flags: ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.NoResize |
                   ImGuiTableColumnFlags.NoHeaderLabel | ImGuiTableColumnFlags.NoHide,
            Draw: row => DrawLineMenu(row, alwaysShowRemove: true),
            Id: "line-menu"),
    ], DalamudTableSelection<TransferWorkbenchRow>.Multi(selection, row => row.Rule.Id));

    private string CourierKey(Guid ruleId)
    {
        if (!courierKeys.TryGetValue(ruleId, out var key))
            courierKeys[ruleId] = key = ruleId.ToString("N");
        return key;
    }

    private bool CourierExpanded(Guid ruleId) => courierList.IsExpanded(CourierKey(ruleId));

    /// <summary>
    /// Records whether a line needs the user (a shortfall, surplus with nowhere to go, nothing to move between, or its
    /// own refusal): such a line opens the first time it is shown and again whenever it newly needs the user; quiet lines
    /// start closed. A line opened before it was first shown (just added or sent) stays open.
    /// </summary>
    private void EnsureCourierSeen(TransferWorkbenchRow row) => courierList.Observe(CourierKey(row.Rule.Id), CourierException(row));

    private static bool CourierNeedsUser(TransferWorkbenchRow row) =>
        row.Distribution is { NeedsAttention: true } ||
        row.CourierRefusal is { } refusal && !CourierSession.IsPlanWide(refusal.Code);

    /// <summary>A line that needs the user and is not paused: it sorts first, opens on its own and carries the amber edge.</summary>
    private static bool CourierException(TransferWorkbenchRow row) => row.Rule.Enabled && CourierNeedsUser(row);

    /// <summary>
    /// The lines with exceptions first, each group in the table's sort order. Returns the previous list while the order is
    /// unchanged, so the row keys built from it are reused.
    /// </summary>
    private IReadOnlyList<TransferWorkbenchRow> CourierOrder(IReadOnlyList<TransferWorkbenchRow> rows)
    {
        var ordered = courierList.Order(rows, row => CourierKey(row.Rule.Id), CourierException);
        if (courierOrdered is { } previous && previous.Count == ordered.Count &&
            previous.Zip(ordered).All(pair => ReferenceEquals(pair.First, pair.Second)))
            return previous;
        return courierOrdered = ordered;
    }

    /// <summary>
    /// Draws the item rows clipped to the viewport. An open row has its places under it, so the
    /// clipper runs over each stretch of closed rows and open rows draw directly with their places.
    /// </summary>
    private int DrawCourierRows(IReadOnlyList<TransferWorkbenchRow> rows)
    {
        var table = courierWorkbenchTable;
        var rendered = 0;
        var start = 0;
        for (var index = 0; index <= rows.Count; index++)
        {
            if (index < rows.Count)
                EnsureCourierSeen(rows[index]);
            if (index < rows.Count && !CourierExpanded(rows[index].Rule.Id))
                continue;
            if (index > start)
            {
                var offset = start;
                rendered += table.DrawClippedRows(new RowRange<TransferWorkbenchRow>(rows, offset, index - offset),
                    (_, local) => DrawRow(rows, offset + local));
            }
            if (index < rows.Count)
            {
                var row = rows[index];
                DrawRow(rows, index);
                if (CourierExpanded(row.Rule.Id))
                    DrawCourierPlaces(row);
                rendered++;
            }
            start = index + 1;
        }
        return rendered;
    }

    private void DrawCourierItemCell(TransferWorkbenchRow row)
    {
        var rule = row.Rule;
        var key = CourierKey(rule.Id);
        EnsureCourierSeen(row);
        // A double-click anywhere on the item row opens or closes it, except on its own buttons or the trailing menu column.
        var open = courierList.DrawEntryCell(key, CourierException(row),
            ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X - CourierMenuWidth - 4f,
            expanded => reviewRegistry.RegisterLastButton(
                $"quartermaster.courier.line.expand.{rule.Id:N}",
                $"{(expanded ? "Collapse" : "Expand")} the places of {rule.ItemName}",
                true,
                () => courierList.Toggle(key),
                expanded ? "Expanded" : "Collapsed"),
            () =>
            {
                if (!drawingRows || drawingRowKeys is not { } keys || (uint)drawingRowIndex >= (uint)keys.Length || keys[drawingRowIndex] != rule.Id)
                    return false;
                DalamudTableSelectionRenderer.DrawRow(selection, keys, drawingRowIndex, $"##courier-select:{key}",
                    new Vector2(0, ImGui.GetFrameHeight()));
                return ImGui.IsItemHovered();
            });
        ImGui.TextUnformatted(rule.ItemName);
        if (rule.Quality != ItemQualityPolicy.Any)
            Tag(TransferPresentation.QualityLabel(rule.Quality));
        if (!string.IsNullOrWhiteSpace(rule.Notes))
        {
            Tag("note");
            if (ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()))
                ImGui.SetTooltip(rule.Notes);
        }
        if (row.Distribution is { } distribution && (rule.Enabled && distribution.Moving > 0 || !open))
        {
            // Moving lines name their route; a closed line still says where it stands.
            var summary = CourierLineSummary(row, distribution);
            if (summary.Length > 0)
            {
                ImGui.SameLine();
                var shown = ElideCached(rule.Id, summary, ImGui.GetContentRegionAvail().X);
                ImGui.TextDisabled(shown);
                if (shown.Length < summary.Length && ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax()))
                    ImGui.SetTooltip(summary);
            }
        }
        if (lineErrors.TryGetValue(rule.Id, out var error))
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(ErrorColor, error);
            ImGui.PopTextWrapPos();
        }

        static void Tag(string text)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(text);
        }
    }

    private static string CourierOutcome(TransferWorkbenchRow row) =>
        !row.Rule.Enabled ? "Paused"
        : row.CourierRefusal is { } refusal && !CourierSession.IsPlanWide(refusal.Code) ? CourierSession.RefusalLabel(refusal.Code)
        : row.Distribution is { } distribution ? CourierSession.Outcome(distribution).Text
        : "In place";

    /// <summary>
    /// What a line's moves come to, as both views word it: paused, its own refusal, the solved outcome,
    /// or in place. A refusal's detail is built only when <paramref name="withDetail"/>, as on hover.
    /// </summary>
    private (string Text, Vector4? Color, string? Detail) CourierVerdict(TransferWorkbenchRow row, bool withDetail)
    {
        if (!row.Rule.Enabled)
            return ("Paused", QuartermasterPalette.Dim, null);
        if (row.CourierRefusal is { } refusal && !CourierSession.IsPlanWide(refusal.Code))
            return (CourierSession.RefusalLabel(refusal.Code), ErrorColor, withDetail ? courier.RefusalDetail(row.Runtime, refusal) : null);
        return row.Distribution is { } distribution
            ? CourierSession.Outcome(distribution)
            : ("In place", QuartermasterPalette.Green, null);
    }

    private void DrawCourierMoves(TransferWorkbenchRow row)
    {
        var (text, color, detail) = CourierVerdict(row, withDetail: false);
        // A verdict wider than the column is elided; hovering shows it whole.
        var shown = ImGui.CalcTextSize(text).X > ImGui.GetContentRegionAvail().X
            ? DalamudUiLayout.ElideText(text, ImGui.GetContentRegionAvail().X)
            : text;
        RightAligned(shown, color);
        if (ImGui.IsItemHovered() && (detail ?? CourierVerdict(row, withDetail: true).Detail) is { } hover)
            ImGui.SetTooltip(shown.Length < text.Length ? $"{text}\n{hover}" : hover);
        else if (shown.Length < text.Length && ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private static void RightAligned(string text, Vector4? color)
    {
        ImGui.AlignTextToFramePadding();
        var offset = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        if (offset > 0)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);
        if (color is { } value)
            ImGui.TextColored(value, text);
        else
            ImGui.TextUnformatted(text);
    }

    /// <summary>
    /// A line's places as rows of the plan table in listed order, then the place it suggests (while it lists a single
    /// place), then what has no listed place to go, then the row that adds a place.
    /// </summary>
    private void DrawCourierPlaces(TransferWorkbenchRow row)
    {
        if (row.Distribution is not { } allocation)
            return;
        var rule = row.Rule;
        var runtime = row.Runtime;
        var whoWidth = 0f;
        foreach (var spot in allocation.Places)
            whoWidth = Math.Max(whoWidth, ImGui.CalcTextSize(CourierSession.CharacterLabel(spot.Character)).X);
        if (allocation.Suggestion is { } offered)
            whoWidth = Math.Max(whoWidth, ImGui.CalcTextSize(CourierSession.CharacterLabel(offered.Character)).X);
        // The widest name seen so far, so containers line up across items rather than per item.
        courierWhoWidth = whoWidth = Math.Max(courierWhoWidth, whoWidth);
        var paused = rule.Enabled ? (Vector4?)null : PausedRowColor;
        var rows = new List<DalamudDestinationRow<CourierPlaceCell>>(allocation.Places.Length + 2);
        DalamudDestinationRow<CourierPlaceCell> Place(CourierSpot spot, int rank, bool suggested) =>
            new(DalamudDestinationRowKind.Destination, PlaceKey(rule.Id, spot), CourierSession.ContainerLabel(runtime, spot.Retainer),
                new CourierPlaceCell(row, spot, suggested))
            {
                Rank = rank,
                Qualifier = CourierSession.CharacterLabel(spot.Character),
                QualifierColor = !suggested && spot.Character.Matches(runtime.Owner) ? QuartermasterPalette.Info : QuartermasterPalette.Dim,
                Muted = suggested,
                Background = paused,
            };
        for (var index = 0; index < allocation.Places.Length; index++)
            rows.Add(Place(allocation.Places[index], index + 1, false));
        if (allocation.Suggestion is { } suggestion)
            rows.Add(Place(suggestion, allocation.Places.Length + 1, true));
        if (rule.Enabled && allocation.Stuck > 0)
            rows.Add(new(DalamudDestinationRowKind.Unplaced, "unplaced", "Unplaced", new CourierPlaceCell(row, null, false))
            {
                Units = allocation.Stuck,
            });
        ImGui.PushID(CourierKey(rule.Id));
        courierList.DrawRows(rows, CourierPlaceColumns(), 0, new DalamudDestinationRowsLayout(DalamudDestinationList.LeadWidth(), whoWidth));
        DrawAddPlace(row, allocation, DalamudDestinationList.LeadWidth());
        ImGui.PopID();
    }

    /// <summary>One place row's data: the line, the place (null on the unplaced row), and whether it is only suggested.</summary>
    private sealed record CourierPlaceCell(TransferWorkbenchRow Row, CourierSpot? Spot, bool Suggested);

    private IReadOnlyList<DalamudDestinationColumn<CourierPlaceCell>>? courierPlaceColumns;

    /// <summary>The place rows' cells in the plan table's columns: place, Has, Target, Moves, then remove or the suggestion's choice.</summary>
    private IReadOnlyList<DalamudDestinationColumn<CourierPlaceCell>> CourierPlaceColumns() => courierPlaceColumns ??=
    [
        new("Place", DalamudDestinationCell.Label),
        new("Has", DalamudDestinationCell.Custom, Draw: cell =>
        {
            if (cell.Value.Spot is { } spot)
                RightAligned(spot.Has?.ToString("N0") ?? "—", spot.Has is null || cell.Value.Suggested ? QuartermasterPalette.Dim : null);
        }),
        new("Target", DalamudDestinationCell.Custom, Draw: cell =>
        {
            if (cell.Value.Spot is not { } spot)
                return;
            if (!cell.Value.Suggested)
            {
                DrawTargetInput(cell.Value.Row, spot);
                return;
            }
            var locked = string.Empty;
            ImGui.BeginDisabled();
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##target", spot.End.ToString("N0"), ref locked, 16, ImGuiInputTextFlags.ReadOnly);
            ImGui.EndDisabled();
        }),
        new("Moves", DalamudDestinationCell.Custom, Draw: cell =>
        {
            if (cell.Value.Spot is not { } spot)
                return;
            var delta = spot.Delta;
            RightAligned(delta < 0 ? $"−{-delta:N0}" : delta > 0 ? $"+{delta:N0}" : "—",
                cell.Value.Suggested || delta == 0 ? QuartermasterPalette.Dim : delta < 0 ? QuartermasterPalette.Amber : QuartermasterPalette.Green);
        }) { CarriesUnplaced = true },
        new("##place-menu", DalamudDestinationCell.Custom, Draw: cell =>
        {
            if (cell.Value.Spot is not { } spot)
                return;
            if (cell.Value.Suggested)
                DrawSuggestionChoice(cell.Value.Row, spot);
            else
                DrawRemovePlace(cell.Value.Row, spot);
        }),
    ];

    private static string PlaceKey(Guid ruleId, CourierSpot spot) =>
        $"{ruleId:N}.{spot.Character.LocalContentId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.{spot.Retainer?.ToString(CultureInfo.InvariantCulture) ?? "bags"}";

    private static string PlaceLabel(QuartermasterRuntimeSnapshot runtime, CourierSpot spot) =>
        $"{CourierSession.CharacterLabel(spot.Character)} · {CourierSession.ContainerLabel(runtime, spot.Retainer)}";

    /// <summary>The line a change starts from: the stored one, or a line in an older shape as it was solved.</summary>
    private static CourierLine EditableLine(TransferWorkbenchRow row, TargetPlanItem draftRule) =>
        draftRule.Courier is { NeedsResolve: false } line ? line : row.Distribution?.Line ?? draftRule.Courier ?? new CourierLine();

    private bool MutateCourierLine(TransferWorkbenchRow row, Func<CourierLine, CourierLine> change) =>
        MutateRules(row.Owner, row.PlanId, [row.Rule.Id], draftRule => draftRule.Courier = change(EditableLine(row, draftRule)));

    /// <summary>
    /// The bounds a place keeps after the run, typed as text (<see cref="CourierBoundsText"/>): empty
    /// makes it a pool and shows its computed end state. Numbers are never capped by what the line holds,
    /// only to whole units up to <see cref="CourierPlace.Limit"/>. Text that does not read as bounds stays
    /// in the box, outlined, while the stored bounds are kept.
    /// </summary>
    private void DrawTargetInput(TransferWorkbenchRow row, CourierSpot spot)
    {
        var rule = row.Rule;
        var key = PlaceKey(rule.Id, spot);
        var stored = CourierBoundsText.Format(spot.Min, spot.Max);
        var rejected = rejectedTargets.GetValueOrDefault(key);
        var text = afterEditKey == key ? afterEditText : rejected ?? stored;
        ImGui.SetNextItemWidth(-1);
        if (rejected is not null)
        {
            ImGui.PushStyleColor(ImGuiCol.Border, QuartermasterPalette.Amber);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        }
        ImGui.InputTextWithHint("##target", spot.End.ToString("N0"), ref text, 32, ImGuiInputTextFlags.AutoSelectAll);
        if (rejected is not null)
        {
            ImGui.PopStyleVar();
            ImGui.PopStyleColor();
        }
        if (ImGui.IsItemActive())
        {
            afterEditKey = key;
            afterEditText = text;
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            if (CourierBoundsText.TryParse(text, out var min, out var max))
                Set(min, max);
            else
                rejectedTargets[key] = text;
        }
        if (ImGui.IsItemDeactivated() && afterEditKey == key)
            afterEditKey = null;
        if (ImGui.IsItemHovered() && !ImGui.IsItemActive())
            ImGui.SetTooltip(rejected is not null
                ? $"Not a target: {rejected}\n{CourierBoundsText.Describe(spot.Min, spot.Max)} · {CourierBoundsText.Syntax}"
                : $"{CourierBoundsText.Describe(spot.Min, spot.Max)} · {CourierBoundsText.Syntax}");

        reviewRegistry.RegisterLastAction(
            $"quartermaster.courier.place.target.{key}",
            $"Set what {PlaceLabel(row.Runtime, spot)} keeps of {rule.ItemName} after the run: quantity for exactly that many, " +
            "min and/or max for a range; omit all to make it a pool",
            AgentBridgeUiControlKind.Input,
            true,
            false,
            stored,
            new AgentBridgeActionArgumentSchema(
            [
                new("quantity", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 0),
                new("min", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 0),
                new("max", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 0),
            ]),
            arguments =>
            {
                string? error = null;
                int? Argument(string name)
                {
                    if (arguments is not { ValueKind: System.Text.Json.JsonValueKind.Object } value || !value.TryGetProperty(name, out var element) ||
                        element.ValueKind == System.Text.Json.JsonValueKind.Null)
                        return null;
                    if (!element.TryGetInt64(out var number) || number < 0)
                    {
                        error ??= $"{name} must be a whole number of at least 0.";
                        return null;
                    }
                    return (int)Math.Min(number, CourierPlace.Limit);
                }
                var quantity = Argument("quantity");
                var min = Argument("min");
                var max = Argument("max");
                if (error is not null)
                    return AgentBridgeUiActionResult.Fail(error);
                if (quantity is not null && (min is not null || max is not null))
                    return AgentBridgeUiActionResult.Fail("Give quantity, or min and max, not both.");
                var (low, high) = CourierPlace.Normalize(quantity ?? min, quantity ?? max);
                return Set(low, high)
                    ? AgentBridgeUiActionResult.Ok($"{CourierBoundsText.Describe(low, high)}.")
                    : AgentBridgeUiActionResult.Fail("Not changed.");
            });

        bool Set(int? min, int? max)
        {
            rejectedTargets.Remove(key);
            (min, max) = CourierPlace.Normalize(min, max);
            return min == spot.Min && max == spot.Max ||
                MutateCourierLine(row, line => line.WithBounds(spot.Character, spot.Retainer, min, max));
        }
    }

    private void DrawRemovePlace(TransferWorkbenchRow row, CourierSpot spot)
    {
        var rule = row.Rule;
        void Remove() => MutateCourierLine(row, line => line.Without(spot.Character, spot.Retainer));
        if (DalamudRowRemoveButton.Draw("remove-place", rowHovered: true))
            Remove();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Remove {PlaceLabel(row.Runtime, spot)}");
        reviewRegistry.RegisterLastButton(
            $"quartermaster.courier.place.remove.{PlaceKey(rule.Id, spot)}",
            $"Remove {PlaceLabel(row.Runtime, spot)} from {rule.ItemName}",
            true,
            Remove,
            "Available");
    }

    /// <summary>Lists the suggested place on the line as a pool, or dismisses the suggestion for good.</summary>
    private void DrawSuggestionChoice(TransferWorkbenchRow row, CourierSpot spot)
    {
        var rule = row.Rule;
        const string prefix = "quartermaster.courier.suggestion";
        void Confirm() => MutateCourierLine(row, line => line.WithPlace(spot.Character, spot.Retainer));
        void Dismiss() => MutateCourierLine(row, line => line with { SuggestionDismissed = true });
        ImGui.PushFont(UiBuilder.IconFont);
        var confirmed = ImGui.SmallButton($"{ConfirmIcon}##confirm-suggestion");
        ImGui.PopFont();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Add {PlaceLabel(row.Runtime, spot)}");
        reviewRegistry.RegisterLastButton(
            $"{prefix}.confirm.{rule.Id:N}",
            $"Add {PlaceLabel(row.Runtime, spot)} to {rule.ItemName} as a pool",
            true,
            Confirm,
            PlaceLabel(row.Runtime, spot));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.PushFont(UiBuilder.IconFont);
        var dismissed = ImGui.SmallButton($"{DismissIcon}##dismiss-suggestion");
        ImGui.PopFont();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Dismiss {PlaceLabel(row.Runtime, spot)}");
        reviewRegistry.RegisterLastButton(
            $"{prefix}.dismiss.{rule.Id:N}",
            $"Dismiss {PlaceLabel(row.Runtime, spot)} as the suggested place of {rule.ItemName}",
            true,
            Dismiss,
            PlaceLabel(row.Runtime, spot));
        if (confirmed)
            Confirm();
        else if (dismissed)
            Dismiss();
    }

    /// <summary>
    /// Containers a line can add, by character: none already listed on it. Characters and containers
    /// holding the item come first, most units first.
    /// </summary>
    private DalamudContainerGroup<ContainerPick>[] PlaceChoices(TransferWorkbenchRow row, CourierAllocation allocation) =>
        courier.DestinationCharacters(row.Runtime)
            .Select(character => (Character: character, Containers: courier.Containers(row.Runtime, character, row.Rule.ItemId, row.Rule.Quality)
                .Where(container => !allocation.Places.Any(spot => spot.Retainer == container.Retainer && spot.Character.Matches(character)))
                .OrderByDescending(container => container.Has ?? 0)
                .ToArray()))
            .Where(choice => choice.Containers.Length > 0)
            .OrderByDescending(choice => choice.Containers.Sum(container => (long)(container.Has ?? 0)))
            .Select(choice => ContainerPicks.Group(choice.Character, choice.Containers))
            .ToArray();

    /// <summary>
    /// The row that adds a place: a 1-click chip per unlisted container already holding the item (the
    /// suggested place has its own row), then the place picker for any other container.
    /// </summary>
    private void DrawAddPlace(TransferWorkbenchRow row, CourierAllocation allocation, float indent)
    {
        var choices = PlaceChoices(row, allocation);
        var holders = allocation.Holders
            .Where(holder => allocation.Suggestion is not { } offered ||
                             offered.Retainer != holder.Retainer || !offered.Character.Matches(holder.Character))
            .OrderByDescending(holder => holder.Has ?? 0)
            .ToArray();
        if (choices.Length == 0 && holders.Length == 0)
            return;
        var rule = row.Rule;
        ImGui.TableNextRow();
        if (!rule.Enabled)
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(PausedRowColor));
        ImGui.TableSetColumnIndex(0);
        // Wraps under the first chip rather than the cell's edge, so the strip stays under the places.
        var chips = new DalamudChipFlow(ImGui.GetCursorPosX() + indent);
        foreach (var holder in holders)
        {
            var name = HolderChipName(row.Runtime, holder);
            var count = (holder.Has ?? 0).ToString("N0");
            chips.Next(DalamudDestinationList.ChipWidth(name, count));
            DrawHolderChip(row, holder, name, count);
        }
        if (choices.Length == 0)
            return;
        var label = holders.Length > 0 ? "+ Other container…" : "+ Add container…";
        chips.Next(DalamudDestinationList.ChipWidth(label, string.Empty));
        placePicker.DrawChip(label, QuartermasterPalette.Info);
        var ruleId = rule.Id;
        reviewRegistry.RegisterLastButton(
            $"quartermaster.courier.place.add.{ruleId:N}",
            $"Choose a place for {rule.ItemName}",
            true,
            () => pickerOpenRequest = ruleId,
            "Available");
        if (pickerOpenRequest == ruleId)
        {
            pickerOpenRequest = null;
            placePicker.Open(at: new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y));
        }
        // The chosen container joins the line as a pool.
        placePicker.Draw(() => choices,
            pick => MutateCourierLine(row, line => line.WithPlace(pick.Value.Character, pick.Value.Retainer)),
            showHas: true,
            controls: ContainerPicks.Controls(reviewRegistry, "quartermaster.courier.picker",
                pick => $"Add {ContainerPicks.Label(pick)} to {rule.ItemName}"));
    }

    /// <summary>A holder chip's name part: "+ Banshee · Grungler-perfected".</summary>
    private static string HolderChipName(QuartermasterRuntimeSnapshot runtime, CourierSpot holder)
    {
        var name = CourierSession.CharacterLabel(holder.Character);
        var space = name.IndexOf(' ', StringComparison.Ordinal);
        return $"+ {(space > 0 ? name[..space] : name)} · {CourierSession.ContainerLabel(runtime, holder.Retainer)}";
    }

    /// <summary>A quiet chip for a container that holds the item but is not listed: clicking it lists the container as a pool.</summary>
    private void DrawHolderChip(TransferWorkbenchRow row, CourierSpot holder, string name, string count)
    {
        var runtime = row.Runtime;
        var rule = row.Rule;
        var key = PlaceKey(rule.Id, holder);
        var clicked = DalamudDestinationList.DrawChip($"##holder:{key}", name, count, QuartermasterPalette.Info);
        void Add() => MutateCourierLine(row, line => line.WithPlace(holder.Character, holder.Retainer));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Include {PlaceLabel(runtime, holder)} ({(holder.Has ?? 0):N0})");
        reviewRegistry.RegisterLastButton(
            $"quartermaster.courier.holder.add.{key}",
            $"Add {PlaceLabel(runtime, holder)}, which holds {(holder.Has ?? 0):N0}, to {rule.ItemName} as a pool",
            true,
            Add,
            PlaceLabel(runtime, holder));
        if (clicked)
            Add();
    }
}

/// <summary>
/// A courier place's bounds as the Target cell shows and reads them. Blank is a pool; <c>N</c> or
/// <c>=N</c> keeps exactly N (0 drains); <c>A-B</c>, <c>A–B</c> or <c>A..B</c> keeps a range, either
/// way round; <c>N+</c>, <c>&gt;=N</c>, <c>≥N</c>, <c>N-</c> or <c>N..</c> keeps at least N; <c>&lt;=N</c>,
/// <c>≤N</c>, <c>-N</c> or <c>..N</c> keeps at most N. Spaces and group separators are ignored and numbers
/// are clamped to [0, <see cref="CourierPlace.Limit"/>].
/// </summary>
internal static class CourierBoundsText
{
    internal const string Syntax = "blank: no target, N: exact, A-B: range, N+: min, <=N: max";

    private static readonly Regex Exact = new(@"^=?(\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex Range = new(@"^(\d+)(?:-|\.\.)(\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex Floor = new(@"^(?:>=(\d+)|(\d+)(?:\+|-|\.\.))$", RegexOptions.CultureInvariant);
    private static readonly Regex Ceiling = new(@"^(?:<=|-|\.\.)(\d+)$", RegexOptions.CultureInvariant);

    internal static string Format(int? min, int? max) => (min, max) switch
    {
        (null, null) => string.Empty,
        ({ } low, { } high) when low == high => Number(low),
        ({ } low, { } high) => $"{Number(low)}-{Number(high)}",
        ({ } low, null) => $"{Number(low)}+",
        (null, { } high) => $"<={Number(high)}",
    };

    internal static string Describe(int? min, int? max) => (min, max) switch
    {
        (null, null) => "No target",
        (0, 0) => "Drains",
        ({ } low, { } high) when low == high => $"Maintains {Number(low)}",
        ({ } low, { } high) => $"Maintains {Number(low)}–{Number(high)}",
        ({ } low, null) => $"Keeps at least {Number(low)}",
        (null, { } high) => $"Keeps at most {Number(high)}",
    };

    /// <summary>Reads typed bounds; false when the text is not one of the accepted forms.</summary>
    internal static bool TryParse(string text, out int? min, out int? max)
    {
        min = max = null;
        var compact = new string(text.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '_' or '\'')).ToArray())
            .Replace('–', '-').Replace('—', '-').Replace('−', '-')
            .Replace("≥", ">=", StringComparison.Ordinal).Replace("≤", "<=", StringComparison.Ordinal);
        if (compact.Length == 0)
            return true;
        if (Exact.Match(compact) is { Success: true } exact)
            min = max = Value(exact.Groups[1]);
        else if (Range.Match(compact) is { Success: true } range)
            (min, max) = CourierPlace.Normalize(Value(range.Groups[1]), Value(range.Groups[2]));
        else if (Floor.Match(compact) is { Success: true } floor)
            min = Value(floor.Groups[1].Success ? floor.Groups[1] : floor.Groups[2]);
        else if (Ceiling.Match(compact) is { Success: true } ceiling)
            max = Value(ceiling.Groups[1]);
        else
            return false;
        return true;
    }

    private static int Value(Group digits) =>
        long.TryParse(digits.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? (int)Math.Min(number, CourierPlace.Limit)
            : CourierPlace.Limit;

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
