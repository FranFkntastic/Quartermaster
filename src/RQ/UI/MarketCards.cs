using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;

namespace RQ.UI;

/// <summary>The Market tab's card chrome: bordered cards, their headers, and the plan bar's dock pill.</summary>
internal static class MarketCards
{
    private static float Scale => ImGuiHelpers.GlobalScale;

    /// <summary>A style colour with its alpha scaled.</summary>
    private static uint StyleColor(ImGuiCol col, float alpha = 1)
    {
        var color = ImGui.GetStyle().Colors[(int)col];
        color.W *= alpha;
        return ImGui.GetColorU32(color);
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

    private static string Glyph => FontAwesomeIcon.Tag.ToIconString();

    private static float GlyphWidth()
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var width = ImGui.CalcTextSize(Glyph).X;
        ImGui.PopFont();
        return width;
    }

    /// <summary>Width of a <see cref="DockPill"/> with this label.</summary>
    internal static float DockPillWidth(string label) =>
        (ImGui.GetStyle().FramePadding.X * 2) + GlyphWidth() + (5 * Scale) + ImGui.CalcTextSize(label).X + (6 * Scale) + (ImGui.GetFontSize() * .5f);

    /// <summary>
    /// The plan bar's dock pill: a glyph, the label, and a caret pointing down while the dock is open, when it is also lit.
    /// The last item drawn is the pill, so a caller can register it.
    /// </summary>
    internal static bool DockPill(string id, string label, bool open)
    {
        var style = ImGui.GetStyle();
        var size = new Vector2(DockPillWidth(label), ImGui.GetFrameHeight());
        var origin = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var draw = ImGui.GetWindowDrawList();
        var run = QuartermasterPalette.Run;
        draw.AddRectFilled(origin, origin + size, open ? ImGui.GetColorU32(run with { W = hovered ? .24f : .16f })
            : StyleColor(hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg), style.FrameRounding);
        if (open)
            draw.AddRect(origin, origin + size, ImGui.GetColorU32(run with { W = .9f }), style.FrameRounding);
        var x = origin.X + style.FramePadding.X;
        ImGui.PushFont(UiBuilder.IconFont);
        draw.AddText(new Vector2(x, origin.Y + ((size.Y - ImGui.GetTextLineHeight()) / 2)),
            open ? ImGui.GetColorU32(run) : ImGui.GetColorU32(ImGuiCol.TextDisabled), Glyph);
        ImGui.PopFont();
        x += GlyphWidth() + (5 * Scale);
        draw.AddText(new Vector2(x, origin.Y + style.FramePadding.Y), ImGui.GetColorU32(open || hovered ? ImGuiCol.Text : ImGuiCol.TextDisabled), label);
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
}
