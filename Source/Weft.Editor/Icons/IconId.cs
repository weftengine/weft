namespace Weft.Editor.Icons;

/// <summary>One icon of the editor. Each has one row in <see cref="IconCatalog"/>, which names its picture and its color; the same thing has the same icon wherever it is shown.</summary>
public enum IconId
{
    /// <summary>A plus: make something new.</summary>
    New,

    /// <summary>A page with a plus: a new file.</summary>
    NewFile,

    /// <summary>A folder with a plus: a new folder.</summary>
    NewFolder,

    /// <summary>A bin: delete.</summary>
    Delete,

    /// <summary>A pencil on a sheet: rename or edit.</summary>
    Rename,

    /// <summary>Two arrows in a circle: refresh, import again.</summary>
    Refresh,

    /// <summary>A magnifying glass: search.</summary>
    Search,

    /// <summary>A funnel: filter.</summary>
    Filter,

    /// <summary>A folder.</summary>
    Folder,

    /// <summary>An open folder: open, browse.</summary>
    FolderOpen,

    /// <summary>Four tiles: the grid view.</summary>
    GridView,

    /// <summary>Lines with bullets: the list view.</summary>
    ListView,

    /// <summary>A triangle pointing right: play.</summary>
    Play,

    /// <summary>A square: stop.</summary>
    Stop,

    /// <summary>Two bars: pause.</summary>
    Pause,

    /// <summary>A triangle after a bar: one step of a paused game.</summary>
    Step,

    /// <summary>A cog: settings, or a game's manifest.</summary>
    Settings,

    /// <summary>A floppy disk: save.</summary>
    Save,

    /// <summary>Two floppy disks: save under another name, or save all.</summary>
    SaveAs,

    /// <summary>An arrow turning back: undo, or go back to the default.</summary>
    Undo,

    /// <summary>An arrow turning forward: redo.</summary>
    Redo,

    /// <summary>A tray with an arrow going up: export.</summary>
    Export,

    /// <summary>A tray with an arrow going down: import, or what an import made.</summary>
    Import,

    /// <summary>Two sheets: copy.</summary>
    Copy,

    /// <summary>Two sheets with a plus: duplicate.</summary>
    Duplicate,

    /// <summary>Scissors: cut.</summary>
    Cut,

    /// <summary>A clipboard: paste.</summary>
    Paste,

    /// <summary>A clipboard with a plus: paste under the selected entity.</summary>
    PasteChild,

    /// <summary>A cross: close or clear.</summary>
    Close,

    /// <summary>A check mark.</summary>
    Check,

    /// <summary>A chevron pointing down: expand.</summary>
    Expand,

    /// <summary>A chevron pointing right: next, or collapsed.</summary>
    Next,

    /// <summary>Two arrows that meet: put together what is repeated.</summary>
    Collapse,

    /// <summary>Two chevrons pointing down: open every branch of a tree.</summary>
    ExpandAll,

    /// <summary>Two chevrons that meet: close every branch of a tree.</summary>
    CollapseAll,

    /// <summary>An arrow pointing up: go to the parent folder.</summary>
    Up,

    /// <summary>An arrow pointing left: back to what was shown before.</summary>
    Back,

    /// <summary>An arrow pointing right: forward again, after going back.</summary>
    Forward,

    /// <summary>An eye: shown.</summary>
    Visible,

    /// <summary>A crossed-out eye: hidden.</summary>
    Hidden,

    /// <summary>An arrow beside lines: sort.</summary>
    Sort,

    /// <summary>An <c>i</c> in a circle: information.</summary>
    Info,

    /// <summary>An exclamation mark in a triangle: a warning.</summary>
    Warning,

    /// <summary>A cross in a circle: an error.</summary>
    Error,

    /// <summary>A closed padlock: locked or read-only.</summary>
    Locked,

    /// <summary>An arrow in a window: open in a window of its own or outside the editor.</summary>
    OpenExternal,

    /// <summary>A clock turning back: what was opened lately, or the settings that were there before.</summary>
    History,

    /// <summary>An arrow leaving a door: quit.</summary>
    Quit,

    /// <summary>Sliders: the editor's preferences.</summary>
    Preferences,

    /// <summary>A keyboard: key bindings.</summary>
    Keys,

    /// <summary>A key: the pack key.</summary>
    Key,

    /// <summary>Three dots: more commands.</summary>
    More,

    /// <summary>Four arrows: the move tool.</summary>
    Move,

    /// <summary>An arrow around an axis: the rotate tool.</summary>
    Rotate,

    /// <summary>Two arrows that part: the scale tool.</summary>
    Scale,

    /// <summary>A globe with its lines: the world's axes.</summary>
    World,

    /// <summary>Three axes from a point: the object's own axes.</summary>
    Local,

    /// <summary>A magnet: snap to a step.</summary>
    Snap,

    /// <summary>A gauge: a speed, or the profiler.</summary>
    Speed,

    /// <summary>Four arrows to the corners: fill the window.</summary>
    Maximize,

