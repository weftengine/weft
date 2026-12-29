using System;
using System.Text;
using Weft.Native.Ufbx;
using Xunit;
using UfbxApi = Weft.Native.Ufbx.Ufbx;

namespace Weft.Native.Tests;

/// <summary>Reads a triangle and something that is no model with ufbx.</summary>
public unsafe class UfbxSmokeTests
{
    [Fact]
    public void UfbxReadsATriangleAndRefusesJunk()
    {
        NativeRequirements.Require(typeof(UfbxApi).Assembly, "ufbx");

        byte[] obj = Encoding.ASCII.GetBytes("o Triangle\nv 0 0 0\nv 1 0 0\nv 0 2 0\nf 1 2 3\n");
        LoadOpts options = default;
        Error error;
        fixed (byte* data = obj)
        {
            Scene* scene = UfbxApi.LoadMemory(data, (nuint)obj.Length, &options, &error);
            Assert.True(scene != null);
            Assert.Equal(1u, (uint)scene->Meshes.Count);
            Mesh* mesh = scene->Meshes.Data[0];
            Assert.Equal(3u, (uint)mesh->NumVertices);
            Assert.Equal(1u, (uint)mesh->NumTriangles);
            Assert.Equal(2.0, mesh->Vertices.Data[2].Y);
            UfbxApi.FreeScene(scene);
        }

        fixed (byte* junk = "Kaydara FBX Binary  \0nothing"u8)
        {
            Assert.True(UfbxApi.LoadMemory(junk, 20, &options, &error) == null);
            Assert.NotEqual(ErrorType.None, error.Type);
        }
    }
}
