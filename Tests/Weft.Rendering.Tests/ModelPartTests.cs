using System.Numerics;
using Weft.Content;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The boxes of a model's mesh instances that the editor picks a material slot with (no GPU).</summary>
public class ModelPartTests
{
    private static MeshData Mesh(string name, int material, int vertices) =>
        new(name, new Vertex[vertices], [], material, new Vector3(-1f, 0f, 2f), new Vector3(1f, 3f, 4f));

    [Fact]
    public void EachMeshInstanceIsAPartWithItsMatrixItsBoxAndItsMaterialSlot()
    {
        Matrix4x4 moved = Matrix4x4.CreateTranslation(5f, 0f, 0f);
        var model = new ModelData
        {
            Name = "m",
            Meshes = [Mesh("a", 1, 3), Mesh("none", -1, 3), Mesh("empty", 0, 0)],
            Instances = [new MeshInstance(0, Matrix4x4.Identity), new MeshInstance(0, moved), new MeshInstance(1, Matrix4x4.Identity), new MeshInstance(2, Matrix4x4.Identity)],
            Materials = [],
            Textures = [],
            Lights = [],
            Skins = [],
            Animations = [],
            BoundsMin = Vector3.Zero,
            BoundsMax = Vector3.One,
        };

        ModelPart[] parts = ModelPart.Of(model);

        Assert.Equal(3, parts.Length);                       // the mesh without vertices has nothing to point at
        Assert.Equal(1, parts[0].Slot);
        Assert.Equal(moved, parts[1].World);
        Assert.Equal(new Vector3(-1f, 0f, 2f), parts[1].Min);
        Assert.Equal(new Vector3(1f, 3f, 4f), parts[1].Max);
        Assert.Equal(0, parts[2].Slot);                      // a mesh without a material is drawn with the model's first, as the renderer does
    }
}
