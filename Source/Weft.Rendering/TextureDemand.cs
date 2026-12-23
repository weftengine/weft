using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>A streamed texture a material samples: with which set of texture coordinates, and how much its texture transform scales them.</summary>
internal readonly record struct StreamedUse(StreamedTexture Texture, int UvSet, float Scale)
{
    /// <summary>
    /// The streamed textures each material of a model uses, and (as a side effect) the places in the buffer of the materials where their slots are written, so that the streamer can write a new slot there when it
    /// replaces a texture's image. Entry <c>i</c> is for material <c>i</c>; there is always at least one.
    /// </summary>
    public static StreamedUse[][] Register(IReadOnlyList<MaterialData> materials, IReadOnlyList<StreamedTexture?> streamed, GpuBuffer materialBuffer)
    {
        var result = new StreamedUse[Math.Max(1, materials.Count)][];
        for (int m = 0; m < result.Length; m++)
        {
            result[m] = m < materials.Count ? Register(materials[m], streamed, materialBuffer, (uint)(m * System.Runtime.CompilerServices.Unsafe.SizeOf<GpuMaterial>())) : [];
        }

        return result;
    }

    /// <summary>The streamed textures of one material, whose <see cref="GpuMaterial"/> is at <paramref name="materialOffset"/> in <paramref name="materialBuffer"/>.</summary>
    public static StreamedUse[] Register(MaterialData material, IReadOnlyList<StreamedTexture?> streamed, GpuBuffer materialBuffer, uint materialOffset)
    {
        List<StreamedUse>? uses = null;
        TextureRef?[] slots = GpuModel.SlotRefs(material);
        for (int s = 0; s < slots.Length; s++)
        {
            if (slots[s] is not { } reference || reference.Texture < 0 || reference.Texture >= streamed.Count || streamed[reference.Texture] is not { } texture)
            {
                continue;
            }

            texture.AddReference(materialBuffer, materialOffset + (uint)GpuModel.SlotOffsets[s]);
            (uses ??= []).Add(new StreamedUse(texture, reference.TexCoord == 1 ? 1 : 0, Math.Max(MathF.Abs(reference.Scale.X), MathF.Abs(reference.Scale.Y))));
        }

        return uses is null ? [] : [.. uses];
    }
}

/// <summary>How densely a mesh's texture coordinates cover its surface: the part of a texture's size that a unit of the surface shows.</summary>
internal static class UvDensity
{
    /// <summary>
    /// For each mesh instance of the model, the square root of the area of its triangles in texture coordinates over their area in the model's space, for the first set and the second: multiplied by the size of
    /// a texture it is how many texels of level 0 cover a unit of the model. A mesh with no area gets 0.
    /// </summary>
    public static Vector2[] OfNodes(ModelData model)
    {
        var perMesh = new (double Position, double Uv0, double Uv1)[model.Meshes.Count];
        for (int i = 0; i < perMesh.Length; i++)
        {
            perMesh[i] = Areas(model.Meshes[i]);
        }

        var result = new Vector2[model.Instances.Count];
        for (int i = 0; i < result.Length; i++)
        {
            MeshInstance instance = model.Instances[i];
            (double position, double uv0, double uv1) = perMesh[instance.Mesh];
            Matrix4x4 world = instance.World;
            double determinant = Math.Abs((double)world.GetDeterminant());
            double areaScale = Math.Pow(Math.Max(determinant, 1e-30), 2.0 / 3.0);
            double worldArea = position * areaScale;
            result[i] = worldArea > 1e-20 ? new Vector2((float)Math.Sqrt(uv0 / worldArea), (float)Math.Sqrt(uv1 / worldArea)) : Vector2.Zero;
        }

        return result;
    }

    private static (double Position, double Uv0, double Uv1) Areas(MeshData mesh)
    {
        double position = 0;
        double uv0 = 0;
        double uv1 = 0;
        Vertex[] vertices = mesh.Vertices;
        uint[] indices = mesh.Indices;
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            ref readonly Vertex a = ref vertices[indices[i]];
            ref readonly Vertex b = ref vertices[indices[i + 1]];
            ref readonly Vertex c = ref vertices[indices[i + 2]];
            position += 0.5 * Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length();
            uv0 += 0.5 * Math.Abs(Cross(b.Uv0 - a.Uv0, c.Uv0 - a.Uv0));
            uv1 += 0.5 * Math.Abs(Cross(b.Uv1 - a.Uv1, c.Uv1 - a.Uv1));
        }

        return (position, uv0, uv1);
    }

    private static double Cross(Vector2 a, Vector2 b) => ((double)a.X * b.Y) - ((double)a.Y * b.X);
}

/// <summary>The CPU's estimate of what a frame needs of the streamed textures: from where the placements are, how big they look and how densely their textures cover them. For the textures the GPU's feedback watches it is a prefetch only; for the others (those only a custom material shader samples) it is the demand.</summary>
internal static class TextureDemand
{
    /// <summary>How much wider than the view a part may be and still count as seen: the camera turns and the texture should be there.</summary>
    public const float FrustumMargin = 1.5f;

