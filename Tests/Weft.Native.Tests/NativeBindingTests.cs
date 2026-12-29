using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Interop;
using Xunit;
using Ecs = Weft.Native.Flecs.Ecs;
using ImGui = Weft.Native.CImGui.ImGui;
using Lua = Weft.Native.Luau.Lua;
using SDL = Weft.Native.Sdl.SDL;
using Vk = Weft.Native.Vulkan.Vk;
using AudioDecodeApi = Weft.Native.AudioDecode.AudioDecode;
using NetApi = Weft.Native.Net.Net;
using OpenALApi = Weft.Native.OpenAL.OpenAL;
using CgltfApi = Weft.Native.Cgltf.Cgltf;
using UfbxApi = Weft.Native.Ufbx.Ufbx;
using ExrApi = Weft.Native.Exr.Exr;
using FtApi = Weft.Native.FreeType.FT;
using GizmoApi = Weft.Native.ImGuizmo.Gizmo;
using JoltApi = Weft.Native.Jolt.Jolt;
using NodesApi = Weft.Native.ImNodes.Nodes;
using PlotApi = Weft.Native.ImPlot.Plot;
using RmlApi = Weft.Native.RmlUi.Rml;
using KtxApi = Weft.Native.Ktx.Ktx;
using MeshoptApi = Weft.Native.Meshopt.Meshopt;
using MtlApi = Weft.Native.Metal.Mtl;
using SlangApi = Weft.Native.Slang.Slang;
using Stbi = Weft.Native.Stb.Stbi;
using SteamApi = Weft.Native.Steam.Steam;
using TracyApi = Weft.Native.Tracy.Tracy;
using RecastApi = Weft.Native.Recast.Recast;
using VhacdApi = Weft.Native.Vhacd.Vhacd;
using VmaApi = Weft.Native.Vma.Vma;
using ZstdApi = Weft.Native.Zstd.Zstd;

namespace Weft.Native.Tests;

/// <summary>Checks every generated binding assembly against the native library it was generated from.</summary>
public class NativeBindingTests
{
    public static TheoryData<string> Bindings => new(BindingAssemblies.Keys);

    private static readonly Dictionary<string, Assembly> BindingAssemblies = new()
    {
        ["Sdl"] = typeof(SDL).Assembly,
        ["Flecs"] = typeof(Ecs).Assembly,
        ["Luau"] = typeof(Lua).Assembly,
        ["CImGui"] = typeof(ImGui).Assembly,
        ["Vulkan"] = typeof(Vk).Assembly,
        ["Vma"] = typeof(VmaApi).Assembly,
        ["Meshopt"] = typeof(MeshoptApi).Assembly,
        ["Cgltf"] = typeof(CgltfApi).Assembly,
        ["Ufbx"] = typeof(UfbxApi).Assembly,
        ["Exr"] = typeof(ExrApi).Assembly,
        ["Stb"] = typeof(Stbi).Assembly,
        ["AudioDecode"] = typeof(AudioDecodeApi).Assembly,
        ["OpenAL"] = typeof(OpenALApi).Assembly,
        ["Net"] = typeof(NetApi).Assembly,
        ["Ktx"] = typeof(KtxApi).Assembly,
        ["Jolt"] = typeof(JoltApi).Assembly,
        ["Tracy"] = typeof(TracyApi).Assembly,
        ["Vhacd"] = typeof(VhacdApi).Assembly,
        ["Recast"] = typeof(RecastApi).Assembly,
        ["Steam"] = typeof(SteamApi).Assembly,
        ["Slang"] = typeof(SlangApi).Assembly,
        ["Zstd"] = typeof(ZstdApi).Assembly,
        ["FreeType"] = typeof(FtApi).Assembly,
        ["Metal"] = typeof(MtlApi).Assembly,
        ["RmlUi"] = typeof(RmlApi).Assembly,
        ["ImGuizmo"] = typeof(GizmoApi).Assembly,
        ["ImPlot"] = typeof(PlotApi).Assembly,
        ["ImNodes"] = typeof(NodesApi).Assembly,
    };

    /// <summary>The bindings whose C API has no struct of a known size: ImGuizmo takes plain floats, imnodes and OpenAL only hand out opaque contexts and devices.</summary>
    private static readonly string[] NoSizedStructs = ["ImGuizmo", "ImNodes", "OpenAL"];

