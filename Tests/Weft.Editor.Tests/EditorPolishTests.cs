using System;
using System.IO;
using System.Linq;
using Weft.Audio;
using Weft.Content;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Weft.UI;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Editor.Tests;

/// <summary>What the editor's widgets decide without a window: which picture an entity and a component have, the labels around the pictures, where the fields of a form go and what the rename dialog says.</summary>
[Collection("editor")]
public sealed class EditorPolishTests
{
    [Fact]
    public void AnEntityHasThePictureOfWhatItIs()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var world = new World();
        Entity empty = world.CreateEntity("empty");
        Entity point = world.CreateEntity("point");
        world.Set(point, new Light { Kind = (byte)LightKind.Point });
        Entity sun = world.CreateEntity("sun");
        world.Set(sun, new Light { Kind = (byte)LightKind.Directional });
        Entity model = world.CreateEntity("model");
        world.Set(model, new ModelRenderer { Model = 1 });
        Entity camera = world.CreateEntity("camera");
        world.Set(camera, new CameraComponent());
        world.Set(camera, new ModelRenderer { Model = 1 }); // a camera with a body is still looked for as a camera

        Assert.Equal(IconId.EntityEmpty, IconCatalog.ForEntity(world, empty));
        Assert.Equal(IconId.Light, IconCatalog.ForEntity(world, point));
        Assert.Equal(IconId.Sun, IconCatalog.ForEntity(world, sun));
        Assert.Equal(IconId.Model, IconCatalog.ForEntity(world, model));
        Assert.Equal(IconId.Camera, IconCatalog.ForEntity(world, camera));
    }

    [Theory]
    [InlineData(nameof(Transform), IconId.Transform)]
    [InlineData(nameof(WorldTransform), IconId.Transform)]
    [InlineData(nameof(ModelRenderer), IconId.Model)]
    [InlineData(nameof(Light), IconId.Light)]
    [InlineData(nameof(CameraComponent), IconId.Camera)]
    [InlineData(nameof(MainCamera), IconId.MainCamera)]
    [InlineData(nameof(Body), IconId.Body)]
    [InlineData(nameof(AudioListener), IconId.Listener)]
    [InlineData(nameof(ReverbZone), IconId.Reverb)]
    [InlineData(nameof(PrefabInstance), IconId.Prefab)]
    [InlineData("SomethingAGameDeclares", IconId.Component)]
    public void AComponentHasAPictureByItsName(string component, IconId expected) => Assert.Equal(expected, IconCatalog.ForComponent(component));

    [Fact]
    public void AWidgetHasTheSameIdWithAndWithoutItsPicture()
    {
        Assert.Equal("Save###Save", IconUi.Compose("", "Save"));
        Assert.Equal("    Save###Save", IconUi.Compose("    ", "Save"));
        Assert.Equal("  Cancel###Cancel##rebind", IconUi.Compose("  ", "Cancel##rebind"));
        Assert.Equal("Cancel", IconUi.Visible("Cancel##rebind"));
        Assert.Equal("", IconUi.Visible("##only an id"));
        Assert.NotEqual(IconUi.Compose("", "Clear##a"), IconUi.Compose("", "Clear##b"));
    }

    [Fact]
    public void AButtonWithOnlyAPictureSaysItsNameAndShortcut()
    {
        Assert.Equal("Move (W)", IconUi.Describe("Move", "W"));
        Assert.Equal("Step", IconUi.Describe("Step", null));
        Assert.Equal("Step", IconUi.Describe("Step", ""));
    }

    [Theory]
    [InlineData(15f, 4f, 5)]
    [InlineData(16f, 4f, 5)]
    [InlineData(17f, 4f, 6)]
    [InlineData(15f, 0f, 19)]
    public void TheSpacesBeforeALabelAreAsWideAsThePictureAndItsGap(float points, float space, int expected) => Assert.Equal(expected, IconUi.Spaces(points, space));

    [Theory]
    [InlineData(0f, 0f, 400f, 160f, 160f, 240f)] // the labels take 40 percent of the form: 160 of 400
    [InlineData(0f, 0f, 1000f, 195f, 195f, 805f)] // a wide window: the label column stops growing at 13 lines of text high
    [InlineData(0f, 0f, 250f, 105f, 105f, 145f)] // a narrow one: and does not shrink below 7
    public void TheLabelsAreInAColumnOfTheSameWidthOnTheLeft(float left, float cursor, float right, float expectedValueX, float expectedLabelPlusSpacing, float expectedValueWidth)
    {
        FormColumns columns = FormLayout.Columns(left, cursor, right, fontSize: 15f, spacing: 6f, hasLabel: true);
        Assert.False(columns.Stacked);
        Assert.Equal(expectedValueX, columns.ValueX);
        Assert.Equal(expectedLabelPlusSpacing - 6f, columns.LabelWidth);
        Assert.Equal(expectedValueWidth, columns.ValueWidth);
    }

    [Fact]
    public void TheFieldsOfAnIndentedRowStartWhereTheOthersDoAndItsLabelHasLessRoom()
    {
        FormColumns top = FormLayout.Columns(0f, 0f, 400f, 15f, 6f, true);
        FormColumns indented = FormLayout.Columns(0f, 14f, 400f, 15f, 6f, true);
        Assert.Equal(top.ValueX, indented.ValueX);
        Assert.Equal(top.ValueWidth, indented.ValueWidth);
        Assert.Equal(top.LabelWidth - 14f, indented.LabelWidth);
    }

    [Fact]
    public void ARowTooNarrowForTwoColumnsStacksItsLabelOverTheField()
    {
        FormColumns narrow = FormLayout.Columns(0f, 0f, 150f, 15f, 6f, true);
        Assert.True(narrow.Stacked);
        Assert.Equal(150f, narrow.ValueWidth);
        Assert.Equal(0f, narrow.ValueX);
    }

    [Fact]
    public void AFieldWithNoLabelTakesTheRow()
    {
        FormColumns none = FormLayout.Columns(0f, 20f, 400f, 15f, 6f, hasLabel: false);
        Assert.False(none.Stacked);
        Assert.Equal(0f, none.LabelWidth);
        Assert.Equal(20f, none.ValueX);
        Assert.Equal(380f, none.ValueWidth);
    }

    [Fact]
    public void AnAssetFieldKnowsWhetherItHoldsAFileAndWhichOne()
    {
        var none = new AssetFieldView("None", null, false, false, false);
        Assert.True(none.Empty);
        Assert.Null(none.FilePath);

        var file = new AssetFieldView("Boom.glb", "res://models/Boom.glb\nuid://abc", false, false, true);
        Assert.False(file.Empty);
        Assert.Equal("res://models/Boom.glb", file.FilePath);

        var named = new AssetFieldView("None", "res://None\nuid://abc", false, false, true);
        Assert.False(named.Empty);     // a file that is called None is not an empty field

        Assert.Null(new AssetFieldView("---", "different", false, true, false).FilePath);
        Assert.Null(new AssetFieldView("gone.glb", "missing", true, false, false).FilePath);
    }

    [Theory]
    [InlineData(120f, 900f, 170f)] // short names: the minimum
    [InlineData(230f, 900f, 230f)] // the longest root fits
    [InlineData(800f, 900f, 360f)] // never more than two fifths
    [InlineData(230f, 300f, 150f)] // a narrow panel: half at most
    public void TheTreeColumnStartsWideEnoughForTheRoots(float widest, float panel, float expected) => Assert.Equal(expected, FormLayout.TreeWidth(widest, 170f, panel));

    [Fact]
    public void TheDialogSaysWhetherItNamesSomethingNewOrRenames()
    {
        using var rig = new ProjectRig();
        rig.Write("game/notes.txt", "n");
        rig.Write("game/art/inner.txt", "i");
        AssetBrowserModel browser = rig.Project.Browser;

        Assert.True(browser.BeginRename("res://notes.txt"));
        Assert.Equal("Rename file", browser.Prompt!.Title);
        Assert.Equal("Rename notes.txt in res://", browser.Prompt.Question);

        Assert.True(browser.BeginRename("res://art"));
        Assert.Equal("Rename folder", browser.Prompt!.Title);
        Assert.Equal("Rename art in res://", browser.Prompt.Question);

        Assert.True(browser.BeginNewFolder());
        Assert.StartsWith("New folder", browser.Prompt!.Title, StringComparison.Ordinal);
        Assert.Equal($"{browser.Prompt.Title} in res://", browser.Prompt.Question);
    }
}

