using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Icons;

/// <summary>One row of <see cref="IconCatalog"/>: an icon, the files of its pictures and where it comes from.</summary>
/// <param name="Id">The icon.</param>
/// <param name="Name">The name of its pictures: <c>ui-&lt;Name&gt;-&lt;size&gt;.png</c> for an interface icon, <c>file-&lt;Name&gt;-&lt;size&gt;.png</c> for a file-type icon.</param>
/// <param name="Set">The set it comes from.</param>
/// <param name="Upstream">The icon's name in the upstream set (the file <c>&lt;Upstream&gt;.svg</c> under <c>Resources/icons/source</c>).</param>
/// <param name="Licence">The licence it is used under (<see cref="IconCatalog.Isc"/>, <see cref="IconCatalog.MitFeather"/>, <see cref="IconCatalog.MitMaterial"/>, <see cref="IconCatalog.ApacheMdi"/>).</param>
public sealed record IconEntry(IconId Id, string Name, IconSet Set, string Upstream, string Licence)
{
    /// <summary>The upstream set's name (the licence tells the two sets of file-type icons apart).</summary>
    public string SetName => Set == IconSet.Interface ? IconCatalog.LucideName : Licence == IconCatalog.ApacheMdi ? IconCatalog.MdiName : IconCatalog.MaterialName;
}

/// <summary>
/// The table of the editor's icons: for each <see cref="IconId"/> the picture it is, the set and the licence it comes from, and the one table that says which file-type icon each kind of file has (<see cref="ForKind"/>,
/// which goes by the browser's kind of a format: <see cref="BrowserEntry.IconOf"/>, which goes by <see cref="AssetFormats"/>). Pure code: the pictures are PNG files embedded in the editor, rendered from the SVG
/// files under <c>Source/Weft.Editor/Resources/icons/source</c> as <c>Docs/contributing/icons.md</c> says; <see cref="Load"/> decodes one.
/// </summary>
public static class IconCatalog
{
    /// <summary>The licence of the interface icons Lucide made itself.</summary>
    public const string Isc = "ISC";

    /// <summary>The licence of the interface icons derived from Feather (Lucide's <c>LICENSE</c> lists them): MIT.</summary>
    public const string MitFeather = "MIT (Feather)";

    /// <summary>The licence of the file-type icons of Material Icon Theme.</summary>
    public const string MitMaterial = "MIT";

    /// <summary>The licence of the folder icons of Material Design Icons (its Pictogrammers Free License puts them under Apache-2.0).</summary>
    public const string ApacheMdi = "Apache-2.0";

    /// <summary>The name of the set of the folder icons.</summary>
    public const string MdiName = "Material Design Icons";

    /// <summary>The name of the set of the interface icons.</summary>
    public const string LucideName = "Lucide";

    /// <summary>The name of the set of the file-type icons (all but the folders).</summary>
    public const string MaterialName = "Material Icon Theme";

