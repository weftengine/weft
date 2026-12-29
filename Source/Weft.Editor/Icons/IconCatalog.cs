using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Audio;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Thumbnails;
using Weft.Navigation;
using Weft.Network.Replication;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Weft.UI;

namespace Weft.Editor.Icons;

/// <summary>What an icon's color says: the kind of thing it stands for. The colors are the same everywhere (the hierarchy, the inspector, the asset browser, menus), so a kind is found by its color as well as by its shape.</summary>
public enum IconColor
{
    /// <summary>The color of text: a command, or a thing of no kind of its own.</summary>
    Plain,

    /// <summary>Lights: yellow.</summary>
    Light,

    /// <summary>Cameras and what they do to the picture: cyan.</summary>
    Camera,

    /// <summary>Models: blue-grey.</summary>
    Model,

    /// <summary>Prefabs: blue.</summary>
    Prefab,

    /// <summary>Physics: green.</summary>
    Physics,

    /// <summary>Sound: violet.</summary>
    Audio,

    /// <summary>Animation and characters: orange.</summary>
    Animation,

    /// <summary>Navigation: teal.</summary>
    Navigation,

    /// <summary>Particle effects: pink.</summary>
    Effect,

    /// <summary>Terrain and sky: leaf green.</summary>
    Nature,

    /// <summary>Materials: rose.</summary>
    Material,

    /// <summary>Shaders: purple.</summary>
    Shader,

    /// <summary>Images: turquoise.</summary>
    Texture,

    /// <summary>Scripts: sky blue.</summary>
    Script,

    /// <summary>Data and curves: sand.</summary>
    Data,

    /// <summary>Fonts and texts: light grey-blue.</summary>
    Text,

    /// <summary>Scenes: amber.</summary>
    Scene,

    /// <summary>What goes over the network: azure.</summary>
    Network,

    /// <summary>Folders: tan.</summary>
    Folder,

    /// <summary>Files of no kind of their own: grey.</summary>
    Document,

    /// <summary>Information: blue.</summary>
    Info,

    /// <summary>Warnings: amber.</summary>
    Warning,

    /// <summary>Errors: red.</summary>
    Error,
}

/// <summary>One row of <see cref="IconCatalog"/>: an icon, its picture and its color.</summary>
/// <param name="Id">The icon.</param>
/// <param name="Name">The name of its pictures: <c>&lt;Name&gt;-&lt;size&gt;.png</c>, and of the drawing they are made from, <c>&lt;Name&gt;.svg</c>.</param>
/// <param name="Color">What its color says.</param>
/// <param name="Large">It is shown on the tiles of the asset browser too: it has pictures up to 256 pixels.</param>
public sealed record IconEntry(IconId Id, string Name, IconColor Color, bool Large = false);

