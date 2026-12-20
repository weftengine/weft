using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Editor.Themes;

/// <summary>
/// A theme of the editor: its name and the colours of its surfaces, text and borders. <see cref="Build"/> adds an accent to make a <see cref="ThemePalette"/>. There are three: <see cref="Dark"/> (the editor's first look),
/// <see cref="Slate"/> (a cooler, bluer dark) and <see cref="Light"/>. A name that is not one of them is <see cref="Dark"/> (<see cref="Find"/>), so that a preferences file from a newer editor, or a typo, never leaves the
/// editor without a theme.
/// </summary>
public sealed class ThemePreset
{
    private readonly Dictionary<ThemeSlot, ThemeColor> _surfaces;

    private ThemePreset(string name, bool isLight, Dictionary<ThemeSlot, ThemeColor> surfaces)
    {
        Name = name;
        IsLight = isLight;
        _surfaces = surfaces;
    }

    /// <summary>The accent a new editor starts with: the blue the editor has always had. Each theme keeps it visible (see <see cref="Build"/>).</summary>
    public static ThemeColor DefaultAccent { get; } = ThemeColor.Hex(0x4C8BF5);

    /// <summary>The first theme, and the one that is used when a name is not known: neutral charcoal.</summary>
    public static ThemePreset Dark { get; } = new("Dark", false, DarkSurfaces());

    /// <summary>A cooler dark theme: blue-grey surfaces.</summary>
    public static ThemePreset Slate { get; } = new("Slate", false, SlateSurfaces());

    /// <summary>A light theme: dark text on pale grey and white surfaces.</summary>
    public static ThemePreset Light { get; } = new("Light", true, LightSurfaces());

    /// <summary>The themes, in the order the Preferences window lists them.</summary>
    public static IReadOnlyList<ThemePreset> All { get; } = [Dark, Slate, Light];

    /// <summary>The name shown for the theme and written to <c>preferences.xml</c>.</summary>
    public string Name { get; }

    /// <summary>True for a theme with dark text on light surfaces.</summary>
    public bool IsLight { get; }