    private static readonly IconEntry[] s_all =
    [
        UiIcon(IconId.New, "new", "plus", MitFeather),
        UiIcon(IconId.NewFile, "new-file", "file-plus", Isc),
        UiIcon(IconId.NewFolder, "new-folder", "folder-plus", Isc),
        UiIcon(IconId.Delete, "delete", "trash", MitFeather),
        UiIcon(IconId.Rename, "rename", "pencil", Isc),
        UiIcon(IconId.Refresh, "refresh", "refresh-cw", Isc),
        UiIcon(IconId.Search, "search", "search", MitFeather),
        UiIcon(IconId.Filter, "filter", "funnel", Isc),
        UiIcon(IconId.Folder, "folder", "folder", Isc),
        UiIcon(IconId.FolderOpen, "folder-open", "folder-open", Isc),
        UiIcon(IconId.GridView, "grid-view", "layout-grid", Isc),
        UiIcon(IconId.ListView, "list-view", "list", Isc),
        UiIcon(IconId.Play, "play", "play", Isc),
        UiIcon(IconId.Stop, "stop", "square", MitFeather),
        UiIcon(IconId.Pause, "pause", "pause", Isc),
        UiIcon(IconId.Settings, "settings", "settings", Isc),
        UiIcon(IconId.Save, "save", "save", Isc),
        UiIcon(IconId.Undo, "undo", "undo-2", Isc),
        UiIcon(IconId.Redo, "redo", "redo-2", Isc),
        UiIcon(IconId.Export, "export", "upload", MitFeather),
        UiIcon(IconId.Import, "import", "download", MitFeather),
        UiIcon(IconId.Copy, "copy", "copy", Isc),
        UiIcon(IconId.Duplicate, "duplicate", "copy-plus", Isc),
        UiIcon(IconId.Cut, "cut", "scissors", Isc),
        UiIcon(IconId.Paste, "paste", "clipboard-paste", Isc),
        UiIcon(IconId.Close, "close", "x", MitFeather),
        UiIcon(IconId.Check, "check", "check", MitFeather),
        UiIcon(IconId.Expand, "expand", "chevron-down", MitFeather),
        UiIcon(IconId.Next, "next", "chevron-right", MitFeather),
        UiIcon(IconId.Up, "up", "arrow-up", MitFeather),
        UiIcon(IconId.Back, "back", "arrow-left", MitFeather),
        UiIcon(IconId.Forward, "forward", "arrow-right", MitFeather),
        UiIcon(IconId.Visible, "visible", "eye", Isc),
        UiIcon(IconId.Hidden, "hidden", "eye-off", Isc),
        UiIcon(IconId.Sort, "sort", "arrow-up-down", Isc),
        UiIcon(IconId.Info, "info", "info", MitFeather),
        UiIcon(IconId.Warning, "warning", "triangle-exclamation-point", MitFeather),
        UiIcon(IconId.Locked, "locked", "lock", MitFeather),
        UiIcon(IconId.OpenExternal, "open-external", "external-link", MitFeather),
        UiIcon(IconId.SaveAs, "save-as", "save-all", Isc),
        UiIcon(IconId.OpenProject, "open-project", "folder-input", Isc),
        UiIcon(IconId.History, "history", "rotate-ccw-clock", Isc),
        UiIcon(IconId.Quit, "quit", "log-out", MitFeather),
        UiIcon(IconId.PasteChild, "paste-child", "clipboard-plus", Isc),
        UiIcon(IconId.Preferences, "preferences", "sliders-horizontal", Isc),
        UiIcon(IconId.EntityEmpty, "entity", "square-dashed", Isc),
        UiIcon(IconId.Light, "light", "lightbulb", Isc),
        UiIcon(IconId.Sun, "sun", "sun", Isc),
        UiIcon(IconId.Camera, "camera", "camera", Isc),
        UiIcon(IconId.Model, "model", "box", Isc),
        UiIcon(IconId.Component, "component", "component", Isc),
        UiIcon(IconId.Move, "move", "move", MitFeather),
        UiIcon(IconId.Rotate, "rotate", "rotate-3d", Isc),
        UiIcon(IconId.Scale, "scale", "scale-3d", Isc),
        UiIcon(IconId.Transform, "transform", "move-3d", Isc),
        UiIcon(IconId.Step, "step", "step-forward", Isc),
        UiIcon(IconId.Debugger, "debugger", "bug", Isc),
        UiIcon(IconId.Shapes, "shapes", "shapes", Isc),
        UiIcon(IconId.EngineObjects, "engine-objects", "boxes", Isc),
        UiIcon(IconId.Keys, "keys", "keyboard", Isc),
        UiIcon(IconId.Key, "key", "key-round", Isc),
        UiIcon(IconId.Error, "error", "circle-x", MitFeather),
        UiIcon(IconId.MainCamera, "main-camera", "video", Isc),
        UiIcon(IconId.Body, "body", "weight", Isc),
        UiIcon(IconId.Listener, "listener", "ear", Isc),
        UiIcon(IconId.Reverb, "reverb", "audio-waveform", Isc),
        UiIcon(IconId.Prefab, "prefab", "package", Isc),
        UiIcon(IconId.World, "world", "globe", Isc),
        UiIcon(IconId.Snap, "snap", "magnet", Isc),
        UiIcon(IconId.Speed, "speed", "gauge", Isc),
        UiIcon(IconId.Ortho, "ortho", "grid-3x3", Isc),
        FolderIcon(IconId.FileFolder, "folder", "folder"),
        FolderIcon(IconId.FileFolderOpen, "folder-open", "folder-open"),
        FileIcon(IconId.FileScene, "scene", "tree"),
        FileIcon(IconId.FilePrefab, "prefab", "template"),
        FileIcon(IconId.FileMaterial, "material", "palette"),
        FileIcon(IconId.FileData, "data", "database"),
        FileIcon(IconId.FileCurve, "curve", "tune"),
        FileIcon(IconId.FileStrings, "strings", "i18n"),
        FileIcon(IconId.FileFont, "font", "font"),
        FileIcon(IconId.FilePhysicsMaterial, "physics-material", "architecture"),
        FileIcon(IconId.FileModel, "model", "3d"),
        FileIcon(IconId.FileTexture, "texture", "image"),
        FileIcon(IconId.FileSound, "sound", "audio"),
        FileIcon(IconId.FileSoundEvent, "sound-event", "lilypond"),
        FileIcon(IconId.FileEffect, "effect", "firebase"),
        FileIcon(IconId.FileShader, "shader", "shader"),
        FileIcon(IconId.FileScript, "script", "luau"),
        FileIcon(IconId.FileXml, "xml", "xml"),
        FileIcon(IconId.FileDocument, "document", "document"),
        FileIcon(IconId.FileManifest, "manifest", "settings"),
        FileIcon(IconId.FilePack, "pack", "zip"),
        FileIcon(IconId.FileImported, "imported", "installation"),
        FileIcon(IconId.FileVisualShader, "visual-shader", "pipeline"),
        FileIcon(IconId.FileAnimationGraph, "animation-graph", "video"),
        FileIcon(IconId.FileSkeleton, "skeleton", "robot"),
    ];

