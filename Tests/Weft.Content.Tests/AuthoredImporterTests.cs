using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>An importer takes an authored asset (a visual shader: its UID is in its file, it has no <c>.wimp</c>): what the import writes into the file must not make the asset out of date.</summary>
public sealed class AuthoredImporterTests : IDisposable
{
    /// <summary>Makes an artifact from every <c>.vshd</c> file, the way the shader importer does for a visual shader.</summary>
    private sealed class GraphImporter : IAssetImporter
    {
        public string Name => "graph";

        public IReadOnlyList<string> Extensions { get; } = [".vshd"];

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

    private static string Graph(string? uid, string node = "a") => $"<VisualShader version=\"1\"{(uid is null ? "" : $" uid=\"{uid}\"")}><Node id=\"{node}\"/></VisualShader>";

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
        Write("graphs/water.vshd", Graph(null));

        ImportReport report = Importer().Run();

        Assert.True(report.Success);
        Assert.False(AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.vshd"))).IsNone);   // the import wrote the UID into the file
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water.vshd"));
        Assert.Empty(Importer().Run().Imported);                                                                              // and nothing is imported a second time
    }

    [Fact]
    public void ACopyOfAGraphIsUpToDateRightAfterTheImportThatGaveItANewUid()
    {
        string text = Graph(Uid);
        Write("graphs/water.vshd", text);
        Write("graphs/water2.vshd", text);        // copied in a file manager: the same UID

        ImportReport report = Importer().Run();

        Assert.True(report.Success);
        Assert.Single(report.Reassigned);
        Assert.NotEqual(
            AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.vshd"))),
            AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water2.vshd"))));
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water.vshd"));
        Assert.Equal(AssetStatus.UpToDate, Importer().StatusOf("graphs/water2.vshd"));
        Assert.Empty(Importer().Run().Imported);
    }

    [Fact]
    public void AnEditToTheGraphIsStillAChange()
    {
        Write("graphs/water.vshd", Graph(null));
        _ = Importer().Run();
        string uid = AuthoredAssets.ReadUid(File.ReadAllBytes(Path.Combine(_folder.Root, "graphs", "water.vshd"))).ToString();

        Write("graphs/water.vshd", Graph(uid, node: "b"));

        Assert.Equal(AssetStatus.Stale, Importer().StatusOf("graphs/water.vshd"));
    }

    [Fact]
    public void ReimportingAGraphKeepsItsRowInTheProjectsUidList()
    {
        Write("graphs/water.vshd", Graph(Uid));
        _ = Importer().Run();
        Assert.True(AssetDatabase.Load(_files).ContainsKey("res://graphs/water.vshd"));

        ImportReport report = Importer().Reimport("graphs/water.vshd");

        Assert.True(report.Success);
        Assert.Equal(Uid, AssetDatabase.Load(_files)["res://graphs/water.vshd"].ToString());
    }
}