    /// <summary>The theme called <paramref name="name"/> (case does not matter); <see cref="Dark"/> when there is none, or the name is null or empty.</summary>
    public static ThemePreset Find(string? name) =>
        All.FirstOrDefault(p => string.Equals(p.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Dark;

    /// <summary>The surface slots that this preset gives no colour (none, for the presets that ship; a test checks it).</summary>
    internal IEnumerable<ThemeSlot> MissingSurfaces() =>
        Enum.GetValues<ThemeSlot>().Where(s => s < ThemeSlot.Accent && !_surfaces.ContainsKey(s));

    /// <summary>The colour the preset gives to a surface slot.</summary>
    internal ThemeColor Surface(ThemeSlot slot) => _surfaces[slot];

    /// <summary>
    /// The palette of this theme with <paramref name="accent"/>. The accent is made opaque and, where it would be hard to see against the theme's surfaces (a dark blue on Dark, a pale yellow on Light), moved lighter or darker
    /// until it has a contrast of 3 to 1 with each of them. Everything that follows the accent (selected rows, drop marks, the graph editors' links and frames) is made from that colour.
    /// </summary>
    public ThemePalette Build(ThemeColor accent)
    {
        var missing = MissingSurfaces().ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"The {Name} theme gives no colour for {string.Join(", ", missing)}.");
        }

        var colors = new ThemeColor[ThemePalette.SlotCount];
        foreach ((ThemeSlot slot, ThemeColor color) in _surfaces)
        {
            colors[(int)slot] = color;
        }

        ThemeColor window = Solid(ThemeSlot.WindowBg);
        ThemeColor a = ThemeColor.Clamped(accent.R, accent.G, accent.B);
        foreach (ThemeSlot ground in new[] { ThemeSlot.WindowBg, ThemeSlot.ChildBg, ThemeSlot.FrameBg, ThemeSlot.TileCard, ThemeSlot.GraphBackground, ThemeSlot.NodeBody })
        {
            a = a.EnsureContrast(_surfaces[ground].Over(window), 3.0);
        }

        // Hovered is a step towards the surface's own contrast (lighter on a dark theme, darker on a light one), pressed a step the other way and a little duller.
        ThemeColor hovered = IsLight ? a.Shift(-0.05f) : a.Shift(0.047f);
        ThemeColor active = IsLight ? a.Shift(-0.10f, 0.9f) : a.Shift(-0.074f, 0.81f);
        ThemeColor text = _surfaces[ThemeSlot.Text];
        ThemeColor onAccent = ThemeColor.Contrast(text, a) >= 2.5
            ? text
            : ThemeColor.Contrast(new ThemeColor(0f, 0f, 0f), a) >= ThemeColor.Contrast(new ThemeColor(1f, 1f, 1f), a) ? new ThemeColor(0f, 0f, 0f) : new ThemeColor(1f, 1f, 1f);
        ThemeColor graph = _surfaces[ThemeSlot.GraphBackground];

        colors[(int)ThemeSlot.Accent] = a;
        colors[(int)ThemeSlot.AccentHovered] = hovered;
        colors[(int)ThemeSlot.AccentActive] = active;
        colors[(int)ThemeSlot.OnAccent] = onAccent;
        colors[(int)ThemeSlot.RowSelected] = a.WithAlpha(0.42f);
        colors[(int)ThemeSlot.RowSelectedHovered] = hovered.WithAlpha(0.55f);
        colors[(int)ThemeSlot.RowSelectedActive] = hovered.WithAlpha(0.68f);
        colors[(int)ThemeSlot.TileSelectedFill] = a.WithAlpha(0.20f);
        colors[(int)ThemeSlot.DropFill] = a.WithAlpha(0.22f);
        colors[(int)ThemeSlot.TextSelectedBg] = a.WithAlpha(0.30f);
        colors[(int)ThemeSlot.DockingPreview] = a.WithAlpha(0.45f);
        colors[(int)ThemeSlot.CheckboxSelectedBg] = a.WithAlpha(IsLight ? 0.14f : 0.45f);
        colors[(int)ThemeSlot.FrameFill] = a.WithAlpha(0x16 / 255f);
        colors[(int)ThemeSlot.FrameTitleFill] = a.WithAlpha(0x40 / 255f);
        colors[(int)ThemeSlot.FrameOutline] = a.WithAlpha(0x90 / 255f);
        colors[(int)ThemeSlot.Link] = (IsLight ? a : a.Shift(0.07f)).EnsureContrast(graph, 3.0);
        colors[(int)ThemeSlot.LinkHovered] = (IsLight ? a.Shift(-0.08f) : a.Shift(0.13f)).EnsureContrast(graph, 3.0);
        return new ThemePalette(Name, IsLight, accent, colors);

        ThemeColor Solid(ThemeSlot slot) => _surfaces[slot] with { A = 1f };
    }

    private static ThemeColor C(uint rgb, float alpha = 1f) => ThemeColor.Hex(rgb, alpha);

    // ---- Dark: the editor's first look, unchanged ---------------------------------------------------------------------------------

