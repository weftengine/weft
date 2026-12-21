using System;
using System.IO;
using System.Linq;
using Weft.Editor.Editing;
using Weft.Editor.Panels;
using Weft.Editor.Settings;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the editor writes of a folder of the machine (the project's as &lt;project&gt;, the home folder as ~), and the Project settings window that keeps its size and its fields where they are.</summary>
[Collection("editor")]
public sealed class PathDisplayTests
{
    private static string Home => OperatingSystem.IsWindows() ? "C:/Users/ada" : "/home/ada";

    private static T WithHome<T>(Func<T> body)
    {
        string before = DisplayPath.HomeFolder;
        DisplayPath.HomeFolder = Home;
        try
        {
            return body();
        }
        finally
        {
            DisplayPath.HomeFolder = before;
        }
    }

    [Fact]
    public void TheProjectsFolderIsWrittenAsProjectAndTheHomeFolderAsATilde()
    {
        Assert.Equal("<project>/scenes/a.wscn", WithHome(() => DisplayPath.Of($"{Home}/games/farm/scenes/a.wscn", $"{Home}/games/farm")));
        Assert.Equal("~/.local/share/Acme/farm", WithHome(() => DisplayPath.Of($"{Home}/.local/share/Acme/farm")));
        Assert.Equal("<project>", WithHome(() => DisplayPath.Of($"{Home}/games/farm/", $"{Home}/games/farm")).TrimEnd('/'));
    }

    [Fact]
    public void AFolderIsReplacedAsAWholeNameAndInsideASentence()
    {
        Assert.Equal("The export is in ~/out, and <project>/x is the game.", WithHome(() => DisplayPath.Of($"The export is in {Home}/out, and {Home}/g/x is the game.", $"{Home}/g")));
        Assert.Equal("ends at ~.", WithHome(() => DisplayPath.Of($"ends at {Home}.")));

        // Another folder that starts with the same letters, or holds the name deeper in a path, is not the home folder.
        Assert.Equal($"{Home}el/x", WithHome(() => DisplayPath.Of($"{Home}el/x")));
        Assert.Equal($"/mnt{Home}/x", WithHome(() => DisplayPath.Of($"/mnt{Home}/x")));
        Assert.Equal("/tmp/demo/mygame", WithHome(() => DisplayPath.Of("/tmp/demo/mygame", "/tmp/demo/other")));
    }

    [Fact]
    public void NothingIsHiddenWhenTheFolderIsNotKnownOrIsTheRoot()
    {
        string before = DisplayPath.HomeFolder;
        DisplayPath.HomeFolder = "";
        try
        {
            Assert.Equal("/a/b", DisplayPath.Of("/a/b"));
            Assert.Equal("/a/b", DisplayPath.Of("/a/b", "/"));
            Assert.Equal("/a/b", DisplayPath.Of("/a/b", ""));
        }
        finally
        {
            DisplayPath.HomeFolder = before;
        }
    }

    [Fact]
    public void TheSettingsViewNamesThePlayersFolderWithoutTheHomeFolder()
    {
        using var rig = new ProjectRig();
        GameSettingsForm form = rig.Project.GameSettings;
        _ = form.Set("name", "farm");
        _ = form.Set("organization", "Acme");
        Assert.NotNull(form.PlayerFolder);

        // Whatever folder the machine keeps the player's files under counts as the home folder here: it is not shown, and the name of the folder still is.
        string saved = DisplayPath.HomeFolder;
        DisplayPath.HomeFolder = Path.GetDirectoryName(Path.GetDirectoryName(form.PlayerFolder!.TrimEnd('/', '\\')))!.Replace('\\', '/');
        try
        {
            var ui = new FakeInspectorUi();
            rig.Project.Catalog.Refresh();
            new GameSettingsView().DrawBody(ui, form, rig.Project.Catalog, rig.Project.AssetsVersion);
            string line = ui.Texts.Single(t => t.Contains("the player's files go in", StringComparison.Ordinal));
            Assert.DoesNotContain(DisplayPath.HomeFolder, line, StringComparison.Ordinal);
            Assert.Contains("~", line, StringComparison.Ordinal);
            Assert.Contains("farm", line, StringComparison.Ordinal);
        }
        finally
        {
            DisplayPath.HomeFolder = saved;
        }
    }

    [Fact]
    public void TheFieldsTakeTheSameRoomWhateverTheyHaveToSay()
    {
        using var rig = new ProjectRig();
        GameSettingsForm form = rig.Project.GameSettings;
        rig.Project.Catalog.Refresh();
        var view = new GameSettingsView();

        int Lines(Action change)
        {
            change();
            var ui = new FakeInspectorUi();
            view.DrawBody(ui, form, rig.Project.Catalog, rig.Project.AssetsVersion);
            return ui.Texts.Count + ui.Errors.Count;
        }

        // A message that comes (the organization is empty), one that goes, a default that shows and one that does not, a range and a bad range: the lines drawn stay the same.
        int empty = Lines(() => { _ = form.Set("name", "farm"); _ = form.Set("organization", ""); });
        int filled = Lines(() => _ = form.Set("organization", "Acme"));
        int range = Lines(() => _ = form.Set("engine", ">=0.1"));
        int broken = Lines(() => _ = form.Set("engine", "not a range"));
        int executable = Lines(() => { _ = form.Set("engine", ""); _ = form.Set("executable", "game"); });
        Assert.Equal(empty, filled);
        Assert.Equal(empty, range);
        Assert.Equal(empty, broken);
        Assert.Equal(empty, executable);
    }

    [Fact]
    public void TheSettingsWindowFitsTheEditorsWindowAndNeverGrowsPastIt()
    {
        // At the size the editor opens on a 1080p screen, on a 900-pixel one, and on a 720p one: at most 80% of the height and 90% of the width, and the default size is inside that.
        foreach ((float w, float h) in new[] { (1600f, 900f), (1280f, 720f), (1216f, 684f), (1920f, 1080f), (800f, 500f) })
        {
            var (maxWidth, maxHeight) = ProjectSettingsWindow.Limits(w, h);
            var (width, height) = ProjectSettingsWindow.DefaultSize(w, h);
            Assert.True(maxHeight <= h * 0.8f + 0.01f && maxWidth <= w * 0.9f + 0.01f);
            Assert.True(height <= maxHeight && width <= maxWidth);
            Assert.True(height <= 640f && width <= 640f);
        }

        // On a 900-pixel window it opens whole, at 640; on a small one it is what fits.
        Assert.Equal((640f, 640f), ProjectSettingsWindow.DefaultSize(1600f, 900f));
        Assert.Equal(576f, ProjectSettingsWindow.DefaultSize(1280f, 720f).Height, 0.01f);
    }
}
