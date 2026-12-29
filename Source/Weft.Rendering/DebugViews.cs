using System;
using System.Collections.Generic;
using System.Linq;

namespace Weft.Rendering;

/// <summary>What the picture shows (<see cref="RenderSettings.Debug"/>): the scene as it is, or one part of how it is made. <see cref="DebugViews"/> names them. The numbers are the shaders' (<c>DEBUG_*</c> in <c>common.slang</c>): from
/// <see cref="Unlit"/> on the view shows data in place of light.</summary>
public enum DebugView
{
    /// <summary>The scene as the game shows it.</summary>
    None = 0,

    /// <summary>Shades each pixel by how many lights its cluster has: black none, blue one, green a few, red eight or more.</summary>
    ClusterLights = 1,

    /// <summary>Shades without the multiple-scattering energy compensation (see <c>Docs/manual/graphics/materials.md</c>): what the single-scattering GGX alone gives, to see how much light the compensation adds (rough metals show it best).</summary>
    SingleScattering = 2,

    /// <summary>Tints each lit pixel by the directional shadow cascade that shadows it (red, green, blue, yellow).</summary>
    ShadowCascades = 3,

    /// <summary>Displays the denoised Ground-Truth Ambient Occlusion buffer on opaque and masked geometry.</summary>
    AmbientOcclusion = 4,

    /// <summary>Gives each draw a colour of its own: each cluster of a mesh drawn by clusters (Docs/engine/graphics/cluster-lod.md), each mesh instance of the others.</summary>
    Clusters = 5,

    /// <summary>The light alone: every surface is a plain grey, without its normal map.</summary>
    Lighting = 6,

    /// <summary>The light alone, on the normal maps too: every surface is a plain grey.</summary>
    DetailLighting = 7,

    /// <summary>Every surface is a mirror: what there is to reflect.</summary>
    Reflections = 8,

    /// <summary>The scene as it is with the edges of its triangles over it.</summary>
    ShadedWireframe = 9,

    /// <summary>The base colour, without any light.</summary>
    Unlit = 16,

    /// <summary>The normals in the world's axes, normal maps included: red is x, green y, blue z, and grey is 0.</summary>
    WorldNormals = 17,

    /// <summary>The roughness: black is a mirror, white is rough.</summary>
    Roughness = 18,

    /// <summary>The metalness: white is metal.</summary>
    Metallic = 19,

    /// <summary>The occlusion of the materials' textures, without the one of the screen (<see cref="AmbientOcclusion"/>).</summary>
    MaterialOcclusion = 20,

    /// <summary>What the surfaces give off, as bright as the camera sees it.</summary>
    Emissive = 21,

    /// <summary>How far the surfaces are: black at the camera, half grey at 20 metres, white far away.</summary>
    Depth = 22,

    /// <summary>A colour for each level of detail: white for the mesh as it is, then red, orange, yellow, green, cyan, blue and violet.</summary>
    LodLevels = 23,

    /// <summary>How many texels of the base colour texture lie on a metre: blue 32, green 256, red 2048. Grey without a texture.</summary>
    TextureDensity = 24,

    /// <summary>The mipmap level of the base colour texture that the pixels need, in the colours of <see cref="LodLevels"/>; magenta where it is not loaded.</summary>
    MipLevels = 25,

    /// <summary>How many surfaces lie over each other at each pixel, hidden ones and particles too: dark red for one, orange for ten, white for many.</summary>
    Overdraw = 26,

    /// <summary>The edges of the triangles alone, a colour for each mesh; the ground's in the colours of <see cref="LodLevels"/>.</summary>
    Wireframe = 27,
}

/// <summary>A <see cref="DebugView"/> as people choose it.</summary>
/// <param name="View">The view.</param>
/// <param name="Id">Its name in scripts (<c>debug_draw.set_view</c>).</param>
/// <param name="Group">What it is listed under in a menu; empty for the picture itself.</param>
/// <param name="Name">Its name in a menu.</param>
/// <param name="Description">What it shows, in one sentence.</param>
public sealed record DebugViewInfo(DebugView View, string Id, string Group, string Name, string Description);

