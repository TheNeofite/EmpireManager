using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace EmpireManager.UI;

/// <summary>
/// The design tokens of the plugin's user interface: a flat, neutral palette with a single
/// accent colour, plus spacing and rounding scales.
/// </summary>
/// <remarks>
/// The accent colour and the light/dark mode are the only user-configurable parts of the theme;
/// everything else is fixed so that the interface always reads as one coherent surface.
/// </remarks>
internal static class Theme
{
    private static Vector4 Hex(uint rgb, float a = 1f) => new(
        ((rgb >> 16) & 0xFF) / 255f,
        ((rgb >> 8) & 0xFF) / 255f,
        (rgb & 0xFF) / 255f,
        a);

    /// <summary>The accent colour used when the user has not picked one.</summary>
    public static readonly Vector4 DefaultAccent = Hex(0x4C9AFF);

    /// <summary>Status colours for the queue and the log.</summary>
    public static readonly Vector4 Success = Hex(0x3DD68C);
    public static readonly Vector4 Warning = Hex(0xF5B83D);
    public static readonly Vector4 Danger = Hex(0xFF7358);

    /// <summary>
    /// Whether two colours are the same. The comparison allows a small difference, because
    /// the accent colour is saved as a JSON number and comes back with a rounding error.
    /// </summary>
    public static bool SameColour(Vector4 a, Vector4 b)
        => Math.Abs(a.X - b.X) < 0.002f
        && Math.Abs(a.Y - b.Y) < 0.002f
        && Math.Abs(a.Z - b.Z) < 0.002f;

    /// <summary>The accent colours offered in the sidebar.</summary>
    public static readonly Vector4[] AccentPresets =
    {
        DefaultAccent,
        Hex(0xFF7358),
        Hex(0x3DD68C),
        Hex(0xA78BFA),
        Hex(0xF5B83D),
        Hex(0xFF6FB5),
    };

    /// <summary>One coherent set of colours: the dark one and the light one.</summary>
    private sealed record Palette(
        Vector4 Bg, Vector4 Sidebar, Vector4 Surface, Vector4 SurfaceHover, Vector4 SurfaceActive,
        Vector4 Border, Vector4 BorderStrong,
        Vector4 Input, Vector4 InputHover, Vector4 InputActive,
        Vector4 ButtonBg, Vector4 ButtonHover, Vector4 ButtonActive,
        Vector4 Text, Vector4 TextMuted, Vector4 TextFaint, Vector4 TextStrong);

    // Surfaces run darkest to lightest. Inputs are inset (darker than their surroundings),
    // buttons are a raised grey.
    private static readonly Palette DarkPalette = new(
        Bg: Hex(0x151515), Sidebar: Hex(0x0F0F0F), Surface: Hex(0x1C1C1C),
        SurfaceHover: Hex(0x242424), SurfaceActive: Hex(0x2C2C2C),
        Border: Hex(0x2B2B2B), BorderStrong: Hex(0x404040),
        Input: Hex(0x0F0F0F), InputHover: Hex(0x171717), InputActive: Hex(0x1F1F1F),
        ButtonBg: Hex(0x2E2E2E), ButtonHover: Hex(0x383838), ButtonActive: Hex(0x424242),
        Text: Hex(0xEDEDED), TextMuted: Hex(0xA3A3A3), TextFaint: Hex(0x6B6B6B), TextStrong: Hex(0xFFFFFF));

    // The same structure inverted: surfaces lightest, inputs a touch darker than the page.
    private static readonly Palette LightPalette = new(
        Bg: Hex(0xFAFAFA), Sidebar: Hex(0xF0F0F0), Surface: Hex(0xFFFFFF),
        SurfaceHover: Hex(0xF0F0F0), SurfaceActive: Hex(0xE6E6E6),
        Border: Hex(0xE2E2E2), BorderStrong: Hex(0xCCCCCC),
        Input: Hex(0xF2F2F2), InputHover: Hex(0xEBEBEB), InputActive: Hex(0xE3E3E3),
        ButtonBg: Hex(0xE4E4E4), ButtonHover: Hex(0xD9D9D9), ButtonActive: Hex(0xCECECE),
        Text: Hex(0x1A1A1A), TextMuted: Hex(0x5E5E5E), TextFaint: Hex(0x949494), TextStrong: Hex(0x000000));

    /// <summary>Whether the light palette is in use.</summary>
    public static bool IsLight => Plugin.Config?.LightMode ?? false;

    private static Palette Pal => IsLight ? LightPalette : DarkPalette;

