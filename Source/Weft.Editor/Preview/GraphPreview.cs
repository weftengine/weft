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

/// <summary>
/// The picture of a visual shader's material in its editor: the material that the graph compiles to <em>as it is now</em> (not as it was saved). The picture is made again when the graph's code or textures change, once the editing
/// has paused (a drag over a number changes the code every frame, and making the shader takes the renderer a moment), and when the shape or the turn of the object changes.
/// </summary>
/// <param name="renderer">What draws the picture; null: the editor's preview renderer (<see cref="ThumbnailGpuSource.GetPreview"/> of the context).</param>
public sealed class GraphPreview(Func<IThumbnailGpu?>? renderer = null) : ShapePreview(renderer)
{
    /// <summary>How long the graph's code has to stay the same before the picture is made again, in seconds.</summary>
    public const double SettleSeconds = 0.4;

    private string? _source;
    private string _shown = "";
    private string _textures = "";
    private double _changedAt;
    private Task<Prepared>? _loading;
    private Prepared? _prepared;

    /// <summary>Whether a picture is being prepared (textures are read) or waits for the editing to pause.</summary>
    public override bool Busy => _loading is { IsCompleted: false } || (_source is not null && _source != _shown);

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
            Problem = model.LastCompile is null ? null : "The graph does not compile; the picture is the last one that did.";
            return;
        }

        string textures = string.Join('|', compile.Textures.Select(t => $"{t.Slot}={t.Texture}"));
        if (compile.SlangSource != _source || textures != _textures)
        {
            _source = compile.SlangSource;
            _textures = textures;
            _changedAt = now;
            Failure = null;
        }

        if (_source != _shown || _textures != (_prepared?.Textures ?? "") )
        {
            if (_loading is null && Failure is null && settled && now - _changedAt >= SettleSeconds)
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
                Dirty = true;
            }
            else
            {
                Failure = done.Exception?.GetBaseException().Message ?? "The preview could not be made.";
                _shown = _source ?? "";
                _prepared = null; // the picture before it stays, and is not turned: it is not this graph's
                Log.Error("Preview", $"The preview of {model.Path} could not be made: {Failure}");
            }
        }

        if (_prepared is { } prepared)
        {
            Redraw(ctx, prepared.Model, prepared.Shader, model.Path);
        }

        Problem = Failure;
    }

    // The textures the graph's nodes name are resolved here, on the main thread; reading and decoding them is the worker's.
    private void Start(EditorProject project, GraphEditorModel model, MaterialGraphCompileResult compile, TextureCaps caps0)
    {
        VirtualFileSystem? files = project.Session.Files;
        AssetDatabase? assets = project.Session.World.Assets;
        if (files is null || assets is null)
        {
            Failure = "The project has no assets.";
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
            ModelData model = MaterialPreviewModel.Build(material, name, ProjectThumbnailContent.LoadTextures(files, roots, paths, caps, CancellationToken.None));
            return new Prepared(model, shader, source, textures);
        });
    }
}
