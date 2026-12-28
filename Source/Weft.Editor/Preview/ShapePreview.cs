using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Materials;
using Weft.Core.Logging;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>What the preview of a material is drawn on.</summary>
public enum PreviewShape
{
    /// <summary>A sphere.</summary>
    Sphere,

    /// <summary>A cube.</summary>
    Cube,

    /// <summary>A square plane.</summary>
    Plane,
}

/// <summary>
/// The picture of a material on a sphere, a cube or a plane that a person turns, drawn by the editor's preview renderer (<see cref="ThumbnailGpu"/>: the renderer of the thumbnails, so the picture is what the asset browser would
/// show). What the material is made from is the subclass's: <see cref="GraphPreview"/> a visual shader as it is being edited, <see cref="MaterialPreview"/> a material.
/// </summary>
/// <param name="renderer">What draws the picture; null: the editor's preview renderer (<see cref="ThumbnailGpuSource.GetPreview"/> of the context).</param>
public abstract class ShapePreview(Func<IThumbnailGpu?>? renderer) : IDisposable
{
    private const float CubeSide = 0.62f;
    private const float PlaneSide = 1.1f;

    private IThumbnailTexture? _texture;

    /// <summary>What the picture is drawn on.</summary>
    public PreviewShape Shape { get; set; }

    /// <summary>The turn of the object around the vertical axis, in radians (dragging sideways).</summary>
    public float Yaw { get; set; } = 0.5f;

    /// <summary>The tilt of the object, in radians (dragging up and down).</summary>
    public float Pitch { get; set; } = -0.25f;

    /// <summary>The picture (null until the first one is made), with its size in pixels.</summary>
    public IThumbnailTexture? Texture => _texture;

    /// <summary>Why there is no picture, or none of what is edited now; null when there is.</summary>
    public string? Problem { get; protected set; }

    /// <summary>Whether a picture is being prepared.</summary>
    public abstract bool Busy { get; }

    /// <summary>The picture has to be drawn again.</summary>
    protected bool Dirty { get; set; }

    /// <summary>Why the picture that was asked for last could not be made, or null.</summary>
    protected string? Failure { get; set; }

    /// <summary>Asks for the picture to be drawn again (the shape or the turn changed).</summary>
    public void Invalidate() => Dirty = true;

    /// <summary>Draws <paramref name="sphere"/>'s material on the shape when the picture is <see cref="Dirty"/> and there is a renderer. <paramref name="path"/> is for the log.</summary>
    protected void Redraw(EditorContext ctx, ModelData sphere, MaterialShader? shader, string path)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(sphere);
        if (!Dirty || (renderer is null ? ctx.ThumbnailGpu?.GetPreview() : renderer()) is not { IsUsable: true } gpu)
        {
            return;
        }

        Dirty = false;
        try
        {
            IThumbnailTexture next = gpu.Render(WithShape(sphere), shader);
            Release(ctx);
            _texture = next;
            Failure = null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Failure = "The preview could not be drawn (the console says why).";
            Log.Error("Preview", $"The preview of {path} could not be drawn: {e.Message}");
        }
    }

    // The mesh of the shape, turned by the person's drag; the bounds are those of the sphere for every shape, so the picture does not change its size as the object turns.
    private ModelData WithShape(ModelData sphere)
    {
        MeshData mesh = Shape switch
        {
            PreviewShape.Cube => ProceduralMeshes.Box("Preview cube", new Vector3(CubeSide), 0),
            PreviewShape.Plane => ProceduralMeshes.Plane("Preview plane", PlaneSide, PlaneSide, 0),
            _ => sphere.Meshes[0],
        };

        return new ModelData
        {
            Name = sphere.Name,
            Meshes = [mesh],
            Instances = [new MeshInstance(0, Matrix4x4.CreateFromYawPitchRoll(Yaw, Pitch, 0f))],
            Materials = sphere.Materials,
            Textures = sphere.Textures,
            Lights = [],
            BoundsMin = sphere.BoundsMin,
            BoundsMax = sphere.BoundsMax,
        };
    }

    /// <summary>Gives the picture's texture back (to be freed once no frame reads it).</summary>
    public void Release(EditorContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (_texture is not null && ctx.Defer is { } defer)
        {
            defer(_texture);
        }
        else
        {
            _texture?.Dispose();
        }

        _texture = null;
    }

    /// <summary>Frees the picture at once: only for what is closed together with the device.</summary>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Frees what the preview holds.</summary>
    protected virtual void Dispose(bool disposing)
    {
        _texture?.Dispose();
        _texture = null;
    }
}