    // --- Surfaces (darkest to lightest) -------------------------------------------------------------

    /// <summary>The window background.</summary>
    public static Vector4 Bg => Pal.Bg;

    /// <summary>The sidebar panel, darker than the window.</summary>
    public static Vector4 Sidebar => Pal.Sidebar;

    /// <summary>Cards and panels.</summary>
    public static Vector4 Surface => Pal.Surface;

    /// <summary>A surface under the mouse.</summary>
    public static Vector4 SurfaceHover => Pal.SurfaceHover;

    /// <summary>A surface that is being pressed.</summary>
    public static Vector4 SurfaceActive => Pal.SurfaceActive;

    /// <summary>Hairlines and card outlines.</summary>
    public static Vector4 Border => Pal.Border;

    /// <summary>Outlines that need to be visible against the background.</summary>
    public static Vector4 BorderStrong => Pal.BorderStrong;

    // --- Inputs and buttons ------------------------------------------------------------------------

    /// <summary>Input fields, inset (darker) than the surface around them.</summary>
    public static Vector4 Input => Pal.Input;

    /// <summary>An input field under the mouse.</summary>
    public static Vector4 InputHover => Pal.InputHover;

    /// <summary>An input field that is being edited.</summary>
    public static Vector4 InputActive => Pal.InputActive;

    /// <summary>A raised button.</summary>
    public static Vector4 ButtonBg => Pal.ButtonBg;

    /// <summary>A button under the mouse.</summary>
    public static Vector4 ButtonHover => Pal.ButtonHover;

    /// <summary>A button that is being pressed.</summary>
    public static Vector4 ButtonActive => Pal.ButtonActive;

    // --- Text --------------------------------------------------------------------------------------

    /// <summary>Body text.</summary>
    public static Vector4 Text => Pal.Text;

    /// <summary>Secondary text.</summary>
    public static Vector4 TextMuted => Pal.TextMuted;

    /// <summary>Disabled text and hints.</summary>
    public static Vector4 TextFaint => Pal.TextFaint;

    /// <summary>Text that is pushed as far from the background as possible.</summary>
    public static Vector4 TextStrong => Pal.TextStrong;

    // --- Accent ------------------------------------------------------------------------------------

    /// <summary>The accent colour itself.</summary>
    public static Vector4 Accent => Set.Accent;

    /// <summary>The accent colour, lightened - used when the mouse is over it.</summary>
    public static Vector4 AccentHover => Set.Hover;

    /// <summary>The accent colour at low opacity - used for selections and highlights.</summary>
    public static Vector4 AccentSoft => Set.Soft;

    /// <summary>The first end of the accent gradient.</summary>
    public static Vector4 AccentFrom => Set.From;

    /// <summary>The second end of the accent gradient.</summary>
    public static Vector4 AccentTo => Set.To;

    private readonly record struct AccentColours(
        Vector4 Accent, Vector4 Hover, Vector4 Soft, Vector4 From, Vector4 To);

    private static Vector4 _source = new(-1f);
    private static AccentColours _set;
    private static bool _built;
    private static bool _builtForLightMode;

    private static AccentColours Set
    {
        get
        {
            var source = Plugin.Config?.AccentColor ?? DefaultAccent;
            if (!builtFor(source))
            {
                _source = source;
                _set = Build(source);
                _builtForLightMode = IsLight;
                _built = true;
            }
            return _set;
        }
    }

    private static bool builtFor(Vector4 source)
        => _built && _builtForLightMode == IsLight
            && Math.Abs(source.X - _source.X) < 0.0001f
            && Math.Abs(source.Y - _source.Y) < 0.0001f
            && Math.Abs(source.Z - _source.Z) < 0.0001f;

    private static AccentColours Build(Vector4 source)
    {
        var accent = new Vector4(source.X, source.Y, source.Z, 1f);
        ToHsv(accent, out var h, out var s, out var v);

        // The gradient runs through two neighbouring hues, so it stays recognisably "the accent"
        // without being a flat block of colour.
        var from = FromHsv(h + 17f, s, v);
        var to = FromHsv(h - 20f, s, v);

        return new AccentColours(
            accent,
            Vector4.Lerp(accent, Vector4.One, 0.17f) with { W = 1f },
            accent with { W = IsLight ? 0.22f : 0.18f },
            from,
            to);
    }

