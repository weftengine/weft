using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Editor.Panels;
using Weft.Editor.Themes;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Editor.Tests;

/// <summary>The palettes of the three themes as data: nothing here needs a window or a Dear ImGui context.</summary>
[Collection("EditorTheme")]
public sealed class ThemeTests(ITestOutputHelper output)
{
    private static readonly ThemePreset[] Presets = [ThemePreset.Dark, ThemePreset.Slate, ThemePreset.Light];

    public static TheoryData<string> Names => new() { "Dark", "Slate", "Light" };

    private static ThemePalette Build(string name, ThemeColor? accent = null) => ThemePreset.Find(name).Build(accent ?? ThemePreset.DefaultAccent);

    // ---- Presets ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ThereAreThreePresetsInTheOrderOfTheCombo()
    {
        Assert.Equal(["Dark", "Slate", "Light"], ThemePreset.All.Select(p => p.Name));
        Assert.False(ThemePreset.Dark.IsLight);
        Assert.False(ThemePreset.Slate.IsLight);
        Assert.True(ThemePreset.Light.IsLight);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryPresetGivesEverySurfaceAndEverySlotIsFilledInTheBuiltPalette(string name)
    {
        ThemePreset preset = ThemePreset.Find(name);
        Assert.Empty(preset.MissingSurfaces());

        ThemePalette palette = preset.Build(ThemePreset.DefaultAccent);
        Assert.Equal(ThemePalette.SlotCount, palette.All().Count());
        foreach ((ThemeSlot slot, ThemeColor color) in palette.All())
        {
            Assert.True(color != default, $"{name}: {slot} has no colour");
            Assert.InRange(color.A, 0.0001f, 1f);
            Assert.InRange(color.R, 0f, 1f);
            Assert.InRange(color.G, 0f, 1f);
            Assert.InRange(color.B, 0f, 1f);
        }
    }

    [Fact]
    public void TheThreeThemesAreDifferent()
    {
        ThemePalette dark = Build("Dark");
        ThemePalette slate = Build("Slate");
        ThemePalette light = Build("Light");
        Assert.True(light[ThemeSlot.WindowBg].Luminance > 0.5);
        Assert.True(light[ThemeSlot.Text].Luminance < 0.1);
        Assert.True(dark[ThemeSlot.WindowBg].Luminance < 0.05);
        Assert.True(slate[ThemeSlot.WindowBg].Luminance < 0.05);
        Assert.NotEqual(dark[ThemeSlot.WindowBg], slate[ThemeSlot.WindowBg]);

        // Slate is the cooler one: more blue over red in its surfaces than Dark has.
        Assert.True(slate[ThemeSlot.WindowBg].B - slate[ThemeSlot.WindowBg].R > dark[ThemeSlot.WindowBg].B - dark[ThemeSlot.WindowBg].R);
        Assert.True(slate[ThemeSlot.ChildBg].B - slate[ThemeSlot.ChildBg].R > dark[ThemeSlot.ChildBg].B - dark[ThemeSlot.ChildBg].R);
    }

    [Fact]
    public void DarkKeepsTheLookTheEditorStartedWith()
    {
        ThemePalette dark = Build("Dark");
        Assert.Equal("#E4E6EB", dark[ThemeSlot.Text].ToHex());
        Assert.Equal("#1E2025", dark[ThemeSlot.WindowBg].ToHex());
        Assert.Equal("#15171B", dark[ThemeSlot.ChildBg].ToHex());
        Assert.Equal("#4C8BF5", dark.Accent.ToHex());
        Assert.Equal(0xFF2B2421u, dark[ThemeSlot.TileCard].ToAbgr()); // 0x21242B as 0xAABBGGRR

        // The accent's hovered and pressed colours were two fixed blues, and are now made from the accent: close to them for the default one.
        AssertNear(ThemeColor.Hex(0x629BF7), dark[ThemeSlot.AccentHovered], 18);
        AssertNear(ThemeColor.Hex(0x3B79E0), dark[ThemeSlot.AccentActive], 18);
        AssertNear(ThemeColor.Hex(0x6C9EF8), dark[ThemeSlot.Link], 12);
        Assert.Equal(0.42f, dark[ThemeSlot.RowSelected].A);
    }

    private static void AssertNear(ThemeColor expected, ThemeColor actual, int tolerance)
    {
        Assert.InRange(Math.Abs(((int)Math.Round(expected.R * 255)) - (int)Math.Round(actual.R * 255)), 0, tolerance);
        Assert.InRange(Math.Abs(((int)Math.Round(expected.G * 255)) - (int)Math.Round(actual.G * 255)), 0, tolerance);
        Assert.InRange(Math.Abs(((int)Math.Round(expected.B * 255)) - (int)Math.Round(actual.B * 255)), 0, tolerance);
    }

    [Theory]
    [InlineData("Dark", "Dark")]
    [InlineData("dark", "Dark")]
    [InlineData("SLATE", "Slate")]
    [InlineData(" Light ", "Light")]
    [InlineData("Solarized", "Dark")]
    [InlineData("", "Dark")]
    [InlineData(null, "Dark")]
    public void AnUnknownThemeNameIsDark(string? name, string expected) => Assert.Equal(expected, ThemePreset.Find(name).Name);

    // ---- Colours --------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("#4C8BF5", "#4C8BF5")]
    [InlineData("4c8bf5", "#4C8BF5")]
    [InlineData("#abc", "#AABBCC")]
    [InlineData("  #FFFFFF ", "#FFFFFF")]
    [InlineData("#000000", "#000000")]
    public void AnAccentIsReadFromHex(string text, string expected)
    {
        Assert.True(ThemeColor.TryParse(text, out ThemeColor color));
        Assert.Equal(expected, color.ToHex());
        Assert.Equal(1f, color.A);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("#12")]
    [InlineData("#1234")]
    [InlineData("#1234567")]
    [InlineData("#GGGGGG")]
    [InlineData("red")]
    [InlineData("#+12345")]
    [InlineData("0x4C8BF5")]
    public void ATextThatIsNotAColourIsRefused(string? text) => Assert.False(ThemeColor.TryParse(text, out _));

    [Fact]
    public void ComponentsAreClampedAndNotANumberIsZero()
    {
        ThemeColor color = ThemeColor.Clamped(-1f, 2f, float.NaN, 5f);
        Assert.Equal(new ThemeColor(0f, 1f, 0f, 1f), color);
        Assert.Equal("#00FF00", color.ToHex());
        Assert.Equal(1f, ThemeColor.Hex(0xFFFFFF).WithAlpha(7f).A);
        Assert.Equal(0f, ThemeColor.Hex(0xFFFFFF).WithAlpha(-3f).A);
    }

    [Fact]
    public void ColoursPackAsAbgrForTheDrawListsAndFlattenOntoTheirGround()
    {
        Assert.Equal(0xFF332211u, ThemeColor.Hex(0x112233).ToAbgr());
        Assert.Equal(0x80332211u, ThemeColor.Hex(0x112233, 0.5f).ToAbgr());
        ImVec4 v = ThemeColor.Hex(0xFF0000, 0.25f).ToImVec4();
        Assert.Equal((1f, 0f, 0f, 0.25f), (v.X, v.Y, v.Z, v.W));

        ThemeColor half = new ThemeColor(1f, 0f, 0f, 0.5f).Over(new ThemeColor(0f, 0f, 1f));
        Assert.Equal(new ThemeColor(0.5f, 0f, 0.5f, 1f), half);
    }

    [Fact]
    public void ContrastIsTheWcagRatio()
    {
        Assert.Equal(21.0, ThemeColor.Contrast(new ThemeColor(0, 0, 0), new ThemeColor(1, 1, 1)), 6);
        Assert.Equal(1.0, ThemeColor.Contrast(ThemeColor.Hex(0x4C8BF5), ThemeColor.Hex(0x4C8BF5)), 6);
        // The same either way round.
        Assert.Equal(ThemeColor.Contrast(ThemeColor.Hex(0x123456), ThemeColor.Hex(0xFEDCBA)), ThemeColor.Contrast(ThemeColor.Hex(0xFEDCBA), ThemeColor.Hex(0x123456)), 12);
    }

    [Fact]
    public void HslRoundTripsAndEnsureContrastMovesTowardsTheFarEnd()
    {
        ThemeColor blue = ThemeColor.Hex(0x4C8BF5);
        (float h, float s, float l) = blue.ToHsl();
        AssertNear(blue, ThemeColor.FromHsl(h, s, l), 1);

        ThemeColor paleOnLight = ThemeColor.Hex(0xFFE680).EnsureContrast(ThemeColor.Hex(0xF7F8FA), 3.0);
        Assert.True(ThemeColor.Contrast(paleOnLight, ThemeColor.Hex(0xF7F8FA)) >= 3.0);
        Assert.True(paleOnLight.Luminance < ThemeColor.Hex(0xFFE680).Luminance);

        ThemeColor darkOnDark = ThemeColor.Hex(0x101830).EnsureContrast(ThemeColor.Hex(0x15171B), 3.0);
        Assert.True(ThemeColor.Contrast(darkOnDark, ThemeColor.Hex(0x15171B)) >= 3.0);
        Assert.True(darkOnDark.Luminance > ThemeColor.Hex(0x101830).Luminance);

        // A colour that already shows is not touched.
        Assert.Equal(blue, blue.EnsureContrast(ThemeColor.Hex(0x15171B), 3.0));
    }

    // ---- Contrast of the palettes -------------------------------------------------------------------------------------------------

    private static readonly ThemeSlot[] Grounds = [ThemeSlot.WindowBg, ThemeSlot.ChildBg, ThemeSlot.PopupBg, ThemeSlot.FrameBg, ThemeSlot.TileCard, ThemeSlot.PanelHeader, ThemeSlot.TableHeaderBg, ThemeSlot.MenuBarBg, ThemeSlot.TitleBgActive, ThemeSlot.TabSelected, ThemeSlot.TabDimmedSelected];

    [Theory]
    [MemberData(nameof(Names))]
    public void BodyTextHasAContrastOfAtLeast4Point5OnEverySurface(string name)
    {
        ThemePalette p = Build(name);
        foreach (ThemeSlot ground in Grounds)
        {
            double ratio = ThemeColor.Contrast(p[ThemeSlot.Text], p[ground].Over(p[ThemeSlot.WindowBg]));
            Assert.True(ratio >= 4.5, $"{name}: Text on {ground} is {ratio:0.00}:1");
        }

        foreach ((ThemeSlot fill, ThemeSlot ground) in new[]
        {
            (ThemeSlot.Button, ThemeSlot.WindowBg), (ThemeSlot.ButtonHovered, ThemeSlot.WindowBg), (ThemeSlot.ButtonActive, ThemeSlot.WindowBg),
            (ThemeSlot.FrameBgHovered, ThemeSlot.WindowBg), (ThemeSlot.FrameBgActive, ThemeSlot.WindowBg), (ThemeSlot.HeaderHovered, ThemeSlot.PopupBg),
            (ThemeSlot.TileCardHovered, ThemeSlot.ChildBg), (ThemeSlot.TabHovered, ThemeSlot.WindowBg), (ThemeSlot.PanelHeaderHovered, ThemeSlot.WindowBg),
            (ThemeSlot.PanelHeaderActive, ThemeSlot.WindowBg), (ThemeSlot.NodeBodyHovered, ThemeSlot.GraphBackground), (ThemeSlot.NodeBodySelected, ThemeSlot.GraphBackground),
        })
        {
            ThemeColor surface = p[fill].Over(p[ground].Over(p[ThemeSlot.WindowBg]));
            double ratio = ThemeColor.Contrast(p[ThemeSlot.Text], surface);
            Assert.True(ratio >= 4.5, $"{name}: Text on {fill} is {ratio:0.00}:1");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TextOnASelectedRowIsReadableInEveryState(string name)
    {
        ThemePalette p = Build(name);
        foreach (ThemeSlot ground in new[] { ThemeSlot.WindowBg, ThemeSlot.ChildBg })
        {
            ThemeColor under = p[ground];
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.RowSelected].Over(under)) >= 4.5, $"{name}: selected row on {ground}");
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.RowSelectedHovered].Over(under)) >= 3.5, $"{name}: selected row under the pointer on {ground}");
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.RowSelectedActive].Over(under)) >= 3.0, $"{name}: selected row pressed on {ground}");
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.RowHovered].Over(under)) >= 4.5, $"{name}: row under the pointer on {ground}");
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.TextSelectedBg].Over(p[ThemeSlot.FrameBg])) >= 4.5, $"{name}: selected text in a field");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void MutedAndDisabledTextAreReadable(string name)
    {
        ThemePalette p = Build(name);
        foreach (ThemeSlot ground in Grounds)
        {
            ThemeColor surface = p[ground].Over(p[ThemeSlot.WindowBg]);
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.TextMuted], surface) >= 4.5, $"{name}: muted text on {ground} is {ThemeColor.Contrast(p[ThemeSlot.TextMuted], surface):0.00}:1");
            Assert.True(ThemeColor.Contrast(p[ThemeSlot.TextDisabled], surface) >= 3.0, $"{name}: disabled text on {ground}");

            // A disabled widget is drawn with its colours at the style's DisabledAlpha (0.6).
            ThemeColor dimmed = p[ThemeSlot.Text].WithAlpha(0.6f).Over(surface);
            Assert.True(ThemeColor.Contrast(dimmed, surface) >= 3.0, $"{name}: text of a disabled widget on {ground}");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheAccentShowsOnEverySurfaceAndWhatIsOnItIsReadable(string name)
    {
        ThemePalette p = Build(name);
        foreach (ThemeSlot ground in new[] { ThemeSlot.WindowBg, ThemeSlot.ChildBg, ThemeSlot.FrameBg, ThemeSlot.TileCard, ThemeSlot.GraphBackground, ThemeSlot.NodeBody })
        {
            double ratio = ThemeColor.Contrast(p.Accent, p[ground].Over(p[ThemeSlot.WindowBg]));
            Assert.True(ratio >= 3.0, $"{name}: accent on {ground} is {ratio:0.00}:1");
        }

        Assert.True(ThemeColor.Contrast(p[ThemeSlot.OnAccent], p.Accent) >= 2.5, $"{name}: text on the accent");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.OnAccent], p[ThemeSlot.AccentHovered]) >= 2.0, $"{name}: text on the hovered accent");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.OnAccent], p[ThemeSlot.AccentActive]) >= 2.0, $"{name}: text on the pressed accent");
    }

    public static TheoryData<string, uint> ExtremeAccents()
    {
        var data = new TheoryData<string, uint>();
        foreach (string theme in new[] { "Dark", "Slate", "Light" })
        {
            foreach (uint accent in new uint[] { 0x000000, 0xFFFFFF, 0xFFFF00, 0xFF0000, 0x808080, 0x000040, 0xFFF8DC, 0x0A0A0A, 0xF5F5F5, 0x00FF00 })
            {
                data.Add(theme, accent);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ExtremeAccents))]
    public void AnyAccentIsKeptVisibleOnEveryTheme(string name, uint rgb)
    {
        ThemePalette p = Build(name, ThemeColor.Hex(rgb));
        foreach (ThemeSlot ground in new[] { ThemeSlot.WindowBg, ThemeSlot.ChildBg, ThemeSlot.FrameBg, ThemeSlot.TileCard, ThemeSlot.GraphBackground, ThemeSlot.NodeBody })
        {
            double ratio = ThemeColor.Contrast(p.Accent, p[ground].Over(p[ThemeSlot.WindowBg]));
            Assert.True(ratio >= 2.99, $"{name} with #{rgb:X6}: accent on {ground} is {ratio:0.00}:1");
        }

        Assert.True(ThemeColor.Contrast(p[ThemeSlot.OnAccent], p.Accent) >= 2.5);
        Assert.Equal(1f, p.Accent.A);
        foreach (ThemeSlot link in new[] { ThemeSlot.Link, ThemeSlot.LinkHovered })
        {
            Assert.True(ThemeColor.Contrast(p[link], p[ThemeSlot.GraphBackground]) >= 2.99, $"{name} with #{rgb:X6}: {link}");
        }

        Assert.Equal(ThemeColor.Hex(rgb).ToHex(), p.RequestedAccent.ToHex());
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void MessagesAreReadableAndStayRecognisable(string name)
    {
        ThemePalette p = Build(name);
        foreach (ThemeSlot ground in new[] { ThemeSlot.WindowBg, ThemeSlot.ChildBg, ThemeSlot.PopupBg, ThemeSlot.TileCard })
        {
            ThemeColor surface = p[ground].Over(p[ThemeSlot.WindowBg]);
            foreach (ThemeSlot text in new[] { ThemeSlot.Error, ThemeSlot.ErrorSoft, ThemeSlot.Warning, ThemeSlot.Good, ThemeSlot.PrefabText, ThemeSlot.PrefabMember })
            {
                double ratio = ThemeColor.Contrast(p[text], surface);
                Assert.True(ratio >= 4.5, $"{name}: {text} on {ground} is {ratio:0.00}:1");
            }
        }

        Assert.True(ThemeColor.Contrast(p[ThemeSlot.PrefabText], p[ThemeSlot.PrefabBar]) >= 4.5, $"{name}: prefab name on its bar");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.PrefabBar]) >= 4.5, $"{name}: text on the prefab bar");

        // Red stays red, amber stays yellow, green stays green.
        Assert.True(p[ThemeSlot.Error].R > p[ThemeSlot.Error].G + 0.25f && p[ThemeSlot.Error].R > p[ThemeSlot.Error].B + 0.25f);
        Assert.True(p[ThemeSlot.ErrorSoft].R > p[ThemeSlot.ErrorSoft].G + 0.2f);
        Assert.True(p[ThemeSlot.Warning].R > p[ThemeSlot.Warning].B + 0.3f && p[ThemeSlot.Warning].G > p[ThemeSlot.Warning].B + 0.2f);
        Assert.True(p[ThemeSlot.Good].G > p[ThemeSlot.Good].R + 0.15f && p[ThemeSlot.Good].G > p[ThemeSlot.Good].B + 0.1f);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void LinesAndTheGraphEditorsShowAgainstTheirGround(string name)
    {
        ThemePalette p = Build(name);
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.Border], p[ThemeSlot.WindowBg]) >= 1.15, $"{name}: border");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.TileBorder], p[ThemeSlot.TileCard]) >= 1.1, $"{name}: tile border");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.NodeOutline], p[ThemeSlot.GraphBackground]) >= 1.3, $"{name}: node outline");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.GridDot], p[ThemeSlot.GraphBackground]) >= 1.1, $"{name}: grid dot");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.PinText], p[ThemeSlot.NodeBody]) >= 4.5, $"{name}: pin label on a node");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.Link], p[ThemeSlot.GraphBackground]) >= 3.0, $"{name}: link");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.LinkSelected], p[ThemeSlot.GraphBackground]) >= 7.0, $"{name}: selected link");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.DocText], p[ThemeSlot.DocFill]) >= 4.5, $"{name}: file extension on its page");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.WaveLine], p[ThemeSlot.PreviewWell]) >= 3.0, $"{name}: waveform");
        Assert.True(ThemeColor.Contrast(p[ThemeSlot.CheckerDark], p[ThemeSlot.CheckerLight]) >= 1.1, $"{name}: checkerboard");
        foreach (ThemeSlot dot in new[] { ThemeSlot.StatusImported, ThemeSlot.StatusChanged, ThemeSlot.StatusNotImported })
        {
            Assert.True(ThemeColor.Contrast(p[dot], p[ThemeSlot.TileCard]) >= 3.0, $"{name}: {dot} on a tile");
        }

        Assert.True(ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.ClearColor]) >= 4.5, $"{name}: clear colour");
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void ThePinColoursOfTheGraphEditorsShowOnTheBodyOfANode(string name)
    {
        ThemePalette previous = EditorTheme.Palette;
        try
        {
            ThemePalette p = Build(name);
            EditorTheme.Select(p);
            ThemeColor body = p[ThemeSlot.NodeBody];
            foreach (string type in new[] { "float", "vec2", "vec3", "vec4", "texture", "pose", "other" })
            {
                (uint pin, uint hovered) = GraphStyle.PinColor(type);
                Assert.True(ThemeColor.Contrast(FromAbgr(pin), body) >= 2.99, $"{name}: {type} pin");
                Assert.True(ThemeColor.Contrast(FromAbgr(hovered), body) >= 2.99, $"{name}: {type} pin under the pointer");
            }

            // Another palette is a new set of pin colours, not a stale cache: a light theme darkens the pale float pin.
            EditorTheme.Select(Build("Dark"));
            uint onDark = GraphStyle.PinColor("float").Pin;
            EditorTheme.Select(Build("Light"));
            Assert.NotEqual(onDark, GraphStyle.PinColor("float").Pin);
        }
        finally
        {
            EditorTheme.Select(previous);
        }

        static ThemeColor FromAbgr(uint abgr) => new((abgr & 0xFF) / 255f, ((abgr >> 8) & 0xFF) / 255f, ((abgr >> 16) & 0xFF) / 255f);
    }

    [Fact]
    public void TheEditorThemeReadsTheSelectedPalette()
    {
        ThemePalette previous = EditorTheme.Palette;
        try
        {
            EditorTheme.Select(Build("Light"));
            Assert.Equal(ThemePreset.Light.Build(ThemePreset.DefaultAccent)[ThemeSlot.TileCard].ToAbgr(), EditorTheme.TileCard);
            Assert.Equal(0xFFFFFFFFu, EditorTheme.TileCard);
            Assert.Equal("Light", EditorTheme.Palette.Name);

            EditorTheme.Select(Build("Dark"));
            Assert.Equal(0xFF2B2421u, EditorTheme.TileCard);
            Assert.Equal(EditorTheme.Palette.Accent.ToImVec4().X, EditorTheme.Accent.X);
            Assert.Equal(EditorTheme.AccentPacked, EditorTheme.TileSelectedBorder);
        }
        finally
        {
            EditorTheme.Select(previous);
        }
    }

    /// <summary>The numbers the manual's page and the report quote: written to the test output, so that a change of a colour shows its effect.</summary>
    [Fact]
    public void ContrastTable()
    {
        var table = new StringBuilder();
        table.AppendLine("theme  | body text | disabled text (alpha .6) | muted text | accent on window | accent on field | text on accent | text on selected row");
        foreach (ThemePreset preset in Presets)
        {
            ThemePalette p = preset.Build(ThemePreset.DefaultAccent);
            ThemeColor window = p[ThemeSlot.WindowBg];
            ThemeColor child = p[ThemeSlot.ChildBg];
            double body = new[] { ThemeColor.Contrast(p[ThemeSlot.Text], window), ThemeColor.Contrast(p[ThemeSlot.Text], child) }.Min();
            double disabled = ThemeColor.Contrast(p[ThemeSlot.Text].WithAlpha(0.6f).Over(window), window);
            double muted = ThemeColor.Contrast(p[ThemeSlot.TextMuted], window);
            double accentWindow = ThemeColor.Contrast(p.Accent, window);
            double accentField = ThemeColor.Contrast(p.Accent, p[ThemeSlot.FrameBg]);
            double onAccent = ThemeColor.Contrast(p[ThemeSlot.OnAccent], p.Accent);
            double row = ThemeColor.Contrast(p[ThemeSlot.Text], p[ThemeSlot.RowSelected].Over(child));
            table.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{preset.Name,-6} | {body:0.0}:1 | {disabled:0.0}:1 | {muted:0.0}:1 | {accentWindow:0.0}:1 (shown as {p.Accent.ToHex()}) | {accentField:0.0}:1 | {onAccent:0.0}:1 | {row:0.0}:1"));
            Assert.True(body >= 4.5 && disabled >= 3.0 && muted >= 4.5 && accentWindow >= 3.0 && accentField >= 3.0);
        }

        output.WriteLine(table.ToString());
    }
}

