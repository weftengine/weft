using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Editor.Themes;

/// <summary>
/// A theme of the editor: its name and the colours of its surfaces, text and borders. <see cref="Build"/> adds an accent to make a <see cref="ThemePalette"/>. There are three: <see cref="Dark"/> (neutral greys),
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

    /// <summary>The accent a new editor starts with: a calm blue. Each theme keeps it visible (see <see cref="Build"/>).</summary>
    public static ThemeColor DefaultAccent { get; } = ThemeColor.Hex(0x4A90D9);

    /// <summary>The first theme, and the one that is used when a name is not known: neutral greys, so that the colors of a scene are seen as they are.</summary>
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
        colors[(int)ThemeSlot.CheckboxSelectedBg] = a.WithAlpha(1f);
        colors[(int)ThemeSlot.FrameFill] = a.WithAlpha(0x16 / 255f);
        colors[(int)ThemeSlot.FrameTitleFill] = a.WithAlpha(0x40 / 255f);
        colors[(int)ThemeSlot.FrameOutline] = a.WithAlpha(0x90 / 255f);
        colors[(int)ThemeSlot.Link] = (IsLight ? a : a.Shift(0.07f)).EnsureContrast(graph, 3.0);
        colors[(int)ThemeSlot.LinkHovered] = (IsLight ? a.Shift(-0.08f) : a.Shift(0.13f)).EnsureContrast(graph, 3.0);
        return new ThemePalette(Name, IsLight, accent, colors);

        ThemeColor Solid(ThemeSlot slot) => _surfaces[slot] with { A = 1f };
    }

    private static ThemeColor C(uint rgb, float alpha = 1f) => ThemeColor.Hex(rgb, alpha);

    // ---- Dark: neutral greys. Panels are lighter than the lines between them; what can be typed in is a well, darker than its panel. ----

    private static Dictionary<ThemeSlot, ThemeColor> DarkSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0xE2E2E2),
        [ThemeSlot.TextDisabled] = C(0xA6A6A8),
        [ThemeSlot.TextMuted] = C(0xB2B2B5),
        [ThemeSlot.WindowBg] = C(0x333336),
        [ThemeSlot.ChildBg] = C(0x2A2A2C),
        [ThemeSlot.PopupBg] = C(0x2B2B2D, 0.98f),
        [ThemeSlot.Border] = C(0x1E1E20),
        [ThemeSlot.FrameBg] = C(0x202022),
        [ThemeSlot.FrameBgHovered] = C(0x28282B),
        [ThemeSlot.FrameBgActive] = C(0x1A1A1C),
        [ThemeSlot.TitleBg] = C(0x262628),
        [ThemeSlot.TitleBgActive] = C(0x262628),
        [ThemeSlot.TitleBgCollapsed] = C(0x141518, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0x262628),
        [ThemeSlot.ScrollbarBg] = C(0x2A2A2C),
        [ThemeSlot.ScrollbarGrab] = C(0x505054),
        [ThemeSlot.ScrollbarGrabHovered] = C(0x626267),
        [ThemeSlot.ScrollbarGrabActive] = C(0x74747A),
        [ThemeSlot.Button] = C(0x47474B),
        [ThemeSlot.ButtonHovered] = C(0x545459),
        [ThemeSlot.ButtonActive] = C(0x3A3A3E),
        [ThemeSlot.HeaderHovered] = C(0x35557A),
        [ThemeSlot.Separator] = C(0x1E1E20),
        [ThemeSlot.ResizeGrip] = C(0x505054, 0.45f),
        [ThemeSlot.Tab] = C(0x262628),
        [ThemeSlot.TabHovered] = C(0x3D3D41),
        [ThemeSlot.TabSelected] = C(0x333336),
        [ThemeSlot.TabDimmed] = C(0x262628),
        [ThemeSlot.TabDimmedSelected] = C(0x333336),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x5C5C61),
        [ThemeSlot.DockingEmptyBg] = C(0x1E1E20),
        [ThemeSlot.TableHeaderBg] = C(0x3A3A3E),
        [ThemeSlot.TableBorderStrong] = C(0x1E1E20),
        [ThemeSlot.TableBorderLight] = C(0x242426),
        [ThemeSlot.TableRowBgAlt] = C(0xFFFFFF, 0.02f),
        [ThemeSlot.PlotLines] = new ThemeColor(0.61f, 0.61f, 0.61f),
        [ThemeSlot.PlotLinesHovered] = new ThemeColor(1.00f, 0.43f, 0.35f),
        [ThemeSlot.PlotHistogram] = new ThemeColor(0.90f, 0.70f, 0.00f),
        [ThemeSlot.PlotHistogramHovered] = new ThemeColor(1.00f, 0.60f, 0.00f),
        [ThemeSlot.NavWindowingHighlight] = C(0xFFFFFF, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = C(0x000000, 0.35f),
        [ThemeSlot.ModalWindowDimBg] = C(0x000000, 0.45f),
        [ThemeSlot.ClearColor] = C(0x1E1E20),

        [ThemeSlot.RowHovered] = C(0xFFFFFF, 0.09f),
        [ThemeSlot.RowActive] = C(0xFFFFFF, 0.15f),
        [ThemeSlot.RowAlt] = C(0xFFFFFF, 0.025f),
        [ThemeSlot.PanelHeader] = C(0x404044),
        [ThemeSlot.PanelHeaderHovered] = C(0x4A4A4F),
        [ThemeSlot.PanelHeaderActive] = C(0x54545A),

        [ThemeSlot.ToolbarBg] = C(0x333336),
        [ThemeSlot.StatusBarBg] = C(0x262628),
        [ThemeSlot.AxisX] = C(0xC94444),
        [ThemeSlot.AxisY] = C(0x398F4F),
        [ThemeSlot.AxisZ] = C(0x3574C4),
        [ThemeSlot.AxisW] = C(0x7D54C2),

        [ThemeSlot.TileCard] = C(0x303033),
        [ThemeSlot.TileCardHovered] = C(0x3D3D41),
        [ThemeSlot.TileBorder] = C(0x404044),
        [ThemeSlot.TileBorderHovered] = C(0x66666C),
        [ThemeSlot.TileWell] = C(0x202022),
        [ThemeSlot.RenameField] = C(0x18181A),
        [ThemeSlot.DocFill] = C(0x3A3A3A),
        [ThemeSlot.DocFold] = C(0x8A8A8A),
        [ThemeSlot.DocText] = C(0xE6E6E6),
        [ThemeSlot.DocOutline] = C(0xCCCCCC),
        [ThemeSlot.DocMarker] = C(0xDDDDDD),
        [ThemeSlot.StatusImported] = C(0x50C878),
        [ThemeSlot.StatusChanged] = C(0xF0A030),
        [ThemeSlot.StatusNotImported] = C(0x9A9A9A),

        [ThemeSlot.PreviewWell] = C(0x262628),
        [ThemeSlot.CheckerDark] = C(0x3A3A3A),
        [ThemeSlot.CheckerLight] = C(0x4A4A4A),
        [ThemeSlot.WaveLine] = C(0xE0C060),
        [ThemeSlot.WaveSelection] = C(0x40A0A0, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x808080),

        [ThemeSlot.Error] = C(0xFF7A6E),
        [ThemeSlot.ErrorSoft] = C(0xFF8C73),
        [ThemeSlot.Warning] = C(0xFFD166),
        [ThemeSlot.Good] = C(0x5FCF80),
        [ThemeSlot.PrefabText] = C(0x78C2FF),
        [ThemeSlot.PrefabMember] = C(0xA9CBEA),
        [ThemeSlot.PrefabBar] = C(0x2B3A4D),

        [ThemeSlot.GraphBackground] = C(0x1C1C1E),
        [ThemeSlot.GridDot] = C(0x3A3A3E),
        [ThemeSlot.GridMajor] = C(0x2A2A2D),
        [ThemeSlot.NodeBody] = C(0x2C2C2F),
        [ThemeSlot.NodeBodyHovered] = C(0x313134),
        [ThemeSlot.NodeBodySelected] = C(0x36363A),
        [ThemeSlot.NodeOutline] = C(0x505055),
        [ThemeSlot.PinText] = C(0xD0D0D2),
        [ThemeSlot.LinkSelected] = C(0xFFFFFF),
    };

    // ---- Slate: a cooler, bluer dark ---------------------------------------------------------------------------------------------

    private static Dictionary<ThemeSlot, ThemeColor> SlateSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0xDFE5EC),
        [ThemeSlot.TextDisabled] = C(0xA3AFBE),
        [ThemeSlot.TextMuted] = C(0xA3AFBE),
        [ThemeSlot.WindowBg] = C(0x2B333E),
        [ThemeSlot.ChildBg] = C(0x232A33),
        [ThemeSlot.PopupBg] = C(0x252D37, 0.98f),
        [ThemeSlot.Border] = C(0x171C23),
        [ThemeSlot.FrameBg] = C(0x1A2028),
        [ThemeSlot.FrameBgHovered] = C(0x222A34),
        [ThemeSlot.FrameBgActive] = C(0x151A21),
        [ThemeSlot.TitleBg] = C(0x1F252D),
        [ThemeSlot.TitleBgActive] = C(0x1F252D),
        [ThemeSlot.TitleBgCollapsed] = C(0x171D26, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0x1F252D),
        [ThemeSlot.ScrollbarBg] = C(0x232A33),
        [ThemeSlot.ScrollbarGrab] = C(0x465364),
        [ThemeSlot.ScrollbarGrabHovered] = C(0x56657A),
        [ThemeSlot.ScrollbarGrabActive] = C(0x66778F),
        [ThemeSlot.Button] = C(0x3B4757),
        [ThemeSlot.ButtonHovered] = C(0x475568),
        [ThemeSlot.ButtonActive] = C(0x303A48),
        [ThemeSlot.HeaderHovered] = C(0x2F557F),
        [ThemeSlot.Separator] = C(0x171C23),
        [ThemeSlot.ResizeGrip] = C(0x465364, 0.45f),
        [ThemeSlot.Tab] = C(0x1F252D),
        [ThemeSlot.TabHovered] = C(0x35404E),
        [ThemeSlot.TabSelected] = C(0x2B333E),
        [ThemeSlot.TabDimmed] = C(0x1F252D),
        [ThemeSlot.TabDimmedSelected] = C(0x2B333E),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x52617A),
        [ThemeSlot.DockingEmptyBg] = C(0x171C23),
        [ThemeSlot.TableHeaderBg] = C(0x323C49),
        [ThemeSlot.TableBorderStrong] = C(0x171C23),
        [ThemeSlot.TableBorderLight] = C(0x1E242C),
        [ThemeSlot.TableRowBgAlt] = C(0xFFFFFF, 0.025f),
        [ThemeSlot.PlotLines] = new ThemeColor(0.61f, 0.68f, 0.78f),
        [ThemeSlot.PlotLinesHovered] = new ThemeColor(1.00f, 0.43f, 0.35f),
        [ThemeSlot.PlotHistogram] = new ThemeColor(0.90f, 0.70f, 0.00f),
        [ThemeSlot.PlotHistogramHovered] = new ThemeColor(1.00f, 0.60f, 0.00f),
        [ThemeSlot.NavWindowingHighlight] = C(0xFFFFFF, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = new ThemeColor(0.75f, 0.80f, 0.88f, 0.20f),
        [ThemeSlot.ModalWindowDimBg] = new ThemeColor(0.05f, 0.08f, 0.12f, 0.55f),
        [ThemeSlot.ClearColor] = C(0x171C23),

        [ThemeSlot.RowHovered] = C(0xFFFFFF, 0.09f),
        [ThemeSlot.RowActive] = C(0xFFFFFF, 0.15f),
        [ThemeSlot.RowAlt] = C(0xFFFFFF, 0.025f),
        [ThemeSlot.PanelHeader] = C(0x36414F),
        [ThemeSlot.PanelHeaderHovered] = C(0x405062),
        [ThemeSlot.PanelHeaderActive] = C(0x4A5B70),

        [ThemeSlot.ToolbarBg] = C(0x2B333E),
        [ThemeSlot.StatusBarBg] = C(0x1F252D),
        [ThemeSlot.AxisX] = C(0xC94444),
        [ThemeSlot.AxisY] = C(0x398F4F),
        [ThemeSlot.AxisZ] = C(0x3574C4),
        [ThemeSlot.AxisW] = C(0x7D54C2),

        [ThemeSlot.TileCard] = C(0x28303A),
        [ThemeSlot.TileCardHovered] = C(0x35404E),
        [ThemeSlot.TileBorder] = C(0x384453),
        [ThemeSlot.TileBorderHovered] = C(0x5C6E86),
        [ThemeSlot.TileWell] = C(0x1A2028),
        [ThemeSlot.RenameField] = C(0x131820),
        [ThemeSlot.DocFill] = C(0x36404E),
        [ThemeSlot.DocFold] = C(0x8C98A8),
        [ThemeSlot.DocText] = C(0xE6EBF2),
        [ThemeSlot.DocOutline] = C(0xC7D0DC),
        [ThemeSlot.DocMarker] = C(0xD8DFE9),
        [ThemeSlot.StatusImported] = C(0x50C878),
        [ThemeSlot.StatusChanged] = C(0xF0A030),
        [ThemeSlot.StatusNotImported] = C(0x9AA6B6),

        [ThemeSlot.PreviewWell] = C(0x1F252D),
        [ThemeSlot.CheckerDark] = C(0x36404E),
        [ThemeSlot.CheckerLight] = C(0x465263),
        [ThemeSlot.WaveLine] = C(0xE0C060),
        [ThemeSlot.WaveSelection] = C(0x40A0A0, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x7C8899),

        [ThemeSlot.Error] = C(0xFF7A6E),
        [ThemeSlot.ErrorSoft] = C(0xFF8C73),
        [ThemeSlot.Warning] = C(0xFFD166),
        [ThemeSlot.Good] = C(0x5FCF80),
        [ThemeSlot.PrefabText] = C(0x7FC6FF),
        [ThemeSlot.PrefabMember] = C(0xA9CDEE),
        [ThemeSlot.PrefabBar] = C(0x253A54),

        [ThemeSlot.GraphBackground] = C(0x181D24),
        [ThemeSlot.GridDot] = C(0x34404E),
        [ThemeSlot.GridMajor] = C(0x252D37),
        [ThemeSlot.NodeBody] = C(0x262E38),
        [ThemeSlot.NodeBodyHovered] = C(0x2B343F),
        [ThemeSlot.NodeBodySelected] = C(0x303A47),
        [ThemeSlot.NodeOutline] = C(0x4A596C),
        [ThemeSlot.PinText] = C(0xCDD5E1),
        [ThemeSlot.LinkSelected] = C(0xFFFFFF),
    };

    // ---- Light: dark text on pale surfaces ---------------------------------------------------------------------------------------

    private static Dictionary<ThemeSlot, ThemeColor> LightSurfaces() => new()
    {
        [ThemeSlot.Text] = C(0x1E1E20),
        [ThemeSlot.TextDisabled] = C(0x55555A),
        [ThemeSlot.TextMuted] = C(0x4D4D52),
        [ThemeSlot.WindowBg] = C(0xE6E6E8),
        [ThemeSlot.ChildBg] = C(0xF4F4F5),
        [ThemeSlot.PopupBg] = C(0xF8F8F9, 0.98f),
        [ThemeSlot.Border] = C(0xAEAEB3),
        [ThemeSlot.FrameBg] = C(0xFFFFFF),
        [ThemeSlot.FrameBgHovered] = C(0xF1F5FA),
        [ThemeSlot.FrameBgActive] = C(0xE6EDF5),
        [ThemeSlot.TitleBg] = C(0xD2D2D5),
        [ThemeSlot.TitleBgActive] = C(0xD2D2D5),
        [ThemeSlot.TitleBgCollapsed] = C(0xDADDE3, 0.85f),
        [ThemeSlot.MenuBarBg] = C(0xD2D2D5),
        [ThemeSlot.ScrollbarBg] = C(0xECECEE),
        [ThemeSlot.ScrollbarGrab] = C(0xB9B9BE),
        [ThemeSlot.ScrollbarGrabHovered] = C(0xA4A4AA),
        [ThemeSlot.ScrollbarGrabActive] = C(0x8E8E95),
        [ThemeSlot.Button] = C(0xD3D3D6),
        [ThemeSlot.ButtonHovered] = C(0xC6C6CA),
        [ThemeSlot.ButtonActive] = C(0xB8B8BD),
        [ThemeSlot.HeaderHovered] = C(0xBFD8F2),
        [ThemeSlot.Separator] = C(0xB9B9BE),
        [ThemeSlot.ResizeGrip] = C(0xB9B9BE, 0.6f),
        [ThemeSlot.Tab] = C(0xD2D2D5),
        [ThemeSlot.TabHovered] = C(0xDDDDE0),
        [ThemeSlot.TabSelected] = C(0xE6E6E8),
        [ThemeSlot.TabDimmed] = C(0xD2D2D5),
        [ThemeSlot.TabDimmedSelected] = C(0xE6E6E8),
        [ThemeSlot.TabDimmedSelectedOverline] = C(0x96969C),
        [ThemeSlot.DockingEmptyBg] = C(0xC4C4C8),
        [ThemeSlot.TableHeaderBg] = C(0xDADADD),
        [ThemeSlot.TableBorderStrong] = C(0xAEAEB3),
        [ThemeSlot.TableBorderLight] = C(0xD2D2D5),
        [ThemeSlot.TableRowBgAlt] = C(0x000000, 0.03f),
        [ThemeSlot.PlotLines] = C(0x4B5563),
        [ThemeSlot.PlotLinesHovered] = C(0xC2410C),
        [ThemeSlot.PlotHistogram] = C(0xB45309),
        [ThemeSlot.PlotHistogramHovered] = C(0xC2410C),
        [ThemeSlot.NavWindowingHighlight] = C(0x000000, 0.70f),
        [ThemeSlot.NavWindowingDimBg] = new ThemeColor(0.20f, 0.20f, 0.20f, 0.20f),
        [ThemeSlot.ModalWindowDimBg] = new ThemeColor(0.10f, 0.12f, 0.16f, 0.35f),
        [ThemeSlot.ClearColor] = C(0xC4C4C8),

        [ThemeSlot.RowHovered] = C(0x000000, 0.07f),
        [ThemeSlot.RowActive] = C(0x000000, 0.12f),
        [ThemeSlot.RowAlt] = C(0x000000, 0.025f),
        [ThemeSlot.PanelHeader] = C(0xD6D6D9),
        [ThemeSlot.PanelHeaderHovered] = C(0xCBCBCF),
        [ThemeSlot.PanelHeaderActive] = C(0xBFBFC4),

        [ThemeSlot.ToolbarBg] = C(0xE6E6E8),
        [ThemeSlot.StatusBarBg] = C(0xD2D2D5),
        [ThemeSlot.AxisX] = C(0xC94040),
        [ThemeSlot.AxisY] = C(0x2E8547),
        [ThemeSlot.AxisZ] = C(0x2D6BB8),
        [ThemeSlot.AxisW] = C(0x744BB8),

        [ThemeSlot.TileCard] = C(0xEDEDEF),
        [ThemeSlot.TileCardHovered] = C(0xE0E6ED),
        [ThemeSlot.TileBorder] = C(0xCDCDD1),
        [ThemeSlot.TileBorderHovered] = C(0x96969C),
        [ThemeSlot.TileWell] = C(0xE4E7EC),
        [ThemeSlot.RenameField] = C(0xFFFFFF),
        [ThemeSlot.DocFill] = C(0xE6E9EE),
        [ThemeSlot.DocFold] = C(0xB0B7C2),
        [ThemeSlot.DocText] = C(0x3A414C),
        [ThemeSlot.DocOutline] = C(0x8E99AB),
        [ThemeSlot.DocMarker] = C(0x3A414C),
        [ThemeSlot.StatusImported] = C(0x1A8747),
        [ThemeSlot.StatusChanged] = C(0xBC6605),
        [ThemeSlot.StatusNotImported] = C(0x7A828E),

        [ThemeSlot.PreviewWell] = C(0xDCE0E6),
        [ThemeSlot.CheckerDark] = C(0xC9CDD3),
        [ThemeSlot.CheckerLight] = C(0xE8EAEE),
        [ThemeSlot.WaveLine] = C(0x1778A0),
        [ThemeSlot.WaveSelection] = C(0xB58A00, 0x60 / 255f),
        [ThemeSlot.WaveMid] = C(0x8A92A0),

        [ThemeSlot.Error] = C(0xB42318),
        [ThemeSlot.ErrorSoft] = C(0xB23A2E),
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