    private static void ToHsv(Vector4 c, out float h, out float s, out float v)
    {
        var max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        var min = MathF.Min(c.X, MathF.Min(c.Y, c.Z));
        var d = max - min;
        v = max;
        s = max <= 0f ? 0f : d / max;

        if (d <= 0f)
        {
            h = 0f;
        }
        else if (max == c.X)
        {
            h = 60f * (((c.Y - c.Z) / d) % 6f);
        }
        else if (max == c.Y)
        {
            h = 60f * (((c.Z - c.X) / d) + 2f);
        }
        else
        {
            h = 60f * (((c.X - c.Y) / d) + 4f);
        }

        if (h < 0f) h += 360f;
    }

    private static Vector4 FromHsv(float h, float s, float v)
    {
        h = ((h % 360f) + 360f) % 360f;
        var c = v * s;
        var x = c * (1f - MathF.Abs((h / 60f) % 2f - 1f));
        var m = v - c;

        var (r, g, b) = (int)(h / 60f) switch
        {
            0 => (c, x, 0f),
            1 => (x, c, 0f),
            2 => (0f, c, x),
            3 => (0f, x, c),
            4 => (x, 0f, c),
            _ => (c, 0f, x),
        };

        return new Vector4(r + m, g + m, b + m, 1f);
    }

    // --- Scales ------------------------------------------------------------------------------------

    /// <summary>Scales a value by the global interface scale.</summary>
    public static float Px(float v) => v * ImGuiHelpers.GlobalScale;

    /// <summary>Scales a vector by the global interface scale.</summary>
    public static Vector2 Px(float x, float y) => new(x * ImGuiHelpers.GlobalScale, y * ImGuiHelpers.GlobalScale);

    /// <summary>The gaps and paddings used throughout the interface.</summary>
    public static class Space
    {
        public static float Xs => 4f;
        public static float Sm => 8f;
        public static float Md => 12f;
        public static float Lg => 16f;
        public static float Xl => 24f;
    }

    /// <summary>The corner radii used throughout the interface.</summary>
    public static class Radius
    {
        public const float Sm = 4f;
        public const float Md = 8f;
        public const float Lg = 12f;
        public const float Pill = 999f;
    }

    /// <summary>The height of a sidebar row.</summary>
    public static float NavRowHeight => Px(34f);

    /// <summary>The height of the icon tile in a page header.</summary>
    public static float TileHeight => Px(44f);

    /// <summary>Converts a colour for the draw list.</summary>
    public static uint U32(Vector4 c) => ImGui.GetColorU32(c);

    // --- Drawing helpers --------------------------------------------------------------------------

    /// <summary>
    /// Draws a thin gradient line across the available width - the accent fading out to the
    /// right. Used as a separator under headers.
    /// </summary>
    public static void GradientDivider()
    {
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        var h = Px(1.5f);
        var draw = ImGui.GetWindowDrawList();
        var from = U32(AccentFrom);
        var to = U32(AccentTo with { W = 0f });
        draw.AddRectFilledMultiColor(p, p + new Vector2(w, h), from, to, to, from);
        ImGui.Dummy(new Vector2(w, h + Px(Space.Xs)));
    }

    /// <summary>
    /// The accent gradient along the bottom edge of the current window's title bar.
    /// </summary>
    public static void TitleBarAccent()
    {
        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var y = winPos.Y + ImGui.GetFontSize() + ImGui.GetStyle().FramePadding.Y * 2f;

        var draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(winPos, winPos + winSize, false);
        draw.AddRectFilledMultiColor(
            new Vector2(winPos.X, y),
            new Vector2(winPos.X + winSize.X, y + Px(2f)),
            U32(AccentFrom), U32(AccentTo), U32(AccentTo), U32(AccentFrom));
        draw.PopClipRect();
    }

