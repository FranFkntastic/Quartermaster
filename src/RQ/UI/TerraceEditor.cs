using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Franthropy.Dalamud.AgentBridge;
using RQ.Domain;
using RQ.Planning;

namespace RQ.UI;

/// <summary>
/// The terracing editor shared by the plan default popover and the Market ladder popup: Terraces, Rise and Ceiling as
/// three plain fields (any two held, the third auto), the Shape curve, Rounding and Layout. Which field was typed last
/// and the value a field gave up when it was displaced are transient editing state; only the spec is stored, through the
/// commit callback of the latest draw.
/// </summary>
internal sealed class TerraceEditor(string bridgeId, bool planLevel)
{
    private const float FieldWidth = 82;
    private static readonly TerraceField[] Fields = [TerraceField.Terraces, TerraceField.Rise, TerraceField.Ceiling];
    internal static readonly string[] Presets = ["Even", "Front", "Back", "Bell"];
    private static readonly string[] RoundingLabels = ["Exact", "100", "1,000", "5,000", "10,000"];
    private PriceTerraceSpec spec = new();
    private PriceTerraceSpec? synced;
    private object? subject;
    // Least recently typed first.
    private readonly List<TerraceField> order = [.. Fields];
    private readonly Dictionary<TerraceField, decimal> displaced = [];
    private readonly string[] text = ["", "", ""];
    private int editing = -1;
    private List<decimal>? drag;
    private int dragIndex = -1;
    private Action<PriceTerraceSpec>? commit;
    private int floor = 1, surface = 1;

    public PriceTerraceSpec Spec => spec;
    private string Id(string part) => $"quartermaster.listings.terrace.{bridgeId}.{part}";

    /// <summary>
    /// Points the editor at <paramref name="stored"/> for <paramref name="editedSubject"/>. A different subject, or a stored
    /// value changed elsewhere (another control, an agent, Discard), reloads it and forgets the transient field state.
    /// </summary>
    public void Sync(object editedSubject, PriceTerraceSpec? stored, Action<PriceTerraceSpec> onCommit,
        int anchorFloor, int anchorSurface)
    {
        commit = onCommit;
        floor = Math.Max(1, anchorFloor);
        surface = Math.Max(1, anchorSurface);
        if (Equals(editedSubject, subject) && PriceTerraceSpec.Same(stored, synced)) return;
        subject = editedSubject;
        synced = stored?.Copy();
        spec = stored?.Copy() ?? new() { CeilingUnit = planLevel ? TerraceValueUnit.Percent : TerraceValueUnit.Gil };
        order.Clear();
        order.AddRange(Fields);
        displaced.Clear();
        editing = -1;
        drag = null;
        dragIndex = -1;
    }

    private void Commit()
    {
        synced = spec.Copy();
        commit?.Invoke(spec.Copy());
    }

    /// <summary>The effective resolution at the anchor Floor and Surface.</summary>
    public TerraceResolution Resolution => PriceTerracePlanner.Resolve(floor, spec, surface);

    private decimal? Held(TerraceField field) => field switch
    {
        TerraceField.Terraces => spec.Terraces,
        TerraceField.Rise => spec.RiseValue,
        _ => spec.CeilingValue,
    };

    private void SetHeld(TerraceField field, decimal? value)
    {
        switch (field)
        {
            case TerraceField.Terraces: spec.Terraces = value is { } n ? (int)n : null; break;
            case TerraceField.Rise: spec.RiseValue = value; break;
            default: spec.CeilingValue = value; break;
        }
    }

    private TerraceValueUnit Unit(TerraceField field) => field == TerraceField.Rise ? spec.RiseUnit : spec.CeilingUnit;

    /// <summary>The auto field's derived value in its own unit; null for a held or empty field.</summary>
    private decimal? AutoValue(TerraceField field)
    {
        if (PriceTerracePlanner.AutoField(spec) != field) return null;
        var r = Resolution;
        return field switch
        {
            TerraceField.Terraces => r.Terraces,
            TerraceField.Rise => spec.RiseUnit == TerraceValueUnit.Gil ? Math.Round(r.RiseGil) : Percent(r.RiseGil / floor),
            _ => spec.CeilingUnit == TerraceValueUnit.Gil ? r.Ceiling : Percent((r.Ceiling - floor) / (decimal)floor),
        };
    }

