using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Editor.Graphs;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>What the material preview of a visual shader is drawn on.</summary>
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
/// The picture of a visual shader's material in the editor: a sphere, a cube or a plane drawn with the material that the graph compiles to <em>as it is now</em> (not as it was saved), by the editor's preview renderer
/// (<see cref="ThumbnailGpu"/>: the renderer of the thumbnails, so the picture is what the asset browser would show and nothing new draws). The picture is made again when the graph's code or textures change, once the
/// editing has paused (a drag over a number changes the code every frame, and making the shader takes the renderer a moment), and when the shape or the turn of the object changes.
/// </summary>
/// <param name="renderer">What draws the picture; null: the editor's preview renderer (<see cref="ThumbnailGpuSource.GetPreview"/> of the context).</param>
public sealed class GraphPreview(Func<IThumbnailGpu?>? renderer = null) : IDisposable
{
    /// <summary>How long the graph's code has to stay the same before the picture is made again, in seconds.</summary>
    public const double SettleSeconds = 0.4;

    private const float CubeSide = 0.62f;
    private const float PlaneSide = 1.1f;

    private string? _source;
    private string _shown = "";
    private string _textures = "";
    private double _changedAt;
    private Task<Prepared>? _loading;
    private Prepared? _prepared;
    private bool _dirty;
    private IThumbnailTexture? _texture;
    private string? _failure; // why the source that was tried last (_shown) has no picture: it stays until there is another source to try
    private string? _problem;

    /// <summary>What the picture is drawn on.</summary>
    public PreviewShape Shape { get; set; }

    /// <summary>The turn of the object around the vertical axis, in radians (dragging sideways).</summary>
    public float Yaw { get; set; } = 0.5f;

    /// <summary>The tilt of the object, in radians (dragging up and down).</summary>
    public float Pitch { get; set; } = -0.25f;

    /// <summary>The picture (null until the first one is made, and while the graph has never compiled), with its size in pixels.</summary>
    public IThumbnailTexture? Texture => _texture;

    /// <summary>Why there is no picture, or null.</summary>
    public string? Problem => _problem;

    /// <summary>Whether a picture is being prepared (textures are read) or waits for the editing to pause.</summary>
    public bool Busy => _loading is { IsCompleted: false } || (_source is not null && _source != _shown);

    /// <summary>Asks for the picture to be drawn again (the shape or the turn changed).</summary>
    public void Invalidate() => _dirty = true;

    private sealed record Prepared(ModelData Model, MaterialShader Shader, string Source, string Textures);

    /// <summary>
    /// Called every frame with the graph being edited. <paramref name="settled"/> is false while the author is dragging or typing (the picture waits). Draws the picture when it has to be.
    /// </summary>
    public void Update(EditorContext ctx, EditorProject project, GraphEditorModel model, double now, bool settled)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(model);
        if (model.LastCompile is not { Success: true } compile)
        {
            _problem = model.LastCompile is null ? null : "The graph does not compile; the picture is the last one that did.";
            return;
        }

        string textures = string.Join('|', compile.Textures.Select(t => $"{t.Slot}={t.Texture}"));
        if (compile.SlangSource != _source || textures != _textures)
        {
            _source = compile.SlangSource;
            _textures = textures;
            _changedAt = now;
            _failure = null;
        }

        if (_source != _shown || _textures != (_prepared?.Textures ?? "") )
        {
            if (_loading is null && _failure is null && settled && now - _changedAt >= SettleSeconds)
            {
                Start(project, model, compile, ctx.ThumbnailGpu?.Caps ?? TextureCaps.None);
            }
        }

        if (_loading is { IsCompleted: true } done)
        {
            _loading = null;
            if (done.IsCompletedSuccessfully)
            {
                _prepared = done.Result;
                _shown = _prepared.Source;
                _dirty = true;
            }
            else
            {
                _failure = done.Exception?.GetBaseException().Message ?? "The preview could not be made.";
                _shown = _source ?? "";
                _prepared = null; // the picture before it stays, and is not turned: it is not this graph's
                Log.Error("Preview", $"The preview of {model.Path} could not be made: {_failure}");
            }
        }

        if (_dirty && _prepared is { } prepared && (renderer is null ? ctx.ThumbnailGpu?.GetPreview() : renderer()) is { IsUsable: true } gpu)
        {
            _dirty = false;
            try
            {
                IThumbnailTexture next = gpu.Render(WithShape(prepared.Model), prepared.Shader);
                Retire(ctx, _texture);
                _texture = next;
                _failure = null;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                _failure = "The preview could not be drawn (the console says why).";
                Log.Error("Preview", $"The preview of {model.Path} could not be drawn: {e.Message}");
            }
        }

        _problem = _failure;
    }

    // The textures the graph's nodes name are resolved here, on the main thread; reading and decoding them is the worker's.
    private void Start(EditorProject project, GraphEditorModel model, MaterialGraphCompileResult compile, TextureCaps caps0)
    {
        VirtualFileSystem? files = project.Session.Files;
        AssetDatabase? assets = project.Session.World.Assets;
        if (files is null || assets is null)
        {
            _failure = "The project has no assets.";
            _shown = _source ?? "";
            return;
        }

        var shaderTextures = new List<MaterialShaderTexture>();
        var paths = new List<(string Slot, string Path)>();
        foreach (MaterialGraphTexture node in compile.Textures)
        {
            if (shaderTextures.Exists(t => t.Slot == node.Slot))
            {
                continue;
            }

            if (assets.Resolve(node.Texture) is { } resolved)
            {
                string path = VfsPath.Normalize(resolved);
                shaderTextures.Add(new MaterialShaderTexture(node.Slot, path, MaterialMapper.IsSrgb(node.Slot)));
                paths.Add((node.Slot, path));
            }
        }

        var shader = new MaterialShader(model.Path, compile.SlangSource, shaderTextures, [model.Path, .. paths.Select(p => p.Path)], []);
        string[] roots = [.. assets.Roots];
        TextureCaps caps = caps0;
        string source = compile.SlangSource;
        string textures = _textures;
        string name = VfsPath.FileName(model.Path);
        _loading = Task.Run(() =>
        {
            var material = new ResolvedMaterial(default, AlphaMode.Opaque, 0.5f, false, [], [], []);
            ModelData model = ProjectThumbnailContent.LoadMaterial(files, roots, material, name, paths, caps, CancellationToken.None);
            return new Prepared(model, shader, source, textures);
        });
    }

    // The mesh of the shape, turned by the author's drag; the bounds are those of the sphere for every shape, so the picture does not change its size as the object turns.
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

    private static void Retire(EditorContext ctx, IThumbnailTexture? texture)
    {
        if (texture is null)
        {
            return;
        }

        if (ctx.Defer is { } defer)
        {
            defer(texture);
        }
        else
        {
            texture.Dispose();
        }
    }

    /// <summary>Gives the picture's texture back (to be freed once no frame reads it).</summary>
    public void Release(EditorContext ctx)
    {
        Retire(ctx, _texture);
        _texture = null;
    }

    /// <summary>Frees the picture at once: only for what is closed together with the device.</summary>
    public void Dispose()
    {
        _texture?.Dispose();
        _texture = null;
    }
}