    /// <summary>The icon of each kind of file of the browser: the one table from kinds to file-type icons. A kind that is not here has no icon (a test checks that every kind is).</summary>
    private static readonly (BrowserIcon Kind, IconId Icon)[] s_kinds =
    [
        (BrowserIcon.Folder, IconId.FileFolder),
        (BrowserIcon.Scene, IconId.FileScene),
        (BrowserIcon.Prefab, IconId.FilePrefab),
        (BrowserIcon.Material, IconId.FileMaterial),
        (BrowserIcon.Data, IconId.FileData),
        (BrowserIcon.Curve, IconId.FileCurve),
        (BrowserIcon.Strings, IconId.FileStrings),
        (BrowserIcon.Font, IconId.FileFont),
        (BrowserIcon.PhysicsMaterial, IconId.FilePhysicsMaterial),
        (BrowserIcon.Model, IconId.FileModel),
        (BrowserIcon.Texture, IconId.FileTexture),
        (BrowserIcon.Sound, IconId.FileSound),
        (BrowserIcon.SoundEvent, IconId.FileSoundEvent),
        (BrowserIcon.Effect, IconId.FileEffect),
        (BrowserIcon.Shader, IconId.FileShader),
        (BrowserIcon.Script, IconId.FileScript),
        (BrowserIcon.Document, IconId.FileXml),
        (BrowserIcon.Manifest, IconId.FileManifest),
        (BrowserIcon.Pack, IconId.FilePack),
        (BrowserIcon.Imported, IconId.FileImported),
        (BrowserIcon.VisualShader, IconId.FileVisualShader),
        (BrowserIcon.AnimationGraph, IconId.FileAnimationGraph),
        (BrowserIcon.Skeleton, IconId.FileSkeleton),
        (BrowserIcon.Other, IconId.FileDocument),
    ];

    private static readonly Dictionary<IconId, IconEntry> s_byId = s_all.ToDictionary(e => e.Id);

    /// <summary>The pixel sizes the interface icons are rendered at (16 and 20 for a line of text, 24 and 32 for buttons, 48 for a high-density screen).</summary>
    public static IReadOnlyList<int> InterfaceSizes { get; } = [16, 20, 24, 32, 48];

    /// <summary>The pixel sizes the file-type icons are rendered at (16 to 32 for rows and menus, 48 to 256 for the tiles of the grid).</summary>
    public static IReadOnlyList<int> FileTypeSizes { get; } = [16, 24, 32, 48, 64, 128, 256];

