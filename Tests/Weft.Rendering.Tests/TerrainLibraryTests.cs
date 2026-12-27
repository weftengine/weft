using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Terrain;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Tests;
using Xunit;
using Entity = Weft.Reflection.Entity;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Rendering.Tests;

/// <summary>The terrains of a session by their ids: what scripts ask of the ground, what a changed file reads again, and what saving leaves on the disk when it fails. No GPU.</summary>
public sealed class TerrainLibraryTests : IDisposable
{
    private const string Ground = "res://ground.wter";
    private const string Rock = "res://rock.wmat";

    private readonly string _folder = Directory.CreateTempSubdirectory("weft-terrain-library").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly RefusingSource _source;
    private readonly TerrainLibrary _library;

    public TerrainLibraryTests()
    {
        _source = new RefusingSource(new DirectorySource(_folder, writable: true));
        _files.Mount("res://", _source);
        _library = new TerrainLibrary(_files, new ContentLoader(_files));
        var asset = new TerrainAsset { Uid = AssetUid.New(), HeightsFile = "ground.heights.png", Size = 64f, Samples = 129, MinHeight = 0f, MaxHeight = 40f, Layers = [new TerrainLayer(AssetRef.FromPath(Rock), 4f)] };
        _files.WriteAllText(Ground, asset.ToXml());
        _files.WriteAllText(Rock, "<Material version=\"1\"/>");
        _files.WriteAllBytes("res://ground.heights.png", Png16.Encode(129, 129, TerrainData.Flat(asset, 10f).Heights));
    }

    public void Dispose()
    {
        _library.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>The files of a folder, but no file whose name has <see cref="Refused"/> in it is written: a full disk.</summary>
    private sealed class RefusingSource(DirectorySource inner) : IFileSource
    {
        public string? Refused { get; set; }

        public string Description => inner.Description;

        public bool CanWrite => true;

        public FileKind Kind(string path) => inner.Kind(path);

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public Stream OpenRead(string path) => inner.OpenRead(path);

        public void List(string directory, List<(string Name, FileKind Kind)> into) => inner.List(directory, into);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
        {
            if (Refused is { } refused && path.Contains(refused, StringComparison.Ordinal))
            {
                throw new IOException("No space left on device");
            }

            inner.WriteAllBytes(path, bytes);
        }
    }

    [Fact]
    public void AMapThatIsNotWrittenLeavesADocumentThatStillLoads()
    {
        uint id = _library.Load(Ground);
        TerrainData data = _library.Find(id)!;
        data.EnsureSplatMap(0, 64, "ground");
        data.SetSplat(0, new TerrainRect(0, 0, 1, 1), [1, 2, 3, 4]);
        _source.Refused = "splat";

        Assert.Throws<IOException>(() => _library.Save(Ground));

        Assert.True(data.IsModified);           // it is still to be saved
        Assert.Equal(10f, TerrainData.Load(_files, Ground).HeightAt(5f, 5f), 0.01f);

        _source.Refused = null;
        IReadOnlyList<string> written = _library.Save(Ground);
        Assert.Contains(Ground, written);
        Assert.False(data.IsModified);
        Assert.Single(TerrainData.Load(_files, Ground).Splats);
    }

    [Fact]
    public void AChangedMaterialKeepsTheGroundAndIsLookedUpAgain()
    {
        uint id = _library.Load(Ground);
        TerrainData data = _library.Find(id)!;
        uint revision = _library.RevisionOf(id);
        uint materials = _library.MaterialsRevisionOf(id);

        Assert.True(_library.Reload(Rock));
        Assert.Same(data, _library.Find(id));
        Assert.Equal(revision, _library.RevisionOf(id));                   // what the physics body is made from
        Assert.NotEqual(materials, _library.MaterialsRevisionOf(id));

        materials = _library.MaterialsRevisionOf(id);
        Assert.True(_library.Reload("res://ground.heights.png"));
        Assert.NotSame(data, _library.Find(id));
        Assert.NotEqual(revision, _library.RevisionOf(id));
        Assert.NotEqual(materials, _library.MaterialsRevisionOf(id));
        Assert.False(_library.Reload("res://other.png"));
    }

    [Fact]
    public void AskingForTheGroundMakesNoGarbageAndAPlaceThatIsNoneHasNone()
    {
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        using var world = new World();
        _library.World = world;
        Entity ground = world.CreateEntity("ground");
        world.Set(ground, Transform.At(new Double3(100, 5, 0)));
        world.Set(ground, new Terrain { Asset = _library.Load(Ground) });

        Assert.Equal(15.0, _library.HeightAt(110, 10)!.Value, 0.01);
        Assert.Null(_library.HeightAt(10, 10));
        Assert.Null(_library.HeightAt(double.NaN, 10));
        Assert.Null(_library.NormalAt(110, double.NaN));
        Assert.Null(_library.LayerAt(double.PositiveInfinity, 10).Layer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _library.HeightAt(110, 10);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1000);

        // Another world (the editor's play mode): the question is about that one.
        using var other = new World();
        _library.World = other;
        Assert.Null(_library.HeightAt(110, 10));
        _library.World = world;
        Assert.NotNull(_library.HeightAt(110, 10));
    }
}
