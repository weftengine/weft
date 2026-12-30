using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Packages;
using Xunit;

namespace Weft.Scripting.Tests;

public class HotReloaderTests
{
    private static readonly TimeSpan s_debounce = TimeSpan.FromMilliseconds(50);

    /// <summary>Polls until the report says something happened, or ten seconds pass.</summary>
    private static ReloadReport Next(HotReloader reloader)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < end)
        {
            ReloadReport report = reloader.Poll();
            if (report.Any)
            {
                return report;
            }

            Thread.Sleep(25);
        }

        throw new TimeoutException("Nothing was reloaded within ten seconds.");
    }

    /// <summary>
    /// A reloader that has nothing left to say of what the test wrote before it: macOS reports the files written just before a folder is watched too. Those reports are taken here, until none has come for a while.
    /// </summary>
    private static HotReloader Watch(VirtualFileSystem files, LuauVm vm, PackageSet? packages, TimeSpan debounce)
    {
        var reloader = new HotReloader(files, vm, packages, debounce);
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        DateTime quiet = DateTime.UtcNow + (debounce * 5);
        while (DateTime.UtcNow < quiet && DateTime.UtcNow < end)
        {
            if (reloader.Poll().Changes > 0)
            {
                quiet = DateTime.UtcNow + (debounce * 5);
            }

            Thread.Sleep(10);
        }

        return reloader;
    }

    private static string Core(GameFixture game, string relative) => Path.Combine(game.Root, "res", "packages", "core", relative);

    private static void Edit(GameFixture game, string relative, string text)
    {
        string path = Core(game, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static GameFixture Game()
    {
        var game = new GameFixture();
        game.Base(
            "core",
            "<Content path=\"data\"/><Schema path=\"schemas\"/><Script path=\"main.luau\"/>",
            ("main.luau", "defs.on_change(function() print('defs changed') end) print(require('./lib').value())"),
            ("lib.luau", "return { value = function() return 'v1' end }"),
            ("data/crates.xml", "<Crate id=\"wooden\" weight=\"5\"/>"),
            ("schemas/crate.xsd", "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Crate\"><xs:complexType><xs:attribute name=\"id\" type=\"xs:string\" use=\"required\"/><xs:attribute name=\"weight\" type=\"xs:decimal\" default=\"1\"/></xs:complexType></xs:element></xs:schema>"));
        game.Start();
        return game;
    }

    private static string Run(GameFixture game, string source)
    {
        game.Output.Clear();
        game.Vm!.Execute(game.Vm.BaseOwner, "@mod://core/probe.luau", source);
        return string.Join("|", game.Output.Select(o => o.Text));
    }

    [Fact]
    public void AChangedModuleIsReloadedAndScriptsSeeTheNewCode()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);
        Assert.Equal("v1", Run(game, "print(require('./lib').value())"));

        Edit(game, "lib.luau", "return { value = function() return 'v2' end }");
        ReloadReport report = Next(reloader);

        Assert.Equal(["mod://core/lib.luau"], report.Modules);
        Assert.Empty(report.Failures);
        Assert.Equal("v2", Run(game, "print(require('./lib').value())"));
    }

    [Fact]
    public void ABrokenEditKeepsTheOldModuleAndSaysWhy()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);

        Edit(game, "lib.luau", "return { value = function( }");
        ReloadReport report = Next(reloader);

        Assert.Empty(report.Modules);
        Assert.Equal("mod://core/lib.luau", report.Failures.Single().Path);
        Assert.Equal("v1", Run(game, "print(require('./lib').value())"));

        Edit(game, "lib.luau", "return { value = function() return 'fixed' end }"); // fixing it works as if nothing had happened
        Assert.Equal(["mod://core/lib.luau"], Next(reloader).Modules);
        Assert.Equal("fixed", Run(game, "print(require('./lib').value())"));
    }

    [Fact]
    public void ChangedDefinitionsAreReadAgainAndListenersAreCalled()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);
        Assert.Equal("5", Run(game, "print(defs.get('Crate', 'wooden').weight)"));
        game.Output.Clear();

        Edit(game, "data/crates.xml", "<Crates><Crate id=\"wooden\" weight=\"9\"/><Crate id=\"steel\" weight=\"80\"/></Crates>");
        ReloadReport report = Next(reloader);

        Assert.True(report.DefsReloaded);
        Assert.Contains("defs changed", game.Output.Select(o => o.Text)); // the listener the package's script registered
        Assert.Equal("9|80", Run(game, "print(defs.get('Crate', 'wooden').weight) print(defs.get('Crate', 'steel').weight)"));
    }

    [Fact]
    public void ASchemaChangeReloadsTheDefinitionsToo()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);

        Edit(game, "schemas/crate.xsd", "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Crate\"><xs:complexType><xs:attribute name=\"id\" type=\"xs:string\" use=\"required\"/><xs:attribute name=\"weight\" type=\"xs:decimal\" default=\"42\"/></xs:complexType></xs:element></xs:schema>");
        Edit(game, "data/crates.xml", "<Crate id=\"light\"/>");
        ReloadReport report = Next(reloader);
        while (!report.DefsReloaded)
        {
            report = Next(reloader);
        }

        Assert.Equal("42", Run(game, "print(defs.get('Crate', 'light').weight)")); // the default of the new schema
    }

    [Fact]
    public void WhatOnlyApplyOnStartIsListedNotAppliedOrIgnored()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);

        Edit(game, "main.luau", "print('a different entry script')");
        File.WriteAllText(Core(game, "mod.wmod"), "<Mod id=\"core\" version=\"2.0.0\"><Script path=\"main.luau\"/></Mod>");
        var restart = new List<string>();
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while (!(restart.Contains("mod://core/main.luau") && restart.Contains("mod://core/mod.wmod")) && DateTime.UtcNow < end)
        {
            restart.AddRange(reloader.Poll().NeedsRestart);
            Thread.Sleep(25);
        }

        Assert.Contains("mod://core/main.luau", restart);
        Assert.Contains("mod://core/mod.wmod", restart);
    }

    [Fact]
    public void ModulesThatNothingRequiredYetAreNotLoadedByAChange()
    {
        using GameFixture game = Game();
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);

        bool noticed = false;
        reloader.ScriptChanged += path => noticed |= path == "mod://core/never_required.luau";
        Edit(game, "never_required.luau", "print('should not run') return {}");
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while (!noticed && DateTime.UtcNow < end)
        {
            Assert.False(reloader.Poll().Any);
            Thread.Sleep(25);
        }

        Assert.True(noticed);
        Assert.False(game.Vm!.IsModuleLoaded("mod://core/never_required.luau"));
        Assert.DoesNotContain("should not run", game.Output.Select(o => o.Text));
    }

    private sealed class Project : IDisposable
    {
        private readonly TempFolderLike _folder = new();

        public Project()
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
            Vm = new LuauVm(new LuauVmOptions { Output = (_, _, _) => { } });
        }

        public VirtualFileSystem Files { get; }

        public LuauVm Vm { get; }

        public string Root => _folder.Root;

        public void Dispose()
        {
            Vm.Dispose();
            _folder.Dispose();
        }
    }

    private sealed class TempFolderLike : IDisposable
    {
        public TempFolderLike() => Directory.CreateDirectory(Root);

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "weft-hot-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder is not a failure.
            }
        }
    }

    private static byte[] Png(int size, int seed)
    {
        byte[] rgba = new byte[size * size * 4];
        new Random(seed).NextBytes(rgba);
        return Weft.Content.Png.Encode(size, size, rgba);
    }

    [Fact]
    public void AnImageOfAPackageThatChangedIsReportedUnderBothOfItsAddresses()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        using var project = new Project();
        string image = Path.Combine(project.Root, "packages", "core", "ground.png");
        Directory.CreateDirectory(Path.GetDirectoryName(image)!);
        File.WriteAllBytes(image, Png(16, 1));
        project.Files.Mount("mod://core", new VfsSubtreeSource(project.Files, "res://packages/core"));
        Assert.True(new AssetImporter(project.Files).Run().Success);
        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);
        IReadOnlyList<string>? raised = null;
        IReadOnlyList<string>? toImport = null;
        reloader.AssetsChanged += paths => raised = paths;
        reloader.DeferImport = (paths, _) =>
        {
            toImport = paths;
            return false;
        };

        File.WriteAllBytes(image, Png(16, 2));
        ReloadReport report = Next(reloader);

        Assert.Equal(["res://packages/core/ground.png", "mod://core/ground.png"], report.Assets);
        Assert.Equal(report.Assets, raised);
        Assert.Equal(["res://packages/core/ground.png"], toImport); // it is imported once
    }

    [Fact]
    public void AnImageThatChangedIsImportedAgainWhenTheProjectIsImported()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        using var project = new Project();
        File.WriteAllBytes(Path.Combine(project.Root, "ground.png"), Png(16, 1));
        Assert.True(new AssetImporter(project.Files).Run().Success);
        byte[] before = File.ReadAllBytes(Path.Combine(project.Root, "imported", "ground.png.wtex"));
        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);
        IReadOnlyList<string>? raised = null;
        reloader.AssetsChanged += paths => raised = paths;

        File.WriteAllBytes(Path.Combine(project.Root, "ground.png"), Png(16, 2));
        ReloadReport report = Next(reloader);

        Assert.Equal(["res://ground.png"], report.Assets);
        Assert.Equal(["res://ground.png"], raised);
        Assert.NotEqual(before, File.ReadAllBytes(Path.Combine(project.Root, "imported", "ground.png.wtex")));

        // Writing the artifact (and the sidecar) is not a change of an asset. The system may still be telling about the write of the image itself, though: Windows reports the size and the time of a file
        // when its cache is flushed, which can be long after the write, so the same image can be named once more. What must not appear, in any report over the next while, is anything the importer wrote.
        DateTime end = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < end)
        {
            ReloadReport later = reloader.Poll();
            Assert.All(later.Assets, path => Assert.Equal("res://ground.png", path));
            Assert.Empty(later.Failures);
            Assert.Empty(later.NeedsRestart);
            Assert.Empty(later.Shaders);
            Assert.Empty(later.Modules);
            Assert.True(later.Documents is null or { Count: 0 });
            Assert.True(later.Pages is null or { Count: 0 });
            Thread.Sleep(25);
        }
    }

    [Fact]
    public void AnImportSettingsFileEditedByHandIsImportedAgainButTheImportersOwnWritesAreNotChanges()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        using var project = new Project();
        File.WriteAllBytes(Path.Combine(project.Root, "ground.png"), Png(16, 1));
        Assert.True(new AssetImporter(project.Files).Run().Success);
        string sidecar = Path.Combine(project.Root, "ground.png.wimp");
        string written = File.ReadAllText(sidecar);
        byte[] before = File.ReadAllBytes(Path.Combine(project.Root, "imported", "ground.png.wtex"));
        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);

        // The importer found the asset up to date and writes the sidecar again (a version 1 sidecar becomes version 2): the sidecar changed on disk, the asset did not.
        File.WriteAllText(sidecar, System.Text.RegularExpressions.Regex.Replace(written, "sourceHash=\"[0-9a-f]+\"", "sourceHash=\"0\""));
        Thread.Sleep(300);
        Assert.False(reloader.Poll().Any);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(project.Root, "imported", "ground.png.wtex")));

        // A person changes a setting: the asset is imported again, and the importer's rewrite of the sidecar after that is not a change.
        File.WriteAllText(sidecar, written.Replace("<Import ", "<Import srgb=\"false\" ", StringComparison.Ordinal));
        ReloadReport report = Next(reloader);

        Assert.Equal(["res://ground.png"], report.Assets); // what is to be loaded again
        Assert.NotEqual(before, File.ReadAllBytes(Path.Combine(project.Root, "imported", "ground.png.wtex")));
        Thread.Sleep(300);
        Assert.False(reloader.Poll().Any);
    }

    /// <summary>A mono 16-bit WAV file of <paramref name="frames"/> frames of noise (the seed says which).</summary>
    private static byte[] Wav(int frames, int seed)
    {
        byte[] bytes = new byte[44 + (frames * 2)];
        System.Text.Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BitConverter.GetBytes(36 + (frames * 2)).CopyTo(bytes, 4);
        System.Text.Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(8000).CopyTo(bytes, 24);
        BitConverter.GetBytes(16000).CopyTo(bytes, 28);
        BitConverter.GetBytes((short)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((short)16).CopyTo(bytes, 34);
        System.Text.Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BitConverter.GetBytes(frames * 2).CopyTo(bytes, 40);
        var random = new System.Random(seed);
        for (int i = 0; i < frames; i++)
        {
            BitConverter.GetBytes((short)random.Next(-8000, 8000)).CopyTo(bytes, 44 + (i * 2));
        }

        return bytes;
    }

    [Fact]
    public void ASoundThatChangedIsImportedAgainAndTheImportersOwnSidecarWritesAreNotChanges()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.AudioDecode.AudioDecode).Assembly, "audio_decode");
        using var project = new Project();
        File.WriteAllBytes(Path.Combine(project.Root, "hit.wav"), Wav(4000, 1));
        Assert.True(new AssetImporter(project.Files).Run().Success);
        string artifact = Path.Combine(project.Root, "imported", "hit.wav.wsnd");
        string sidecar = Path.Combine(project.Root, "hit.wav.wimp");
        byte[] before = File.ReadAllBytes(artifact);
        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);

        // The importer's rewrite of the sidecar (a version, a hash) is not a change of the sound.
        File.WriteAllText(sidecar, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(sidecar), "sourceHash=\"[0-9a-f]+\"", "sourceHash=\"" + new string('0', 64) + "\""));
        Thread.Sleep(300);
        Assert.False(reloader.Poll().Any);
        Assert.Equal(before, File.ReadAllBytes(artifact));

        // A new sound: imported again, once.
        File.WriteAllBytes(Path.Combine(project.Root, "hit.wav"), Wav(6000, 2));
        ReloadReport report = Next(reloader);
        Assert.Equal(["res://hit.wav"], report.Assets);
        Assert.True(report.Failures.Count == 0, string.Join("; ", report.Failures));
        Assert.Equal(6000, Weft.Content.Audio.WsndFile.Read(File.ReadAllBytes(artifact)).Info.Frames);
        Thread.Sleep(300);
        Assert.False(reloader.Poll().Any); // writing the artifact and the sidecar is not a change of an asset

        // A person sets a loop in the settings: imported again.
        File.WriteAllText(sidecar, File.ReadAllText(sidecar).Replace("<Import ", "<Import loopStart=\"100\" ", StringComparison.Ordinal));
        report = Next(reloader);
        Assert.Equal(["res://hit.wav"], report.Assets);
        Assert.Equal(100, Weft.Content.Audio.WsndFile.Read(File.ReadAllBytes(artifact)).Info.LoopStart);
        Thread.Sleep(300);
        Assert.False(reloader.Poll().Any);
    }

    [Fact]
    public void WithoutAnImportTheHostIsToldTheSourceChangedAndShadersAreReported()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        using var project = new Project();
        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);
        var shaders = new List<string>();
        reloader.ShadersChanged += paths => shaders.AddRange(paths);

        File.WriteAllBytes(Path.Combine(project.Root, "tree.png"), Png(8, 1));
        File.WriteAllText(Path.Combine(project.Root, "lit.slang"), "// shader");
        var assets = new List<string>();
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while ((assets.Count == 0 || shaders.Count == 0) && DateTime.UtcNow < end)
        {
            assets.AddRange(reloader.Poll().Assets);
            Thread.Sleep(25);
        }

        Assert.Equal(["res://tree.png"], assets);
        Assert.Equal(["res://lit.slang"], shaders);
        Assert.False(Directory.Exists(Path.Combine(project.Root, "imported"))); // nothing was imported: the project never was
    }

    [Fact]
    public void AChangedDocumentOfEveryFormatIsReportedForTheHostToReadAgain()
    {
        Weft.Native.Tests.NativeRequirements.Require(typeof(Weft.Native.Luau.Lua).Assembly, "luau");
        using var project = new Project();
        (string File, string Before, string After)[] documents =
        [
            ("ease.wcur", "<Curve version=\"1\"><Key time=\"0\" value=\"0\"/></Curve>", "<Curve version=\"1\"><Key time=\"0\" value=\"0\"/><Key time=\"1\" value=\"1\"/></Curve>"),
            ("fr.wloc", "<Strings version=\"1\" lang=\"fr\"><String id=\"play\">Jouer</String></Strings>", "<Strings version=\"1\" lang=\"fr\"><String id=\"play\">Lancer</String></Strings>"),
            ("game.wfnt", "<FontFamily version=\"1\" name=\"Game\"><Face file=\"res://game.ttf\"/></FontFamily>", "<FontFamily version=\"1\" name=\"Game\"><Face file=\"res://bold.ttf\" weight=\"bold\"/></FontFamily>"),
            ("goblin.wdat", "<Enemy version=\"1\" name=\"Goblin\"/>", "<Enemy version=\"1\" name=\"Goblin\" health=\"40\"/>"),
            ("ice.wphy", "<PhysicsMaterial version=\"1\" friction=\"0.05\"/>", "<PhysicsMaterial version=\"1\" friction=\"0.2\"/>"),
            ("lit.vshd", "<VisualShader version=\"1\"><Node id=\"1\" type=\"output\"/></VisualShader>", "<VisualShader version=\"1\"><Node id=\"1\" type=\"output\"/><Node id=\"2\" type=\"texture\"/></VisualShader>"),
        ];
        foreach ((string file, string before, _) in documents)
        {
            File.WriteAllText(Path.Combine(project.Root, file), before);
        }

        using HotReloader reloader = Watch(project.Files, project.Vm, null, s_debounce);
        var raised = new SortedSet<string>(StringComparer.Ordinal);
        reloader.DocumentsChanged += raised.UnionWith;
        foreach ((string file, _, string after) in documents)
        {
            File.WriteAllText(Path.Combine(project.Root, file), after);
        }

        // One poll may report some of the files and the next one the others.
        var reported = new SortedSet<string>(StringComparer.Ordinal);
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while (reported.Count < documents.Length && DateTime.UtcNow < end)
        {
            reported.UnionWith(reloader.Poll().Documents ?? []);
            Thread.Sleep(25);
        }

        Assert.Equal(documents.Select(d => "res://" + d.File), reported);
        Assert.Equal(reported, raised);
    }

    [Fact]
    public void ChangedUiPagesStyleSheetsAndJavaScriptAreReported()
    {
        using GameFixture game = Game();
        Edit(game, "ui/page.html", "<!DOCTYPE html><script src=\"app.js\"></script>");
        Edit(game, "ui/style.css", "body {}");
        Edit(game, "ui/app.js", "1");
        using HotReloader reloader = Watch(game.Files, game.Vm!, game.Packages, s_debounce);
        var raised = new SortedSet<string>(StringComparer.Ordinal);
        reloader.PagesChanged += raised.UnionWith;

        Edit(game, "ui/page.html", "<!DOCTYPE html><body>hi</body>");
        Edit(game, "ui/style.css", "body { color: white; }");
        Edit(game, "ui/app.js", "2");

        var reported = new SortedSet<string>(StringComparer.Ordinal);
        string[] expected = ["mod://core/ui/app.js", "mod://core/ui/page.html", "mod://core/ui/style.css", "res://packages/core/ui/app.js", "res://packages/core/ui/page.html", "res://packages/core/ui/style.css"];
        DateTime end = DateTime.UtcNow.AddSeconds(10);
        while (reported.Count < expected.Length && DateTime.UtcNow < end)
        {
            reported.UnionWith(reloader.Poll().Pages ?? []);
            Thread.Sleep(25);
        }

        Assert.Equal(expected, reported);
        Assert.Equal(expected, raised);
    }
}