/// <summary>
/// The table of the editor's icons: for each <see cref="IconId"/> the picture it is and its color, and which icon a kind of file (<see cref="ForKind"/>, which goes by the browser's kind of a format:
/// <see cref="BrowserEntry.IconOf"/>), an entity (<see cref="ForEntity"/>) and a component (<see cref="ForComponent"/>) has. Pure code: the pictures are white PNG files embedded in the editor, rendered from the
/// SVG files under <c>Source/Weft.Editor/Resources/icons/source</c> as <c>Docs/contributing/icons.md</c> says; <see cref="Load"/> decodes one, and it is given its color when it is drawn.
/// </summary>
public static class IconCatalog
{
    private static readonly IconEntry[] s_all =
    [
        new(IconId.New, "new", IconColor.Plain),
        new(IconId.NewFile, "new-file", IconColor.Plain),
        new(IconId.NewFolder, "new-folder", IconColor.Plain),
        new(IconId.Delete, "delete", IconColor.Plain),
        new(IconId.Rename, "rename", IconColor.Plain),
        new(IconId.Refresh, "refresh", IconColor.Plain),
        new(IconId.Search, "search", IconColor.Plain),
        new(IconId.Filter, "filter", IconColor.Plain),
        new(IconId.Folder, "folder", IconColor.Folder, Large: true),
        new(IconId.FolderOpen, "folder-open", IconColor.Folder, Large: true),
        new(IconId.GridView, "grid-view", IconColor.Plain),
        new(IconId.ListView, "list-view", IconColor.Plain),
        new(IconId.Play, "play", IconColor.Plain),
        new(IconId.Stop, "stop", IconColor.Plain),
        new(IconId.Pause, "pause", IconColor.Plain),
        new(IconId.Step, "step", IconColor.Plain),
        new(IconId.Settings, "settings", IconColor.Plain, Large: true),
        new(IconId.Save, "save", IconColor.Plain),
        new(IconId.SaveAs, "save-as", IconColor.Plain),
        new(IconId.Undo, "undo", IconColor.Plain),
        new(IconId.Redo, "redo", IconColor.Plain),
        new(IconId.Export, "export", IconColor.Plain),
        new(IconId.Import, "import", IconColor.Plain, Large: true),
        new(IconId.Copy, "copy", IconColor.Plain),
        new(IconId.Duplicate, "duplicate", IconColor.Plain),
        new(IconId.Cut, "cut", IconColor.Plain),
        new(IconId.Paste, "paste", IconColor.Plain),
        new(IconId.PasteChild, "paste-child", IconColor.Plain),
        new(IconId.Close, "close", IconColor.Plain),
        new(IconId.Check, "check", IconColor.Plain),
        new(IconId.Expand, "expand", IconColor.Plain),
        new(IconId.Next, "next", IconColor.Plain),
        new(IconId.Collapse, "collapse", IconColor.Plain),
        new(IconId.ExpandAll, "expand-all", IconColor.Plain),
        new(IconId.CollapseAll, "collapse-all", IconColor.Plain),
        new(IconId.Up, "up", IconColor.Plain),
        new(IconId.Back, "back", IconColor.Plain),
        new(IconId.Forward, "forward", IconColor.Plain),
        new(IconId.Visible, "visible", IconColor.Plain),
        new(IconId.Hidden, "hidden", IconColor.Plain),
        new(IconId.Sort, "sort", IconColor.Plain),
        new(IconId.Info, "info", IconColor.Info),
        new(IconId.Warning, "warning", IconColor.Warning),
        new(IconId.Error, "error", IconColor.Error),
        new(IconId.Locked, "locked", IconColor.Plain),
        new(IconId.OpenExternal, "open-external", IconColor.Plain),
        new(IconId.History, "history", IconColor.Plain),
        new(IconId.Quit, "quit", IconColor.Plain),
        new(IconId.Preferences, "preferences", IconColor.Plain),
        new(IconId.Keys, "keys", IconColor.Plain),
        new(IconId.Key, "key", IconColor.Plain),
        new(IconId.More, "more", IconColor.Plain),
        new(IconId.Move, "move", IconColor.Plain),
        new(IconId.Rotate, "rotate", IconColor.Plain),
        new(IconId.Scale, "scale", IconColor.Plain),
        new(IconId.World, "world", IconColor.Plain),
        new(IconId.Local, "local", IconColor.Plain),
        new(IconId.Snap, "snap", IconColor.Plain),
        new(IconId.Speed, "speed", IconColor.Plain),
        new(IconId.Maximize, "maximize", IconColor.Plain),
        new(IconId.Frame, "frame", IconColor.Plain),
        new(IconId.Console, "console", IconColor.Plain),
        new(IconId.Hierarchy, "hierarchy", IconColor.Plain),
        new(IconId.Inspector, "inspector", IconColor.Plain),
        new(IconId.Layout, "layout", IconColor.Plain),
        new(IconId.Debugger, "debugger", IconColor.Plain),
        new(IconId.EntityEmpty, "entity", IconColor.Plain),
        new(IconId.Light, "light", IconColor.Light),
        new(IconId.SpotLight, "spot-light", IconColor.Light),
        new(IconId.Sun, "sun", IconColor.Light),
        new(IconId.Camera, "camera", IconColor.Camera),
        new(IconId.MainCamera, "main-camera", IconColor.Camera),
        new(IconId.Model, "model", IconColor.Model, Large: true),
        new(IconId.Component, "component", IconColor.Plain),
        new(IconId.Transform, "transform", IconColor.Plain),
        new(IconId.Shapes, "shapes", IconColor.Physics),
        new(IconId.Body, "body", IconColor.Physics),
        new(IconId.Joint, "joint", IconColor.Physics),
        new(IconId.Character, "character", IconColor.Animation),
        new(IconId.Ragdoll, "ragdoll", IconColor.Physics),
        new(IconId.Listener, "listener", IconColor.Audio),
        new(IconId.Reverb, "reverb", IconColor.Audio),
        new(IconId.Audio, "audio", IconColor.Audio, Large: true),
        new(IconId.SoundEvent, "sound-event", IconColor.Audio, Large: true),
        new(IconId.Prefab, "prefab", IconColor.Prefab, Large: true),
        new(IconId.Particles, "particles", IconColor.Effect, Large: true),
        new(IconId.Terrain, "terrain", IconColor.Nature, Large: true),
        new(IconId.Sky, "sky", IconColor.Nature),
        new(IconId.Navigation, "navigation", IconColor.Navigation),
        new(IconId.NavArea, "nav-area", IconColor.Navigation),
        new(IconId.NavObstacle, "nav-obstacle", IconColor.Navigation),
        new(IconId.NavLink, "nav-link", IconColor.Navigation),
        new(IconId.Animation, "animation", IconColor.Animation, Large: true),
        new(IconId.AnimationGraph, "animation-graph", IconColor.Animation, Large: true),
        new(IconId.Bone, "bone", IconColor.Animation, Large: true),
        new(IconId.Footsteps, "footsteps", IconColor.Animation),
        new(IconId.RootMotion, "root-motion", IconColor.Animation),
        new(IconId.LookAt, "look-at", IconColor.Animation),
        new(IconId.Target, "target", IconColor.Animation),
        new(IconId.Attachment, "attachment", IconColor.Animation),
        new(IconId.Link, "link", IconColor.Plain),
        new(IconId.Network, "network", IconColor.Network),
        new(IconId.PostProcess, "post-process", IconColor.Camera),
        new(IconId.Probe, "probe", IconColor.Light),
        new(IconId.Layers, "layers", IconColor.Plain),
        new(IconId.Script, "script", IconColor.Script, Large: true),
        new(IconId.VisualShader, "visual-shader", IconColor.Shader, Large: true),
        new(IconId.PhysicsMaterial, "physics-material", IconColor.Physics, Large: true),
        new(IconId.Shader, "shader", IconColor.Shader, Large: true),
        new(IconId.Material, "material", IconColor.Material, Large: true),
        new(IconId.Texture, "texture", IconColor.Texture, Large: true),
        new(IconId.Font, "font", IconColor.Text, Large: true),
        new(IconId.Strings, "strings", IconColor.Text, Large: true),
        new(IconId.Data, "data", IconColor.Data, Large: true),
        new(IconId.Curve, "curve", IconColor.Data, Large: true),
        new(IconId.Xml, "xml", IconColor.Document, Large: true),
        new(IconId.Document, "document", IconColor.Document, Large: true),
        new(IconId.Pack, "pack", IconColor.Document, Large: true),
        new(IconId.Scene, "scene", IconColor.Scene, Large: true),
        new(IconId.WeftMark, "weft-mark", IconColor.Plain, Large: true),
        new(IconId.WeftWordmark, "weft-wordmark", IconColor.Plain, Large: true),
    ];