    private static Dictionary<ThemeSlot, ThemeColor> DarkSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0xE4E6EB),
        [ThemeSlot.TextDisabled] = C(0x8D929E),
        [ThemeSlot.TextMuted] = C(0x8D929E),
        [ThemeSlot.WindowBg] = C(0x1E2025),
        [ThemeSlot.ChildBg] = C(0x15171B),
        [ThemeSlot.PopupBg] = C(0x22242A, 0.98f),
        [ThemeSlot.Border] = C(0x2E313A),
        [ThemeSlot.FrameBg] = C(0x15171B),
        [ThemeSlot.FrameBgHovered] = C(0x24272F),
        [ThemeSlot.FrameBgActive] = C(0x2A2E38),
        [ThemeSlot.TitleBg] = C(0x141518),
        [ThemeSlot.TitleBgActive] = C(0x1E2025),
        [ThemeSlot.TitleBgCollapsed] = C(0x141518, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0x18191D),
        [ThemeSlot.ScrollbarBg] = C(0x15171B),
        [ThemeSlot.ScrollbarGrab] = C(0x323642),
        [ThemeSlot.ScrollbarGrabHovered] = C(0x414654),
        [ThemeSlot.ScrollbarGrabActive] = C(0x525869),
        [ThemeSlot.Button] = C(0x2B2E36),
        [ThemeSlot.ButtonHovered] = C(0x363A45),
        [ThemeSlot.ButtonActive] = C(0x414654),
        [ThemeSlot.HeaderHovered] = C(0x364056),
        [ThemeSlot.Separator] = C(0x2E313A),
        [ThemeSlot.ResizeGrip] = C(0x323642, 0.45f),
        [ThemeSlot.Tab] = C(0x18191D),
        [ThemeSlot.TabHovered] = C(0x2D313B),
        [ThemeSlot.TabSelected] = C(0x252830),
        [ThemeSlot.TabDimmed] = C(0x141518),
        [ThemeSlot.TabDimmedSelected] = C(0x1E2025),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x3E4352),
        [ThemeSlot.DockingEmptyBg] = C(0x141518),
        [ThemeSlot.TableHeaderBg] = C(0x22242A),
        [ThemeSlot.TableBorderStrong] = C(0x2E313A),
        [ThemeSlot.TableBorderLight] = C(0x262931),
        [ThemeSlot.TableRowBgAlt] = C(0xFFFFFF, 0.02f),
        [ThemeSlot.PlotLines] = new ThemeColor(0.61f, 0.61f, 0.61f),
        [ThemeSlot.PlotLinesHovered] = new ThemeColor(1.00f, 0.43f, 0.35f),
        [ThemeSlot.PlotHistogram] = new ThemeColor(0.90f, 0.70f, 0.00f),
        [ThemeSlot.PlotHistogramHovered] = new ThemeColor(1.00f, 0.60f, 0.00f),
        [ThemeSlot.NavWindowingHighlight] = C(0xFFFFFF, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = new ThemeColor(0.80f, 0.80f, 0.80f, 0.20f),
        [ThemeSlot.ModalWindowDimBg] = new ThemeColor(0.80f, 0.80f, 0.80f, 0.35f),
        [ThemeSlot.ClearColor] = new ThemeColor(0.10f, 0.10f, 0.12f),

        [ThemeSlot.RowHovered] = C(0xFFFFFF, 0.09f),
        [ThemeSlot.RowActive] = C(0xFFFFFF, 0.15f),
        [ThemeSlot.PanelHeader] = C(0x272A32),
        [ThemeSlot.PanelHeaderHovered] = C(0x313540),
        [ThemeSlot.PanelHeaderActive] = C(0x3B404E),

        [ThemeSlot.TileCard] = C(0x21242B),
        [ThemeSlot.TileCardHovered] = C(0x2A2E38),
        [ThemeSlot.TileBorder] = C(0x2E313A),
        [ThemeSlot.TileBorderHovered] = C(0x4A5061),
        [ThemeSlot.TileWell] = C(0x17191E),
        [ThemeSlot.RenameField] = C(0x101114),
        [ThemeSlot.DocFill] = C(0x3A3A3A),
        [ThemeSlot.DocFold] = C(0x8A8A8A),
        [ThemeSlot.DocText] = C(0xE6E6E6),
        [ThemeSlot.DocOutline] = C(0xCCCCCC),
        [ThemeSlot.DocMarker] = C(0xDDDDDD),
        [ThemeSlot.StatusImported] = C(0x50C878),
        [ThemeSlot.StatusChanged] = C(0xF0A030),
        [ThemeSlot.StatusNotImported] = C(0x9A9A9A),

        [ThemeSlot.PreviewWell] = C(0x262626),
        [ThemeSlot.CheckerDark] = C(0x3A3A3A),
        [ThemeSlot.CheckerLight] = C(0x4A4A4A),
        [ThemeSlot.WaveLine] = C(0xE0C060),
        [ThemeSlot.WaveSelection] = C(0x40A0A0, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x808080),

        [ThemeSlot.Error] = C(0xFF6659),
        [ThemeSlot.ErrorSoft] = C(0xFF8C73),
        [ThemeSlot.Warning] = C(0xFFD166),
        [ThemeSlot.Good] = C(0x5FCF80),
        [ThemeSlot.PrefabText] = C(0x78C2FF),
        [ThemeSlot.PrefabMember] = C(0x9ECCF5),
        [ThemeSlot.PrefabBar] = C(0x212E42),

        [ThemeSlot.GraphBackground] = C(0x141518),
        [ThemeSlot.GridDot] = C(0x353842),
        [ThemeSlot.GridMajor] = C(0x22242B),
        [ThemeSlot.NodeBody] = C(0x1A1C21),
        [ThemeSlot.NodeBodyHovered] = C(0x1F2128),
        [ThemeSlot.NodeBodySelected] = C(0x21242C),
        [ThemeSlot.NodeOutline] = C(0x3A3E4A),
        [ThemeSlot.PinText] = C(0xC9CDD6),
        [ThemeSlot.LinkSelected] = C(0xFFFFFF),
    };

    // ---- Slate: a cooler, bluer dark ---------------------------------------------------------------------------------------------

    private static Dictionary<ThemeSlot, ThemeColor> SlateSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0xE6EBF2),
        [ThemeSlot.TextDisabled] = C(0x9AA7BA),
        [ThemeSlot.TextMuted] = C(0x9AA7BA),
        [ThemeSlot.WindowBg] = C(0x232B36),
        [ThemeSlot.ChildBg] = C(0x1A212B),
        [ThemeSlot.PopupBg] = C(0x273140, 0.98f),
        [ThemeSlot.Border] = C(0x374454),
        [ThemeSlot.FrameBg] = C(0x1A212B),
        [ThemeSlot.FrameBgHovered] = C(0x253040),
        [ThemeSlot.FrameBgActive] = C(0x2B394B),
        [ThemeSlot.TitleBg] = C(0x171D26),
        [ThemeSlot.TitleBgActive] = C(0x232B36),
        [ThemeSlot.TitleBgCollapsed] = C(0x171D26, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0x1C232D),
        [ThemeSlot.ScrollbarBg] = C(0x1A212B),
        [ThemeSlot.ScrollbarGrab] = C(0x38465A),
        [ThemeSlot.ScrollbarGrabHovered] = C(0x465670),
        [ThemeSlot.ScrollbarGrabActive] = C(0x556784),
        [ThemeSlot.Button] = C(0x303B4C),
        [ThemeSlot.ButtonHovered] = C(0x3B485C),
        [ThemeSlot.ButtonActive] = C(0x465670),
        [ThemeSlot.HeaderHovered] = C(0x394B66),
        [ThemeSlot.Separator] = C(0x374454),
        [ThemeSlot.ResizeGrip] = C(0x38465A, 0.45f),
        [ThemeSlot.Tab] = C(0x1C232D),
        [ThemeSlot.TabHovered] = C(0x334052),
        [ThemeSlot.TabSelected] = C(0x2A3441),
        [ThemeSlot.TabDimmed] = C(0x171D26),
        [ThemeSlot.TabDimmedSelected] = C(0x232B36),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x475872),
        [ThemeSlot.DockingEmptyBg] = C(0x171D26),
        [ThemeSlot.TableHeaderBg] = C(0x273140),
        [ThemeSlot.TableBorderStrong] = C(0x374454),
        [ThemeSlot.TableBorderLight] = C(0x2D3745),
        [ThemeSlot.TableRowBgAlt] = C(0xFFFFFF, 0.025f),
        [ThemeSlot.PlotLines] = new ThemeColor(0.61f, 0.68f, 0.78f),
        [ThemeSlot.PlotLinesHovered] = new ThemeColor(1.00f, 0.43f, 0.35f),
        [ThemeSlot.PlotHistogram] = new ThemeColor(0.90f, 0.70f, 0.00f),
        [ThemeSlot.PlotHistogramHovered] = new ThemeColor(1.00f, 0.60f, 0.00f),
        [ThemeSlot.NavWindowingHighlight] = C(0xFFFFFF, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = new ThemeColor(0.75f, 0.80f, 0.88f, 0.20f),
        [ThemeSlot.ModalWindowDimBg] = new ThemeColor(0.05f, 0.08f, 0.12f, 0.55f),
        [ThemeSlot.ClearColor] = C(0x171D26),

        [ThemeSlot.RowHovered] = C(0xFFFFFF, 0.09f),
        [ThemeSlot.RowActive] = C(0xFFFFFF, 0.15f),
        [ThemeSlot.PanelHeader] = C(0x2C3747),
        [ThemeSlot.PanelHeaderHovered] = C(0x36445A),
        [ThemeSlot.PanelHeaderActive] = C(0x415169),

        [ThemeSlot.TileCard] = C(0x242D3A),
        [ThemeSlot.TileCardHovered] = C(0x2D3848),
        [ThemeSlot.TileBorder] = C(0x374454),
        [ThemeSlot.TileBorderHovered] = C(0x566A87),
        [ThemeSlot.TileWell] = C(0x1B222C),
        [ThemeSlot.RenameField] = C(0x131820),
        [ThemeSlot.DocFill] = C(0x36404E),
        [ThemeSlot.DocFold] = C(0x8C98A8),
        [ThemeSlot.DocText] = C(0xE6EBF2),
        [ThemeSlot.DocOutline] = C(0xC7D0DC),
        [ThemeSlot.DocMarker] = C(0xD8DFE9),
        [ThemeSlot.StatusImported] = C(0x50C878),
        [ThemeSlot.StatusChanged] = C(0xF0A030),
        [ThemeSlot.StatusNotImported] = C(0x9AA6B6),

        [ThemeSlot.PreviewWell] = C(0x222A35),
        [ThemeSlot.CheckerDark] = C(0x36404E),
        [ThemeSlot.CheckerLight] = C(0x465263),
        [ThemeSlot.WaveLine] = C(0xE0C060),
        [ThemeSlot.WaveSelection] = C(0x40A0A0, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x7C8899),

        [ThemeSlot.Error] = C(0xFF6659),
        [ThemeSlot.ErrorSoft] = C(0xFF8C73),
        [ThemeSlot.Warning] = C(0xFFD166),
        [ThemeSlot.Good] = C(0x5FCF80),
        [ThemeSlot.PrefabText] = C(0x7FC6FF),
        [ThemeSlot.PrefabMember] = C(0xA5CFF5),
        [ThemeSlot.PrefabBar] = C(0x22344D),

        [ThemeSlot.GraphBackground] = C(0x171D26),
        [ThemeSlot.GridDot] = C(0x3A4759),
        [ThemeSlot.GridMajor] = C(0x232C38),
        [ThemeSlot.NodeBody] = C(0x1E2631),
        [ThemeSlot.NodeBodyHovered] = C(0x232D3A),
        [ThemeSlot.NodeBodySelected] = C(0x28323F),
        [ThemeSlot.NodeOutline] = C(0x415065),
        [ThemeSlot.PinText] = C(0xCDD5E1),
        [ThemeSlot.LinkSelected] = C(0xFFFFFF),
    };

    // ---- Light: dark text on pale surfaces ---------------------------------------------------------------------------------------

    private static Dictionary<ThemeSlot, ThemeColor> LightSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0x1F2328),
        [ThemeSlot.TextDisabled] = C(0x4F5662),
        [ThemeSlot.TextMuted] = C(0x4F5662),
        [ThemeSlot.WindowBg] = C(0xECEEF1),
        [ThemeSlot.ChildBg] = C(0xF7F8FA),
        [ThemeSlot.PopupBg] = C(0xFFFFFF, 0.98f),
        [ThemeSlot.Border] = C(0xB4BBC6),
        [ThemeSlot.FrameBg] = C(0xFFFFFF),
        [ThemeSlot.FrameBgHovered] = C(0xEEF2F8),
        [ThemeSlot.FrameBgActive] = C(0xE2E8F1),
        [ThemeSlot.TitleBg] = C(0xDADDE3),
        [ThemeSlot.TitleBgActive] = C(0xD0D5DD),
        [ThemeSlot.TitleBgCollapsed] = C(0xDADDE3, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0xE3E6EB),
        [ThemeSlot.ScrollbarBg] = C(0xF0F2F5),
        [ThemeSlot.ScrollbarGrab] = C(0xBDC3CD),
        [ThemeSlot.ScrollbarGrabHovered] = C(0xA8B0BC),
        [ThemeSlot.ScrollbarGrabActive] = C(0x939CAA),
        [ThemeSlot.Button] = C(0xDCE0E6),
        [ThemeSlot.ButtonHovered] = C(0xCDD3DC),
        [ThemeSlot.ButtonActive] = C(0xBEC6D1),
        [ThemeSlot.HeaderHovered] = C(0xD3E0F5),
        [ThemeSlot.Separator] = C(0xC6CBD3),
        [ThemeSlot.ResizeGrip] = C(0xBDC3CD, 0.6f),
        [ThemeSlot.Tab] = C(0xDCE0E6),
        [ThemeSlot.TabHovered] = C(0xCDD3DC),
        [ThemeSlot.TabSelected] = C(0xF9FAFB),
        [ThemeSlot.TabDimmed] = C(0xD6DAE1),
        [ThemeSlot.TabDimmedSelected] = C(0xECEEF1),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x9AA4B3),
        [ThemeSlot.DockingEmptyBg] = C(0xD6DAE1),
        [ThemeSlot.TableHeaderBg] = C(0xE3E6EB),
        [ThemeSlot.TableBorderStrong] = C(0xB4BBC6),
        [ThemeSlot.TableBorderLight] = C(0xD9DDE3),
        [ThemeSlot.TableRowBgAlt] = C(0x000000, 0.03f),
        [ThemeSlot.PlotLines] = C(0x4B5563),
        [ThemeSlot.PlotLinesHovered] = C(0xC2410C),
        [ThemeSlot.PlotHistogram] = C(0xB45309),
        [ThemeSlot.PlotHistogramHovered] = C(0xC2410C),
        [ThemeSlot.NavWindowingHighlight] = C(0x000000, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = new ThemeColor(0.20f, 0.20f, 0.20f, 0.20f),
        [ThemeSlot.ModalWindowDimBg] = new ThemeColor(0.10f, 0.12f, 0.16f, 0.35f),
        [ThemeSlot.ClearColor] = C(0xD6DAE1),

        [ThemeSlot.RowHovered] = C(0x000000, 0.07f),
        [ThemeSlot.RowActive] = C(0x000000, 0.12f),
        [ThemeSlot.PanelHeader] = C(0xDDE1E8),
        [ThemeSlot.PanelHeaderHovered] = C(0xD1D7E0),
        [ThemeSlot.PanelHeaderActive] = C(0xC4CBD6),

        [ThemeSlot.TileCard] = C(0xFFFFFF),
        [ThemeSlot.TileCardHovered] = C(0xF1F4F9),
        [ThemeSlot.TileBorder] = C(0xCDD2DA),
        [ThemeSlot.TileBorderHovered] = C(0x8E99AB),
        [ThemeSlot.TileWell] = C(0xE4E7EC),
        [ThemeSlot.RenameField] = C(0xFFFFFF),
        [ThemeSlot.DocFill] = C(0xE6E9EE),
        [ThemeSlot.DocFold] = C(0xB0B7C2),
        [ThemeSlot.DocText] = C(0x3A414C),
        [ThemeSlot.DocOutline] = C(0x8E99AB),
        [ThemeSlot.DocMarker] = C(0x3A414C),
        [ThemeSlot.StatusImported] = C(0x1F9D55),
        [ThemeSlot.StatusChanged] = C(0xD97706),
        [ThemeSlot.StatusNotImported] = C(0x7A828E),

        [ThemeSlot.PreviewWell] = C(0xDCE0E6),
        [ThemeSlot.CheckerDark] = C(0xC9CDD3),
        [ThemeSlot.CheckerLight] = C(0xE8EAEE),
        [ThemeSlot.WaveLine] = C(0x1778A0),
        [ThemeSlot.WaveSelection] = C(0xB58A00, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x8A92A0),

        [ThemeSlot.Error] = C(0xB42318),
        [ThemeSlot.ErrorSoft] = C(0xC0392B),
        [ThemeSlot.Warning] = C(0x8A5A00),
        [ThemeSlot.Good] = C(0x166B34),
        [ThemeSlot.PrefabText] = C(0x0D4F9E),
        [ThemeSlot.PrefabMember] = C(0x1F5FA0),
        [ThemeSlot.PrefabBar] = C(0xD6E4F7),

        [ThemeSlot.GraphBackground] = C(0xE9ECF0),
        [ThemeSlot.GridDot] = C(0xC3C9D2),
        [ThemeSlot.GridMajor] = C(0xDADFE6),
        [ThemeSlot.NodeBody] = C(0xFFFFFF),
        [ThemeSlot.NodeBodyHovered] = C(0xF4F6FA),
        [ThemeSlot.NodeBodySelected] = C(0xEAF1FD),
        [ThemeSlot.NodeOutline] = C(0xB3BBC7),
        [ThemeSlot.PinText] = C(0x3A414C),
        [ThemeSlot.LinkSelected] = C(0x1F2328),
    };
}
