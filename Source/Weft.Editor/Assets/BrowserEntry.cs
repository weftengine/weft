using System;
using System.Collections.Generic;
using Weft.Content.Assets;

namespace Weft.Editor.Assets;

/// <summary>What a row of the asset browser is.</summary>
public enum BrowserRowKind
{
    /// <summary>A folder of the game or of a package.</summary>
    Folder,

    /// <summary>A file the game keeps (an authored document, a source, a script, a font).</summary>
    File,

    /// <summary>A file an import made from another asset (a model's texture): it is shown under its asset, read-only, and goes with it.</summary>
    SubAsset,
}

/// <summary>The picture a row is drawn with: one per kind of file the editor knows, chosen from the format table (<see cref="AssetFormats"/>).</summary>
public enum BrowserIcon
{
    /// <summary>A folder.</summary>
    Folder,

    /// <summary>A scene.</summary>
    Scene,

    /// <summary>A prefab.</summary>
    Prefab,

    /// <summary>A material.</summary>
    Material,

    /// <summary>A data record.</summary>
    Data,

    /// <summary>A curve.</summary>
    Curve,

    /// <summary>A string table.</summary>
    Strings,

    /// <summary>A font family or a font file.</summary>
    Font,

    /// <summary>A physics material.</summary>
    PhysicsMaterial,

    /// <summary>A model source (glTF, FBX, OBJ, COLLADA).</summary>
    Model,

    /// <summary>An image.</summary>
    Texture,

    /// <summary>A sound.</summary>
    Sound,

    /// <summary>A sound event.</summary>
    SoundEvent,

    /// <summary>A particle effect.</summary>
    Effect,

    /// <summary>A shader source.</summary>
    Shader,

    /// <summary>A script (Luau or JavaScript).</summary>
    Script,

    /// <summary>A visual shader.</summary>
    VisualShader,

    /// <summary>An animation graph.</summary>
    AnimationGraph,

    /// <summary>A skeleton.</summary>
    Skeleton,

    /// <summary>A terrain.</summary>
    Terrain,

    /// <summary>A text document the engine reads (XML, a UI document or style sheet) or an authored format without a picture of its own.</summary>
    Document,

    /// <summary>A manifest (<c>game.wgam</c>, <c>mod.wmod</c>).</summary>
    Manifest,

    /// <summary>A pack.</summary>
    Pack,

    /// <summary>An artifact of an import.</summary>
    Imported,

    /// <summary>Any other file.</summary>
    Other,
}

/// <summary>
/// One row of the asset browser: a folder, a file or a sub-asset, with what the grid and the list show. What a file <i>is</i> comes from the one table of formats (<see cref="AssetFormats"/>): its extension,
/// its label, its kind; nothing here has a list of extensions of its own.
/// </summary>
/// <param name="Path">The virtual path (<c>res://models/car.glb</c>, <c>mod://core/props</c>); a folder's has no slash at the end, except the root of a scheme (<c>res://</c>).</param>
/// <param name="Name">What the row is called: the file's name, the folder's name, a sub-asset's name in its sidecar (<c>texture/albedo</c>).</param>
/// <param name="Kind">Folder, file or sub-asset.</param>
/// <param name="Format">The file's format, or null for a folder and for a file no format has its extension.</param>
/// <param name="KindLabel">What a person reads in the Kind column (<c>Scene</c>, <c>Folder</c>, <c>PNG image</c>).</param>
/// <param name="Icon">The picture.</param>
/// <param name="Size">The file's size in bytes (0 for a folder).</param>
/// <param name="CanWrite">The file system takes writes to this path: false for a package that is mounted read-only, a pack, and every sub-asset.</param>
/// <param name="Owner">For a sub-asset, the path of the asset it was made from.</param>
public sealed record BrowserEntry(string Path, string Name, BrowserRowKind Kind, AssetFormat? Format, string KindLabel, BrowserIcon Icon, long Size, bool CanWrite, string? Owner = null)
{
    /// <summary>The row is a folder.</summary>
    public bool IsFolder => Kind == BrowserRowKind.Folder;

    /// <summary>The row is a sub-asset of another asset.</summary>
    public bool IsSubAsset => Kind == BrowserRowKind.SubAsset;

    /// <summary>When the file or folder was last written (UTC); <see cref="DateTime.MinValue"/> when the file system cannot say (a pack, a zip). Sorting by <see cref="BrowserSort.Date"/> and the list's column use it.</summary>
    public DateTime Modified { get; init; } = DateTime.MinValue;

    /// <summary>The row is an authored document: a file people and tools write, its own source, with its UID inside (<see cref="AssetFormKind.Authored"/>).</summary>
    public bool IsAuthored => Format is { Kind: AssetFormKind.Authored };

    /// <summary>The row is a scene, which a double click opens.</summary>
    public bool IsScene => Format is { } format && format == AssetFormats.Scene;

