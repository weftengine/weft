using System;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Editor.Preview;
using Weft.Editor.Thumbnails;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// What the inspector shows when the asset selected last is a file of the asset browser: its name and kind, a <b>preview</b> (the texture with a channel and a mip level, the model drawn larger, a sound's length, loop and
/// waveform, or the icon of its kind), the <b>import settings</b> of its importer with <i>Apply and re-import</i> and <i>Revert</i>, and the read-only <b>information</b> (source, artifact, UID, sub-assets, what the
/// import read). The decisions are in <see cref="ImportSettingsModel"/> and the form is drawn by <see cref="ImportSettingsView"/> (both tested without a window); this class only lays them out and draws the picture.
/// <para>
/// The preview is a block of its own (<see cref="DrawPreview"/>), fed by <see cref="AssetPreview"/> and the preview <see cref="ThumbnailService"/>, so that it can be improved without touching the settings.
/// </para>
/// </summary>
public sealed unsafe class AssetInspectorPanel
{
    private static readonly string[] s_channelNames = ["RGBA", "RGB", "Red", "Green", "Blue", "Alpha"];

    private readonly ImGuiInspectorUi _ui = new();
    private EditorProject? _project;
    private ImportSettingsModel? _model;
    private MaterialInspectorModel? _materialModel;
    private PhysicsMaterialInspectorModel? _physicsMaterialModel;

    /// <summary>Draws the asset at <paramref name="path"/> into the window that is open (the inspector's).</summary>
    public void Draw(EditorContext ctx, string path)
    {
        EditorProject project = ctx.Project;
        _ui.Icons = ctx.Icons;
        BrowserEntry? row = project.Browser.Entries.FirstOrDefault(e => e.Path == path);
        DrawHeader(ctx, path, row);
        Ui.Separator();
        if (row is { IsFolder: true })
        {
            Ui.Text("A folder.");
            return;
        }

        if (row is { IsSubAsset: true })
        {
            string? owner = project.Browser.OwnerOf(path);
            ImGui.PushTextWrapPos(0f);
            Ui.Text($"A file the import of {(owner is null ? "another asset" : VfsPath.FileName(owner))} made and keeps beside its artifact (a sub-asset). Select {(owner is null ? "that asset" : VfsPath.FileName(owner))} to change how it is imported.");
            DrawPreview(ctx, path, row);
            ImGui.PopTextWrapPos();
            return;
        }

        if (AssetFormats.Material.Matches(path))
        {
            if (_materialModel is null || !ReferenceEquals(_project, project) || _materialModel.Path != path)
            {
                _project = project;
                _materialModel = new MaterialInspectorModel(project, path);
            }

            ImGui.PushTextWrapPos(0f);
            DrawPreview(ctx, path, row);
            if (!_materialModel.Shader.IsEmpty && _materialModel.Shader.HasPath && AssetFormats.Graph.Matches(_materialModel.Shader.Path))
            {
                if (Gui.Button("Edit Material Graph"))
                {
                    ctx.OpenMaterialGraph?.Invoke(_materialModel.Shader.Path);
                }
            }

            Ui.Separator();
            MaterialInspectorView.Draw(_ui, _materialModel, project.Catalog, project.Session.World.Assets, target => project.Browser.Select([target]));
            ImGui.PopTextWrapPos();
            return;
        }

        if (AssetFormats.PhysicsMaterial.Matches(path))
        {
            if (_physicsMaterialModel is null || !ReferenceEquals(_project, project) || _physicsMaterialModel.Path != path)
            {
                _project = project;
                _physicsMaterialModel = new PhysicsMaterialInspectorModel(project, path);
            }

            ImGui.PushTextWrapPos(0f);
            PhysicsMaterialInspectorView.Draw(_ui, _physicsMaterialModel, project.Catalog, project.Session.World.Assets, target => project.Browser.Select([target]));
            ImGui.PopTextWrapPos();
            return;
        }

        if (AssetFormats.Graph.Matches(path))
        {
            ImGui.PushTextWrapPos(0f);
            Ui.Text("Node graph document (.wgph).");
            if (Gui.Button("Open in Graph Editor"))
            {
                string kind = "";
                try
                {
                    kind = Weft.Content.Graphs.GraphDocument.Load(project.Session.World.Files!, path).Kind;
                }
                catch
                {
                    // Fall back to material graph editor on malformed files so errors are shown there.
                }

                if (kind == Weft.Content.Animation.AnimationGraphRegistry.Kind)
                {
                    ctx.OpenAnimationGraph?.Invoke(path);
                }
                else
                {
                    ctx.OpenMaterialGraph?.Invoke(path);
                }
            }

            ImGui.PopTextWrapPos();
            return;
        }

        if (_model is null || !ReferenceEquals(_project, project) || _model.Path != path)
        {
            _project = project;
            _model = new ImportSettingsModel(project, path);
        }

        _model.Update();
        ImGui.PushTextWrapPos(0f); // captions, messages and the information break at the edge of the panel
        DrawPreview(ctx, path, row);
        Ui.Separator();
        ImportSettingsView.DrawForm(_ui, _model);
        Ui.Separator();
        ImportSettingsView.DrawInfo(_ui, _model);
        ImGui.PopTextWrapPos();
    }