    /// <summary>The icon of each kind of file of the browser: the one table from kinds to icons. A kind that is not here has no icon (a test checks that every kind is).</summary>
    private static readonly (BrowserIcon Kind, IconId Icon)[] s_kinds =
    [
        (BrowserIcon.Folder, IconId.Folder),
        (BrowserIcon.Scene, IconId.Scene),
        (BrowserIcon.Prefab, IconId.Prefab),
        (BrowserIcon.Material, IconId.Material),
        (BrowserIcon.Data, IconId.Data),
        (BrowserIcon.Curve, IconId.Curve),
        (BrowserIcon.Strings, IconId.Strings),
        (BrowserIcon.Font, IconId.Font),
        (BrowserIcon.PhysicsMaterial, IconId.PhysicsMaterial),
        (BrowserIcon.Model, IconId.Model),
        (BrowserIcon.Texture, IconId.Texture),
        (BrowserIcon.Sound, IconId.Audio),
        (BrowserIcon.SoundEvent, IconId.SoundEvent),
        (BrowserIcon.Effect, IconId.Particles),
        (BrowserIcon.Shader, IconId.Shader),
        (BrowserIcon.Script, IconId.Script),
        (BrowserIcon.Document, IconId.Xml),
        (BrowserIcon.Manifest, IconId.Settings),
        (BrowserIcon.Pack, IconId.Pack),
        (BrowserIcon.Imported, IconId.Import),
        (BrowserIcon.VisualShader, IconId.VisualShader),
        (BrowserIcon.AnimationGraph, IconId.AnimationGraph),
        (BrowserIcon.Skeleton, IconId.Bone),
        (BrowserIcon.Terrain, IconId.Terrain),
        (BrowserIcon.Other, IconId.Document),
    ];