    /// <summary>Every icon, interface icons first.</summary>
    public static IReadOnlyList<IconEntry> All => s_all;

    /// <summary>The row of <paramref name="id"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The id is not an icon of the table.</exception>
    public static IconEntry Entry(IconId id) => s_byId.TryGetValue(id, out IconEntry? entry) ? entry : throw new ArgumentOutOfRangeException(nameof(id), id, "No such icon.");

    /// <summary>The sizes the pictures of <paramref name="set"/> exist in, smallest first.</summary>
    public static IReadOnlyList<int> SizesOf(IconSet set) => set == IconSet.Interface ? InterfaceSizes : FileTypeSizes;

    /// <summary>
    /// The size to draw an icon of <paramref name="set"/> that is <paramref name="pixels"/> pixels on the screen: the smallest picture that is not smaller (so it is scaled down, which stays sharp), or the largest
    /// when none is big enough. A size that is not a number or is not positive gets the smallest.
    /// </summary>
    public static int PickSize(IconSet set, float pixels)
    {
        IReadOnlyList<int> sizes = SizesOf(set);
        if (!float.IsFinite(pixels))
        {
            return sizes[0];
        }

        foreach (int size in sizes)
        {
            if (size >= pixels)
            {
                return size;
            }
        }

        return sizes[^1];
    }

