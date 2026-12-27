using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Packages;
using Weft.Content.Xml;
using Xunit;

namespace Weft.Content.Tests;

public class VersionTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData("7", 7, 0, 0)]
    [InlineData("v2.0.1", 2, 0, 1)]
    [InlineData("1.4.0-beta.2", 1, 4, 0)]
    [InlineData("1.4.0+build5", 1, 4, 0)]
    public void VersionsParseWithMissingPartsZero(string text, int major, int minor, int patch)
    {
        Assert.True(PackageVersion.TryParse(text, out PackageVersion version));
        Assert.Equal(new PackageVersion(major, minor, patch), version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("1.2.3.4")]
    [InlineData("1..2")]
    [InlineData("-1.0")]
    public void SomethingElseIsNotAVersion(string text) => Assert.False(PackageVersion.TryParse(text, out _));

    [Fact]
    public void VersionsCompareByPartInOrder()
    {
        Assert.True(new PackageVersion(1, 10, 0) > new PackageVersion(1, 9, 9));
        Assert.True(new PackageVersion(2, 0, 0) > new PackageVersion(1, 99, 99));
        Assert.True(new PackageVersion(1, 2, 3) <= new PackageVersion(1, 2, 3));
        Assert.Equal("1.2.0", new PackageVersion(1, 2, 0).ToString());
    }

    [Theory]
    [InlineData(">=1.2", "1.2.0", true)]
    [InlineData(">=1.2", "1.1.9", false)]
    [InlineData(">1.2", "1.2.0", false)]
    [InlineData(">1.2", "1.2.1", true)]
    [InlineData("<2", "1.99.9", true)]
    [InlineData("<2", "2.0.0", false)]
    [InlineData("<=2", "2.0.0", true)]
    [InlineData("=1.4", "1.4.0", true)]
    [InlineData("1.4", "1.4.1", false)]
    [InlineData("*", "9.9.9", true)]
    [InlineData("", "0.0.1", true)]
    [InlineData("^1.2.3", "1.9.0", true)]
    [InlineData("^1.2.3", "2.0.0", false)]
    [InlineData("^1.2.3", "1.2.2", false)]
    [InlineData("^0.2.3", "0.2.9", true)]
    [InlineData("^0.2.3", "0.3.0", false)]
    [InlineData("^0.0.3", "0.0.3", true)]
    [InlineData("^0.0.3", "0.0.4", false)]
    [InlineData("~1.2.3", "1.2.9", true)]
    [InlineData("~1.2.3", "1.3.0", false)]
    [InlineData(">=1.2 <2.0", "1.5.0", true)]
    [InlineData(">=1.2 <2.0", "2.0.0", false)]
    [InlineData(">=1.2, <2.0", "1.1.0", false)]
    public void ARangeIsAllOfItsComparators(string range, string version, bool expected)
    {
        Assert.True(PackageVersion.TryParse(version, out PackageVersion parsed));
        Assert.Equal(expected, VersionRange.Parse(range).Matches(parsed));
    }

    [Fact]
    public void ABadComparatorSaysWhich()
    {
        Assert.False(VersionRange.TryParse(">=1.x", out _, out string? error));
        Assert.Contains("'>=1.x' is not a version comparator", error);
        Assert.Throws<FormatException>(() => VersionRange.Parse("^"));
        Assert.Equal(">=1.2 <2", VersionRange.Parse(">=1.2 <2").ToString());
        Assert.Equal("*", VersionRange.Any.ToString());
    }
}

public class ManifestTests
{
    private static PackageManifest Parse(string xml)
    {
        Assert.True(PackageManifest.TryParse(xml, "mod.wmod", out PackageManifest? manifest, out IReadOnlyList<string> problems), string.Join("\n", problems));
        return manifest!;
    }

    private static IReadOnlyList<string> Fail(string xml)
    {
        Assert.False(PackageManifest.TryParse(xml, "mod.wmod", out PackageManifest? manifest, out IReadOnlyList<string> problems));
        Assert.Null(manifest);
        Assert.NotEmpty(problems);
        return problems;
    }