/// <summary>The theme and accent in the preferences file, in a temporary editor folder.</summary>
public sealed class ThemePreferencesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("weft-theme-");

    public ThemePreferencesTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string EditorFolder => Path.Combine(_root.FullName, "editor");

    private string PreferencesFile => Path.Combine(EditorFolder, EditorPreferences.FileName);

    private EditorPreferences Open() => EditorPreferences.Open(EditorFolder);

    private void WriteFile(string text)
    {
        Directory.CreateDirectory(EditorFolder);
        File.WriteAllText(PreferencesFile, text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void ANewEditorIsDarkWithTheBlueAccent()
    {
        EditorPreferences prefs = Open();
        Assert.Equal("Dark", prefs.Theme);
        Assert.Equal("#4C8BF5", prefs.AccentHex);
        Assert.Equal(ThemePreset.DefaultAccent, prefs.Accent);
        Assert.Equal("Dark", prefs.BuildPalette().Name);

        prefs.Flush();
        Assert.False(File.Exists(PreferencesFile), "defaults are not written");
    }

    [Fact]
    public void TheThemeAndTheAccentSurviveAReopen()
    {
        EditorPreferences first = Open();
        first.Theme = "Light";
        first.Accent = ThemeColor.Hex(0xE05C8A);
        first.Flush();

        string text = File.ReadAllText(PreferencesFile);
        Assert.Contains("editor.theme", text);
        Assert.Contains("Light", text);
        Assert.Contains("#E05C8A", text);

        EditorPreferences second = Open();
        Assert.Equal("Light", second.Theme);
        Assert.Equal("#E05C8A", second.AccentHex);
        ThemePalette palette = second.BuildPalette();
        Assert.Equal("Light", palette.Name);
        Assert.True(palette.IsLight);
        Assert.Equal("#E05C8A", palette.RequestedAccent.ToHex());
    }

    [Fact]
    public void AnOldFileWithoutTheNewFieldsReadsAsTheDefaults()
    {
        WriteFile("""
            <settings version="1">
              <value key="editor.camera.speed">12</value>
              <value key="editor.ui.scale">1.5</value>
            </settings>
            """);
        EditorPreferences prefs = Open();
        Assert.Empty(prefs.Problems);
        Assert.Equal(12, prefs.CameraSpeed);
        Assert.Equal(1.5, prefs.UiScale);
        Assert.Equal("Dark", prefs.Theme);
        Assert.Equal("#4C8BF5", prefs.AccentHex);

        // Saving it again keeps what it had and adds only what changed.
        prefs.Theme = "Slate";
        prefs.Flush();
        EditorPreferences again = Open();
        Assert.Equal(12, again.CameraSpeed);
        Assert.Equal("Slate", again.Theme);
        Assert.Equal("#4C8BF5", again.AccentHex);
    }

    [Theory]
    [InlineData("Solarized", "Dark")]
    [InlineData("", "Dark")]
    [InlineData("light", "Light")]
    [InlineData("  SLATE", "Slate")]
    public void AnUnknownThemeNameInTheFileIsDark(string written, string expected)
    {
        WriteFile($"""
            <settings version="1">
              <value key="editor.theme">{written}</value>
            </settings>
            """);
        EditorPreferences prefs = Open();
        Assert.Empty(prefs.Problems);
        Assert.Equal(expected, prefs.Theme);
        Assert.Equal(expected, prefs.BuildPalette().Name);
    }

    [Theory]
    [InlineData("banana")]
    [InlineData("#12")]
    [InlineData("")]
    [InlineData("#GG0000")]
    public void AnAccentThatIsNotAColourInTheFileIsTheDefault(string written)
    {
        WriteFile($"""
            <settings version="1">
              <value key="editor.accent">{written}</value>
            </settings>
            """);
        EditorPreferences prefs = Open();
        Assert.Equal("#4C8BF5", prefs.AccentHex);
        Assert.Equal(ThemePreset.DefaultAccent, prefs.Accent);
    }

    [Fact]
    public void SettingTheThemeOrTheAccentNormalisesIt()
    {
        EditorPreferences prefs = Open();
        prefs.Theme = "nonsense";
        Assert.Equal("Dark", prefs.Theme);
        prefs.Theme = "slate";
        Assert.Equal("Slate", prefs.Theme);

        prefs.Accent = ThemeColor.Clamped(2f, -1f, 0.5f, 0.2f);   // a picker that overshoots, and a see-through colour
        Assert.Equal("#FF0080", prefs.AccentHex);
        Assert.Equal(1f, prefs.Accent.A);

        prefs.Accent = ThemeColor.Hex(0xAABBCC);
        Assert.Equal("#AABBCC", prefs.AccentHex);
        prefs.ResetAccent();
        Assert.Equal("#4C8BF5", prefs.AccentHex);
    }

    [Fact]
    public void ResettingThePreferencesPutsTheThemeBack()
    {
        EditorPreferences prefs = Open();
        prefs.Theme = "Light";
        prefs.Accent = ThemeColor.Hex(0x112233);
        prefs.ResetValues();
        Assert.Equal("Dark", prefs.Theme);
        Assert.Equal("#4C8BF5", prefs.AccentHex);
    }
}

/// <summary>The theme tests that touch the editor's one palette run one after the other.</summary>
[CollectionDefinition("EditorTheme", DisableParallelization = true)]
public sealed class EditorThemeSerial;