    /// <summary>
    /// Tells the streamer the finest level the textures of the terrains' layers could be sampled at: the layer repeats every <c>tiling</c> metres, so a texture of <c>n</c> texels has <c>n / tiling</c> texels a metre, and the nearest
    /// ground is as far as the box of the terrain is from the camera (at least the near plane). The feedback of the forward pass is what decides after that; this is the first guess.
    /// </summary>
    public static void RequestTerrains(TextureStreamer streamer, List<TerrainPlacement> terrains, List<GpuMaterialResource?> layers, Camera camera, uint height)
    {
        if (terrains.Count == 0 || height == 0)
        {
            return;
        }

        foreach (TerrainPlacement terrain in terrains)
        {
            Weft.Content.Terrain.TerrainData data = terrain.Data;
            Vector3 origin = terrain.Position.RelativeTo(camera.Position);
            var low = new Vector3(origin.X, origin.Y + data.MinHeight, origin.Z);
            var high = new Vector3(origin.X + data.Size, origin.Y + data.MaxHeight, origin.Z + data.Size);
            Vector3 nearest = Vector3.Clamp(Vector3.Zero, low, high);
            float distance = MathF.Max(nearest.Length(), camera.Near);
            for (int layer = 0; layer < data.Asset.Layers.Count && terrain.LayerStart + layer < layers.Count; layer++)
            {
                if (layers[terrain.LayerStart + layer] is not { } material)
                {
                    continue;
                }

                float tiling = MathF.Max(data.Asset.Layers[layer].Tiling, 1e-3f);
                foreach (StreamedUse use in material.Uses)
                {
                    StreamedTexture texture = use.Texture;
                    float texelsPerUnit = use.Scale * Math.Max(texture.Width, texture.Height) / tiling;
                    streamer.Estimate(texture, TextureStreamPolicy.WantedTop(texelsPerUnit, distance, height, camera.VerticalFov, texture.Cap, texture.Tail));
                }
            }
        }
    }

    /// <summary>
    /// Tells the streamer the finest level each streamed texture of the placed models could be sampled at (<see cref="TextureStreamer.Estimate"/>): for each mesh instance in front of the camera (with a margin), the distance to
    /// its box gives how many pixels a unit of the model covers, and the density of its texture coordinates how many texels (<see cref="TextureStreamPolicy.WantedTop"/>).
    /// </summary>
    public static void Request(TextureStreamer streamer, List<Placement> placements, List<GpuMaterialResource?> slotOverrides, Camera camera, uint width, uint height)
    {
        if (placements.Count == 0 || height == 0)
        {
            return;
        }

        float aspect = width / (float)height;
        float tanY = MathF.Tan(camera.VerticalFov * 0.5f) * FrustumMargin;
        float tanX = tanY * aspect;
        float edgeX = MathF.Sqrt(1f + (tanX * tanX));
        float edgeY = MathF.Sqrt(1f + (tanY * tanY));
        Vector3 forward = camera.Forward;
        Vector3 right = camera.Right;
        Vector3 up = Vector3.Cross(right, forward);

        foreach (Placement placement in placements)
        {
            GpuModel model = placement.Model;
            if (model.NodeUvDensity.Length == 0)
            {
                continue;
            }

            Vector3 origin = placement.Position.RelativeTo(camera.Position);
            bool upright = placement.IsUpright;
            float scaleLargest = upright ? 1f : MathF.Max(MathF.Abs(placement.Scale.X), MathF.Max(MathF.Abs(placement.Scale.Y), MathF.Abs(placement.Scale.Z)));
            float scaleMean = upright ? 1f : MathF.Max(MathF.Cbrt(MathF.Abs(placement.Scale.X * placement.Scale.Y * placement.Scale.Z)), 1e-6f);
            ModelNode[] nodes = model.Nodes;
            for (int n = 0; n < nodes.Length; n++)
            {
                ModelNode node = nodes[n];
                GpuMaterialResource? replaced = placement.MaterialFor(node.Material, slotOverrides);
                StreamedUse[] uses = replaced is not null ? replaced.Uses : node.Material < (uint)model.MaterialUses.Length ? model.MaterialUses[node.Material] : [];
                if (uses.Length == 0)
                {
                    continue;
                }

                Vector3 center = upright ? node.BoxCenter : Vector3.Transform(node.BoxCenter * placement.Scale, placement.Rotation);
                Vector3 position = origin + center;
                float radius = node.BoxExtents.Length() * scaleLargest;
                float z = Vector3.Dot(position, forward);
                if (z + radius <= 0f || MathF.Abs(Vector3.Dot(position, right)) > (z * tanX) + (radius * edgeX) || MathF.Abs(Vector3.Dot(position, up)) > (z * tanY) + (radius * edgeY))
                {
                    continue;
                }

                float distance = MathF.Max(position.Length() - radius, camera.Near);
                Vector2 density = model.NodeUvDensity[n] / scaleMean;
                foreach (StreamedUse use in uses)
                {
                    StreamedTexture texture = use.Texture;
                    float texelsPerUnit = (use.UvSet == 1 ? density.Y : density.X) * use.Scale * Math.Max(texture.Width, texture.Height);
                    streamer.Estimate(texture, TextureStreamPolicy.WantedTop(texelsPerUnit, distance, height, camera.VerticalFov, texture.Cap, texture.Tail));
                }
            }
        }
    }
}