    [Fact]
    public void AFullManifestIsRead()
    {
        PackageManifest manifest = Parse("""
            <Mod id="bigger_crates" name="Bigger Crates" version="1.2.3-beta" author="Ada" description="Crates, bigger." apiVersion="1" gameVersion="&gt;=1.0 &lt;3">
              <Dependency id="base_game" version="^1.0"/>
              <Dependency id="other"/>
              <Script path="main.luau"/>
              <Script path="ui/panel.luau"/>
              <Content path="data"/>
              <Schema path="schemas/"/>
            </Mod>
            """);

        Assert.Equal(("bigger_crates", "Bigger Crates", new PackageVersion(1, 2, 3), "Ada", "Crates, bigger."), (manifest.Id, manifest.Name, manifest.Version, manifest.Author, manifest.Description));
        Assert.Equal(1, manifest.ApiVersion);
        Assert.Equal(">=1.0 <3", manifest.GameVersion.ToString());
        Assert.Equal(["base_game", "other"], manifest.Dependencies.Select(d => d.Id));
        Assert.Equal(["^1.0", "*"], manifest.Dependencies.Select(d => d.Version.ToString()));
        Assert.Equal(["main.luau", "ui/panel.luau"], manifest.Scripts);
        Assert.Equal(["data"], manifest.ContentFolders);
        Assert.Equal(["schemas"], manifest.SchemaFolders);
    }

    [Fact]
    public void AMinimalManifestHasDefaults()
    {
        PackageManifest manifest = Parse("<Mod id=\"tiny\" version=\"0.1\"/>");

        Assert.Equal("tiny", manifest.Name);
        Assert.Equal(1, manifest.ApiVersion);
        Assert.Equal("*", manifest.GameVersion.ToString());
        Assert.Empty(manifest.Dependencies);
        Assert.Empty(manifest.Scripts);
    }