    private static readonly Dictionary<IconId, IconEntry> s_byId = s_all.ToDictionary(e => e.Id);

    /// <summary>The pixel sizes every icon is rendered at (16 and 20 for a line of text, 24 and 32 for buttons, 48 for a high-density screen).</summary>
    public static IReadOnlyList<int> SmallSizes { get; } = [16, 20, 24, 32, 48];

    /// <summary>The pixel sizes of the icons that are shown on tiles too (<see cref="IconEntry.Large"/>).</summary>
    public static IReadOnlyList<int> AllSizes { get; } = [16, 20, 24, 32, 48, 64, 128, 256];

    /// <summary>Every icon.</summary>
    public static IReadOnlyList<IconEntry> All => s_all;

    /// <summary>The row of <paramref name="id"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The id is not an icon of the table.</exception>
    public static IconEntry Entry(IconId id) => s_byId.TryGetValue(id, out IconEntry? entry) ? entry : throw new ArgumentOutOfRangeException(nameof(id), id, "No such icon.");

    /// <summary>The sizes the pictures of <paramref name="entry"/> exist in, smallest first.</summary>
    public static IReadOnlyList<int> SizesOf(IconEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Large ? AllSizes : SmallSizes;
    }

    /// <summary>
    /// The size to draw <paramref name="entry"/> that is <paramref name="pixels"/> pixels on the screen: the smallest picture that is not smaller (so it is scaled down, which stays sharp), or the largest
    /// when none is big enough. A size that is not a number or is not positive gets the smallest.
    /// </summary>
    public static int PickSize(IconEntry entry, float pixels)
    {
        IReadOnlyList<int> sizes = SizesOf(entry);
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

    /// <summary>The logical name of the embedded PNG of <paramref name="entry"/> at <paramref name="size"/> pixels (<c>EditorIcons/new-16.png</c>).</summary>
    public static string ResourceName(IconEntry entry, int size)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return $"EditorIcons/{entry.Name}-{size}.png";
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

        return IconId.Document;
    }

    /// <summary>The icon of a file with <paramref name="format"/> (null: no format knows its extension, so the generic one), by the kind the browser gives the format.</summary>
    public static IconId ForFormat(AssetFormat? format) => ForKind(BrowserEntry.IconOf(format));