    /// <summary>A dot between four corners: show the whole of what is selected.</summary>
    Frame,

    /// <summary>A window with a prompt: the console.</summary>
    Console,

    /// <summary>Boxes on a branch: the tree of the scene.</summary>
    Hierarchy,

    /// <summary>A sheet of fields: the inspector.</summary>
    Inspector,

    /// <summary>A window cut in parts: the arrangement of the panels.</summary>
    Layout,

    /// <summary>A bug: a debugger.</summary>
    Debugger,

    /// <summary>A ring: an entity that has nothing to show.</summary>
    EntityEmpty,

    /// <summary>A bulb: a point or spot light.</summary>
    Light,

    /// <summary>A lamp with its shade, and light under it: a spot light.</summary>
    SpotLight,

    /// <summary>A sun: a directional light.</summary>
    Sun,

    /// <summary>A film camera: a camera.</summary>
    Camera,

    /// <summary>A solid film camera: the camera the game looks through.</summary>
    MainCamera,

    /// <summary>A cube: a model.</summary>
    Model,

    /// <summary>Four diamonds: any component.</summary>
    Component,

    /// <summary>Three arrows from a point: a place, a rotation and a size.</summary>
    Transform,

    /// <summary>A triangle, a square and a circle: colliders.</summary>
    Shapes,

    /// <summary>A weight: a physics body.</summary>
    Body,

    /// <summary>Two links of a chain: a joint between two bodies.</summary>
    Joint,

    /// <summary>A person: an animated character.</summary>
    Character,

    /// <summary>A puppet on its strings: a ragdoll.</summary>
    Ragdoll,

    /// <summary>Headphones: an audio listener.</summary>
    Listener,

    /// <summary>The bars of a sound: a reverb zone.</summary>
    Reverb,

    /// <summary>A loudspeaker: a sound.</summary>
    Audio,

    /// <summary>Two notes: a sound event.</summary>
    SoundEvent,

    /// <summary>A cube in a hexagon: a prefab, or an instance of one.</summary>
    Prefab,

    /// <summary>Sparks from a point: a particle effect.</summary>
    Particles,

    /// <summary>Mountains: a terrain.</summary>
    Terrain,

    /// <summary>Hills under a sun: the sky and the weather.</summary>
    Sky,

    /// <summary>The needle of a compass: something that finds its way.</summary>
    Navigation,

    /// <summary>A needle in a dotted circle: a place where agents walk.</summary>
    NavArea,

    /// <summary>A no-entry sign: what agents go around.</summary>
    NavObstacle,

    /// <summary>An arrow that jumps from a point: a way over what is not ground.</summary>
    NavLink,

    /// <summary>A runner: an animation clip.</summary>
    Animation,

    /// <summary>Two boxes joined by a wire: an animation graph.</summary>
    AnimationGraph,

    /// <summary>A bone: a skeleton.</summary>
    Bone,

    /// <summary>Two footprints: feet that stand on the ground.</summary>
    Footsteps,

    /// <summary>A sprinter: an animation that moves its character.</summary>
    RootMotion,

    /// <summary>An eye with its gaze: something that looks at something.</summary>
    LookAt,

    /// <summary>Cross-hairs: a place to reach.</summary>
    Target,

    /// <summary>Two dots on a line: something that is held.</summary>
    Attachment,

    /// <summary>Two links: goes with something else.</summary>
    Link,

    /// <summary>A box above two others: what the network sends.</summary>
    Network,

    /// <summary>A flare: what is done to the picture after it is drawn.</summary>
    PostProcess,

    /// <summary>A dot in rings: light that is measured around a place.</summary>
    Probe,

    /// <summary>A stack: a list of what there is.</summary>
    Layers,

    /// <summary>Braces: a Luau script.</summary>
    Script,

    /// <summary>A ball on a drawing board: a visual shader.</summary>
    VisualShader,

    /// <summary>An atom: a physics material.</summary>
    PhysicsMaterial,

    /// <summary>Light through a prism: a shader.</summary>
    Shader,

    /// <summary>A shaded ball: a material.</summary>
    Material,

    /// <summary>A framed picture: an image or a texture.</summary>
    Texture,

    /// <summary>A framed letter: a font.</summary>
    Font,

    /// <summary>A speech bubble: a table of texts.</summary>
    Strings,

    /// <summary>A table: a data record.</summary>
    Data,

    /// <summary>A curve in a frame: a curve.</summary>
    Curve,

    /// <summary>A page with angle brackets: an XML or a UI document.</summary>
    Xml,

    /// <summary>A page with lines: any other file.</summary>
    Document,

    /// <summary>A box: a pack.</summary>
    Pack,

    /// <summary>The Earth: a scene.</summary>
    Scene,

    /// <summary>Weft's mark.</summary>
    WeftMark,

    /// <summary>Weft's mark without its orbit, and the name after it, in the middle of the square: about a quarter as high as it is wide.</summary>
    WeftWordmark,
}