    [Theory]
    [InlineData("Bad-Id")]
    [InlineData("UPPER")]
    [InlineData("has space")]
    public void AnIdIsLowercaseLettersDigitsAndUnderscores(string id)
    {
        Assert.Contains(Fail($"<Mod id=\"{id}\" version=\"1\"/>"), p => p.Contains("does not match the pattern", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("self")]
    [InlineData("res")]
    [InlineData("user")]
    [InlineData("mod")]
    public void NamesTheEngineUsesAreNotIds(string id) => Assert.Contains(Fail($"<Mod id=\"{id}\" version=\"1\"/>"), p => p.Contains("a name the engine uses", StringComparison.Ordinal));

    [Fact]
    public void SchemaProblemsAreListedWithTheFileAndLine()
    {
        IReadOnlyList<string> problems = Fail("<Mod id=\"a\"\n version=\"1\" apiVersion=\"0\">\n<Dependency version=\"1\"/></Mod>");

        Assert.Equal(["mod.wmod:1: 0 is below the minimum 1", "mod.wmod:3: <Dependency> needs the attribute 'id'."], problems);
    }

    [Fact]
    public void WhatTheSchemaCannotSayIsCheckedAfterIt()
    {
        IReadOnlyList<string> problems = Fail("<Mod id=\"a\" version=\"one\" gameVersion=\"&gt;=x\"><Dependency id=\"a\"/><Script path=\"../evil.luau\"/><Content path=\"/abs\"/><Content path=\"http://x\"/></Mod>");

        Assert.Contains(problems, p => p.Contains("the version 'one' is not major.minor.patch", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'>=x' is not a version comparator", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("depends on itself", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'../evil.luau' of a <Script> must be a plain relative path", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'/abs' of a <Content> must be a plain relative path", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("'http://x' of a <Content>", StringComparison.Ordinal));
        Assert.All(problems, p => Assert.StartsWith("mod.wmod:1:", p));
    }

    [Fact]
    public void ScriptsMustBeLuau()
    {
        Assert.Contains(Fail("<Mod id=\"a\" version=\"1\"><Script path=\"main.py\"/></Mod>"), p => p.Contains("'main.py' is not a .luau file", StringComparison.Ordinal));
    }

    [Fact]
    public void NotAModOrNotXmlIsRefused()
    {
        Assert.Contains("the root element is <Package>", Fail("<Package id=\"a\"/>").Single());
        Assert.StartsWith("mod.wmod:", Fail("<Mod").Single());
        Assert.Contains(Fail("<Mod id=\"a\" version=\"1\"><Surprise/></Mod>"), p => p.Contains("<Surprise> is not allowed in <Mod>", StringComparison.Ordinal));
    }
}

public class SolverTests
{
    private static PackageCandidate Candidate(string id, string version = "1.0.0", PackageKind kind = PackageKind.User, string dependencies = "", string attributes = "")
    {
        string xml = $"<Mod id=\"{id}\" version=\"{version}\" {attributes}>{dependencies}</Mod>";
        Assert.True(PackageManifest.TryParse(xml, $"{id}/mod.wmod", out PackageManifest? manifest, out IReadOnlyList<string> problems), string.Join("\n", problems));
        return new PackageCandidate(manifest!, kind, id, () => throw new InvalidOperationException());
    }

    private static string Dependency(string id, string version = "*") => $"<Dependency id=\"{id}\" version=\"{version}\"/>";

    private static SolveResult Solve(SolveOptions? options, params PackageCandidate[] candidates) => PackageSolver.Solve(candidates, options);

    private static string[] Order(SolveResult result) => [.. result.LoadOrder.Select(p => p.Id)];

    private static string? Reason(SolveResult result, string id) => result.Packages.Single(p => p.Id == id).Reason;

    [Fact]
    public void DependenciesComeFirstBaseBeforeModsThenById()
    {
        SolveResult result = Solve(
            null,
            Candidate("zeta", kind: PackageKind.User),
            Candidate("alpha", kind: PackageKind.User, dependencies: Dependency("zeta")),
            Candidate("beta", kind: PackageKind.User),
            Candidate("core", kind: PackageKind.Base),
            Candidate("aaa_base", kind: PackageKind.Base, dependencies: Dependency("core")));

        Assert.Equal(["core", "aaa_base", "beta", "zeta", "alpha"], Order(result));
        Assert.All(result.Packages, p => Assert.True(p.Enabled));
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void TheOrderDoesNotDependOnTheOrderOfDiscovery()
    {
        PackageCandidate[] candidates = [Candidate("b"), Candidate("a", dependencies: Dependency("b")), Candidate("c")];

        Assert.Equal(Order(Solve(null, candidates)), Order(Solve(null, [.. candidates.Reverse()])));
    }

    [Fact]
    public void TheFirstPackageWithAnIdWinsAndLaterOnesAreIgnoredWithAProblem()
    {
        SolveResult result = Solve(null, Candidate("dup", "1.0.0", PackageKind.Base), Candidate("dup", "2.0.0", PackageKind.User));

        Assert.Single(result.Packages);
        Assert.Equal(new PackageVersion(1, 0, 0), result.Packages[0].Manifest.Version);
        Assert.Contains("'dup' in dup is ignored: dup has the same id.", result.Problems.Single());
    }

    [Fact]
    public void AMissingDisabledOrOutOfRangeDependencyDisablesAndItCascades()
    {
        SolveResult result = Solve(
            null,
            Candidate("lib", "1.0.0"),
            Candidate("needs_missing", dependencies: Dependency("ghost")),
            Candidate("needs_new_lib", dependencies: Dependency("lib", ">=2.0")),
            Candidate("indirect", dependencies: Dependency("needs_missing")),
            Candidate("deeper", dependencies: Dependency("indirect")),
            Candidate("fine", dependencies: Dependency("lib", "^1.0")));

        Assert.Equal("needs 'ghost', which is not installed", Reason(result, "needs_missing"));
        Assert.Equal("needs 'lib' >=2.0, but 1.0.0 is installed", Reason(result, "needs_new_lib"));
        Assert.Equal("needs 'needs_missing', which does not load", Reason(result, "indirect"));
        Assert.Equal("needs 'indirect', which does not load", Reason(result, "deeper"));
        Assert.Equal(["lib", "fine"], Order(result));
        Assert.Null(Reason(result, "fine"));
    }

    [Fact]
    public void ARingOfPackagesIsDisabledTogetherAndWhatNeedsItToo()
    {
        SolveResult result = Solve(
            null,
            Candidate("a", dependencies: Dependency("b")),
            Candidate("b", dependencies: Dependency("c")),
            Candidate("c", dependencies: Dependency("a")),
            Candidate("consumer", dependencies: Dependency("a")),
            Candidate("free"));

        Assert.Equal("is part of a dependency cycle (a, b, c)", Reason(result, "a"));
        Assert.Equal("is part of a dependency cycle (a, b, c)", Reason(result, "c"));
        Assert.Equal("needs 'a', which does not load", Reason(result, "consumer"));
        Assert.Equal(["free"], Order(result));
    }

    [Fact]
    public void ThePlayerCanSwitchModsOffButNotTheBaseGame()
    {
        var disabled = new HashSet<string> { "mod_a", "core" };
        SolveResult result = Solve(
            new SolveOptions(UserDisabled: disabled),
            Candidate("core", kind: PackageKind.Base),
            Candidate("mod_a"),
            Candidate("mod_b", dependencies: Dependency("mod_a")),
            Candidate("mod_c"));

        Assert.Equal("is switched off", Reason(result, "mod_a"));
        Assert.Equal("needs 'mod_a', which does not load", Reason(result, "mod_b"));
        Assert.Equal(["core", "mod_c"], Order(result));
    }

    [Fact]
    public void ABasePackageThatNeedsAModDoesNotLoad()
    {
        SolveResult result = Solve(null, Candidate("mod_a"), Candidate("core", kind: PackageKind.Base, dependencies: Dependency("mod_a")));

        Assert.Equal("is a base package but needs the mod 'mod_a'", Reason(result, "core"));
        Assert.Equal(["mod_a"], Order(result));
    }

    [Fact]
    public void ThePackageApiAndTheGameVersionAreChecked()
    {
        SolveResult result = Solve(
            new SolveOptions(ApiVersion: 1, GameVersion: new PackageVersion(1, 5, 0)),
            Candidate("future", attributes: "apiVersion=\"2\""),
            Candidate("old_game", attributes: "gameVersion=\"&lt;1.0\""),
            Candidate("right_game", attributes: "gameVersion=\"^1.2\""));

        Assert.Equal("needs package API version 2, but this engine has 1", Reason(result, "future"));
        Assert.Equal("needs game version <1.0, but this is 1.5.0", Reason(result, "old_game"));
        Assert.Equal(["right_game"], Order(result));
        Assert.Equal(["x"], Order(Solve(null, Candidate("x", attributes: "gameVersion=\"&lt;1.0\""))));  // with no game version given, it is not checked
    }
}

public class PackageSetTests
{
    private sealed class Game : IDisposable
    {
        private readonly TempFolder _res = new();
        private readonly TempFolder _user = new();

        public Game(string? noLinksIn = null)
        {
            Files = new VirtualFileSystem();
            Files.Mount("res://", new DirectorySource(_res.Root));
            Files.Mount("user://", new DirectorySource(_user.Root, writable: true, noLinksIn));
        }

        public VirtualFileSystem Files { get; }

        public void Res(string path, string text) => _res.Write(path, text);

        public void User(string path, string text) => _user.Write(path, text);

        public void UserBytes(string path, byte[] bytes) => File.WriteAllBytes(_user.Write(path, ""), bytes);

        public string UserFolder => _user.Root;

        public string ResFolder => _res.Root;

        public void Dispose()
        {
            _res.Dispose();
            _user.Dispose();
        }
    }

    private static string Mod(string id, string inner = "", string version = "1.0.0") => $"<Mod id=\"{id}\" version=\"{version}\">{inner}</Mod>";

    [Fact]
    public void PackagesAreFoundInThePlacesAndMountedAtTheirIds()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core", "<Script path=\"main.luau\"/>"));
        game.Res("packages/core/main.luau", "return 1");
        game.Res("dev_mods/devmod/mod.wmod", Mod("devmod", "<Dependency id=\"core\"/>"));
        game.User("mods/usermod/mod.wmod", Mod("usermod", "<Dependency id=\"core\"/>"));
        game.User("mods/usermod/data/x.xml", "<X id=\"a\"/>");

        using var set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "devmod", "usermod"], set.LoadOrder.Select(p => p.Id));
        Assert.Equal([PackageKind.Base, PackageKind.Dev, PackageKind.User], set.LoadOrder.Select(p => p.Kind));
        Assert.Empty(set.Problems);
        Assert.Equal("return 1", game.Files.ReadAllText("mod://core/main.luau"));
        Assert.Equal("<X id=\"a\"/>", game.Files.ReadAllText("mod://usermod/data/x.xml"));
        Assert.Equal(["mod://core", "mod://devmod", "mod://usermod"], game.Files.EnumerateDirectories("mod://"));
        Assert.Equal([("core", "mod://core/main.luau")], set.Scripts.Select(s => (s.Package.Id, s.Path)));
        Assert.Equal(Path.Combine(game.UserFolder, "mods", "usermod", "data", "x.xml"), game.Files.TryGetPhysicalPath("mod://usermod/data/x.xml"));
    }

