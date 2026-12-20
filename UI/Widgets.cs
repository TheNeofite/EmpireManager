using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace EmpireManager.UI;

/// <summary>
/// The building blocks of the plugin's user interface: cards, navigation rows, section headers
/// and the small helpers that keep settings aligned.
/// </summary>
internal static class Widgets
{
    /// <summary>The measured height of every card, so a card can size itself to its content.</summary>
    private static readonly Dictionary<uint, float> CardHeights = new();

    /// <summary>The average of the measured card heights.</summary>
    private static float Average(IEnumerable<float> values)
    {
        var sum = 0f;
        var count = 0;
        foreach (var v in values)
        {
            sum += v;
            count++;
        }
        return count == 0 ? Theme.Px(96f) : sum / count;
    }

    /// <summary>
    /// A filled, rounded and bordered card that spans the available width and sizes itself to
    /// its content. Dispose the returned scope to close it.
    /// </summary>
    public static CardScope Card(string id, float? padding = null, Vector4? background = null, Vector4? border = null)
        => new(id, Theme.Px(padding ?? Theme.Space.Md), background ?? Theme.Surface, border ?? Theme.Border);

    /// <summary>The font the icon glyphs are drawn with.</summary>
    private static ImFontPtr IconFont => Plugin.PluginInterface.UiBuilder.FontIcon;