    /// <summary>The row is a prefab, which a double click opens in prefab mode.</summary>
    public bool IsPrefab => Format is { } format && format == AssetFormats.Prefab;

    /// <summary>The row is a visual shader, which a double click opens in the Visual Shader Editor.</summary>
    public bool IsVisualShader => Format is { } format && format == AssetFormats.VisualShader;

    /// <summary>The row is an animation graph, which a double click opens in the Animation Graph Editor.</summary>
    public bool IsAnimationGraph => Format is { } format && format == AssetFormats.AnimationGraph;

    /// <summary>It is a skeleton document (<c>.wskl</c>), which opens in the skeleton editor.</summary>
    public bool IsSkeleton => Format is { } format && format == AssetFormats.Skeleton;

    /// <summary>The row is a curve, which a double click opens in the Curve Editor.</summary>
    public bool IsCurve => Format is { } format && format == AssetFormats.Curve;

    /// <summary>The row is a text source people write in an editor of their choice (a script, a Slang shader, an XML, UI, style sheet or JavaScript file, a particle effect, a terrain), which a double click opens in the system's default application for it.</summary>
    public bool IsTextSource => Format is { } format && s_textSources.Contains(format);

    /// <summary>What opening the row does (<see cref="AssetBrowserModel.Open"/>), for a button or a menu that does it; null for a file there is nothing to open with.</summary>
    public string? OpenLabel =>
        IsFolder ? "Open folder"
        : IsScene ? "Open scene"
        : IsPrefab ? "Open prefab"
        : IsVisualShader ? "Open in Visual Shader Editor"
        : IsAnimationGraph ? "Open in Animation Graph Editor"
        : IsSkeleton ? "Open in Skeleton Editor"
        : IsCurve ? "Open in Curve Editor"
        : IsTextSource ? "Open in its default application"
        : null;

    /// <summary>Opening the row takes the place of the scene that is being edited, which cannot be while the game runs.</summary>
    public bool OpensInPlaceOfTheScene => IsScene || IsPrefab;

    private static readonly AssetFormat[] s_textSources = [AssetFormats.Luau, AssetFormats.Slang, AssetFormats.XmlData, AssetFormats.Html, AssetFormats.Css, AssetFormats.Js, AssetFormats.Effect, AssetFormats.Terrain];

    /// <summary>The picture of a file with <paramref name="format"/>, or of one no format knows (<paramref name="format"/> null).</summary>
    public static BrowserIcon IconOf(AssetFormat? format)
    {
        if (format is null)
        {
            return BrowserIcon.Other;
        }

        if (AssetFormats.IsModelSource(format))
        {
            return BrowserIcon.Model;
        }

        foreach ((AssetFormat known, BrowserIcon icon) in s_icons)
        {
            if (known == format)
            {
                return icon;
            }
        }

        return format.Kind switch
        {
            AssetFormKind.Manifest => BrowserIcon.Manifest,
            AssetFormKind.Pack => BrowserIcon.Pack,
            AssetFormKind.Imported => BrowserIcon.Imported,
            AssetFormKind.Authored or AssetFormKind.Sidecar or AssetFormKind.Cooked => BrowserIcon.Document,
            _ => BrowserIcon.Other,
        };
    }

    /// <summary>What a person reads for a file called <paramref name="name"/> with <paramref name="format"/>: the format's label, or for a file no format has the extension in capitals (<c>TXT file</c>), or <c>File</c>.</summary>
    public static string KindLabelOf(AssetFormat? format, string name)
    {
        if (format is not null)
        {
            return format.Label;
        }

        int dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToUpperInvariant() + " file" : "File";
    }

    private static readonly (AssetFormat Format, BrowserIcon Icon)[] s_icons =
    [
        (AssetFormats.Scene, BrowserIcon.Scene),
        (AssetFormats.Prefab, BrowserIcon.Prefab),
        (AssetFormats.Material, BrowserIcon.Material),
        (AssetFormats.Data, BrowserIcon.Data),
        (AssetFormats.Curve, BrowserIcon.Curve),
        (AssetFormats.VisualShader, BrowserIcon.VisualShader),
        (AssetFormats.AnimationGraph, BrowserIcon.AnimationGraph),
        (AssetFormats.Skeleton, BrowserIcon.Skeleton),
        (AssetFormats.Terrain, BrowserIcon.Terrain),
        (AssetFormats.Strings, BrowserIcon.Strings),
        (AssetFormats.FontFamily, BrowserIcon.Font),
        (AssetFormats.Ttf, BrowserIcon.Font),
        (AssetFormats.Otf, BrowserIcon.Font),
        (AssetFormats.PhysicsMaterial, BrowserIcon.PhysicsMaterial),
        (AssetFormats.SoundEvent, BrowserIcon.SoundEvent),
        (AssetFormats.Effect, BrowserIcon.Effect),
        (AssetFormats.Png, BrowserIcon.Texture),
        (AssetFormats.Jpg, BrowserIcon.Texture),
        (AssetFormats.Jpeg, BrowserIcon.Texture),
        (AssetFormats.Ktx2, BrowserIcon.Texture),
        (AssetFormats.Texture, BrowserIcon.Texture),
        (AssetFormats.Wav, BrowserIcon.Sound),
        (AssetFormats.Ogg, BrowserIcon.Sound),
        (AssetFormats.Flac, BrowserIcon.Sound),
        (AssetFormats.Mp3, BrowserIcon.Sound),
        (AssetFormats.Sound, BrowserIcon.Sound),
        (AssetFormats.Slang, BrowserIcon.Shader),
        (AssetFormats.Luau, BrowserIcon.Script),
        (AssetFormats.Js, BrowserIcon.Script),
        (AssetFormats.XmlData, BrowserIcon.Document),
        (AssetFormats.Html, BrowserIcon.Document),
        (AssetFormats.Css, BrowserIcon.Document),
    ];
}