    /// <summary>The icon of the file at <paramref name="path"/>, by its extension: the generic icon when no format has it. A clip in a model file has the one of animations.</summary>
    public static IconId ForPath(string path) => AssetPart.TrySplit(path, out _, out _) ? IconId.Animation : ForFormat(AssetFormats.Find(path));

    /// <summary>The icon of a row of the asset browser: a folder's, or its file's.</summary>
    public static IconId ForEntry(BrowserEntry row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.IsFolder ? IconId.Folder : ForKind(row.Icon);
    }

    /// <summary>
    /// The color of a kind of thing as <c>0xAABBGGRR</c>, for a dark or a light theme (<paramref name="isLight"/>: the same hue, deep enough to be read on a light ground). 0 for <see cref="IconColor.Plain"/>, which has
    /// the color of the text around it.
    /// </summary>
    public static uint ColorOf(IconColor color, bool isLight)
    {
        uint rgb = color switch
        {
            IconColor.Light => 0xF2C44Fu,
            IconColor.Camera => 0x63CFDDu,
            IconColor.Model => 0x9CB9DAu,
            IconColor.Prefab => 0x5AA9F8u,
            IconColor.Physics => 0x8CCB5Eu,
            IconColor.Audio => 0xB99AF5u,
            IconColor.Animation => 0xF2935Cu,
            IconColor.Navigation => 0x4ACBA8u,
            IconColor.Effect => 0xF27FA8u,
            IconColor.Nature => 0x86C98Au,
            IconColor.Material => 0xE58BB9u,
            IconColor.Shader => 0xCB8CF0u,
            IconColor.Texture => 0x5CC6C2u,
            IconColor.Script => 0x6FB4F2u,
            IconColor.Data => 0xD3BD84u,
            IconColor.Text => 0xB8C4D6u,
            IconColor.Scene => 0xF0A94Bu,
            IconColor.Network => 0x7AB8F5u,
            IconColor.Folder => 0xCDAF72u,
            IconColor.Document => 0xB4B4B8u,
            IconColor.Info => 0x6CB2F0u,
            IconColor.Warning => 0xF2B63Cu,
            IconColor.Error => 0xF06A62u,
            _ => 0u,
        };
        if (rgb == 0)
        {
            return 0;
        }

        double depth = isLight ? 0.56 : 1.0;
        static uint Channel(uint value, double by) => (uint)Math.Round((value & 0xFF) * by);
        return 0xFF000000 | (Channel(rgb, depth) << 16) | (Channel(rgb >> 8, depth) << 8) | Channel(rgb >> 16, depth);
    }

    /// <summary>The kinds that <see cref="ForKind"/> knows (for the test that every kind has an icon).</summary>
    internal static IEnumerable<BrowserIcon> KnownKinds => s_kinds.Select(k => k.Kind);

    /// <summary>
    /// The icon of an entity's row: what the entity is, by its components, the first of <see cref="s_entityKinds"/> that it has. A directional light is a sun; an entity with none of them is empty.
    /// </summary>
    public static IconId ForEntity(World world, Entity entity) => KindOf(world, entity).Icon;

    /// <summary>What <see cref="ForEntity"/> goes by, with its name for a list of entities: <i>Sun</i>, <i>Model</i>; no name for an entity with none of them.</summary>
    public static (IconId Icon, string Name) KindOf(World world, Entity entity)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (world.TryGet(entity, out Light light) && !world.Has<CameraComponent>(entity))
        {
            return (LightKind)light.Kind switch
            {
                LightKind.Directional => (IconId.Sun, "Sun"),
                LightKind.Spot => (IconId.SpotLight, "Spot light"),
                _ => (IconId.Light, "Point light"),
            };
        }

        foreach ((Func<World, Entity, bool> has, IconId icon, string name) in s_entityKinds)
        {
            if (has(world, entity))
            {
                return (icon, name);
            }
        }