    /// <summary>
    /// Pushes the theme's colours and style variables. Dispose the returned scope to restore
    /// whatever was in place before.
    /// </summary>
    public static Scope Apply()
    {
        var s = new Scope();

        s.Color(ImGuiCol.WindowBg, Bg);
        s.Color(ImGuiCol.ChildBg, Vector4.Zero);
        s.Color(ImGuiCol.PopupBg, Surface);
        s.Color(ImGuiCol.Border, BorderStrong);
        s.Color(ImGuiCol.BorderShadow, Vector4.Zero);
        s.Color(ImGuiCol.Text, Text);
        s.Color(ImGuiCol.TextDisabled, TextFaint);
        s.Color(ImGuiCol.TextSelectedBg, AccentSoft);
        s.Color(ImGuiCol.TitleBg, Sidebar);
        s.Color(ImGuiCol.TitleBgActive, Sidebar);
        s.Color(ImGuiCol.TitleBgCollapsed, Sidebar);
        s.Color(ImGuiCol.MenuBarBg, Sidebar);

        s.Color(ImGuiCol.FrameBg, Input);
        s.Color(ImGuiCol.FrameBgHovered, InputHover);
        s.Color(ImGuiCol.FrameBgActive, InputActive);
        s.Color(ImGuiCol.CheckMark, Accent);
        s.Color(ImGuiCol.SliderGrab, Accent);
        s.Color(ImGuiCol.SliderGrabActive, AccentHover);

        s.Color(ImGuiCol.Button, ButtonBg);
        s.Color(ImGuiCol.ButtonHovered, ButtonHover);
        s.Color(ImGuiCol.ButtonActive, ButtonActive);
        s.Color(ImGuiCol.Header, AccentSoft);
        s.Color(ImGuiCol.HeaderHovered, SurfaceHover);
        s.Color(ImGuiCol.HeaderActive, SurfaceActive);
        s.Color(ImGuiCol.Separator, Border);
        s.Color(ImGuiCol.SeparatorHovered, BorderStrong);
        s.Color(ImGuiCol.SeparatorActive, Accent);
        s.Color(ImGuiCol.ResizeGrip, Border);
        s.Color(ImGuiCol.ResizeGripHovered, BorderStrong);
        s.Color(ImGuiCol.ResizeGripActive, Accent);

        s.Color(ImGuiCol.ScrollbarBg, Vector4.Zero);
        s.Color(ImGuiCol.ScrollbarGrab, BorderStrong);
        s.Color(ImGuiCol.ScrollbarGrabHovered, TextFaint);
        s.Color(ImGuiCol.ScrollbarGrabActive, TextMuted);
        s.Color(ImGuiCol.NavHighlight, Accent);

        s.VarFloat(ImGuiStyleVar.FrameRounding, Px(Radius.Sm));
        s.VarFloat(ImGuiStyleVar.GrabRounding, Px(Radius.Sm));
        s.VarFloat(ImGuiStyleVar.ChildRounding, Px(Radius.Md));
        s.VarFloat(ImGuiStyleVar.PopupRounding, Px(Radius.Md));
        s.VarFloat(ImGuiStyleVar.ScrollbarRounding, Px(Radius.Pill));
        s.VarFloat(ImGuiStyleVar.TabRounding, Px(Radius.Sm));
        s.VarFloat(ImGuiStyleVar.ScrollbarSize, Px(10f));
        s.VarFloat(ImGuiStyleVar.FrameBorderSize, 1f);
        s.VarVec2(ImGuiStyleVar.ItemSpacing, Px(Space.Sm, Space.Sm));
        s.VarVec2(ImGuiStyleVar.WindowPadding, Px(Space.Lg, Space.Lg));

        return s;
    }

    /// <summary>
    /// Pushes the padding of a child window for the lifetime of the returned scope.
    /// </summary>
    /// <param name="value">The padding in design pixels - it is scaled automatically.</param>
    /// <remarks>
    /// <see cref="ImGuiStyleVar.WindowPadding"/> is a <em>vector</em> in ImGui. Pushing it with
    /// the float overload makes ImGui reject the push, and the matching pop then takes the
    /// style stack below its bottom - which ends the whole Dalamud interface.
    /// </remarks>
    public static Scope PushPadding(float value)
    {
        var s = new Scope();
        s.VarVec2(ImGuiStyleVar.WindowPadding, new Vector2(Px(value)));
        return s;
    }

    /// <summary>A stack of pushed ImGui colours and style variables.</summary>
    internal sealed class Scope : IDisposable
    {
        private int _colors;
        private int _vars;

        public void Color(ImGuiCol col, Vector4 value)
        {
            ImGui.PushStyleColor(col, value);
            _colors++;
        }

        /// <summary>Pushes a style variable that holds a single float.</summary>
        public void VarFloat(ImGuiStyleVar styleVar, float value)
        {
            ImGui.PushStyleVar(styleVar, value);
            _vars++;
        }

        /// <summary>Pushes a style variable that holds two floats.</summary>
        public void VarVec2(ImGuiStyleVar styleVar, Vector2 value)
        {
            ImGui.PushStyleVar(styleVar, value);
            _vars++;
        }

        public void Dispose()
        {
            if (_colors > 0) ImGui.PopStyleColor(_colors);
            if (_vars > 0) ImGui.PopStyleVar(_vars);
        }
    }
}