    /// <summary>
    /// A row in the sidebar navigation: an icon and a label, highlighted when it is the
    /// currently selected page. Returns true on the frame it is clicked.
    /// </summary>
    public static bool NavItem(string id, FontAwesomeIcon icon, string label, bool selected, float width)
    {
        var height = Theme.NavRowHeight;
        var size = new Vector2(width, height);
        var pos = ImGui.GetCursorScreenPos();

        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        if (hovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        var draw = ImGui.GetWindowDrawList();
        var rounding = Theme.Px(Theme.Radius.Md);
        if (hovered && !selected)
            draw.AddRectFilled(pos, pos + size, Theme.U32(Theme.SurfaceHover), rounding);
        if (selected)
            draw.AddRectFilled(pos, pos + size, Theme.U32(Theme.AccentSoft), rounding);

        var labelColor = selected ? Theme.Accent : hovered ? Theme.Text : Theme.TextMuted;

        // The icon sits in a fixed width slot, so all the labels line up
        var slot = Theme.Px(22f);
        var glyph = icon.ToIconString();
        using (ImRaii.PushFont(IconFont))
        {
            var g = ImGui.CalcTextSize(glyph);
            draw.AddText(
                IconFont,
                ImGui.GetFontSize(),
                pos + new Vector2(Theme.Px(Theme.Space.Md) + (slot - g.X) / 2f, (height - g.Y) / 2f),
                Theme.U32(labelColor), glyph);
        }

        draw.AddText(
            pos + new Vector2(Theme.Px(Theme.Space.Md) + slot + Theme.Px(Theme.Space.Sm), (height - ImGui.GetTextLineHeight()) / 2f),
            Theme.U32(labelColor), label);

        return clicked;
    }

    /// <summary>A section title inside a card: an accent icon, the title and a hairline beneath.</summary>
    public static void SectionHeader(FontAwesomeIcon icon, string title)
    {
        using (ImRaii.PushFont(IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Accent))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(icon.ToIconString());
        }
        ImGui.SameLine(0, Theme.Px(Theme.Space.Sm));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(title);
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary>
    /// The banner at the top of a page: the page's icon on an accent tile, its name, what the
    /// page is for in muted text beside it, and an accent rule underneath.
    /// </summary>
    public static void PageHeader(FontAwesomeIcon icon, string title, string? intro = null)
    {
        var tile = Theme.TileHeight;
        var rounding = Theme.Px(Theme.Radius.Md);
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(tile);

        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, Theme.U32(Theme.Sidebar), rounding);
        draw.AddRectFilled(min, max, Theme.U32(Theme.AccentSoft), rounding);
        draw.AddRect(min, max, Theme.U32(Theme.BorderStrong), rounding, ImDrawFlags.None, Theme.Px(1f));

        var glyph = icon.ToIconString();
        using (ImRaii.PushFont(IconFont))
        {
            // AddText scales the glyph, so its measured size has to be scaled by the same
            // factor. Measuring at 100 % but drawing at 140 % puts the icon off centre.
            var fontSize = ImGui.GetFontSize() * 1.4f;
            var g = ImGui.CalcTextSize(glyph) * 1.4f;
            draw.AddText(
                IconFont,
                fontSize,
                (min + max) / 2f - g / 2f,
                Theme.U32(Theme.Accent), glyph);
        }

        ImGui.Dummy(new Vector2(tile));
        ImGui.SameLine(0, Theme.Px(Theme.Space.Md));

        ImGui.BeginGroup();
        {
            ImGui.TextUnformatted(title);
            if (!string.IsNullOrEmpty(intro))
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
                    ImGui.TextWrapped(intro);
            }
        }
        ImGui.EndGroup();

        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
        Theme.GradientDivider();
        ImGui.Dummy(new Vector2(0, Theme.Px(Theme.Space.Xs)));
    }

    /// <summary>
    /// A setting row: the label on the left, the control on the right. The label explains the
    /// setting, the control changes it.
    /// </summary>
    public static void Row(string label, string? tooltip, Action control, float controlWidth = 160f)
    {
        if (!TableActive) return;

        ImGui.TableNextRow();
        ImGui.TableNextColumn();

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (tooltip != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);

        ImGui.TableNextColumn();

        // The control is aligned to the right edge of the cell, so that it lines up with the
        // controls of the other rows. It is never wider than the cell itself.
        var width = MathF.Min(Theme.Px(controlWidth), ImGui.GetColumnWidth());
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, ImGui.GetColumnWidth() - width));
        ImGui.SetNextItemWidth(width);
        control();
    }

    /// <summary>A row that only shows a label and a read-only value.</summary>
    public static void ValueRow(string label, string value)
    {
        if (!TableActive) return;

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.TableNextColumn();
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.TextMuted))
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(value);
        }
    }

    /// <summary>
    /// A two column table for the rows of a card: a stretched label column and a fixed width
    /// column for the controls. Dispose the returned scope to close it.
    /// </summary>
    /// <remarks>
    /// <c>BeginTable</c> returns <c>false</c> when the table lies outside of the visible area.
    /// In that case there is **no** table in ImGui - calling <c>TableSetupColumn</c> or
    /// <c>TableNextRow</c> would dereference a null pointer and kill the game. The rows are
    /// therefore only drawn when the table is really open.
    /// </remarks>
    public static SettingsTableScope BeginSettingsTable(string id, float controlWidth = 160f)
        => new(id, controlWidth);

    /// <summary>The table that is currently open, if any.</summary>
    private static SettingsTableScope? _currentTable;

    /// <summary>Whether the settings table that is currently open can take rows.</summary>
    private static bool TableActive => _currentTable?.Active ?? false;

    /// <summary>A settings table that closes itself when it is disposed.</summary>
    internal sealed class SettingsTableScope : IDisposable
    {
        private readonly bool _active;

        public SettingsTableScope(string id, float controlWidth)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, Theme.Px(Theme.Space.Sm, Theme.Space.Xs));

            _active = ImGui.BeginTable(id, 2,
                ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.SizingStretchProp,
                new Vector2(0, 0), 1f);

            if (_active)
            {
                ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch, 1f);
                ImGui.TableSetupColumn("##control", ImGuiTableColumnFlags.WidthFixed, Theme.Px(controlWidth));
            }

            _currentTable = this;
        }

        /// <summary>Whether the table really exists (it can be completely invisible).</summary>
        public bool Active => _active;

        public void Dispose()
        {
            if (ReferenceEquals(_currentTable, this)) _currentTable = null;

            // "Only call EndTable() if BeginTable() returns true!"
            if (_active) ImGui.EndTable();

            ImGui.PopStyleVar();
        }
    }

    /// <summary>A card that fills itself to the height of its content.</summary>
    internal sealed class CardScope : IDisposable
    {
        private readonly uint _key;
        private readonly float _pad;
        private readonly bool _drawn;
        private readonly Vector4 _bg;
        private readonly Vector4 _border;
        private readonly Vector2 _min;
        private readonly float _width;
        private float _height;

        public CardScope(string id, float pad, Vector4 bg, Vector4 border)
        {
            _pad = pad;
            _bg = bg;
            _border = border;

            var label = $"###card{id}";
            _key = ImGui.GetID(label);

            // A child window cannot size itself to its content, so it opens at the height it
            // needed last time. The card is drawn behind it at the height just measured.
            if (!CardHeights.TryGetValue(_key, out _height))
                _height = CardHeights.Count > 0 ? Average(CardHeights.Values) : Theme.Px(96f);

            _min = ImGui.GetCursorScreenPos();
            _width = ImGui.GetContentRegionAvail().X;

            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, Theme.Px(Theme.Radius.Md));
            ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(pad));

            _drawn = ImGui.BeginChild(label, new Vector2(0, _height), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                ImGuiWindowFlags.AlwaysUseWindowPadding);

            // Controls inside the card keep a visible edge against the card fill.
            ImGui.PushStyleColor(ImGuiCol.Border, Theme.BorderStrong);
        }

        public void Dispose()
        {
            var height = _height;
            if (_drawn)
            {
                // The cursor inside the child starts at the top padding, so the padding is
                // added once more to get the full height of the card. The item spacing is
                // subtracted, because it is only a gap to the next element.
                height = ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y + _pad;
                if (height < Theme.Px(24f)) height = Theme.Px(24f);
                CardHeights[_key] = height;
            }

            ImGui.PopStyleColor();
            ImGui.EndChild();
            ImGui.PopStyleVar(3);
            ImGui.PopStyleColor(2);

            var max = _min + new Vector2(_width, height);
            var rounding = Theme.Px(Theme.Radius.Md);
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(_min, max, Theme.U32(_bg), rounding);
            draw.AddRect(_min, max, Theme.U32(_border), rounding, ImDrawFlags.None, Theme.Px(1f));

            // What follows is shifted by the difference between the measured and the assumed
            // height, so nothing jumps when a card grows.
            var delta = height - _height;
            if (Math.Abs(delta) > 0.5f)
            {
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + delta - ImGui.GetStyle().ItemSpacing.Y);
                ImGui.Dummy(Vector2.Zero);
            }
        }
    }
}