/// <summary>The editor's font: the engine's own Inter, given to Dear ImGui.</summary>
[Collection("editor")]   // it makes an ImGui context, of which there is one at a time: with the other tests that do, in turn
public sealed unsafe class EditorFontTests
{
    [Fact]
    public void TheEditorWritesWithTheEnginesInterAndPicturesFitItsLines()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        byte[] inter = UiSystem.DefaultFontData();
        Assert.True(inter.Length > 100_000);
        using var host = new ImGuiHost();
        host.UseFont(inter, EditorApp.FontSize);

        host.BeginFrame(800, 600, 2f, 1f / 60f);
        float size = ImGui.GetFontSize();
        float narrow = IconUi.TextWidth("iiiiiiii");
        float wide = IconUi.TextWidth("WWWWWWWW");
        float gap = IconUi.TextWidth(IconUi.Gap(size));
        host.EndFrame();

        Assert.Equal(EditorApp.FontSize, size);
        Assert.True(narrow * 2f < wide, $"Inter is proportional (ImGui's built-in font is not): {narrow} and {wide}.");
        Assert.InRange(gap, size, size * 2f);
    }

    [Fact]
    public void BytesThatAreNoFontAreRefused()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        using var host = new ImGuiHost();

        Assert.Throws<ArgumentException>(() => host.UseFont([], EditorApp.FontSize));
        Assert.Throws<ArgumentException>(() => host.UseFont(new byte[4], EditorApp.FontSize));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.UseFont(UiSystem.DefaultFontData(), 0f));
    }
}