    [Fact]
    public void AZippedModIsMountedLikeAFolder()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        string zipPath = Path.Combine(game.UserFolder, "mods", "zipped.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in new[] { ("mod.wmod", Mod("zipped", "<Dependency id=\"core\"/><Script path=\"main.luau\"/>")), ("main.luau", "return 2") })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        using var set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "zipped"], set.LoadOrder.Select(p => p.Id));
        Assert.Equal("return 2", game.Files.ReadAllText("mod://zipped/main.luau"));
        Assert.Single(set.Scripts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AManifestWithAByteOrderMarkIsReadInAZipAsInAFolder(bool zipped)
    {
        using var game = new Game();
        byte[] manifest = [.. System.Text.Encoding.UTF8.Preamble, .. System.Text.Encoding.UTF8.GetBytes(Mod("marked"))];
        string mods = Path.Combine(game.UserFolder, "mods");
        Directory.CreateDirectory(Path.Combine(mods, zipped ? "" : "marked"));
        if (zipped)
        {
            using var archive = ZipFile.Open(Path.Combine(mods, "marked.zip"), ZipArchiveMode.Create);
            using Stream entry = archive.CreateEntry("mod.wmod").Open();
            entry.Write(manifest);
        }
        else
        {
            File.WriteAllBytes(Path.Combine(mods, "marked", "mod.wmod"), manifest);
        }

        using var set = PackageSet.Load(game.Files);
        Assert.Empty(set.Problems);
        Assert.Equal(["marked"], set.LoadOrder.Select(p => p.Id));
    }

    [Fact]
    public void AManifestThatIsTooLongIsAProblemAndIsNotInflated()
    {
        using var game = new Game();
        string text = Mod("zipped", "<!--" + new string(' ', 100_000_000) + "-->");
        Directory.CreateDirectory(Path.Combine(game.UserFolder, "mods"));
        using (ZipArchive archive = ZipFile.Open(Path.Combine(game.UserFolder, "mods", "zipped.zip"), ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("mod.wmod").Open());
            writer.Write(text);
        }

        game.User("mods/loose/mod.wmod", Mod("loose", "<!--" + new string(' ', PackageManifest.MaxBytes) + "-->"));

        long before = GC.GetAllocatedBytesForCurrentThread();
        using PackageSet set = PackageSet.Load(game.Files);

        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 50_000_000);
        Assert.DoesNotContain(set.LoadOrder, p => p.Id is "zipped" or "loose");
        Assert.Contains(set.Problems, p => p.Contains("zipped.zip!mod.wmod is longer than 256 KB", StringComparison.Ordinal));
        Assert.Contains(set.Problems, p => p.Contains("loose/mod.wmod is longer than 256 KB", StringComparison.Ordinal));
    }

    [Fact]
    public void ADependencyNamedTwiceIsOneDependency()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User("mods/extra/mod.wmod", Mod("extra", "<Dependency id=\"core\"/><Dependency id=\"core\" version=\"&gt;=0.0.1\"/>"));
        game.User("mods/more/mod.wmod", Mod("more", "<Dependency id=\"extra\"/>"));

        using var set = PackageSet.Load(game.Files);
        Assert.Equal(["core", "extra", "more"], set.LoadOrder.Select(p => p.Id));
    }

    [Fact]
    public void WhatIsWrongWithTheSearchIsAProblemNotAnException()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.Res("packages/no_manifest/readme.txt", "x");
        game.Res("packages/wrong_name/mod.wmod", Mod("something_else"));
        game.Res("packages/broken/mod.wmod", "<Mod id=\"broken\"");
        game.User("mods/junk.zip", "not a zip");
        game.User("mods/empty/mod.wmod", Mod("empty"));

        using var set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "empty"], set.LoadOrder.Select(p => p.Id));
        Assert.Contains(set.Problems, p => p.Contains("no_manifest has no mod.wmod", StringComparison.Ordinal));
        Assert.Contains(set.Problems, p => p.Contains("the id 'something_else' must be the name of the package's folder", StringComparison.Ordinal) && p.Contains("'wrong_name'", StringComparison.Ordinal));
        Assert.Contains(set.Problems, p => p.StartsWith("res://packages/broken/mod.wmod:", StringComparison.Ordinal));
        Assert.Contains(set.Problems, p => p.Contains("junk.zip", StringComparison.Ordinal) && p.Contains("not a valid zip", StringComparison.Ordinal));
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach ((string name, string text) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return stream.ToArray();
    }

    /// <summary>The offsets at which a record of the zip format with this signature starts.</summary>
    private static IEnumerable<int> Records(byte[] zip, uint signature) => Enumerable.Range(0, zip.Length - 4).Where(i => BitConverter.ToUInt32(zip, i) == signature);

    private const uint LocalHeader = 0x04034b50, CentralHeader = 0x02014b50, EndOfDirectory = 0x06054b50;

    [Fact]
    public void ADamagedZipIsAProblemOfItsOwnAndTheGameStarts()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        byte[] whole = Zip(("mod.wmod", Mod("whole")));
        game.UserBytes("mods/whole.zip", whole);

        byte[] count = Zip(("mod.wmod", Mod("count")));
        int end = Records(count, EndOfDirectory).Single();
        (count[end + 8], count[end + 10]) = (7, 7); // it says that it has seven entries
        game.UserBytes("mods/count.zip", count);

        byte[] method = Zip(("mod.wmod", Mod("method"))); // LZMA, which 7-Zip can write and .NET does not read
        method[Records(method, LocalHeader).Single() + 8] = 14;
        method[Records(method, CentralHeader).Single() + 10] = 14;
        game.UserBytes("mods/method.zip", method);

        byte[] data = Zip(("mod.wmod", Mod("data")));
        int local = Records(data, LocalHeader).Single();
        data.AsSpan(local + 30 + "mod.wmod".Length, 12).Fill(0xff);
        game.UserBytes("mods/data.zip", data);

        byte[] size = Zip(("mod.wmod", Mod("size")));
        BitConverter.TryWriteBytes(size.AsSpan(Records(size, CentralHeader).Single() + 24), 0x7fff0000); // two gigabytes, in a hundred bytes
        game.UserBytes("mods/size.zip", size);

        using PackageSet set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "whole"], set.LoadOrder.Select(p => p.Id));
        foreach (string name in new[] { "count", "method", "data", "size" })
        {
            Assert.Contains(set.Problems, p => p.Contains(name + ".zip", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AFileOfAZipThatCannotBeReadIsTheProblemOfThatFile()
    {
        using var game = new Game();
        byte[] zip = Zip(("mod.wmod", Mod("cool", "<Content path=\"data\"/><Schema path=\"schemas\"/>")), ("data/good.xml", "<Item id=\"good\"/>"), ("data/lzma.xml", "<Item id=\"lzma\"/>"), ("schemas/item.xsd", "<schema/>"), ("lang/de.wloc", "x"));
        foreach (int entry in Records(zip, CentralHeader).Skip(2)) // all but the manifest and the first definition
        {
            zip[entry + 10] = 14;
        }

        foreach (int entry in Records(zip, LocalHeader).Skip(2))
        {
            zip[entry + 8] = 14;
        }

        game.UserBytes("mods/cool.zip", zip);
        using PackageSet set = PackageSet.Load(game.Files);

        DefDatabase defs = set.LoadDefs();
        Weft.Content.Localization.StringTables strings = Weft.Content.Localization.StringTables.Load(game.Files, set);

        Assert.NotNull(defs.Get("Item", "good"));
        Assert.Contains(defs.Problems, p => p.File!.EndsWith("lzma.xml", StringComparison.Ordinal));
        Assert.Contains(set.Problems, p => p.Contains("item.xsd", StringComparison.Ordinal));
        Assert.Contains(strings.Problems, p => p.Contains("de.wloc", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("aux")]
    [InlineData("what?")]
    [InlineData("12:30")]
    [InlineData("dot.")]
    public void ANameThatNoPathCanHaveIsNotListed(string name)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no such names.");
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User($"mods/{name}/mod.wmod", Mod("bad"));
        game.User("mods/cool/mod.wmod", Mod("cool", "<Content path=\"data\"/><Schema path=\"schemas\"/>"));
        game.User("mods/cool/data/good.xml", "<Item id=\"good\"/>");
        foreach (string folder in new[] { "", "data/", "schemas/" })
        {
            game.User($"mods/cool/{folder}{name}/inside.xml", "<Item id=\"inside\"/>");
        }

        using PackageSet set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "cool"], set.LoadOrder.Select(p => p.Id));
        Assert.Equal(["good"], set.LoadDefs().All.Select(d => d.Id));
        Assert.Empty(Weft.Content.Localization.StringTables.Load(game.Files, set).Problems);
    }

    [Theory]
    [InlineData("a:b.xsd")]
    [InlineData("types")]
    [InlineData("aux.xsd")]
    public void ASchemaThatIncludesWhatIsNoFileIsAProblem(string location)
    {
        using var game = new Game();
        game.User("mods/cool/mod.wmod", Mod("cool", "<Schema path=\"schemas\"/>"));
        game.User("mods/cool/schemas/types/more.txt", "");
        game.User("mods/cool/schemas/a.xsd", $"<schema><element name=\"First\"/><include schemaLocation=\"{location}\"/></schema>");
        game.User("mods/tidy/mod.wmod", Mod("tidy", "<Schema path=\"schemas\"/>"));
        game.User("mods/tidy/schemas/b.xsd", "<schema><element name=\"First\"/><element name=\"Second\"/></schema>");
        using PackageSet set = PackageSet.Load(game.Files);

        SchemaSet schemas = set.LoadSchemas();

        Assert.Single(set.Problems, p => p.Contains("a.xsd", StringComparison.Ordinal));
        Assert.Equal(["First", "Second"], schemas.ElementNames); // nothing of the package with the mistake is left to be "declared twice"
    }

    [Fact]
    public void AFileOrFolderThatMayNotBeReadIsAProblem()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Needs file modes, and a user that they bind.");
            return;
        }

        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User("mods/locked/mod.wmod", Mod("locked"));
        game.User("mods/cool/mod.wmod", Mod("cool", "<Content path=\"data\"/><Schema path=\"schemas\"/>"));
        game.User("mods/cool/data/good.xml", "<Item id=\"good\"/>");
        game.User("mods/cool/data/locked.xml", "<Item id=\"locked\"/>");
        game.User("mods/cool/schemas/item.xsd", "<schema/>");
        string user = game.UserFolder;
        string[] locked = [user + "/mods/locked/mod.wmod", user + "/mods/cool/data/locked.xml", user + "/mods/cool/schemas"];
        foreach (string path in locked)
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        try
        {
            using PackageSet set = PackageSet.Load(game.Files);
            DefDatabase defs = set.LoadDefs();
            Weft.Content.Localization.StringTables strings = Weft.Content.Localization.StringTables.Load(game.Files, set);

            Assert.Equal(["core", "cool"], set.LoadOrder.Select(p => p.Id));
            Assert.Contains(set.Problems, p => p.Contains("mods/locked", StringComparison.Ordinal));
            Assert.Contains(set.Problems, p => p.Contains("schemas", StringComparison.Ordinal));
            Assert.Contains(defs.Problems, p => p.File!.EndsWith("locked.xml", StringComparison.Ordinal));
            Assert.Equal(["good"], defs.All.Select(d => d.Id));
            Assert.Single(strings.Problems);
        }
        finally
        {
            foreach (string path in locked)
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public void AModIsWhatIsInItsFolderAndNotWhereItsLinksLead()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        using var elsewhere = new TempFolder();
        elsewhere.Write("secret.txt", "secret");
        elsewhere.Write("linked/mod.wmod", Mod("linked"));
        using var game = new Game(noLinksIn: "mods/*");
        game.User("mods/evil/mod.wmod", Mod("evil", "<Content path=\"data\"/><Schema path=\"schemas\"/>"));
        game.User("mods/evil/data/item.xml", "<Item id=\"one\"/>");
        game.User("mods/evil/schemas/types.xsd", "<schema><element name=\"Item\"><complexType><attribute name=\"id\"/></complexType></element></schema>");
        foreach (string folder in new[] { "", "/data", "/schemas" })
        {
            File.CreateSymbolicLink(game.UserFolder + $"/mods/evil{folder}/a", "."); // two of them: a tree that doubles at every level
            File.CreateSymbolicLink(game.UserFolder + $"/mods/evil{folder}/b", ".");
        }

        File.CreateSymbolicLink(game.UserFolder + "/mods/evil/out", elsewhere.Root);
        File.CreateSymbolicLink(game.UserFolder + "/mods/evil/secret.txt", elsewhere.Root + "/secret.txt");
        File.CreateSymbolicLink(game.UserFolder + "/mods/linked", elsewhere.Root + "/linked"); // the player's own link to a mod is theirs to make
        File.CreateSymbolicLink(game.UserFolder + "/notes", elsewhere.Root); // and so is one anywhere else

        var clock = System.Diagnostics.Stopwatch.StartNew();
        using PackageSet set = PackageSet.Load(game.Files);
        Assert.Equal(["one"], set.LoadDefs().All.Select(d => d.Id));
        Assert.Empty(Weft.Content.Localization.StringTables.Load(game.Files, set).Problems);
        Assert.True(clock.Elapsed.TotalSeconds < 5, $"it took {clock.Elapsed}");

        Assert.Equal(["evil", "linked"], set.LoadOrder.Select(p => p.Id));
        foreach (string path in new[] { "mod://evil/out/secret.txt", "mod://evil/secret.txt", "mod://evil/a/mod.wmod", "user://mods/evil/out/secret.txt" })
        {
            Assert.False(game.Files.Exists(path), path);
            Assert.Throws<FileNotFoundException>(() => game.Files.ReadAllBytes(path));
            Assert.Null(game.Files.TryGetPhysicalPath(path));
        }

        Assert.Equal(["mod://evil/data/item.xml", "mod://evil/mod.wmod", "mod://evil/schemas/types.xsd"], game.Files.EnumerateFiles("mod://evil", "*", recursive: true));
        Assert.Equal("secret", game.Files.ReadAllText("user://notes/secret.txt"));
    }

    [Fact]
    public void LinksInTheGamesOwnFoldersThatLoopAreAProblemAndNotAHang()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating a symbolic link needs a privilege on Windows.");
        using var game = new Game();
        game.Res("dev_mods/cool/mod.wmod", Mod("cool", "<Content path=\"data\"/><Schema path=\"schemas\"/>"));
        foreach (string folder in new[] { "data", "schemas" })
        {
            game.Res($"dev_mods/cool/{folder}/keep/a.txt", "");
            File.CreateSymbolicLink(game.ResFolder + $"/dev_mods/cool/{folder}/a", ".");
            File.CreateSymbolicLink(game.ResFolder + $"/dev_mods/cool/{folder}/b", ".");
        }

        using PackageSet set = PackageSet.Load(game.Files);

        Assert.Contains("a link", Assert.Single(set.LoadDefs().Problems).Message, StringComparison.Ordinal);
        Assert.Contains("a link", Assert.Single(set.Problems), StringComparison.Ordinal);
        Assert.Contains("a link", Assert.Single(Weft.Content.Localization.StringTables.Load(game.Files, set).Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void ModsThePlayerSwitchedOffDoNotLoadAndAreNotMounted()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User("mods/on/mod.wmod", Mod("on"));
        game.User("mods/off/mod.wmod", Mod("off"));
        UserModSettings.SaveDisabled(game.Files, ["off", "core", "off"]);

        using var set = PackageSet.Load(game.Files);

        Assert.Equal(["core", "on"], set.LoadOrder.Select(p => p.Id));
        Assert.Equal("is switched off", set.Find("off")!.Reason);
        Assert.False(game.Files.Exists("mod://off"));
        Assert.Equal(3, set.Packages.Count);
        Assert.Equal(["core", "off"], UserModSettings.LoadDisabled(game.Files).Order());
    }

    [Fact]
    public void ADamagedSettingsFileSwitchesNothingOff()
    {
        using var game = new Game();
        game.User("mods.xml", "<Mods><Disabled");

        Assert.Empty(UserModSettings.LoadDisabled(game.Files));
        Assert.Empty(UserModSettings.LoadDisabled(new VirtualFileSystem()));
    }

    [Fact]
    public void TheContentAndSchemasOfThePackagesBuildTheDefinitions()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core", "<Content path=\"data\"/><Schema path=\"schemas\"/>"));
        game.Res("packages/core/schemas/crate.xsd", "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Crate\"><xs:complexType><xs:attribute name=\"id\" type=\"xs:string\" use=\"required\"/><xs:attribute name=\"weight\" type=\"xs:decimal\" default=\"1\"/></xs:complexType></xs:element></xs:schema>");
        game.Res("packages/core/data/crates.xml", "<Crates><Crate id=\"wooden\" weight=\"12\"/></Crates>");
        game.User("mods/bigger/mod.wmod", Mod("bigger", "<Dependency id=\"core\" version=\"^1.0\"/><Content path=\"data\"/>"));
        game.User("mods/bigger/data/patch.xml", "<Crate id=\"wooden\" patch=\"true\" weight=\"20\"/>");

        using var set = PackageSet.Load(game.Files);
        DefDatabase defs = set.LoadDefs();

        Assert.Empty(defs.Problems);
        Assert.Equal("{id: \"wooden\", weight: 20}", defs.Get("Crate", "wooden")!.Value.ToString());
        Assert.Equal(["core", "bigger"], defs.Get("Crate", "wooden")!.Sources.Select(s => s.Package));
        Assert.Equal("mod://bigger/data/patch.xml", defs.Get("Crate", "wooden")!.Sources[1].Path);
    }

    [Fact]
    public void ABrokenSchemaInAModIsAProblemAndTheGameStillLoads()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User("mods/bad/mod.wmod", Mod("bad", "<Schema path=\"s\"/>"));
        game.User("mods/bad/s/x.xsd", "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:key name=\"k\"/></xs:schema>");

        using var set = PackageSet.Load(game.Files);
        SchemaSet schemas = set.LoadSchemas();

        Assert.Empty(schemas.ElementNames);
        Assert.Contains(set.Problems, p => p.Contains("<xs:key> is not supported", StringComparison.Ordinal));
    }

    [Fact]
    public void DisposingTakesTheMountsAway()
    {
        using var game = new Game();
        game.Res("packages/core/mod.wmod", Mod("core"));
        game.User("mods/m/mod.wmod", Mod("m"));
        var set = PackageSet.Load(game.Files);
        Assert.True(game.Files.DirectoryExists("mod://core"));

        set.Dispose();

        Assert.False(game.Files.Exists("mod://core"));
        Assert.False(game.Files.Exists("mod://m"));
    }

    [Fact]
    public void ThereCanBeNoPackagesAtAll()
    {
        using var set = PackageSet.Load(new VirtualFileSystem());

        Assert.Empty(set.Packages);
        Assert.Empty(set.Problems);
    }
}