    private static decimal Percent(decimal ratio) => Math.Round(ratio * 100m, 2);

    private decimal Clamp(TerraceField field, decimal value) => field switch
    {
        TerraceField.Terraces => Math.Clamp(Math.Round(value), 1, PriceTerraceSpec.MaxTerraces),
        _ when Unit(field) == TerraceValueUnit.Gil => Math.Clamp(Math.Round(value), 1, PriceTerracePlanner.MaxUnitPrice),
        TerraceField.Rise => Math.Clamp(Math.Round(value, 2), .01m, 1_000m),
        _ => Math.Clamp(Math.Round(value, 2), .01m, 10_000m),
    };

    private string Format(TerraceField field, decimal value) =>
        field == TerraceField.Terraces || Unit(field) == TerraceValueUnit.Gil
            ? value.ToString("N0", CultureInfo.InvariantCulture)
            : value.ToString("0.##", CultureInfo.InvariantCulture);

    private static decimal? Parse(string raw)
    {
        var cleaned = new string(raw.Where(c => char.IsDigit(c) || c == '.').ToArray());
        return cleaned.Length > 0 && decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>
    /// A value typed into a field (§4.1): it becomes held; when two others already hold, the least recently typed of them
    /// gives way and becomes auto, remembering its value for the swap. Empty text clears the field instead.
    /// </summary>
    private string Type(TerraceField field, string raw)
    {
        if (raw.Trim().Length == 0) return Clear(field);
        if (Parse(raw) is not { } parsed) return $"{field} was not changed.";
        var value = Clamp(field, parsed);
        if (Held(field) is null && spec.HeldCount >= 2)
        {
            var victim = order.First(other => other != field && Held(other) is not null);
            displaced[victim] = Held(victim)!.Value;
            SetHeld(victim, null);
        }
        SetHeld(field, value);
        displaced.Remove(field);
        order.Remove(field);
        order.Add(field);
        Commit();
        return $"{field} is {Format(field, value)}.";
    }

    /// <summary>Clearing a held field makes it the auto one; the previously auto value is kept as held.</summary>
    private string Clear(TerraceField field)
    {
        if (Held(field) is null) return $"{field} is already auto.";
        if (PriceTerracePlanner.AutoField(spec) is { } auto && auto != field && AutoValue(auto) is { } value)
            SetHeld(auto, Clamp(auto, value));
        SetHeld(field, null);
        displaced.Remove(field);
        Commit();
        return $"{field} is auto.";
    }

    /// <summary>The held field other than the one typed last can take auto back, restoring the displaced field's value.</summary>
    private bool Swappable(TerraceField field) => spec.HeldCount == 2 && Held(field) is not null && order[^1] != field &&
        PriceTerracePlanner.AutoField(spec) is { } auto && displaced.ContainsKey(auto);

    private void Swap(TerraceField field)
    {
        if (!Swappable(field)) return;
        var auto = PriceTerracePlanner.AutoField(spec)!.Value;
        displaced[field] = Held(field)!.Value;
        SetHeld(field, null);
        SetHeld(auto, displaced[auto]);
        displaced.Remove(auto);
        Commit();
    }

    /// <summary>Unit toggles convert the current (and any displaced) value in place at the anchor Floor.</summary>
    private void ToggleUnit(TerraceField field)
    {
        var to = Unit(field) == TerraceValueUnit.Gil ? TerraceValueUnit.Percent : TerraceValueUnit.Gil;
        decimal Convert(decimal value) => (field, to) switch
        {
            (TerraceField.Rise, TerraceValueUnit.Percent) => Percent(value / floor),
            (TerraceField.Rise, _) => Math.Round(floor * value / 100m),
            (_, TerraceValueUnit.Percent) => Percent((value - floor) / floor),
            _ => Math.Round(floor * (1m + (value / 100m))),
        };
        var held = Held(field);
        var memory = displaced.TryGetValue(field, out var remembered) ? remembered : (decimal?)null;
        if (field == TerraceField.Rise) spec.RiseUnit = to; else spec.CeilingUnit = to;
        if (held is { } h) SetHeld(field, Clamp(field, Convert(h)));
        if (memory is { } m) displaced[field] = Clamp(field, Convert(m));
        Commit();
    }

    /// <summary>The Terraces / Rise / Ceiling grid. Ceiling is +% only at plan level.</summary>
    public void DrawFields(AgentBridgeUiReviewRegistry? registry)
    {
        if (!ImGui.BeginTable("##terrace-fields", 3, ImGuiTableFlags.SizingFixedFit)) return;
        try
        {
            var auto = PriceTerracePlanner.AutoField(spec);
            ImGui.TableNextRow();
            foreach (var field in Fields)
            {
                ImGui.TableNextColumn();
                ImGui.TextDisabled(field.ToString());
                if (Swappable(field))
                {
                    ImGui.SameLine(0, 4);
                    if (ImGui.SmallButton($"auto##terrace-swap-{field}")) Swap(field);
                    registry?.RegisterLastButton(Id($"{field.ToString().ToLowerInvariant()}.auto"),
                        $"Make {field} the auto field, restoring {auto}", true, () => Swap(field), "auto");
                }
                else if (auto == field)
                {
                    ImGui.SameLine(0, 4);
                    ImGui.TextColored(QuartermasterPalette.Info, "auto");
                }
            }
            ImGui.TableNextRow();
            foreach (var field in Fields)
            {
                ImGui.TableNextColumn();
                DrawField(field, auto == field, registry);
            }
        }
        finally { ImGui.EndTable(); }
    }

    private void DrawField(TerraceField field, bool auto, AgentBridgeUiReviewRegistry? registry)
    {
        var i = (int)field;
        if (editing != i) text[i] = (Held(field) ?? AutoValue(field)) is { } value ? Format(field, value) : string.Empty;
        ImGui.SetNextItemWidth(FieldWidth);
        var dim = auto && editing != i;
        if (dim) ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Dim);
        var enter = ImGui.InputText($"##terrace-{field}", ref text[i], 24, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        if (dim) ImGui.PopStyleColor();
        if (ImGui.IsItemActivated()) editing = i;
        var done = enter || ImGui.IsItemDeactivatedAfterEdit();
        var name = field.ToString().ToLowerInvariant();
        registry?.RegisterLastAction(Id(name), $"Terracing {field}{UnitSuffix(field)}; empty makes it auto",
            AgentBridgeUiControlKind.Input, true, false, auto ? $"{text[i]} (auto)" : text[i],
            new AgentBridgeActionArgumentSchema([new("value", AgentBridgeActionArgumentKind.String, Required: false)]),
            arguments =>
            {
                var raw = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("value", out var v)
                    ? v.ValueKind == JsonValueKind.Number ? v.GetRawText() : v.GetString() ?? string.Empty
                    : string.Empty;
                return AgentBridgeUiActionResult.Ok(Type(field, raw));
            });
        if (ImGui.IsItemDeactivated()) editing = -1;
        if (done)
        {
            editing = -1;
            Type(field, text[i]);
        }
        if (field == TerraceField.Terraces) return;
        ImGui.SameLine(0, 2);
        if (field == TerraceField.Ceiling && planLevel)
        {
            ImGui.TextDisabled("+%");
            return;
        }
        var label = Unit(field) == TerraceValueUnit.Gil ? "g" : field == TerraceField.Ceiling ? "+%" : "%";
        if (ImGui.SmallButton($"{label}##terrace-unit-{field}")) ToggleUnit(field);
        registry?.RegisterLastButton(Id($"{name}.unit"), $"Switch {field} between gil and percent", true, () => ToggleUnit(field), label);
    }

    private string UnitSuffix(TerraceField field) => field == TerraceField.Terraces ? string.Empty
        : Unit(field) == TerraceValueUnit.Gil ? " (gil)" : field == TerraceField.Ceiling ? " (+% above Floor)" : " (% of Floor)";

    private decimal[] Heights(int n) => (spec.Shape.Count == 0 ? PriceTerracePlanner.Preset("Even", n)
        : PriceTerracePlanner.Resample(spec.Shape, n).Select(h => Math.Round(Math.Clamp(h, 0, 1), 2))).ToArray();

    private void SetShape(IEnumerable<decimal> heights)
    {
        spec.Shape = heights.Select(h => Math.Round(Math.Clamp(h, 0, 1), 2)).ToList();
        Commit();
    }

    /// <summary>
    /// The Shape curve: one draggable handle per terrace with its slot share beneath, then the starting shapes. A drag
    /// first rewrites the stored curve at the current terrace count; every handle is also settable by value via the bridge.
    /// </summary>
    public void DrawShape(int n, int slots, float width, AgentBridgeUiReviewRegistry? registry)
    {
        if (n < 2) return;
        const float height = 70, top = 6, bottom = 16, pad = 10;
        var heights = drag?.ToArray() ?? Heights(n);
        if (heights.Length != n) { drag = null; dragIndex = -1; heights = Heights(n); }
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##terrace-shape", new Vector2(width, height));
        var span = height - top - bottom;
        float X(int i) => origin.X + pad + (i * (width - (2 * pad)) / (n - 1));
        float Y(decimal h) => origin.Y + top + ((1 - (float)h) * span);
        var mouse = ImGui.GetMousePos();
        var nearest = Enumerable.Range(0, n).MinBy(i => Math.Abs(X(i) - mouse.X));
        if (ImGui.IsItemActivated())
        {
            drag = heights.ToList();
            dragIndex = nearest;
        }
        if (ImGui.IsItemActive() && drag is not null && dragIndex >= 0)
        {
            drag[dragIndex] = Math.Round((decimal)Math.Clamp((origin.Y + top + span - mouse.Y) / span, 0f, 1f), 2);
            heights = drag.ToArray();
        }
        if (ImGui.IsItemDeactivated() && drag is not null)
        {
            var shape = drag;
            drag = null;
            dragIndex = -1;
            SetShape(shape);
        }
        if (ImGui.IsItemHovered() || ImGui.IsItemActive()) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);
        var counts = PriceTerracePlanner.Allocate(slots, n, heights);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + new Vector2(width, height - bottom + 2), ImGui.GetColorU32(ImGuiCol.FrameBg), ImGui.GetStyle().FrameRounding);
        var line = ImGui.GetColorU32(QuartermasterPalette.Info);
        for (var i = 0; i < n; i++)
        {
            var point = new Vector2(X(i), Y(heights[i]));
            draw.AddLine(new Vector2(point.X, origin.Y + top + span), point, ImGui.GetColorU32(new Vector4(.56f, .70f, .85f, .25f)), 3);
            if (i > 0) draw.AddLine(new Vector2(X(i - 1), Y(heights[i - 1])), point, line, 1.5f);
        }
        for (var i = 0; i < n; i++)
        {
            var point = new Vector2(X(i), Y(heights[i]));
            draw.AddCircleFilled(point, i == dragIndex ? 5 : 4, ImGui.GetColorU32(i == dragIndex ? QuartermasterPalette.Run : QuartermasterPalette.Info));
            if (slots > 0 && n <= 16 && i < counts.Length)
            {
                var label = counts[i].ToString(CultureInfo.InvariantCulture);
                var size = ImGui.CalcTextSize(label);
                draw.AddText(new Vector2(point.X - (size.X / 2), origin.Y + height - bottom + 2), ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
            }
        }
        registry?.RegisterLastAction(Id("shape"),
            "Terracing Shape: handle heights 0–100, lowest terrace first; set all (handles), one (index + height), or a preset",
            AgentBridgeUiControlKind.Input, true, false,
            string.Join(", ", heights.Select(h => ((int)Math.Round(h * 100)).ToString(CultureInfo.InvariantCulture))),
            new AgentBridgeActionArgumentSchema([
                new("handles", AgentBridgeActionArgumentKind.String, Required: false),
                new("index", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 1, Maximum: n),
                new("height", AgentBridgeActionArgumentKind.Integer, Required: false, Minimum: 0, Maximum: 100),
                new("preset", AgentBridgeActionArgumentKind.Enum, Required: false, AllowedValues: Presets),
            ]),
            arguments => SetShapeByValue(arguments, n));
        foreach (var preset in Presets)
        {
            if (ImGui.SmallButton($"{preset}##terrace-preset")) SetShape(PriceTerracePlanner.Preset(preset, n));
            registry?.RegisterLastButton(Id($"preset.{preset.ToLowerInvariant()}"), $"Set the Shape to {preset}", true,
                () => SetShape(PriceTerracePlanner.Preset(preset, n)), preset);
            if (preset != Presets[^1]) ImGui.SameLine(0, 4);
        }
    }

