using System.Collections.Generic;
using System.Numerics;
using Weft.Content;

namespace Weft.Rendering;

/// <summary>
/// One mesh instance of a model as the editor sees it for picking: the box around its mesh, placed in the model's space by the instance's matrix, and the material slot it is drawn with. A model's
/// parts are what a ray is tested against to find which material a pointer is over (see <see cref="ModelLibrary.PartsOf"/>).
/// </summary>
/// <param name="World">The instance's matrix, from the mesh's own space to the model's space (translation included).</param>
/// <param name="Min">The low corner of the mesh's box, in its own space.</param>
/// <param name="Max">The high corner of the mesh's box, in its own space.</param>
/// <param name="Slot">The index of the model's material this mesh is drawn with, which is the slot of <see cref="MaterialSlots"/> that replaces it.</param>
public readonly record struct ModelPart(Matrix4x4 World, Vector3 Min, Vector3 Max, int Slot)
{
    /// <summary>The parts of a model: one for each mesh instance that has vertices. A mesh with no material uses slot 0, as the renderer does.</summary>
    public static ModelPart[] Of(ModelData model)
    {
        var parts = new List<ModelPart>(model.Instances.Count);
        foreach (MeshInstance instance in model.Instances)
        {
            MeshData mesh = model.Meshes[instance.Mesh];
            if (mesh.Vertices.Length == 0)
            {
                continue;
            }

            parts.Add(new ModelPart(instance.World, mesh.BoundsMin, mesh.BoundsMax, mesh.MaterialIndex >= 0 ? mesh.MaterialIndex : 0));
        }

        return [.. parts];
    }
}