    [Theory]
    [MemberData(nameof(Bindings))]
    public void EveryEntryPointResolves(string binding)
    {
        Assembly assembly = BindingAssemblies[binding];
        var imports = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => (Method: m, Import: m.GetCustomAttribute<DllImportAttribute>()))
            .Where(x => x.Import is not null)
            .ToList();
        Assert.NotEmpty(imports);

        string library = imports[0].Import!.Value;
        IntPtr handle = NativeRequirements.Require(assembly, library);

        List<string> missing = imports
            .Select(x => x.Import!.EntryPoint ?? x.Method.Name)
            .Where(entry => !NativeLibrary.TryGetExport(handle, entry, out _))
            .ToList();
        Assert.True(missing.Count == 0, $"{missing.Count} entry points are not exported by {library}: {string.Join(", ", missing.Take(20))}");

        // Exported variables are properties over the symbol's address, so the layout class lists their symbols.
        if (assembly.GetTypes().Select(t => t.GetField("ExportedGlobals", BindingFlags.Public | BindingFlags.Static)).FirstOrDefault(f => f is not null) is { } globals)
        {
            List<string> missingGlobals = ((string[])globals.GetValue(null)!).Where(symbol => !NativeLibrary.TryGetExport(handle, symbol, out _)).ToList();
            Assert.True(missingGlobals.Count == 0, $"{missingGlobals.Count} variables are not exported by {library}: {string.Join(", ", missingGlobals.Take(20))}");
        }
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public void StructLayoutsMatchC(string binding)
    {
        Assembly assembly = BindingAssemblies[binding];
        Type layout = assembly.GetTypes().First(t => t.GetField("Layouts", BindingFlags.Public | BindingFlags.Static)?.FieldType == typeof((Type, int, int[])[]));
        var expected = ((Type Type, int Size, int[] Offsets)[])layout.GetField("Layouts")!.GetValue(null)!;

        // A binding whose structs are all opaque handles (or that has none) has no layout to check.
        if (expected.Length == 0)
        {
            Assert.Contains(binding, NoSizedStructs);
            return;
        }

        // C's long and the packing of Steam's callbacks are different on Windows, and with them these structs.
        if (OperatingSystem.IsWindows() && layout.GetField("WindowsLayouts") is { } windows)
        {
            var there = ((Type Type, int Size, int[] Offsets)[])windows.GetValue(null)!;
            expected = [.. expected.ExceptBy(there.Select(e => e.Type), e => e.Type), .. there];
        }

        var wrong = new List<string>();
        foreach ((Type type, int size, int[] offsets) in expected)
        {
            (int actualSize, int[] actualOffsets) = LayoutOf(type);
            if (size != actualSize || !offsets.SequenceEqual(actualOffsets))
            {
                wrong.Add($"{type.Name}: C {size} [{string.Join(", ", offsets)}], C# {actualSize} [{string.Join(", ", actualOffsets)}]");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} struct layouts differ: {string.Join("; ", wrong.Take(20))}");
    }

    /// <summary>The size of a struct and the offsets of its fields, in the order they are declared, as the runtime lays them out in memory (<see cref="Marshal.OffsetOf(Type, string)"/> is about marshalling).</summary>
    private static (int Size, int[] Offsets) LayoutOf(Type type)
    {
        FieldInfo[] fields = [.. type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).OrderBy(f => f.MetadataToken)];
        var method = new DynamicMethod("LayoutOf", typeof(void), [typeof(int[])], typeof(NativeBindingTests).Module, skipVisibility: true);
        ILGenerator il = method.GetILGenerator();
        il.DeclareLocal(type);
        for (int i = 0; i < fields.Length; i++)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldloca_S, (byte)0);
            il.Emit(OpCodes.Ldflda, fields[i]);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Ldloca_S, (byte)0);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Stelem_I4);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, fields.Length);
        il.Emit(OpCodes.Sizeof, type);
        il.Emit(OpCodes.Stelem_I4);
        il.Emit(OpCodes.Ret);

        int[] layout = new int[fields.Length + 1];
        method.Invoke(null, [layout]);
        return (layout[^1], layout[..^1]);
    }
}
