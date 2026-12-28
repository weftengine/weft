using System;
using System.IO;
using System.Linq;
using Weft.Content.Packages;
using Weft.Editor.Editing;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>New project: what is asked, and the folder made from the answers.</summary>
[Collection("editor")]
public sealed class NewProjectTests
{
    [Fact]
    public void ANewProjectOpensWithItsSceneAndAPackageForScripts()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-new-" + Guid.NewGuid().ToString("N"));
        using var cleanup = new Cleanup(root);
        var model = new NewProjectModel { Name = " Tom & Jerry's 2nd Game ", Organization = "A <small> studio", Place = Path.Combine(root, "new") };
        Assert.Null(model.Problem);
        Assert.Equal("tom_jerry_s_2nd_game", model.PackageId);

        Assert.True(model.TryCreate(out string? error), error);
        Assert.Equal(Path.Combine(root, "new", "Tom & Jerry's 2nd Game"), model.Folder);
        Assert.Null(ProjectHost.CheckGameFolder(model.Folder));
        GameManifest manifest = GameManifest.Load(model.Folder, out var problems)!;
        Assert.Empty(problems);
        Assert.Equal(("Tom & Jerry's 2nd Game", "A <small> studio", NewProjectModel.ScenePath), (manifest.Name, manifest.Organization, manifest.EntryScene));

        using var host = new ProjectHost();
        Assert.True(host.TryOpen(model.Folder, Path.Combine(root, "user"), out error), error);
        EditorProject project = host.Current!;
        string scene = project.StartScenePath(null)!;
        Assert.True(project.TryOpenScene(scene, out error), error);
        Assert.Equal(["Camera", "Sky", "Sun"], project.World.UserEntities().Select(e => project.World.GetName(e)!).Order());
        Assert.False(project.SceneDirty);
        Assert.Contains("tom_jerry_s_2nd_game", project.Browser.WritablePackages());
        Assert.True(project.Play(), project.PlayError);
        project.Stop();

        // Once is enough: what is there is never written over.
        Assert.Contains("is there already", model.Problem, StringComparison.Ordinal);
        Assert.False(model.TryCreate(out _));
    }

    private sealed class Cleanup(string folder) : IDisposable
    {
        public void Dispose() => Directory.Delete(folder, recursive: true);
    }

    [Theory]
    [InlineData("", "me", "name")]
    [InlineData("a/b", "me", "name of a folder")]
    [InlineData("a:b", "me", "name of a folder")]
    [InlineData("Game", " ", "who makes")]
    public void WhatCannotBeMadeSaysWhy(string name, string organization, string expected) =>
        Assert.Contains(expected, new NewProjectModel { Name = name, Organization = organization, Place = Path.GetTempPath() }.Problem, StringComparison.Ordinal);

    [Fact]
    public void ThePlaceHasToBeAFullPathAndTheFolderFree()
    {
        Assert.Contains("Choose the folder", new NewProjectModel { Place = "games" }.Problem, StringComparison.Ordinal);
        Assert.Contains("Choose the folder", new NewProjectModel().Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Été 3000", "t_3000")]
    [InlineData("日本", "my_game")]
    [InlineData("42", null)]
    [InlineData("core", null)]
    public void AnyNameMakesAPackageTheEngineTakes(string name, string? expected)
    {
        string id = new NewProjectModel { Name = name }.PackageId;
        if (expected is not null)
        {
            Assert.Equal(expected, id);
        }

        Assert.True(PackageManifest.TryParse(Weft.Editor.Assets.PackagePrompt.ManifestText(id), PackageManifest.FileName, out _, out var problems), string.Join("; ", problems));
    }
}
