using System;
using System.IO;
using System.Linq;
using Weft.Content.Packages;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Editor.Assets;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>New package, and the script that has to be in one: the question asked in a folder that is not a package, the package's folder and manifest, and the packages being read again without a restart.</summary>
[Collection("editor")]
public sealed class PackageCreationTests
{
    private static string GameFile(ProjectRig rig, string relative) => Path.Combine(rig.Root, "game", relative);

    [Fact]
    public void AScriptAskedForInTheGameRootAsksWhichPackageAndMakesNothingYet()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Equal("res://", browser.Folder);
        Assert.True(browser.NeedsPackage(AssetTemplates.Find("script")!));
        Assert.False(browser.NeedsPackage(AssetTemplates.Find("material")!));

        Assert.Null(browser.Create(AssetTemplates.Find("script")!));
        PackageChoice question = Assert.IsType<PackageChoice>(browser.PackageQuestion);
        Assert.Equal(["scene"], question.Packages);
        Assert.Null(browser.Prompt);
        Assert.False(File.Exists(GameFile(rig, "New Script.luau")));

        // The package chosen is where the script is made, selected and open for renaming.
        Assert.Equal("mod://scene/New Script.luau", question.Choose("scene"));
        Assert.True(File.Exists(GameFile(rig, "packages/scene/New Script.luau")));
        Assert.Null(browser.PackageQuestion);
        Assert.Equal("mod://scene", browser.Folder);
    }

    [Fact]
    public void AScriptInAPackageIsMadeAtOnce()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.True(browser.Navigate("mod://scene"));
        Assert.Equal("scene", browser.PackageOf(browser.Folder));

        Assert.NotNull(browser.Create(AssetTemplates.Find("script")!));
        Assert.Null(browser.PackageQuestion);
        Assert.True(File.Exists(GameFile(rig, "packages/scene/New Script.luau")));
    }

    [Fact]
    public void AFolderThatIsNotAPackageAsksEvenInsideTheGame()
    {
        using var rig = new ProjectRig();
        rig.Write("game/scripts/a.txt", "x");
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.True(browser.Navigate("res://scripts"));
        Assert.Null(browser.PackageOf("res://scripts"));
        Assert.Equal("scene", browser.PackageOf("res://packages/scene"));
        Assert.Equal("scene", browser.PackageOf("res://packages/scene/sub/x.luau"));
        Assert.Equal("scene", browser.PackageOf("mod://scene/x.luau"));

        Assert.False(browser.BeginNew(AssetTemplates.Find("script")!));
        Assert.NotNull(browser.PackageQuestion);
        browser.CancelPackageQuestion();
        Assert.Null(browser.PackageQuestion);
        Assert.False(File.Exists(GameFile(rig, "scripts/New Script.luau")));
    }

    [Fact]
    public void ANewPackageIsAFolderWithAMinimalManifestAndIsLoadedAtOnce()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        object before = rig.Project.Session;
        Assert.DoesNotContain("mod://garden", browser.Roots);

        Assert.True(browser.BeginNewPackage());
        PackagePrompt prompt = Assert.IsType<PackagePrompt>(browser.NewPackagePrompt);
        Assert.Equal("my_package", prompt.Text);
        Assert.Null(prompt.Problem);
        prompt.Text = " garden_game ";
        Assert.Equal("garden_game", prompt.Id);

        Assert.Equal("garden_game", browser.AcceptNewPackage());
        Assert.Null(browser.NewPackagePrompt);

        string manifest = File.ReadAllText(GameFile(rig, "packages/garden_game/mod.wmod"));
        Assert.Equal("<Mod id=\"garden_game\" name=\"Garden Game\" version=\"0.1.0\"/>\n", manifest);
        Assert.True(PackageManifest.TryParse(manifest, "mod.wmod", out PackageManifest? parsed, out _));
        Assert.Equal("garden_game", parsed!.Id);

        // Loaded without a restart: a new session read the packages, the package is a root and its folder is shown.
        Assert.NotSame(before, rig.Project.Session);
        Assert.Contains("mod://garden_game", browser.Roots);
        Assert.Equal("mod://garden_game", browser.Folder);
        Assert.Contains("garden_game", browser.WritablePackages());
        Assert.Contains("scene", browser.WritablePackages());
    }

    [Fact]
    public void AScriptMadeInANewPackageFromTheQuestionIsABehaviourWithoutARestart()
    {
        using var rig = new InspectorRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Null(browser.Create(AssetTemplates.Find("script")!));
        Assert.True(browser.PackageQuestion!.NewPackage());
        Assert.Null(browser.PackageQuestion);
        browser.NewPackagePrompt!.Text = "garden";

        Assert.Equal("garden", browser.AcceptNewPackage());
        Assert.True(File.Exists(Path.Combine(rig.Root, "game", "packages", "garden", "New Script.luau")));
        Assert.Equal(["mod://garden/New Script.luau"], browser.Selected);

        // The template is a working behaviour: the package's component is named after the package and the file.
        browser.Prompt!.Text = "spin";
        Assert.True(browser.AcceptRename());
        Entity e = rig.World.CreateEntity("e");
        rig.Select([e]);
        Assert.True(rig.Editor.AddBehaviour([e], "res://packages/garden/spin.luau", out string? error), error);
        ComponentInfo info = rig.World.GetComponentInfo(rig.World.FindComponent("GardenSpin"))!;
        Assert.True(info.IsBehaviour);
        Assert.Contains("mod://garden/spin.luau", rig.Editor.BehaviourFiles(""));
    }

    [Fact]
    public void AGameWithNoPackageOffersNoneAndStillMakesTheFirstOne()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-editor-" + Guid.NewGuid().ToString("N"));
        string game = Path.Combine(root, "game");
        Directory.CreateDirectory(game);
        try
        {
            using var project = new EditorProject(game, Path.Combine(root, "user"));
            AssetBrowserModel browser = project.Browser;
            Assert.Empty(browser.WritablePackages());

            Assert.Null(browser.Create(AssetTemplates.Find("script")!));
            Assert.Empty(browser.PackageQuestion!.Packages);
            Assert.Contains("none yet", browser.PackageQuestion.Question, StringComparison.Ordinal);

            Assert.True(browser.PackageQuestion.NewPackage());
            browser.NewPackagePrompt!.Text = "mygame";
            Assert.Equal("mygame", browser.AcceptNewPackage());
            Assert.True(File.Exists(Path.Combine(game, "packages", "mygame", "mod.wmod")));
            Assert.True(File.Exists(Path.Combine(game, "packages", "mygame", "New Script.luau")));
            Assert.Contains("mod://mygame", browser.Roots);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary folder is not a failure.
            }
        }
    }

    [Fact]
    public void ThePackageIdIsCheckedLikeTheManifestReaderChecksIt()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.Equal("Type an id.", browser.PackageIdProblem(""));
        Assert.Contains("lowercase", browser.PackageIdProblem("Garden"), StringComparison.Ordinal);
        Assert.Contains("lowercase", browser.PackageIdProblem("my game"), StringComparison.Ordinal);
        Assert.Contains("lowercase", browser.PackageIdProblem("../x"), StringComparison.Ordinal);
        Assert.Contains("lowercase", browser.PackageIdProblem(new string('a', 65)), StringComparison.Ordinal);
        Assert.Contains("engine", browser.PackageIdProblem("engine"), StringComparison.Ordinal);   // a name the engine uses
        Assert.Contains("already", browser.PackageIdProblem("scene"), StringComparison.Ordinal);
        Assert.Null(browser.PackageIdProblem("garden_2"));

        // A bad id is refused by the question and nothing is made.
        Assert.True(browser.BeginNewPackage());
        browser.NewPackagePrompt!.Text = "Bad Name";
        Assert.Null(browser.AcceptNewPackage());
        Assert.NotEmpty(browser.Notice);
        Assert.False(Directory.Exists(GameFile(rig, "packages/Bad Name")));
        browser.CancelNewPackage();
        Assert.Null(browser.NewPackagePrompt);
    }

    [Fact]
    public void TheSuggestedIdIsOneNothingHas()
    {
        using var rig = new ProjectRig();
        rig.Write("game/packages/my_package/mod.wmod", "<Mod id=\"my_package\" version=\"1.0.0\"/>");
        rig.Project.Browser.Invalidate();
        Assert.True(rig.Project.Browser.BeginNewPackage());
        Assert.Equal("my_package_2", rig.Project.Browser.NewPackagePrompt!.Text);
    }

    [Fact]
    public void ReadingThePackagesAgainKeepsTheSceneItsIdsTheSelectionAndTheHistory()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        Entity a = project.CreateEmpty();
        Entity b = project.CreateEmpty();
        project.Selected.Set([a, b], b);
        bool dirty = project.SceneDirty;
        int steps = project.History.Steps.Count;
        Assert.True(steps > 0);

        Assert.True(project.TryReloadPackages(out string? error), error);

        Assert.True(project.World.IsAlive(a) && project.World.IsAlive(b));
        Assert.Equal([a, b], project.Selected.Items);
        Assert.Equal(b, project.Selected.Active);
        Assert.Equal(steps, project.History.Steps.Count);
        Assert.Equal(dirty, project.SceneDirty);
        project.History.Undo();
        Assert.False(project.World.IsAlive(b));
    }

    [Fact]
    public void NoPackageIsMadeOrReadWhileTheGameRuns()
    {
        using var rig = new ProjectRig();
        AssetBrowserModel browser = rig.Project.Browser;
        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        try
        {
            Assert.False(browser.BeginNewPackage());
            Assert.Contains("Stop the game", browser.Notice, StringComparison.Ordinal);
            Assert.False(rig.Project.TryReloadPackages(out string? error));
            Assert.Contains("Stop the game", error, StringComparison.Ordinal);
        }
        finally
        {
            rig.Project.Stop();
        }
    }
}
