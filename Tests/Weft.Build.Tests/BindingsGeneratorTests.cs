using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Weft.Build.Bindings;
using ClangSharp.Interop;
using Xunit;

namespace Weft.Build.Tests;

/// <summary>Runs the generator on fixtures and on the real Vulkan registry. Needs libclang and an installed clang.</summary>
public class BindingsGeneratorTests
{
    private static readonly string s_root = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }

    /// <summary>Skips without clang and libclang; fails instead when <c>WEFT_REQUIRE_CLANG=1</c> (the Linux CI job), so the tests cannot silently stop running.</summary>
    private static void RequireClang()
    {
        string? problem = null;
        try
        {
            using Process process = Process.Start(new ProcessStartInfo("clang", "-print-resource-dir") { RedirectStandardOutput = true })!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                problem = $"clang -print-resource-dir exited with {process.ExitCode}.";
            }
            else
            {
                CXIndex.Create().Dispose();
            }
        }
        catch (Exception e) when (e is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            problem = $"clang or libclang is not usable: {e.GetType().Name}: {e.Message}";
        }

        if (problem is not null)
        {
            if (Environment.GetEnvironmentVariable("WEFT_REQUIRE_CLANG") == "1")
            {
                Assert.Fail(problem);
            }

            Assert.Skip(problem);
        }
    }

    private static BindingConfig FixtureConfig() => new()
    {
        Name = "fixture",
        Project = "Bin/bindings/fixture",
        Namespace = "Fixture",
        ClassName = "Fixture",
        Library = new LibraryConfig { Name = "fixture", Linux = ["libfixture.so"], Windows = ["fixture.dll"], Macos = ["libfixture.dylib"] },
        IncludeDirs = ["Tests/Weft.Build.Tests/Fixtures/other", "Tests/Weft.Build.Tests/Fixtures/own"],
        Includes = ["own.h"],
        OwnDirs = ["Tests/Weft.Build.Tests/Fixtures/own"],
        StripPrefixes = ["own_"],
        ForeignTypes = new() { ["^Other"] = "Other.Binding" },
        TypeMap = new() { ["OtherFlags"] = "uint" },
    };

    [Fact]
    public void ForeignTypesAreReferencedNotGenerated()
    {
        RequireClang();

        BindingConfig config = FixtureConfig();
        ApiModel model = new HeaderParser(config, s_root).Parse();

        Assert.Equal(["Other.Binding"], model.Usings);
        Assert.DoesNotContain(model.Skipped, line => !line.StartsWith("variable ", StringComparison.Ordinal)); // the fixture's array variable is reported

        // Handles, structs and enums by value and behind pointers resolve to the other assembly's types; typeMap still wins for a typedef.
        StructModel createInfo = Assert.Single(model.Structs, s => s.Name == "OwnCreateInfo");
        Assert.Equal(
            [("Owner", "OtherHandle"), ("Info", "OtherInfo*"), ("Flags", "uint"), ("Kind", "OtherKind"), ("Usage", "OwnUsageFlagBits")],
            createInfo.Fields.Select(f => (f.Name, f.Type)));
        Assert.Equal(["OwnUsageFlagBits"], model.Enums.Select(e => e.Name));

        FunctionModel create = Assert.Single(model.Functions, f => f.CName == "own_create");
        Assert.Equal("OtherHandle", create.ReturnType);
        Assert.Equal(["OwnCreateInfo*", "OtherInfo*"], create.Parameters.Select(p => p.Type));

        FunctionModel use = Assert.Single(model.Functions, f => f.CName == "own_use");
        Assert.Equal(["OtherKind", "OtherInfo", "OtherInfo**"], use.Parameters.Select(p => p.Type));

        string types = CSharpEmitter.Emit(config, model)["Fixture.Types.g.cs"];
        Assert.Contains("using Other.Binding;", types);
        Assert.DoesNotContain("struct OtherInfo", types);
    }

    [Fact]
    public void AStructMentionedBeforeItsDefinitionIsBoundOnce()
    {
        RequireClang();

        ApiModel model = new HeaderParser(FixtureConfig(), s_root).Parse();

        StructModel face = Assert.Single(model.Structs, s => s.Name.Contains("Face", StringComparison.Ordinal));
        Assert.Equal("OwnFace", face.Name);
        Assert.Equal([("Glyphs", "int"), ("Next", "OwnFace*")], face.Fields.Select(f => (f.Name, f.Type)));
        Assert.All(model.Functions.Where(f => f.CName.EndsWith("_face", StringComparison.Ordinal)), f => Assert.Equal("OwnFace*", Assert.Single(f.Parameters).Type));
    }

    [Fact]
    public void ABannerOfAsterisksIsNotADescription()
    {
        RequireClang();

        ApiModel model = new HeaderParser(FixtureConfig(), s_root).Parse();

        Assert.Null(Assert.Single(model.Functions, f => f.CName == "own_banner").Doc);
        Assert.Equal("Says hello.", Assert.Single(model.Functions, f => f.CName == "own_hello").Doc);
    }

    [Fact]
    public void FlagBitsEnumsAreFlagsAndTheirFlagsTypedefIsTheEnum()
    {
        RequireClang();

        ApiModel model = new HeaderParser(FixtureConfig(), s_root).Parse();

        // OwnUsageFlags → OwnUsageFlagBits (see the Usage field above); no _BIT suffix, no _MAX_ENUM sentinel.
        EnumModel usage = Assert.Single(model.Enums);
        Assert.True(usage.IsFlags);
        Assert.Equal([("Read", "1"), ("Write", "2")], usage.Members.Select(m => (m.Name, m.Value)));
    }

    [Fact]
    public void TheLayoutTableHasSizesAndOffsetsAndWhatDiffersOnWindows()
    {
        RequireClang();

        BindingConfig config = FixtureConfig();
        string layout = CSharpEmitter.Emit(config, new HeaderParser(config, s_root).Parse())["Fixture.Layout.g.cs"];
        string all = layout[..layout.IndexOf("WindowsLayouts", StringComparison.Ordinal)];
        string windows = layout[layout.IndexOf("WindowsLayouts", StringComparison.Ordinal)..];

        // OwnStream has a long, which has 4 bytes on Windows; OwnHolder contains an OwnStream. OwnCreateInfo and OwnClock (an int64_t) are the same everywhere.
        Assert.Contains("(typeof(OwnCreateInfo), 32, [0, 8, 16, 20, 24])", all);
        Assert.Contains("(typeof(OwnClock), 16, [0, 8])", all);
        Assert.Contains("(typeof(OwnStream), 16, [0, 8])", all);
        Assert.Contains("(typeof(OwnHolder), 24, [0, 16])", all);
        Assert.Contains("(typeof(OwnStream), 8, [0, 4])", windows);
        Assert.Contains("(typeof(OwnHolder), 12, [0, 8])", windows);
        Assert.DoesNotContain("typeof(OwnCreateInfo)", windows);
        Assert.DoesNotContain("typeof(OwnClock)", windows);
    }

    [Fact]
    public void ExportedVariablesAreRefPropertiesFoundByName()
    {
        RequireClang();

        BindingConfig config = FixtureConfig();
        config.GlobalRenames = new() { ["^FLECS_ID(.+)ID_$"] = "$1_id" };
        ApiModel model = new HeaderParser(config, s_root).Parse();

        // Arrays are skipped (and reported); the id macro's symbol is renamed before the usual prefix stripping.
        Assert.Equal(
            [("own_limit", "Limit", "ulong", true), ("own_counter", "Counter", "int", false), ("FLECS_IDown_valueID_", "ValueId", "ulong", true)],
            model.Globals.Select(g => (g.CName, g.Name, g.Type, g.IsConst)));
        Assert.Equal(["variable own_table: arrays are not supported"], model.Skipped);

        Dictionary<string, string> files = CSharpEmitter.Emit(config, model);
        string globals = files["Fixture.Globals.g.cs"];
        Assert.Contains("public static ref readonly ulong Limit =>", globals);
        Assert.Contains("public static ref int Counter =>", globals);
        Assert.Contains("GlobalAddress(\"FLECS_IDown_valueID_\")", globals);
        Assert.Contains("\"own_limit\",", files["Fixture.Layout.g.cs"]);
    }

    [Fact]
    public void AnArrayParameterIsAPointerToItsFirstElement()
    {
        RequireClang();

        ApiModel model = new HeaderParser(FixtureConfig(), s_root).Parse();

        // `float color[4]` is `float*` in C; passing an inline array by value would hand the function the bytes instead of an address.
        FunctionModel function = Assert.Single(model.Functions, f => f.CName == "own_set_color");
        Assert.Equal(["byte*", "float*", "InlineArray2_int*", "int*"], function.Parameters.Select(p => p.Type));
    }

    [Fact]
    public void ExcludedVariablesAreLeftOut()
    {
        RequireClang();

        BindingConfig config = FixtureConfig();
        config.ExcludeGlobals = ["^own_(limit|counter)$", "^own_table$"];
        config.GlobalRenames = new() { ["^FLECS_ID(.+)ID_$"] = "$1_id" };
        ApiModel model = new HeaderParser(config, s_root).Parse();

        Assert.Equal(["FLECS_IDown_valueID_"], model.Globals.Select(g => g.CName));
        Assert.Empty(model.Skipped);
    }

    private static (BindingConfig Config, ApiModel Model) ParseVulkan()
    {
        BindingConfig config = BindingConfig.Load(Path.Combine(s_root, "Tools/Weft.Build/Bindings/Configs/vulkan.json"));
        return (config, new VulkanRegistryParser(config, s_root).Parse());
    }

    [Fact]
    public void VulkanStructsSetTheirStructureType()
    {
        RequireClang();

        (BindingConfig config, ApiModel model) = ParseVulkan();
        Assert.Equal("RenderingInfo", model.Structs.Single(s => s.Name == "VkRenderingInfo").StructureType);
        Assert.Equal("ApplicationInfo", model.Structs.Single(s => s.Name == "VkApplicationInfo").StructureType);
        Assert.Null(model.Structs.Single(s => s.Name == "VkBaseInStructure").StructureType);
        Assert.Null(model.Structs.Single(s => s.Name == "VkExtent2D").StructureType);

        string types = CSharpEmitter.Emit(config, model)["Vk.Types.g.cs"];
        Assert.Contains("    public VkRenderingInfo()\n    {\n        SType = VkStructureType.RenderingInfo;\n    }", types.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("public VkBaseInStructure()", types);
        Assert.DoesNotContain("public VkExtent2D()", types);
    }

    /// <summary>Every binding but Steam's, whose headers may not be in the repository.</summary>
    public static TheoryData<string> CommittedBindings() =>
        [.. Directory.GetFiles(Path.Combine(s_root, "Tools/Weft.Build/Bindings/Configs"), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Where(name => name != "steam").Order(StringComparer.Ordinal)];

    /// <summary>A header or a config that changed without <c>./build.sh bindings</c> leaves the C# declarations with the parameters and fields of before: the call then passes the wrong bytes, and nothing else notices.</summary>
    [Theory]
    [MemberData(nameof(CommittedBindings))]
    public void CommittedBindingsAreCurrent(string name)
    {
        RequireClang();

        BindingConfig config = BindingConfig.Load(Path.Combine(s_root, "Tools/Weft.Build/Bindings/Configs", name + ".json"));
        string generated = Path.Combine(s_root, config.Project, "Generated");
        Dictionary<string, string> files = CSharpEmitter.Emit(config, BindingsCommand.Parse(config, s_root));
        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(generated).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        foreach ((string file, string contents) in files)
        {
            string committed = File.ReadAllText(Path.Combine(generated, file));
            Assert.True(
                committed.ReplaceLineEndings("\n") == contents.ReplaceLineEndings("\n"),
                $"{file} differs from what the generator writes: run ./build.sh bindings {name}.");
        }
    }
}