        return (IconId.EntityEmpty, "");
    }

    // What a person looks for first comes first: the camera, then what is one of a kind in a scene, then what stands in it, and last what is only made of other things.
    private static readonly (Func<World, Entity, bool> Has, IconId Icon, string Name)[] s_entityKinds =
    [
        (static (w, e) => w.Has<CameraComponent>(e), IconId.Camera, "Camera"),
        (static (w, e) => w.Has<SkyEnvironment>(e), IconId.Sky, "Sky"),
        (static (w, e) => w.Has<Fog>(e), IconId.Sky, "Fog"),
        (static (w, e) => w.Has<PostProcess>(e), IconId.PostProcess, "Post process"),
        (static (w, e) => w.Has<Terrain>(e), IconId.Terrain, "Terrain"),
        (static (w, e) => w.Has<ParticleEmitter>(e), IconId.Particles, "Particles"),
        (static (w, e) => w.Has<UiPanel>(e), IconId.Layout, "UI panel"),
        (static (w, e) => w.Has<GiVolume>(e), IconId.Probe, "GI volume"),
        (static (w, e) => w.Has<NavMeshVolume>(e) || w.Has<NavArea>(e), IconId.NavArea, "Navigation"),
        (static (w, e) => w.Has<NavLink>(e), IconId.NavLink, "Navigation link"),
        (static (w, e) => w.Has<ReverbZone>(e), IconId.Reverb, "Reverb"),
        (static (w, e) => w.Has<Animator>(e), IconId.Character, "Character"),
        (static (w, e) => w.Has<ModelRenderer>(e), IconId.Model, "Model"),
        (static (w, e) => w.Has<PrefabInstance>(e), IconId.Prefab, "Prefab"),
        (static (w, e) => w.Has<AudioListener>(e), IconId.Listener, "Listener"),
        (static (w, e) => w.Has<ForceZone>(e), IconId.Shapes, "Force zone"),
        (static (w, e) => w.Has<Collider>(e), IconId.Shapes, "Collider"),
    ];

    /// <summary>The icon of a component's heading and of its line in <i>Add component</i>, by the component's name; any component without one of its own (a game's) has <see cref="IconId.Component"/>.</summary>
    public static IconId ForComponent(string name) => name switch
    {
        nameof(Transform) or nameof(WorldTransform) => IconId.Transform,
        nameof(ModelRenderer) => IconId.Model,
        nameof(MaterialSlots) => IconId.Material,
        nameof(Light) => IconId.Light,
        nameof(CameraComponent) => IconId.Camera,
        nameof(MainCamera) => IconId.MainCamera,
        nameof(PostProcess) => IconId.PostProcess,
        nameof(SkyEnvironment) or nameof(Fog) => IconId.Sky,
        nameof(GiVolume) => IconId.Probe,
        nameof(Terrain) => IconId.Terrain,
        nameof(ParticleEmitter) => IconId.Particles,
        nameof(UiPanel) => IconId.Layout,
        nameof(Animator) => IconId.Animation,
        nameof(RootMotion) => IconId.RootMotion,
        nameof(FootIk) => IconId.Footsteps,
        nameof(IkGoal) => IconId.Target,
        nameof(LookAt) => IconId.LookAt,
        nameof(Attachment) => IconId.Attachment,
        nameof(Ragdoll) => IconId.Ragdoll,
        nameof(Rigidbody) or nameof(Body) => IconId.Body,
        nameof(Collider) => IconId.Shapes,
        nameof(ForceZone) => IconId.Shapes,
        nameof(Joint) => IconId.Joint,
        nameof(NavAgent) => IconId.Navigation,
        nameof(NavArea) or nameof(NavMeshVolume) => IconId.NavArea,
        nameof(NavObstacle) => IconId.NavObstacle,
        nameof(NavLink) => IconId.NavLink,
        nameof(AudioListener) => IconId.Listener,
        nameof(ReverbZone) => IconId.Reverb,
        nameof(Replicated) => IconId.Network,
        nameof(ParentAnchor) => IconId.Link,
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
}
