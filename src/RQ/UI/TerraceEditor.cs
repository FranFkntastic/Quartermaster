using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.AgentBridge;
using RQ.Domain;
using RQ.Planning;

namespace RQ.UI;

/// <summary>
/// The terracing editor shared by the Terracing panel's plan default and selected item cards: Terraces, Rise and Ceiling as
/// three plain fields (any two held, the third auto), the Shape curve, Rounding and Layout. Which field was typed last
/// and the value a field gave up when it was displaced are transient editing state; only the spec is stored, through the
/// commit callback of the latest draw.
/// </summary>
internal sealed class TerraceEditor(string bridgeId, bool planLevel)
{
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

    /// <summary>
    /// The Terraces / Rise / Ceiling grid: three equal boxed cells across <paramref name="width"/>, each with its label,
    /// the AUTO tag (or the swap button) and a right-aligned value. The auto cell is dimmer with a dashed border. Ceiling
    /// is +% only at plan level.
    /// </summary>
    public void DrawFields(AgentBridgeUiReviewRegistry? registry, float width)
    {
        var s = Scale;
        var gap = 6 * s;
        var pad = 5 * s;
        var cell = Math.Max(40 * s, (width - (2 * gap)) / 3);
        var line = ImGui.GetTextLineHeight();
        var height = pad + line + (3 * s) + ImGui.GetFrameHeight() + pad;
        var start = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var auto = PriceTerracePlanner.AutoField(spec);
        var rounding = ImGui.GetStyle().FrameRounding;
        for (var k = 0; k < Fields.Length; k++)
        {
            var field = Fields[k];
            var min = start + new Vector2(k * (cell + gap), 0);
            var max = min + new Vector2(cell, height);
            if (auto == field)
            {
                draw.AddRectFilled(min, max, StyleColor(ImGuiCol.WindowBg, .45f), rounding);
                DashedRect(draw, min, max, StyleColor(ImGuiCol.Border, .8f));
            }
            else
            {
                draw.AddRectFilled(min, max, InsetBg, rounding);
                draw.AddRect(min, max, InsetBorder, rounding);
            }
            ImGui.SetCursorScreenPos(min + new Vector2(pad, pad));
            ImGui.TextDisabled(field.ToString());
            if (Swappable(field))
            {
                var label = $"auto##terrace-swap-{field}";
                ImGui.SetCursorScreenPos(new Vector2(max.X - pad - SmallButtonWidth("auto"), min.Y + pad));
                if (ImGui.SmallButton(label)) Swap(field);
                registry?.RegisterLastButton(Id($"{field.ToString().ToLowerInvariant()}.auto"),
                    $"Make {field} the auto field, restoring {auto}", true, () => Swap(field), "auto");
            }
            else if (auto == field)
            {
                const string tag = "AUTO";
                draw.AddText(new Vector2(max.X - pad - ImGui.CalcTextSize(tag).X, min.Y + pad),
                    ImGui.GetColorU32(QuartermasterPalette.Info with { W = .85f }), tag);
            }
            ImGui.SetCursorScreenPos(min + new Vector2(pad, pad + line + (3 * s)));
            DrawField(field, auto == field, registry, cell - (2 * pad));
        }
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(width, height));
    }

    private void DrawField(TerraceField field, bool auto, AgentBridgeUiReviewRegistry? registry, float width)
    {
        var i = (int)field;
        if (editing != i) text[i] = (Held(field) ?? AutoValue(field)) is { } value ? Format(field, value) : string.Empty;
        var plainCeiling = field == TerraceField.Ceiling && planLevel;
        var unitLabel = field == TerraceField.Terraces ? null : plainCeiling ? "+%"
            : Unit(field) == TerraceValueUnit.Gil ? "g" : field == TerraceField.Ceiling ? "+%" : "%";
        var unitWidth = unitLabel is null ? 0 : (plainCeiling ? ImGui.CalcTextSize(unitLabel).X : SmallButtonWidth(unitLabel)) + (3 * Scale);
        ImGui.SetNextItemWidth(Math.Max(24 * Scale, width - unitWidth));
        // ImGui has no right-aligned input: while not being edited the value is drawn right-aligned over a blank field.
        var overlay = editing != i;
        if (overlay) ImGui.PushStyleColor(ImGuiCol.Text, Vector4.Zero);
        var enter = ImGui.InputText($"##terrace-{field}", ref text[i], 24, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        if (overlay)
        {
            ImGui.PopStyleColor();
            if (text[i].Length > 0)
            {
                var min = ImGui.GetItemRectMin();
                var max = ImGui.GetItemRectMax();
                var size = ImGui.CalcTextSize(text[i]);
                var padding = ImGui.GetStyle().FramePadding;
                var draw = ImGui.GetWindowDrawList();
                draw.PushClipRect(min, max, true);
                draw.AddText(new Vector2(Math.Max(min.X + padding.X, max.X - padding.X - size.X), min.Y + padding.Y),
                    ImGui.GetColorU32(auto ? QuartermasterPalette.Info : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]), text[i]);
                draw.PopClipRect();
            }
        }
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
        if (unitLabel is null) return;
        ImGui.SameLine(0, 3 * Scale);
        if (plainCeiling)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(unitLabel);
            return;
        }
        // The small unit toggle sits on the input's text line.
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + ImGui.GetStyle().FramePadding.Y);
        if (ImGui.SmallButton($"{unitLabel}##terrace-unit-{field}")) ToggleUnit(field);
        registry?.RegisterLastButton(Id($"{name}.unit"), $"Switch {field} between gil and percent", true, () => ToggleUnit(field), unitLabel);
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
    /// The Shape curve as a full-width inset panel: a filled area under the line, one hollow draggable handle per terrace
    /// with its slot count and the anchor item's price at that terrace beneath (only when <paramref name="slots"/> are
    /// known), then the starting shapes as one segmented group. A drag first rewrites the stored curve at the current
    /// terrace count; every handle is also settable by value via the bridge.
    /// </summary>
    public void DrawShape(int n, int slots, float width, AgentBridgeUiReviewRegistry? registry)
    {
        if (n < 2) return;
        var s = Scale;
        var line = ImGui.GetTextLineHeight();
        float height = 110 * s, top = 12 * s, pad = 16 * s;
        var bottom = (2 * line) + (8 * s);
        var heights = drag?.ToArray() ?? Heights(n);
        if (heights.Length != n) { drag = null; dragIndex = -1; heights = Heights(n); }
        var origin = ImGui.GetCursorScreenPos();
        var frame = ImGui.GetWindowDrawList();
        frame.AddRectFilled(origin, origin + new Vector2(width, height), InsetBg, ImGui.GetStyle().FrameRounding);
        frame.AddRect(origin, origin + new Vector2(width, height), InsetBorder, ImGui.GetStyle().FrameRounding);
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
        var draw = ImGui.GetWindowDrawList();
        var baseline = origin.Y + top + span;
        var run = QuartermasterPalette.Run;
        draw.AddLine(new Vector2(origin.X + pad, baseline), new Vector2(origin.X + width - pad, baseline), InsetBorder);
        for (var i = 1; i < n; i++)
            draw.AddQuadFilled(new Vector2(X(i - 1), baseline), new Vector2(X(i - 1), Y(heights[i - 1])),
                new Vector2(X(i), Y(heights[i])), new Vector2(X(i), baseline), ImGui.GetColorU32(run with { W = .13f }));
        for (var i = 0; i < n; i++)
        {
            var point = new Vector2(X(i), Y(heights[i]));
            draw.AddLine(new Vector2(point.X, baseline), point, ImGui.GetColorU32(run with { W = .3f }));
            if (i > 0) draw.AddLine(new Vector2(X(i - 1), Y(heights[i - 1])), point, ImGui.GetColorU32(run), 1.5f * s);
        }
        // Counts and prices only when the anchor has slots; they are skipped when the handles sit too close to read them.
        int[]? counts = null, prices = null;
        if (slots > 0)
        {
            counts = PriceTerracePlanner.Allocate(slots, n, heights);
            prices = PriceTerracePlanner.LevelPrices(floor, Resolution, n, spec.RoundingGil);
            var widest = ImGui.CalcTextSize(Short(prices[^1])).X;
            if ((width - (2 * pad)) / (n - 1) < widest + (4 * s)) counts = prices = null;
        }
        for (var i = 0; i < n; i++)
        {
            var point = new Vector2(X(i), Y(heights[i]));
            var radius = (i == dragIndex ? 5.5f : 4.5f) * s;
            draw.AddCircleFilled(point, radius, InsetBg);
            if (i == dragIndex) draw.AddCircleFilled(point, radius, ImGui.GetColorU32(run));
            else draw.AddCircle(point, radius, ImGui.GetColorU32(QuartermasterPalette.Info), 0, 1.5f * s);
            if (counts is null || prices is null || i >= counts.Length) continue;
            var count = $"×{counts[i]}";
            var countSize = ImGui.CalcTextSize(count);
            draw.AddText(new Vector2(point.X - (countSize.X / 2), baseline + (3 * s)), ImGui.GetColorU32(ImGuiCol.Text), count);
            var price = Short(prices[i]);
            var priceSize = ImGui.CalcTextSize(price);
            draw.AddText(new Vector2(point.X - (priceSize.X / 2), baseline + (3 * s) + line), ImGui.GetColorU32(ImGuiCol.TextDisabled), price);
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
        ImGui.Dummy(new Vector2(0, 1 * s));
        if (Segment("terrace-preset", Presets, -1, i => registry?.RegisterLastButton(Id($"preset.{Presets[i].ToLowerInvariant()}"),
                $"Set the Shape to {Presets[i]}", true, () => SetShape(PriceTerracePlanner.Preset(Presets[i], n)), Presets[i])) is { } chosen)
            SetShape(PriceTerracePlanner.Preset(Presets[chosen], n));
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

    /// <summary>
    /// The Rounding row, then the Multi-retainer layout row when <paramref name="layoutApplies"/> (a character lists the
    /// item on 2+ retainers): labels left, controls right-aligned across <paramref name="width"/>.
    /// </summary>
    public void DrawRoundingAndLayout(bool layoutApplies, float width, AgentBridgeUiReviewRegistry? registry)
    {
        var comboWidth = 92 * Scale;
        ImGui.AlignTextToFramePadding();
        RowLabel("Rounding", width, comboWidth);
        var current = Array.IndexOf(PriceTerraceSpec.RoundingSteps, spec.RoundingGil);
        ImGui.SetNextItemWidth(comboWidth);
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
        string[] layouts = ["Sequential", "Mirrored"];
        RowLabel("Multi-retainer layout", width, SegmentWidth(layouts));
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

    private static float Scale => ImGuiHelpers.GlobalScale;

    /// <summary>A style colour with its alpha scaled.</summary>
    internal static uint StyleColor(ImGuiCol col, float alpha = 1)
    {
        var color = ImGui.GetStyle().Colors[(int)col];
        color.W *= alpha;
        return ImGui.GetColorU32(color);
    }

    /// <summary>The recessed panels inside a card (field cells, curve, chart, sample cards): darker than the card.</summary>
    internal static uint InsetBg => StyleColor(ImGuiCol.WindowBg, .8f);
    internal static uint InsetBorder => StyleColor(ImGuiCol.Border, .7f);

    internal static float SmallButtonWidth(string label) => ImGui.CalcTextSize(label).X + (ImGui.GetStyle().FramePadding.X * 2);

    /// <summary>Width of a <see cref="Segment"/> group with these options.</summary>
    internal static float SegmentWidth(IReadOnlyList<string> options) =>
        options.Sum(SmallButtonWidth) + Math.Max(0, options.Count - 1);

    /// <summary>A dim row label, then the cursor placed so a control <paramref name="controlWidth"/> wide ends at the row's right edge.</summary>
    internal static void RowLabel(string label, float width, float controlWidth)
    {
        var x = ImGui.GetCursorPosX();
        ImGui.TextDisabled(label);
        ImGui.SameLine(0, 0);
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX() + (8 * Scale), x + width - controlWidth));
    }

    private static void DashedRect(ImDrawListPtr draw, Vector2 min, Vector2 max, uint color)
    {
        var dash = 3 * Scale;
        var gap = 2 * Scale;
        void Dashes(Vector2 from, Vector2 to)
        {
            var length = Vector2.Distance(from, to);
            var direction = (to - from) / Math.Max(1, length);
            for (var at = 0f; at < length; at += dash + gap)
                draw.AddLine(from + (direction * at), from + (direction * Math.Min(length, at + dash)), color);
        }
        Dashes(min, new Vector2(max.X, min.Y));
        Dashes(new Vector2(max.X, min.Y), max);
        Dashes(max, new Vector2(min.X, max.Y));
        Dashes(new Vector2(min.X, max.Y), min);
    }

    /// <summary>A <see cref="Card"/>'s inner padding.</summary>
    internal static Vector2 CardPadding => new(10 * Scale, 8 * Scale);

    /// <summary>
    /// A bordered card <paramref name="width"/> wide on a slightly raised background, sized to what
    /// <paramref name="body"/> draws (given its inner width) and at least <paramref name="minHeight"/> tall. The
    /// background goes on a lower draw channel once the body is measured, so the card never lags its content. Returns the
    /// height the body needed, padding included.
    /// </summary>
    internal static float Card(string id, float width, Action<float> body, float minHeight = 0)
    {
        var pad = CardPadding;
        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        draw.ChannelsSplit(2);
        draw.ChannelsSetCurrent(1);
        ImGui.BeginGroup();
        ImGui.PushID(id);
        ImGui.SetCursorScreenPos(origin + pad);
        ImGui.BeginGroup();
        body(width - (2 * pad.X));
        ImGui.EndGroup();
        ImGui.PopID();
        var needed = ImGui.GetItemRectMax().Y + pad.Y - origin.Y;
        var bottom = origin.Y + Math.Max(needed, minHeight);
        ImGui.SetCursorScreenPos(new Vector2(origin.X, bottom));
        ImGui.Dummy(new Vector2(width, 0));
        ImGui.EndGroup();
        draw.ChannelsSetCurrent(0);
        var max = new Vector2(origin.X + width, bottom);
        var rounding = ImGui.GetStyle().FrameRounding;
        draw.AddRectFilled(origin, max, StyleColor(ImGuiCol.FrameBg, .5f), rounding);
        draw.AddRect(origin, max, StyleColor(ImGuiCol.Border), rounding);
        draw.ChannelsMerge();
        return needed;
    }

    /// <summary>A card header: <paramref name="title"/> left, <paramref name="sub"/> dim and right-aligned.</summary>
    internal static void CardHeader(string title, string? sub, float width)
    {
        var x = ImGui.GetCursorPosX();
        var y = ImGui.GetCursorPosY();
        ImGui.TextUnformatted(title);
        if (string.IsNullOrEmpty(sub)) return;
        ImGui.SameLine(0, 0);
        // A card placed beside another starts mid-line, where SameLine would return to the neighbour's row, not the title's.
        ImGui.SetCursorPos(new Vector2(Math.Max(ImGui.GetCursorPosX() + (8 * Scale), x + width - ImGui.CalcTextSize(sub).X), y));
        ImGui.TextDisabled(sub);
    }

    /// <summary>
    /// A row of joined small buttons, the selected one lit; returns the clicked index when it differs from the selection.
    /// <paramref name="each"/> runs right after each button is drawn (to register it); otherwise the last item drawn is the
    /// whole group, so a caller can register that.
    /// </summary>
    internal static int? Segment(string id, IReadOnlyList<string> options, int selected, Action<int>? each = null)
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
            else
            {
                // Unselected options stay readable and clickable-looking: a dim button face reads as disabled.
                ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg]);
                ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.Text] with { W = .8f });
            }
            if (ImGui.SmallButton($"{options[i]}##{id}-{i}") && !on) clicked = i;
            ImGui.PopStyleColor(2);
            each?.Invoke(i);
            if (i < options.Count - 1) ImGui.SameLine();
        }
        ImGui.PopStyleVar();
        ImGui.EndGroup();
        return clicked;
    }

    private static float GlyphWidth => ((4 * 2.5f) + 3) * Scale;

    /// <summary>Width of a <see cref="TerracePill"/> with this label.</summary>
    internal static float TerracePillWidth(string label) =>
        (ImGui.GetStyle().FramePadding.X * 2) + GlyphWidth + (5 * Scale) + ImGui.CalcTextSize(label).X + (6 * Scale) + (ImGui.GetFontSize() * .5f);

    /// <summary>
    /// The plan bar's Terracing pill: ascending bars, the label, and a caret pointing down while the panel is open. Lit
    /// while the plan default is terraced; the last item drawn is the pill, so a caller can register it.
    /// </summary>
    internal static bool TerracePill(string id, string label, bool open, bool terraced)
    {
        var s = Scale;
        var style = ImGui.GetStyle();
        var size = new Vector2(TerracePillWidth(label), ImGui.GetFrameHeight());
        var origin = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        var run = QuartermasterPalette.Run;
        draw.AddRectFilled(origin, origin + size, terraced ? ImGui.GetColorU32(run with { W = hovered ? .24f : .16f })
            : StyleColor(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), style.FrameRounding);
        if (terraced || open)
            draw.AddRect(origin, origin + size, ImGui.GetColorU32(run with { W = open || hovered ? .9f : .45f }), style.FrameRounding);
        var x = origin.X + style.FramePadding.X;
        var foot = origin.Y + (size.Y / 2) + (5 * s);
        var bar = terraced ? ImGui.GetColorU32(run) : ImGui.GetColorU32(ImGuiCol.TextDisabled);
        float[] heights = [3, 5, 7, 10];
        for (var i = 0; i < heights.Length; i++)
        {
            var left = x + (i * 3.5f * s);
            draw.AddRectFilled(new Vector2(left, foot - (heights[i] * s)), new Vector2(left + (2.5f * s), foot), bar);
        }
        x += GlyphWidth + (5 * s);
        draw.AddText(new Vector2(x, origin.Y + style.FramePadding.Y), ImGui.GetColorU32(terraced ? ImGuiCol.Text : ImGuiCol.TextDisabled), label);
        var caret = ImGui.GetFontSize() * .5f;
        var center = new Vector2(origin.X + size.X - style.FramePadding.X - (caret / 2), origin.Y + (size.Y / 2));
        var color = ImGui.GetColorU32(ImGuiCol.TextDisabled);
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

    /// <summary>
    /// A staircase as one line of text that wraps at <paramref name="width"/>: <c>T1 2× 800k   T2 4× 840k</c> with
    /// <paramref name="tags"/>, else <c>2× 800k · 4× 840k</c>; counts dim, prices in <paramref name="priceColor"/>.
    /// </summary>
    internal static void DrawStepsText(IReadOnlyList<PriceTerrace> terraces, bool tags, float width, Vector4 priceColor)
    {
        var gap = tags ? 10 * Scale : 0;
        var used = 0f;
        for (var i = 0; i < terraces.Count; i++)
        {
            var lead = (!tags && i > 0 ? " · " : "") + (tags ? $"T{i + 1} " : "") + $"{terraces[i].Slots}× ";
            var price = Short(terraces[i].Price);
            var size = ImGui.CalcTextSize(lead).X + ImGui.CalcTextSize(price).X;
            if (i > 0)
            {
                if (used + gap + size <= width) { ImGui.SameLine(0, gap); used += gap; }
                else used = 0;
            }
            ImGui.TextDisabled(lead);
            ImGui.SameLine(0, 0);
            ImGui.TextColored(priceColor, price);
            used += size;
        }
    }

    /// <summary>How many lines <see cref="DrawStepsText"/> takes at <paramref name="width"/>.</summary>
    internal static int StepsTextLines(IReadOnlyList<PriceTerrace> terraces, bool tags, float width)
    {
        var gap = tags ? 10 * Scale : 0;
        var used = 0f;
        var lines = terraces.Count > 0 ? 1 : 0;
        for (var i = 0; i < terraces.Count; i++)
        {
            var lead = (!tags && i > 0 ? " · " : "") + (tags ? $"T{i + 1} " : "") + $"{terraces[i].Slots}× ";
            var size = ImGui.CalcTextSize(lead).X + ImGui.CalcTextSize(Short(terraces[i].Price)).X;
            if (i > 0)
            {
                if (used + gap + size <= width) used += gap;
                else { used = 0; lines++; }
            }
            used += size;
        }
        return lines;
    }

    /// <summary>A <see cref="DrawStairChart"/>'s default height.</summary>
    internal static float StairChartHeight => (44 * Scale) + ImGui.GetTextLineHeight();

    /// <summary>
    /// A staircase bar chart, in its own inset panel when <paramref name="framed"/>: one bar per terrace, its width the
    /// slot share, its height rising with the price between <paramref name="low"/> and <paramref name="high"/>, and its
    /// short price above it when it fits. <paramref name="height"/> 0 is the default height.
    /// </summary>
    internal static void DrawStairChart(IReadOnlyList<PriceTerrace> terraces, int low, int high, float width,
        float height = 0, bool framed = true)
    {
        var s = Scale;
        var line = ImGui.GetTextLineHeight();
        if (height <= 0) height = StairChartHeight;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        var draw = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        if (framed)
        {
            draw.AddRectFilled(origin, origin + new Vector2(width, height), InsetBg, rounding);
            draw.AddRect(origin, origin + new Vector2(width, height), InsetBorder, rounding);
        }
        var total = terraces.Sum(t => t.Slots);
        if (total <= 0) return;
        var pad = framed ? 6 * s : 0;
        var foot = origin.Y + height - (4 * s);
        var room = height - (4 * s) - line - (4 * s);
        var x = origin.X + pad;
        var inner = width - (2 * pad);
        var run = QuartermasterPalette.Run;
        for (var i = 0; i < terraces.Count; i++)
        {
            var w = inner * terraces[i].Slots / total;
            var rise = high > low ? (float)(terraces[i].Price - low) / (high - low) : 0f;
            var h = Math.Max(4 * s, room * (terraces.Count == 1 && high <= low ? .45f : .22f + (.78f * rise)));
            var top = foot - h;
            draw.AddRectFilled(new Vector2(x + s, top), new Vector2(x + Math.Max(2 * s, w - s), foot),
                ImGui.GetColorU32(i == 0 ? run : run with { W = .5f }), 1.5f * s);
            var label = Short(terraces[i].Price);
            var size = ImGui.CalcTextSize(label);
            if (size.X <= w + (4 * s))
                draw.AddText(new Vector2(x + ((w - size.X) / 2), top - line - (1 * s)), ImGui.GetColorU32(QuartermasterPalette.Info), label);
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