    private AgentBridgeUiActionResult SetShapeByValue(JsonElement? arguments, int n)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } a) return AgentBridgeUiActionResult.Fail("Give handles, index + height, or preset.");
        if (a.TryGetProperty("preset", out var preset) && Presets.FirstOrDefault(p => string.Equals(p, preset.GetString(), StringComparison.OrdinalIgnoreCase)) is { } name)
        {
            SetShape(PriceTerracePlanner.Preset(name, n));
            return AgentBridgeUiActionResult.Ok($"Shape set to {name}.");
        }
        if (a.TryGetProperty("handles", out var handles) && handles.GetString() is { } list)
        {
            var values = list.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToArray();
            if (values.Length != n || values.Any(v => v is null))
                return AgentBridgeUiActionResult.Fail($"Give exactly {n} heights from 0 to 100.");
            SetShape(values.Select(v => Math.Clamp(v!.Value, 0, 100) / 100m));
            return AgentBridgeUiActionResult.Ok("Shape handles set.");
        }
        if (a.TryGetProperty("index", out var index) && index.TryGetInt32(out var at) && at is >= 1 && at <= n &&
            a.TryGetProperty("height", out var height) && height.TryGetInt32(out var h))
        {
            var heights = Heights(n);
            heights[at - 1] = Math.Clamp(h, 0, 100) / 100m;
            SetShape(heights);
            return AgentBridgeUiActionResult.Ok($"Handle {at} set to {Math.Clamp(h, 0, 100)}.");
        }
        return AgentBridgeUiActionResult.Fail($"Give handles, index (1–{n}) + height (0–100), or preset.");
    }

    /// <summary>Rounding, then Layout when <paramref name="layoutApplies"/> (a character lists the item on 2+ retainers).</summary>
    public void DrawRoundingAndLayout(bool layoutApplies, AgentBridgeUiReviewRegistry? registry)
    {
        ImGui.TextDisabled("Rounding");
        ImGui.SameLine();
        var current = Array.IndexOf(PriceTerraceSpec.RoundingSteps, spec.RoundingGil);
        ImGui.SetNextItemWidth(82);
        if (ImGui.BeginCombo("##terrace-rounding", current >= 0 ? RoundingLabels[current] : spec.RoundingGil.ToString("N0", CultureInfo.InvariantCulture)))
        {
            for (var i = 0; i < RoundingLabels.Length; i++)
                if (ImGui.Selectable(RoundingLabels[i], i == current) && i != current) SetRounding(PriceTerraceSpec.RoundingSteps[i]);
            ImGui.EndCombo();
        }
        registry?.RegisterLastAction(Id("rounding"), "Terracing Rounding (gil)", AgentBridgeUiControlKind.Select, true, false,
            string.Join(" | ", RoundingLabels.Select((label, i) => i == current ? $"[{label}]" : label)),
            new AgentBridgeActionArgumentSchema([new("rounding", AgentBridgeActionArgumentKind.Enum, AllowedValues: RoundingLabels)]),
            arguments =>
            {
                var chosen = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("rounding", out var r) ? r.GetString() : null;
                var at = Array.FindIndex(RoundingLabels, label => string.Equals(label, chosen, StringComparison.OrdinalIgnoreCase));
                if (at < 0) return AgentBridgeUiActionResult.Fail($"Rounding is one of {string.Join(", ", RoundingLabels)}.");
                SetRounding(PriceTerraceSpec.RoundingSteps[at]);
                return AgentBridgeUiActionResult.Ok($"Rounding is {RoundingLabels[at]}.");
            });
        if (!layoutApplies) return;
        ImGui.SameLine(0, 12);
        ImGui.TextDisabled("Layout");
        ImGui.SameLine();
        string[] layouts = ["Sequential", "Mirrored"];
        if (Segment("terrace-layout", layouts, (int)spec.Layout) is { } layout) SetLayout((TerraceLayout)layout);
        registry?.RegisterLastAction(Id("layout"), "Terracing Layout across one character's retainers", AgentBridgeUiControlKind.Select, true, false,
            string.Join(" | ", layouts.Select((label, i) => i == (int)spec.Layout ? $"[{label}]" : label)),
            new AgentBridgeActionArgumentSchema([new("layout", AgentBridgeActionArgumentKind.Enum, AllowedValues: layouts)]),
            arguments =>
            {
                var chosen = arguments is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("layout", out var l) ? l.GetString() : null;
                var at = Array.FindIndex(layouts, label => string.Equals(label, chosen, StringComparison.OrdinalIgnoreCase));
                if (at < 0) return AgentBridgeUiActionResult.Fail("Layout is Sequential or Mirrored.");
                SetLayout((TerraceLayout)at);
                return AgentBridgeUiActionResult.Ok($"Layout is {layouts[at]}.");
            });
    }

    private void SetRounding(int step)
    {
        if (spec.RoundingGil == step) return;
        spec.RoundingGil = step;
        Commit();
    }

    private void SetLayout(TerraceLayout layout)
    {
        if (spec.Layout == layout) return;
        spec.Layout = layout;
        Commit();
    }

    /// <summary>
    /// A row of joined small buttons, the selected one lit; returns the clicked index when it differs from the selection.
    /// The last item drawn is the whole group, so a caller can register it.
    /// </summary>
    internal static int? Segment(string id, IReadOnlyList<string> options, int selected)
    {
        int? clicked = null;
        ImGui.BeginGroup();
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(1, ImGui.GetStyle().ItemSpacing.Y));
        for (var i = 0; i < options.Count; i++)
        {
            var on = i == selected;
            if (on)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.21f, .35f, .45f, 1));
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
            }
            else ImGui.PushStyleColor(ImGuiCol.Text, QuartermasterPalette.Dim);
            if (ImGui.SmallButton($"{options[i]}##{id}-{i}") && !on) clicked = i;
            ImGui.PopStyleColor(on ? 2 : 1);
            if (i < options.Count - 1) ImGui.SameLine();
        }
        ImGui.PopStyleVar();
        ImGui.EndGroup();
        return clicked;
    }

    /// <summary>Width of a <see cref="CaretButton"/> with this label.</summary>
    internal static float CaretButtonWidth(string label) =>
        ImGui.CalcTextSize(label).X + (ImGui.GetStyle().FramePadding.X * 2) + (ImGui.GetFontSize() * .5f) + 6;

    /// <summary>A framed pill with its label left and a caret right: pointing down when open, right when closed.</summary>
    internal static bool CaretButton(string id, string label, bool open)
    {
        var style = ImGui.GetStyle();
        var caret = ImGui.GetFontSize() * .5f;
        ImGui.PushStyleVar(ImGuiStyleVar.ButtonTextAlign, new Vector2(0, .5f));
        var clicked = ImGui.Button($"{label}##{id}", new Vector2(CaretButtonWidth(label), ImGui.GetFrameHeight()));
        ImGui.PopStyleVar();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var center = new Vector2(max.X - style.FramePadding.X - (caret / 2), (min.Y + max.Y) / 2);
        var color = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var draw = ImGui.GetWindowDrawList();
        if (open)
            draw.AddTriangleFilled(center + new Vector2(-caret / 2, -caret / 4), center + new Vector2(caret / 2, -caret / 4),
                center + new Vector2(0, caret / 4), color);
        else
            draw.AddTriangleFilled(center + new Vector2(-caret / 4, -caret / 2), center + new Vector2(caret / 4, 0),
                center + new Vector2(-caret / 4, caret / 2), color);
        return clicked;
    }

    /// <summary>Compact gil: 800k, 818.5k, 1.2M.</summary>
    internal static string Short(int price) => price switch
    {
        >= 1_000_000 => (price / 1_000_000m).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        >= 10_000 => (price / 1_000m).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => price.ToString("N0", CultureInfo.InvariantCulture),
    };

    /// <summary>The effective (merged) staircase as text: <c>6× 800k · 7× 818k</c>.</summary>
    internal static string StaircaseText(IReadOnlyList<PriceTerrace> terraces) =>
        string.Join(" · ", terraces.Select(t => $"{t.Slots}× {Short(t.Price)}"));

    /// <summary>A mini staircase silhouette: one step per terrace, its width the slot share, its height the price above Floor.</summary>
    internal static void DrawStaircase(IReadOnlyList<PriceTerrace> terraces, int low, int high, Vector2 size)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);
        var total = terraces.Sum(t => t.Slots);
        if (total <= 0) return;
        var draw = ImGui.GetWindowDrawList();
        var x = origin.X;
        foreach (var terrace in terraces)
        {
            var w = size.X * terrace.Slots / total;
            var rise = high > low ? (float)(terrace.Price - low) / (high - low) : 0f;
            var h = size.Y * (.3f + (.7f * rise));
            draw.AddRectFilled(new Vector2(x, origin.Y + size.Y - h), new Vector2(x + Math.Max(1, w - 1), origin.Y + size.Y),
                ImGui.GetColorU32(new Vector4(.29f, .62f, .85f, .55f)));
            x += w;
        }
    }

    /// <summary>
    /// The pill summary: <c>Flat</c>, or the fields the user holds, never the auto-filled one, so it reads the same at
    /// any Floor: <c>4 · +5%</c>, <c>4 · +15% cap</c>, <c>+5% · 900k cap</c>. A Floor and Surface, when known, decide
    /// whether the spec degenerates to Flat there and how many terraces fit.
    /// </summary>
    internal static string Summary(PriceTerraceSpec? spec, int floor, int surface)
    {
        if (spec is null || spec.IsFlat) return "Flat";
        var terraces = spec.Terraces;
        if (floor > 0 && surface > 0)
        {
            var r = PriceTerracePlanner.Resolve(floor, spec, surface);
            if (r.IsFlat) return "Flat";
            if (terraces is not null) terraces = r.Terraces;
        }
        static string Value(decimal value, TerraceValueUnit unit) => unit == TerraceValueUnit.Percent
            ? $"+{value.ToString("0.#", CultureInfo.InvariantCulture)}%" : Short((int)Math.Min(value, int.MaxValue));
        var auto = PriceTerracePlanner.AutoField(spec);
        var parts = new List<string>(2);
        if (auto != TerraceField.Terraces && terraces is { } n) parts.Add(n.ToString(CultureInfo.InvariantCulture));
        if (auto != TerraceField.Rise && spec.RiseValue is { } rise)
            parts.Add(spec.RiseUnit == TerraceValueUnit.Percent ? Value(rise, spec.RiseUnit) : "+" + Value(rise, spec.RiseUnit));
        if (auto != TerraceField.Ceiling && spec.CeilingValue is { } ceiling) parts.Add(Value(ceiling, spec.CeilingUnit) + " cap");
        return string.Join(" · ", parts);
    }
}