    /// <summary>The logical name of the embedded PNG of <paramref name="entry"/> at <paramref name="size"/> pixels (<c>EditorIcons/ui-new-16.png</c>).</summary>
    public static string ResourceName(IconEntry entry, int size)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return $"EditorIcons/{(entry.Set == IconSet.Interface ? "ui" : "file")}-{entry.Name}-{size}.png";
    }

    /// <summary>The icon of a kind of file of the browser.</summary>
    public static IconId ForKind(BrowserIcon kind)
    {
        foreach ((BrowserIcon known, IconId icon) in s_kinds)
        {
            if (known == kind)
            {
                return icon;
            }
        }

        return IconId.FileDocument;
    }

    /// <summary>The icon of a file with <paramref name="format"/> (null: no format knows its extension, so the generic one), by the kind the browser gives the format.</summary>
    public static IconId ForFormat(AssetFormat? format) => ForKind(BrowserEntry.IconOf(format));

    /// <summary>The icon of the file at <paramref name="path"/>, by its extension: the generic icon when no format has it. A clip in a model file has the one of animations.</summary>
    public static IconId ForPath(string path) => AssetPart.TrySplit(path, out _, out _) ? IconId.FileAnimationGraph : ForFormat(AssetFormats.Find(path));

    /// <summary>The icon of a row of the asset browser: a folder's, or its file's.</summary>
    public static IconId ForEntry(BrowserEntry row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.IsFolder ? IconId.FileFolder : ForKind(row.Icon);
    }

    private static readonly Dictionary<IconId, uint> s_tints = [];

    /// <summary>
    /// The colour a file-type icon is known by, as <c>0xAABBGGRR</c> (alpha 255): the average of its pixels weighted by how opaque and how saturated they are, so the white highlights and grey outlines of a picture do not wash it out.
    /// Read from the picture itself, so a new kind of file gets its colour with its icon. An icon that has no colour (all grey) gets the average grey.
    /// </summary>
    public static uint TintOf(IconId id)
    {
        lock (s_tints)
        {
            if (s_tints.TryGetValue(id, out uint known))
            {
                return known;
            }

            IconEntry entry = Entry(id);
            ThumbnailBitmap bitmap = Load(entry, SizesOf(entry.Set)[0]);
            double r = 0, g = 0, b = 0, weight = 0, plainR = 0, plainG = 0, plainB = 0, plain = 0;
            for (int i = 0; i + 3 < bitmap.Rgba.Length; i += 4)
            {
                double alpha = bitmap.Rgba[i + 3] / 255.0;
                if (alpha < 0.05)
                {
                    continue;
                }

                double pr = bitmap.Rgba[i], pg = bitmap.Rgba[i + 1], pb = bitmap.Rgba[i + 2];
                double saturation = (Math.Max(pr, Math.Max(pg, pb)) - Math.Min(pr, Math.Min(pg, pb))) / 255.0;
                double w = alpha * (0.05 + (saturation * saturation));
                r += pr * w;
                g += pg * w;
                b += pb * w;
                weight += w;
                plainR += pr * alpha;
                plainG += pg * alpha;
                plainB += pb * alpha;
                plain += alpha;
            }

            uint tint = 0xFF9AA0A6;
            if (plain > 0)
            {
                double w = weight > 0.5 ? weight : plain;
                (double tr, double tg, double tb) = weight > 0.5 ? (r, g, b) : (plainR, plainG, plainB);
                tint = 0xFF000000 | ((uint)Math.Round(tb / w) << 16) | ((uint)Math.Round(tg / w) << 8) | (uint)Math.Round(tr / w);
            }

            s_tints[id] = tint;
            return tint;
        }
    }

    /// <summary>The colour of the kind of file of a row of the browser (see <see cref="TintOf"/>): the bar under its tile and its type label.</summary>
    public static uint TintOf(BrowserEntry row) => TintOf(ForEntry(row));

    /// <summary>The kinds that <see cref="ForKind"/> knows (for the test that every kind has an icon).</summary>
    internal static IEnumerable<BrowserIcon> KnownKinds => s_kinds.Select(k => k.Kind);

    /// <summary>
    /// The icon of an entity's row: what the entity is, by its components. A camera comes first (it is what the person looks for), then a light (a directional one is a sun), a model and an instance of a prefab;
    /// an entity with none of them is empty.
    /// </summary>
    public static IconId ForEntity(World world, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (world.Has<CameraComponent>(entity))
        {
            return IconId.Camera;
        }

        if (world.TryGet(entity, out Light light))
        {
            return light.Kind == (byte)LightKind.Directional ? IconId.Sun : IconId.Light;
        }

        if (world.Has<ModelRenderer>(entity))
        {
            return IconId.Model;
        }

        return world.Has<PrefabInstance>(entity) ? IconId.Prefab : IconId.EntityEmpty;
    }

    /// <summary>The icon of a component's heading and of its line in <i>Add component</i>, by the component's name; any component without one of its own (a game's) has <see cref="IconId.Component"/>.</summary>
    public static IconId ForComponent(string name) => name switch
    {
        nameof(Transform) or nameof(WorldTransform) => IconId.Transform,
        nameof(ModelRenderer) => IconId.Model,
        nameof(Light) => IconId.Light,
        nameof(CameraComponent) => IconId.Camera,
        nameof(MainCamera) => IconId.MainCamera,
        "Body" => IconId.Body,
        "AudioListener" => IconId.Listener,
        "ReverbZone" => IconId.Reverb,
        nameof(PrefabInstance) or nameof(PrefabMember) => IconId.Prefab,
        _ => IconId.Component,
    };

    /// <summary>Decodes the embedded picture of <paramref name="entry"/> at <paramref name="size"/> pixels: a square of RGBA pixels, not premultiplied.</summary>
    /// <exception cref="InvalidDataException">The picture is not embedded, or it is not a square of that size.</exception>
    public static ThumbnailBitmap Load(IconEntry entry, int size)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string name = ResourceName(entry, size);
        using Stream stream = typeof(IconCatalog).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException($"The embedded icon {name} is missing.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        TextureData decoded = ImageDecoder.Decode(name, memory.ToArray(), srgb: false, SamplerData.Default, generateMips: false);
        if (decoded.Width != size || decoded.Height != size)
        {
            throw new InvalidDataException($"The embedded icon {name} is {decoded.Width}x{decoded.Height}, not {size}x{size}.");
        }

        return new ThumbnailBitmap(size, size, decoded.Mips[0]);
    }

    private static IconEntry UiIcon(IconId id, string name, string upstream, string licence) => new(id, name, IconSet.Interface, upstream, licence);

    private static IconEntry FileIcon(IconId id, string name, string upstream) => new(id, name, IconSet.FileType, upstream, MitMaterial);

    private static IconEntry FolderIcon(IconId id, string name, string upstream) => new(id, name, IconSet.FileType, upstream, ApacheMdi);
}
