using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Textures;
using Weft.Core.Graphics;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>A model's textures are imported a few at a time: the same files whatever the number of jobs, what the jobs may hold, the order they start in, what a failure does, and the progress they report.</summary>
public class ParallelImportTests
{
    private const int TextureCount = 7;

    private static byte[] Gradient(int width, int height, int seed)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                rgba[i] = (byte)((x * 4 + seed * 31) & 255);
                rgba[i + 1] = (byte)((y * 3 + seed * 17 + (x * y >> 4)) & 255);
                rgba[i + 2] = (byte)((x ^ y) * 5 + seed);
                rgba[i + 3] = 255;
            }
        }

        return rgba;
    }

    /// <summary>A model of <see cref="TextureCount"/> materials, each with a base colour image in a file of its own (a PNG next to the glTF) and the last one a normal map too.</summary>
    private static void WriteModel(ModelSubAssetTests.Project project, string maxSize = "")
    {
        string images = string.Join(',', Enumerable.Range(0, TextureCount + 1).Select(i => $"{{\"uri\":\"tex{i}.png\"}}"));
        string textures = string.Join(',', Enumerable.Range(0, TextureCount + 1).Select(i => $"{{\"source\":{i}}}"));
        string materials = string.Join(',', Enumerable.Range(0, TextureCount).Select(i => $"{{\"name\":\"m{i}\",\"pbrMetallicRoughness\":{{\"baseColorTexture\":{{\"index\":{i}}}}}" + (i == TextureCount - 1 ? $",\"normalTexture\":{{\"index\":{TextureCount}}}" : "") + "}"));
        var builder = new GltfBuilder { Images = "[" + images + "]", Textures = "[" + textures + "]", Materials = "[" + materials + "]" };
        for (int i = 0; i < TextureCount; i++)
        {
            builder.AddMesh(GltfBuilder.Quad, indices: [0, 1, 2, 0, 2, 3], normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], uvs: [Vector2.Zero, Vector2.UnitX, Vector2.One, Vector2.UnitY], material: i);
        }

        builder.Nodes = "[" + string.Join(',', Enumerable.Range(0, TextureCount).Select(i => $"{{\"mesh\":{i}}}")) + "]";
        builder.Scenes = "[{\"nodes\":[" + string.Join(',', Enumerable.Range(0, TextureCount)) + "]}]";
        project.Write("models/set.gltf", builder.ToBytes());
        for (int i = 0; i <= TextureCount; i++)
        {
            project.Write($"models/tex{i}.png", Png.Encode(64 + i * 8, 48, Gradient(64 + i * 8, 48, i)));
        }

        if (maxSize.Length > 0)
        {
            project.Write("models/set.gltf.wimp", $"<Import maxSize=\"{maxSize}\"/>");
        }
    }

    private static AssetImporter ImporterOf(ModelSubAssetTests.Project project, ImportParallelism parallelism) =>
        new(project.Files, [new ModelImporter(parallelism), new ImageImporter()]);

    private static Dictionary<string, byte[]> ImportedFiles(ModelSubAssetTests.Project project) =>
        Directory.EnumerateFiles(Path.Combine(project.Root, "imported"), "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(project.Root, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);

    // ---- The files do not depend on how they were made ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("32")]
    public void TheFilesAreTheSameBytesWithOneJobAndWithEight(string maxSize)
    {
        using var serial = new ModelSubAssetTests.Project();
        using var parallel = new ModelSubAssetTests.Project();
        WriteModel(serial, maxSize);
        Assert.True(ImporterOf(serial, new ImportParallelism(1, ImportParallelism.DefaultMemoryBudget)).Run().Success);

        // The sidecar is what has the UIDs the files carry: the second import starts from the first one's, so that the files can be compared.
        WriteModel(parallel, maxSize);
        parallel.Write("models/set.gltf.wimp", serial.Read("models/set.gltf.wimp"));
        ImportReport report = ImporterOf(parallel, new ImportParallelism(8, ImportParallelism.DefaultMemoryBudget)).Run();

        Assert.True(report.Success, string.Join("; ", report.Failed.Select(f => f.Message)));
        Dictionary<string, byte[]> expected = ImportedFiles(serial);
        Dictionary<string, byte[]> actual = ImportedFiles(parallel);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        Assert.True(expected.Count > TextureCount, "the textures, the materials, the model and the index");
        foreach ((string path, byte[] bytes) in expected)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(actual[path]), $"{path} is not the same bytes");
        }
    }

    [Fact]
    public void TheMemoryTheJobsMayHoldDoesNotChangeTheFilesEither()
    {
        using var roomy = new ModelSubAssetTests.Project();
        using var tight = new ModelSubAssetTests.Project();
        WriteModel(roomy);
        Assert.True(ImporterOf(roomy, ImportParallelism.Default).Run().Success);
        WriteModel(tight);
        tight.Write("models/set.gltf.wimp", roomy.Read("models/set.gltf.wimp"));

        Assert.True(ImporterOf(tight, new ImportParallelism(4, 1)).Run().Success); // every job needs more than the whole budget: one at a time

        Dictionary<string, byte[]> expected = ImportedFiles(roomy);
        Dictionary<string, byte[]> actual = ImportedFiles(tight);
        foreach ((string path, byte[] bytes) in expected)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(actual[path]), $"{path} is not the same bytes");
        }
    }

    [Fact]
    public void ATextureIsTheBytesTheEncoderMakesOfTheDecodedImage()
    {
        // What the import makes of an image is what decoding it with ImageDecoder.Decode and encoding that with BasisEncoder.Encode makes: the memory the importer saves is not a different picture.
        using var project = new ModelSubAssetTests.Project();
        WriteModel(project, "32");
        ImportReport report = ImporterOf(project, ImportParallelism.Default).Run();
        Assert.True(report.Success, string.Join("; ", report.Failed.Select(f => f.Message)));

        for (int i = 0; i < TextureCount; i++)
        {
            TextureData decoded = ImageDecoder.Decode("t", project.Read($"models/tex{i}.png"), srgb: true, SamplerData.Default, generateMips: true, maxSize: 32);
            WtexFile expected = WtexFile.Read(WtexFile.FromKtx2("t", BasisEncoder.Encode(decoded, normalMap: false), new WtexSettings { Sampler = decoded.Sampler }), "t");
            WtexFile imported = WtexFile.Read(project.Read($"imported/models/set.gltf/{i}.wtex"), "t");
            Assert.True(expected.ToKtx2().AsSpan().SequenceEqual(imported.ToKtx2()), $"texture {i}");
            Assert.Equal(decoded.Width, imported.Info.Width);
            Assert.Equal(decoded.LevelCount, imported.Info.MipCount);
        }
    }

    [Fact]
    public void WithRdoTheEncoderMakesTheSameBytesWithFewAndWithManyThreads()
    {
        TextureData texture = ImageDecoder.Decode("t", Png.Encode(96, 80, Gradient(96, 80, 3)), srgb: true, SamplerData.Default);
        using PixelPyramid pyramid = PixelPyramid.From(texture.Mips, texture.Width, texture.Height);
        byte[] many = BasisEncoder.Encode("t", pyramid, PixelFormat.R8G8B8A8Srgb, normalMap: false, normalMapRg: false, rdo: true, threads: 16);
        using PixelPyramid again = PixelPyramid.From(texture.Mips, texture.Width, texture.Height);

        // Under the minimum the encoder is given the minimum: one thread would make another file.
        byte[] one = BasisEncoder.Encode("t", again, PixelFormat.R8G8B8A8Srgb, normalMap: false, normalMapRg: false, rdo: true, threads: 1);
        byte[] minimum = BasisEncoder.Encode(texture, normalMap: false, rdo: true);

        Assert.True(many.AsSpan().SequenceEqual(one));
        Assert.True(many.AsSpan().SequenceEqual(minimum));
    }

    [Fact]
    public void TheMipChainOfAPyramidIsTheChainOfArrays()
    {
        byte[] level0 = Gradient(37, 21, 2);
        IReadOnlyList<byte[]> arrays = ImageDecoder.BuildMipChain(level0, 37, 21, srgb: true);
        using var pyramid = new PixelPyramid(37, 21, PixelPyramid.FullChain(37, 21));
        level0.CopyTo(pyramid.Level(0));
        ImageDecoder.BuildMipChain(pyramid, srgb: true);

        Assert.Equal(arrays.Count, pyramid.LevelCount);
        for (int level = 0; level < arrays.Count; level++)
        {
            Assert.True(arrays[level].AsSpan().SequenceEqual(pyramid.Level(level)), $"level {level}");
        }
    }

    [Fact]
    public void ADecodedPyramidIsTheDecodedTexture()
    {
        byte[] png = Png.Encode(70, 50, Gradient(70, 50, 5));
        foreach (int maxSize in new[] { 0, 33 })
        {
            TextureData texture = ImageDecoder.Decode("t", png, srgb: false, SamplerData.Default, generateMips: true, maxSize);
            using PixelPyramid pyramid = ImageDecoder.DecodePyramid("t", png, srgb: false, generateMips: true, maxSize);

            Assert.Equal((texture.Width, texture.Height, texture.LevelCount), (pyramid.Width, pyramid.Height, pyramid.LevelCount));
            for (int level = 0; level < texture.LevelCount; level++)
            {
                Assert.True(texture.Mips[level].AsSpan().SequenceEqual(pyramid.Level(level)), $"maxSize {maxSize}, level {level}");
            }
        }
    }

    // ---- The import is still the import --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheImageFilesAreDependenciesAndTheKeyHoldsWhenTheyAreHashedByTheJobs()
    {
        using var project = new ModelSubAssetTests.Project();
        WriteModel(project);
        AssetImporter importer = ImporterOf(project, new ImportParallelism(4, ImportParallelism.DefaultMemoryBudget));

        Assert.True(importer.Run().Success);
        ImportEntry entry = project.Entry("models/set.gltf");
        Assert.Equal(Enumerable.Range(0, TextureCount + 1).Select(i => $"models/tex{i}.png"), entry.Dependencies.Where(d => d.EndsWith(".png", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Contains("models/set.gltf", AssetImporter.LoadIndex(project.Files).Select(e => e.Source));

        // The key written by the import (the jobs hashed what they read) is the key the next run works out from the files: nothing is imported again, and a changed image is.
        ImportReport again = importer.Run();
        Assert.Contains("models/set.gltf", again.UpToDate);
        Assert.Empty(again.Imported);
        project.Write("models/tex3.png", Png.Encode(64, 48, Gradient(64, 48, 99)));
        Assert.Contains("models/set.gltf", importer.Run().Imported);
    }

    [Fact]
    public void EveryTextureReportsItsProgress()
    {
        using var project = new ModelSubAssetTests.Project();
        WriteModel(project);
        var messages = new List<string>();
        AssetImporter importer = ImporterOf(project, new ImportParallelism(4, ImportParallelism.DefaultMemoryBudget));
        importer.Progress = message =>
        {
            lock (messages)
            {
                messages.Add(message);
            }
        };

        Assert.True(importer.Run().Success);

        int total = TextureCount + 1;
        for (int done = 1; done <= total; done++)
        {
            Assert.Single(messages, m => m.StartsWith($"texture {done}/{total}: ", StringComparison.Ordinal));
        }

        Assert.Equal(total, messages.Count);
    }

    [Fact]
    public void ABrokenImageFailsTheModelAndKeepsTheOldFiles()
    {
        using var project = new ModelSubAssetTests.Project();
        WriteModel(project);
        AssetImporter importer = ImporterOf(project, new ImportParallelism(4, ImportParallelism.DefaultMemoryBudget));
        Assert.True(importer.Run().Success);
        byte[] before = project.Read("imported/models/set.gltf/2.wtex");

        project.Write("models/tex5.png", "not an image");
        ImportReport report = importer.Run();

        (string source, string message) = Assert.Single(report.Failed, f => f.Source == "models/set.gltf");
        Assert.Contains("tex5.png", message, StringComparison.Ordinal); // the image is imported on its own too, and fails there as well
        Assert.True(before.AsSpan().SequenceEqual(project.Read("imported/models/set.gltf/2.wtex")));
    }

    // ---- The jobs ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void NoMoreJobsRunThanTheParallelismAndTheyHoldNoMoreThanTheBudget()
    {
        var jobs = new ImportJobs(new ImportParallelism(3, 300));
        var done = new bool[20];

        jobs.Run(20, i => (i, 100L), (i, input, lease) =>
        {
            Thread.SpinWait(20000);
            done[i] = true;
        });

        Assert.All(done, Assert.True);
        Assert.InRange(jobs.PeakRunning, 1, 3);
        Assert.InRange(jobs.PeakHeld, 100, 300);
    }

    [Fact]
    public void TheLimitsCanBeSetByTheEnvironmentAndAWrongValueIsIgnored()
    {
        ImportParallelism asked = ImportParallelism.From(name => name == ImportParallelism.JobsVariable ? "3" : name == ImportParallelism.MemoryVariable ? "2048" : null);
        Assert.Equal(new ImportParallelism(3, 2048L << 20), asked);

        ImportParallelism wrong = ImportParallelism.From(name => name == ImportParallelism.JobsVariable ? "0" : name == ImportParallelism.MemoryVariable ? "lots" : null);
        ImportParallelism none = ImportParallelism.From(_ => null);
        Assert.Equal(none, wrong);
        Assert.Equal(ImportParallelism.DefaultMemoryBudget, none.MemoryBudget);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount - 1), none.Parallelism);
    }

    [Fact]
    public void AJobThatShrinksLetsTheNextOnesStart()
    {
        // Each job needs 100 and drops to 10 at once: with a budget of 150 and no shrinking one would run at a time; shrunk, the later ones are admitted as the first ones go on.
        var jobs = new ImportJobs(new ImportParallelism(4, 150));
        using var release = new ManualResetEventSlim();
        int started = 0;

        jobs.Run(4, i => (i, 100L), (i, input, lease) =>
        {
            lease.Shrink(10);
            if (Interlocked.Increment(ref started) == 4)
            {
                release.Set();
            }

            Assert.True(release.Wait(TimeSpan.FromMinutes(1)), "the four jobs were never in flight together");
        });

        Assert.Equal(4, started);
        Assert.Equal(4, jobs.PeakRunning);
    }

    [Fact]
    public void AJobThatNeedsMoreThanTheBudgetRunsAlone()
    {
        var jobs = new ImportJobs(new ImportParallelism(4, 100));
        int runningInBig = -1;
        int running = 0;

        jobs.Run(5, i => (i, i == 2 ? 1000L : 10L), (i, input, lease) =>
        {
            int now = Interlocked.Increment(ref running);
            if (i == 2)
            {
                runningInBig = now;
                Thread.SpinWait(50000);
                runningInBig = Volatile.Read(ref running);
            }

            Interlocked.Decrement(ref running);
        });

        Assert.Equal(1, runningInBig);
    }

    [Fact]
    public void AFailureStopsTheJobsAfterItAndIsThrownByTheLowestJob()
    {
        var jobs = new ImportJobs(new ImportParallelism(1, 1000));
        var started = new List<int>();

        var error = Assert.Throws<ContentException>(() => jobs.Run(10, i => (i, 10L), (i, input, lease) =>
        {
            started.Add(i);
            if (i == 3)
            {
                throw new ContentException("job 3 failed");
            }
        }));

        Assert.Equal("job 3 failed", error.Message);
        Assert.Equal([0, 1, 2, 3], started);
    }

    [Fact]
    public void AnImageThatCannotBeReadFailsTheImportAfterTheRunningJobsAreDone()
    {
        var jobs = new ImportJobs(new ImportParallelism(2, 1000));
        var finished = new List<int>();

        var error = Assert.Throws<ContentException>(() => jobs.Run<int>(5, i => i == 2 ? throw new ContentException("cannot read 2") : (i, 10L), (i, input, lease) =>
        {
            lock (finished)
            {
                finished.Add(i);
            }
        }));

        Assert.Equal("cannot read 2", error.Message);
        Assert.Equal([0, 1], finished.Order()); // the jobs before it ran to the end, and none started after
    }

    [Fact]
    public void WhenSeveralJobsFailTheLowestNumberIsThrown()
    {
        var jobs = new ImportJobs(new ImportParallelism(4, 1000));
        using var all = new Barrier(4);

        var error = Assert.Throws<ContentException>(() => jobs.Run(4, i => (i, 10L), (i, input, lease) =>
        {
            all.SignalAndWait(TimeSpan.FromMinutes(1)); // all four are running: all four fail
            throw new ContentException($"job {i} failed");
        }));

        Assert.Equal("job 0 failed", error.Message);
    }
}
