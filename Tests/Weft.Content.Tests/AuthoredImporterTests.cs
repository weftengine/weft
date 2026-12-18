using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>An importer takes an authored asset (a material graph: its UID is in its file, it has no <c>.wimp</c>): what the import writes into the file must not make the asset out of date.</summary>
public sealed class AuthoredImporterTests : IDisposable
{
    /// <summary>Makes an artifact from every <c>.wgph</c> file, the way the shader importer does for a material graph.</summary>
    private sealed class GraphImporter : IAssetImporter
    {
        public string Name => "graph";

        public IReadOnlyList<string> Extensions { get; } = [".wgph"];

        public string Fingerprint => "1";

        public ImportResult? Import(ImportContext context) => new(Encoding.UTF8.GetBytes("artifact"), ".wshd");
    }

    private const string Uid = "uid://aaaaaaaaaaaaa";

    private readonly TempFolder _folder = new();
    private readonly VirtualFileSystem _files = new();
    private readonly IAssetImporter[] _importers = [new GraphImporter()];

    public AuthoredImporterTests()
    {
        _files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
    }

    public void Dispose() => _folder.Dispose();

    private static string Graph(string? uid, string node = "a") => $"<Graph version=\"1\" kind=\"material\"{(uid is null ? "" : $" uid=\"{uid}\"")}><Node id=\"{node}\"/></Graph>";

    private void Write(string relative, string text)
    {
        string full = Path.Combine(_folder.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private AssetImporter Importer() => new(_files, _importers);

    [Fact]
    public void AGraphThatHadNoUidIsUpToDateRightAfterTheImportThatGaveItOne()
    {
        Write("graphs/water.wgph", Graph(null));

        ImportReport report = Importer().Run();

        Assert.True(report.Success);
        Assert.False(AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.wgph"))).IsNone);   // the import wrote the UID into the file
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water.wgph"));
        Assert.Empty(Importer().Run().Imported);                                                                              // and nothing is imported a second time
    }

    [Fact]
    public void ACopyOfAGraphIsUpToDateRightAfterTheImportThatGaveItANewUid()
    {
        string text = Graph(Uid);
        Write("graphs/water.wgph", text);
        Write("graphs/water2.wgph", text);        // copied in a file manager: the same UID

        ImportReport report = Importer().Run();

        Assert.True(report.Success);
        Assert.Single(report.Reassigned);
        Assert.NotEqual(
            AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.wgph"))),
            AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water2.wgph"))));
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water.wgph"));
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water2.wgph"));
        Assert.Empty(Importer().Run().Imported);
    }

    [Fact]
    public void AnEditToTheGraphIsStillAChange()
    {
        Write("graphs/water.wgph", Graph(null));
        _ = Importer().Run();
        string uid = AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.wgph"))).ToString();

        Write("graphs/water.wgph", Graph(uid, node: "b"));

        Assert.Equal(AssetStatus.Stale, Importer().StatusOf("graphs/water.wgph"));
    }

    [Fact]
    public void ReimportingAGraphKeepsItsRowInTheProjectsUidList()
    {
        Write("graphs/water.wgph", Graph(Uid));
        _ = Importer().Run();
        Assert.True(AssetDatabase.Load(_files).ContainsKey("res://graphs/water.wgph"));

        ImportReport report = Importer().Reimport("graphs/water.wgph");

        Assert.True(report.Success);
        Assert.Equal(Uid, AssetDatabase.Load(_files)["res://graphs/water.wgph"].ToString());
    }
}