    private static void DrawHeader(EditorContext ctx, string path, BrowserEntry? row)
    {
        float points = IconUi.TextPoints * 2f;
        Vector2 at = Gui.CursorScreen;
        ThumbnailPicture icon = AssetThumbnails.IconFor(row?.Icon ?? BrowserIcon.Folder, ctx.Icons, points, IconUi.Density);
        if (icon.IsIcon)
        {
            ImGui.ImDrawListAddImage(ImGui.GetWindowDrawList(), new ImTextureRef { TexID = icon.Texture }, Gui.V(at), Gui.V(at + new Vector2(points, points)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
            ImGui.Dummy(Gui.V(new Vector2(points + 4f, points)));
            ImGui.SameLine(0f, 4f);
        }

        ImGui.BeginGroup();
        Ui.Text(row?.Name ?? VfsPath.FileName(path));
        Ui.Text((row is { IsFolder: true } ? "Folder" : AssetFormats.Find(path)?.Label ?? "File") + "  " + path);
        ImGui.EndGroup();
    }

    // ---- The preview ---------------------------------------------------------------------------------------------------------------------

    /// <summary>The preview block: what <see cref="PreviewKinds.Of"/> says the asset gets, drawn above the settings. Nothing in it touches the settings.</summary>
    private void DrawPreview(EditorContext ctx, string path, BrowserEntry? row)
    {
        float width = Math.Max(64f, Gui.Available.X);
        PreviewKind kind = PreviewKinds.Of(path);
        ctx.Preview?.Show(path);
        switch (kind)
        {
            case PreviewKind.Image when ctx.Preview is { } preview:
                DrawImage(preview, width);
                break;
            case PreviewKind.Model when ctx.PreviewModels is { } models:
                DrawModel(models, path, row?.Icon ?? BrowserIcon.Folder, width);
                break;
            case PreviewKind.Material when ctx.PreviewModels is { } models:
                DrawMaterialPreview(models, path, row?.Icon ?? BrowserIcon.Material, width);
                break;
            case PreviewKind.Sound when ctx.Preview is { } preview:
                DrawSound(preview, width);
                break;
            default:
                Ui.Text("No preview for this kind of file.");
                break;
        }
    }

    private void DrawImage(AssetPreview preview, float width)
    {
        if (preview.Image is not { } image)
        {
            Ui.Text(preview.Error ?? "Loading the image...");
            return;
        }

        int channel = (int)preview.Channels;
        ImGui.SetNextItemWidth(width * 0.4f);
        if (Ui.Combo("Channels", ref channel, s_channelNames))
        {
            preview.Channels = (PreviewChannels)channel;
        }

        if (image.Levels.Count > 1)
        {
            double[] level = [preview.Level];
            ImGui.SameLine(0f, -1f);
            ImGui.SetNextItemWidth(width * 0.3f);
            if (_ui.Drag("Mip", level, 1, 0, image.Levels.Count - 1, "%.0f", mixed: false))
            {
                preview.Level = (int)Math.Round(level[0]);
            }
        }

        ThumbnailBitmap first = image.Levels[0];
        float scale = Math.Min(1f, width / first.Width);
        scale = Math.Min(scale, 360f / first.Height);
        var size = new Vector2(Math.Max(8f, first.Width * scale), Math.Max(8f, first.Height * scale));
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(Gui.V(size));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        DrawChecker(draw, at, size);
        if (preview.Texture is { } texture)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = texture.Index }, Gui.V(at), Gui.V(at + size), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        Ui.Text($"{image.Width} x {image.Height}, {image.Levels.Count} mip level{(image.Levels.Count == 1 ? "" : "s")}, {image.Format}, {(image.Srgb ? "sRGB" : "linear")}; "
            + (image.Imported ? "the imported texture (with the settings applied)" : "the source image (not imported yet)"));
        if (preview.Error is { } error)
        {
            _ui.ErrorText(error);
        }
    }

    // A grey chess board behind an image, so that transparent parts can be seen.
    private static void DrawChecker(ImDrawList* draw, Vector2 at, Vector2 size)
    {
        const float Cell = 8f;
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), 0xFF3A3A3A, 0f, ImDrawFlags.None);
        for (float y = 0; y < size.Y; y += Cell)
        {
            for (float x = (((int)(y / Cell)) & 1) == 0 ? 0 : Cell; x < size.X; x += Cell * 2)
            {
                ImGui.ImDrawListAddRectFilled(draw, Gui.V(at + new Vector2(x, y)), Gui.V(at + new Vector2(Math.Min(x + Cell, size.X), Math.Min(y + Cell, size.Y))), 0xFF4A4A4A, 0f, ImDrawFlags.None);
            }
        }
    }

    private static void DrawModel(ThumbnailService models, string path, BrowserIcon icon, float width)
    {
        ThumbnailPicture picture = models.PictureOf(path, ThumbnailKind.Model, icon);
        float side = Math.Min(width, ThumbnailGpuSource.PreviewSize);
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(Gui.V(new Vector2(side, side)));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(side, side)), 0xFF262626, 4f, ImDrawFlags.None);
        if (!picture.IsPlaceholder)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(at), Gui.V(at + new Vector2(side, side)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        Ui.Text(models.StateOf(path) switch
        {
            ThumbnailState.Failed => "The model could not be drawn (the console says why).",
            ThumbnailState.Ready => "The model, drawn from the three-quarter view.",
            _ => models.GpuDisabled ? "No preview: the renderer is not available." : "Drawing the model...",
        });
    }

    private static void DrawMaterialPreview(ThumbnailService models, string path, BrowserIcon icon, float width)
    {
        ThumbnailPicture picture = models.PictureOf(path, ThumbnailKind.Material, icon);
        float side = Math.Min(width, ThumbnailGpuSource.PreviewSize);
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(Gui.V(new Vector2(side, side)));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(side, side)), 0xFF262626, 4f, ImDrawFlags.None);
        if (!picture.IsPlaceholder)
        {
            ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(at), Gui.V(at + new Vector2(side, side)), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        }

        Ui.Text(models.StateOf(path) switch
        {
            ThumbnailState.Failed => "The material could not be drawn (the console says why).",
            ThumbnailState.Ready => "Material preview sphere.",
            _ => models.GpuDisabled ? "No preview: the renderer is not available." : "Drawing the material...",
        });
    }

    private static void DrawSound(AssetPreview preview, float width)
    {
        if (preview.Sound is not { } sound)
        {
            Ui.Text(preview.Error ?? "Loading the sound...");
            return;
        }

        if (sound.Info is not { } info)
        {
            Ui.Text("This sound has not been imported: there is nothing to show yet. Re-import it.");
            return;
        }

        var size = new Vector2(width, 64f);
        Vector2 at = Gui.CursorScreen;
        ImGui.Dummy(Gui.V(size));
        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + size), 0xFF262626, 4f, ImDrawFlags.None);
        if (info.HasLoop)
        {
            float from = at.X + (size.X * info.LoopStart / info.Frames);
            float to = at.X + (size.X * info.LoopEnd / info.Frames);
            ImGui.ImDrawListAddRectFilled(draw, Gui.V(new Vector2(from, at.Y)), Gui.V(new Vector2(Math.Max(to, from + 1f), at.Y + size.Y)), 0x60A0A040, 0f, ImDrawFlags.None);
        }

        float middle = at.Y + (size.Y * 0.5f);
        if (sound.Peaks is { } peaks)
        {
            int columns = peaks.Length / 2;
            for (int c = 0; c < columns; c++)
            {
                float x = at.X + (size.X * (c + 0.5f) / columns);
                ImGui.ImDrawListAddLine(draw, Gui.V(new Vector2(x, middle - (peaks[(c * 2) + 1] * size.Y * 0.5f))), Gui.V(new Vector2(x, middle - (peaks[c * 2] * size.Y * 0.5f) + 1f)), 0xFF60C0E0, 1f, ImDrawFlags.None);
            }
        }
        else
        {
            ImGui.ImDrawListAddLine(draw, Gui.V(new Vector2(at.X, middle)), Gui.V(new Vector2(at.X + size.X, middle)), 0xFF808080, 1f, ImDrawFlags.None);
        }

        Ui.Text($"{PreviewKinds.Duration(info.Seconds)}, {info.SampleRate} Hz, {(info.Channels == 1 ? "mono" : "stereo")}, {Plural.Of(info.Frames, "frame")}; "
            + (info.Payload == Weft.Content.Audio.WsndPayload.Pcm16 ? "the samples are in the file (a waveform is drawn)" : "the file keeps the source sound (no waveform: it is not decoded for a preview)"));
        Ui.Text($"Loudness {info.LoudnessLufs:0.0} LUFS, peak {info.Peak:0.000}" + (info.HasLoop ? $"; loop from frame {info.LoopStart} to {info.LoopEnd} ({PreviewKinds.Duration((double)info.LoopStart / info.SampleRate)} to {PreviewKinds.Duration((double)info.LoopEnd / info.SampleRate)})" : "; no loop") + (info.Streams ? "; streamed" : ""));
    }
}