/// <summary>How the browser shows a folder.</summary>
public enum BrowserView
{
    /// <summary>Tiles with a picture and the name below.</summary>
    Grid,

    /// <summary>A table: name, kind, modified, status, size.</summary>
    List,
}

/// <summary>What the rows of a folder are ordered by (folders always come first, by name).</summary>
public enum BrowserSort
{
    /// <summary>By name, not case-sensitive.</summary>
    Name,

    /// <summary>By the kind of file, then by name.</summary>
    Kind,

    /// <summary>By size, then by name.</summary>
    Size,

    /// <summary>By the time the file was last written, newest first, then by name.</summary>
    Date,
}

/// <summary>What opening a row (a double click, Enter) did.</summary>
public enum OpenOutcome
{
    /// <summary>Nothing: the row is a file with nothing to open it with (a model, a sound, a material, which the inspector shows), or whatever opens it is not there (a test without an editor window).</summary>
    Nothing,

    /// <summary>The folder is now the one shown.</summary>
    EnteredFolder,

    /// <summary>The scene is now the open scene.</summary>
    OpenedScene,

    /// <summary>The prefab was opened in prefab mode.</summary>
    OpenedPrefab,

    /// <summary>The visual shader is open in the Visual Shader Editor.</summary>
    OpenedVisualShader,

    /// <summary>The animation graph is open in the Animation Graph Editor.</summary>
    OpenedAnimationGraph,

    /// <summary>The skeleton editor opened a <c>.wskl</c>.</summary>
    OpenedSkeleton,

    /// <summary>The curve is open in the Curve Editor.</summary>
    OpenedCurve,

    /// <summary>The text source was handed to the operating system, which opens it in the application the user has for it.</summary>
    OpenedExternally,

    /// <summary>The scene was handed to the editor, which asks about unsaved changes before it opens it.</summary>
    AskedForScene,

    /// <summary>The scene or prefab could not be opened (<see cref="AssetBrowserModel.Notice"/> says why).</summary>
    Failed,
}

/// <summary>
/// What opening a file in the editor hands off to: the graph editors (windows of the editor) and the operating system. The editor fills them in (<see cref="EditorContext.OpenHandlers"/>); a test gives its own and
/// looks at what was asked, so the routing is tested without a window and without starting an application.
/// </summary>
/// <param name="OpenVisualShader">Opens the visual shader at a virtual path in the Visual Shader Editor.</param>
/// <param name="OpenAnimationGraph">Opens the animation graph at a virtual path in the Animation Graph Editor.</param>
/// <param name="OpenExternally">Opens the file at a real path in the operating system's default application.</param>
/// <param name="OpenScene">Opens the scene at a virtual path in place of the one being edited, after the question about unsaved changes.</param>
/// <param name="OpenSkeleton">Opens the skeleton at a virtual path in the Skeleton Editor.</param>
/// <param name="OpenCurve">Opens the curve at a virtual path in the Curve Editor.</param>
public sealed record OpenHandlers(Action<string>? OpenVisualShader = null, Action<string>? OpenAnimationGraph = null, Action<string>? OpenExternally = null, Action<string>? OpenScene = null, Action<string>? OpenSkeleton = null, Action<string>? OpenCurve = null);

/// <summary>A link of the path above the list: its label and the folder it goes to.</summary>
/// <param name="Label">What the link says (<c>res://</c>, <c>models</c>).</param>
/// <param name="Folder">The folder it opens.</param>
public readonly record struct Breadcrumb(string Label, string Folder);

/// <summary>The payload type and text of something dragged out of the browser.</summary>
/// <param name="Type"><c>ASSET</c> for one path, <c>ASSETS</c> for several (one per line).</param>
/// <param name="Text">The path or paths.</param>
public readonly record struct BrowserDrag(string Type, string Text)
{
    /// <summary>The payload type of one asset.</summary>
    public const string One = "ASSET";

    /// <summary>The payload type of several assets.</summary>
    public const string Many = "ASSETS";

    /// <summary>The paths in <see cref="Text"/>.</summary>
    public IReadOnlyList<string> Paths => Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
