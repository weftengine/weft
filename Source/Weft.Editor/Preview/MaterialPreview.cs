using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Weft.Core.Graphics;
using Weft.Editor.Inspector;
using Weft.Editor.Thumbnails;

namespace Weft.Editor.Preview;

/// <summary>
/// The picture of a material in the Inspector: the material as it is being edited, so that it follows a value while it is dragged and not only once the file is written. A worker reads its textures; what it was before is shown until
/// they are there.
/// </summary>
/// <param name="renderer">What draws the picture; null: the editor's preview renderer.</param>
public sealed class MaterialPreview(Func<IThumbnailGpu?>? renderer = null) : ShapePreview(renderer)
{
    private sealed record Loaded(string Key, IReadOnlyDictionary<string, TextureData> Textures, MaterialShader? Shader);

    private EditorProject? _project;
    private ProjectThumbnailContent? _content;
    private string? _path;
    private ResolvedMaterial? _material;
    private int _version = -1;
    private string _wanted = "";
    private Loaded? _loaded;
    private Task<Loaded>? _loading;
    private CancellationTokenSource? _cancel;
    private ModelData? _sphere;

    /// <inheritdoc/>
    public override bool Busy => _wanted != (_loaded?.Key ?? "");

    /// <summary>Called every frame with the material that is shown. Draws the picture when it has to be.</summary>
    public void Update(EditorContext ctx, EditorProject project, MaterialInspectorModel model)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(model);
        if (!ReferenceEquals(project, _project))
        {
            _project = project;
            _content = new ProjectThumbnailContent(project, ctx.ThumbnailGpu?.Caps ?? TextureCaps.None, ThumbnailGpuSource.PreviewSize);
            _version = -1;
        }

        if (model.Path != _path)
        {
            // Another material: the picture of the one before is not of it.
            Release(ctx);
            _path = model.Path;
            _version = -1;
        }

        if (model.Resolved is not { } material || project.Session.Files is not { } files)
        {
            Problem = model.LoadProblem ?? "The material could not be read.";
            return;
        }

        int version = _content!.Version;
        if (!ReferenceEquals(material, _material) || version != _version)
        {
            _material = material;
            _version = version;
            _sphere = null;
            ProjectThumbnailContent.MaterialFiles from = _content.FilesOf(files, material);
            if (from.Key != _wanted)
            {
                CancelLoads();
                _wanted = from.Key;
                Failure = null;
                string[] roots = [.. project.Session.World.Assets?.Roots ?? []];
                _cancel = new CancellationTokenSource();
                CancellationToken token = _cancel.Token;
                TextureCaps caps = ctx.ThumbnailGpu?.Caps ?? TextureCaps.None;
                _loading = Task.Run(() => new Loaded(from.Key, ProjectThumbnailContent.LoadTextures(files, roots, from.Textures, caps, token), from.Shader?.Source is null ? null : from.Shader), token);
            }
        }

        if (_loading is { IsCompleted: true } done)
        {
            _loading = null;
            if (done.IsCompletedSuccessfully)
            {
                _loaded = done.Result;
                _sphere = null;
            }
            else
            {
                Failure = done.Exception?.GetBaseException().Message ?? "The preview could not be made.";
            }
        }

        if (_loaded is { } loaded && loaded.Key == _wanted)
        {
            if (_sphere is null)
            {
                _sphere = MaterialPreviewModel.Build(material, VfsPath.FileName(model.Path), loaded.Textures);
                Invalidate();
            }

            Redraw(ctx, _sphere, loaded.Shader, model.Path);
        }

        Problem = Failure;
    }

    /// <summary>Stops the worker and waits for it: the files it reads go away.</summary>
    public void CancelLoads()
    {
        if (_loading is { } loading)
        {
            _cancel!.Cancel();
            try
            {
                loading.Wait();
            }
            catch (AggregateException)
            {
                // It was cancelled, or failed: nobody wants what it made.
            }

            _loading = null;
            _wanted = "";
            _version = -1; // asked for again by the next frame
        }

        _cancel?.Dispose();
        _cancel = null;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        CancelLoads();
        base.Dispose(disposing);
    }
}