/// <summary>Every <see cref="DebugView"/>, in the order of the menus.</summary>
public static class DebugViews
{
    /// <summary>The views, those of one group next to each other.</summary>
    public static IReadOnlyList<DebugViewInfo> All { get; } =
    [
        new(DebugView.None, "final", "", "Final picture", "The scene as the game shows it"),
        new(DebugView.Unlit, "unlit", "", "Unlit", "The base color of the materials, without any light"),
        new(DebugView.Wireframe, "wireframe", "", "Wireframe", "The edges of the triangles, a color for each mesh"),
        new(DebugView.ShadedWireframe, "shaded_wireframe", "", "Shaded wireframe", "The scene with the edges of its triangles over it"),

        new(DebugView.Lighting, "lighting", "Light", "Lighting only", "Every surface is a plain grey, without its normal map"),
        new(DebugView.DetailLighting, "detail_lighting", "Light", "Detail lighting", "Every surface is a plain grey, with its normal map"),
        new(DebugView.Reflections, "reflections", "Light", "Reflections", "Every surface is a mirror"),
        new(DebugView.AmbientOcclusion, "ambient_occlusion", "Light", "Ambient occlusion", "Only how much ambient light corners and creases get"),
        new(DebugView.ShadowCascades, "shadow_cascades", "Light", "Shadow cascades", "Which cascade of the sun's shadow each pixel uses"),
        new(DebugView.SingleScattering, "single_scattering", "Light", "Single scattering", "Rough metals without the light that bounces more than once in them"),

        new(DebugView.WorldNormals, "normals", "Surfaces", "World normals", "Red is x, green is y (up), blue is z, with the normal maps"),
        new(DebugView.Roughness, "roughness", "Surfaces", "Roughness", "Black is a mirror, white is rough"),
        new(DebugView.Metallic, "metallic", "Surfaces", "Metalness", "White is metal"),
        new(DebugView.MaterialOcclusion, "material_occlusion", "Surfaces", "Material occlusion", "The occlusion in the materials' textures"),
        new(DebugView.Emissive, "emissive", "Surfaces", "Emission", "What the surfaces give off, as bright as the camera sees it"),
        new(DebugView.Depth, "depth", "Surfaces", "Depth", "Black at the camera, half grey at 20 metres, white far away"),

        new(DebugView.ClusterLights, "light_count", "Cost", "Lights per cluster", "How many lights reach each part of the picture: black none, blue one, green a few, red eight or more"),
        new(DebugView.Overdraw, "overdraw", "Cost", "Overdraw", "How many surfaces and particles lie over each other: dark red one, orange ten, white many"),
        new(DebugView.LodLevels, "lod_levels", "Cost", "Levels of detail", "White is the mesh as it is; red, orange, yellow, green, cyan and blue are coarser and coarser"),
        new(DebugView.Clusters, "clusters", "Cost", "Mesh clusters", "Each cluster of a mesh in a color of its own"),
        new(DebugView.TextureDensity, "texture_density", "Cost", "Texture density", "Texels of the base color texture on a metre: blue 32, green 256, red 2048"),
        new(DebugView.MipLevels, "mip_levels", "Cost", "Mipmap levels", "The level of the base color texture each pixel needs, in the colors of the levels of detail; magenta is not loaded"),
    ];

    /// <summary>What the menus say of <paramref name="view"/>.</summary>
    public static DebugViewInfo Of(DebugView view) => All.First(info => info.View == view);

    /// <summary>The view with the <paramref name="id"/>, or null.</summary>
    public static DebugViewInfo? Find(string id) => All.FirstOrDefault(info => info.Id == id);

    /// <summary>
    /// Whether the view shows data in place of light: what the shaders write is what the display gets, without anti-aliasing, fog, sky, bloom, tone mapping or colour grading, and the exposure stays as it was.
    /// </summary>
    public static bool IsData(DebugView view) => view >= DebugView.Unlit;

    /// <summary>Whether the view draws the geometry itself (its edges, its count) in place of its surfaces.</summary>
    internal static bool IsGeometry(DebugView view) => view is DebugView.Wireframe or DebugView.Overdraw;
}

/// <summary>
/// What a person who looks at a scene chose to see of how it is made: one object for a session, which its renderer reads every frame, and which the scripts (<c>debug_draw.set_view</c>), the dev overlay and the editor's
/// menu change.
/// </summary>
public sealed class DebugViewOptions
{
    /// <summary>What the picture shows.</summary>
    public DebugView View { get; set; }

    /// <summary>Whether a box is drawn around every mesh: what the culling tests.</summary>
    public bool ShowBounds { get; set; }

    /// <summary>
    /// Whether the culling and the levels of detail of the meshes stay as they are for where the camera is when this is set, while the camera moves on: what is not drawn from there can be seen to be missing from elsewhere. The view
    /// volume of that camera is drawn. Nothing is left out for being hidden behind something meanwhile.
    /// </summary>
    public bool FreezeCulling { get; set; }

    /// <summary>Whether nothing was chosen: the picture of the game.</summary>
    public bool IsDefault => View == DebugView.None && !ShowBounds && !FreezeCulling;

    /// <summary>Takes over what <paramref name="other"/> has.</summary>
    public void CopyFrom(DebugViewOptions other)
    {
        ArgumentNullException.ThrowIfNull(other);
        View = other.View;
        ShowBounds = other.ShowBounds;
        FreezeCulling = other.FreezeCulling;
    }
}
