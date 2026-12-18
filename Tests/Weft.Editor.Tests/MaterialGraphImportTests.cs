using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A material graph is imported (its compiled artifact is what an export packs): the editor keeps it imported when the graph is saved, with no import to ask for by hand.</summary>
[Collection("editor")]
public sealed class MaterialGraphImportTests
{
    [Fact]
    public void AGraphSavedInTheEditorIsImportedAgainByTheReloaderAndIsNotStale()
    {
        NativeRequirements.Require(typeof(Weft.Native.Slang.Slang).Assembly, "slang_c");
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        var seen = new List<string>();
        project.Session.Reloader!.DocumentsChanged += seen.AddRange;
        GraphDocument graph = MaterialGraphRegistry.CreateDefaultGraph(AssetUid.New());
        rig.Write("game/graphs/g.wgph", graph.ToXml());
        WaitFor(project, seen, "res://graphs/g.wgph");                      // the editor noticed the new file (the project is not imported yet: nothing to import into)
        ImportedProject.Mark(project);
        var importer = new AssetImporter(project.Session.Files!, project.Importers);
        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("graphs/g.wgph"));
        string artifact = Path.Combine(rig.Root, "game", "imported", "graphs", "g.wgph.wshd");
        Assert.True(File.Exists(artifact));
        byte[] before = File.ReadAllBytes(artifact);

        // The graph panel saves the graph with a node moved: the graph compiles to the same Slang, but the file is not what it was.
        seen.Clear();
        string xml = graph.ToXml();
        string moved = System.Text.RegularExpressions.Regex.Replace(xml, "(<Node [^>]*?\\bx=\")([^\"]*)\"", m => m.Groups[1].Value + (float.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) + 40f).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(5));
        Assert.NotEqual(xml, moved);
        rig.Write("game/graphs/g.wgph", moved);
        WaitFor(project, seen, "res://graphs/g.wgph");

        Assert.Equal(AssetStatus.UpToDate, importer.StatusOf("graphs/g.wgph"));
        Assert.Equal(before, File.ReadAllBytes(artifact));                  // the same shader: the artifact is the same
    }

    private static void WaitFor(EditorProject project, List<string> seen, string path)
    {
        DateTime until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!seen.Contains(path) && DateTime.UtcNow < until)
        {
            Thread.Sleep(100);
            project.Update(0f);
        }

        Assert.Contains(path, seen);
    }
}
