namespace Weft.Editor.Icons;

/// <summary>Which icon set a picture comes from, which says what it is for (<c>Docs/contributing/icons.md</c>).</summary>
public enum IconSet
{
    /// <summary>Interface icons for buttons and menus: Lucide, single-colour strokes drawn white, so the editor tints them.</summary>
    Interface,

    /// <summary>File-type icons for the asset browser: Material Icon Theme, flat coloured pictures drawn as they are.</summary>
    FileType,
}

/// <summary>
/// One icon of the editor: first the interface icons (<see cref="IconSet.Interface"/>), then the file-type icons (<see cref="IconSet.FileType"/>, their names start with <c>File</c>). Each has one row in
/// <see cref="IconCatalog"/> that names its picture.
/// </summary>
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

    /// <summary>A pencil: rename or edit.</summary>
    Rename,

    /// <summary>Two arrows in a circle: refresh, re-import.</summary>
    Refresh,

    /// <summary>A magnifying glass: search.</summary>
    Search,

    /// <summary>A funnel: filter.</summary>
    Filter,

    /// <summary>A folder (the outline, for buttons).</summary>
    Folder,

    /// <summary>An open folder (the outline, for buttons).</summary>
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

    /// <summary>A cog: settings.</summary>
    Settings,

    /// <summary>A floppy disk: save.</summary>
    Save,

    /// <summary>An arrow turning back: undo.</summary>
    Undo,

    /// <summary>An arrow turning forward: redo.</summary>
    Redo,

    /// <summary>A tray with an arrow going up: export.</summary>
    Export,

    /// <summary>A tray with an arrow going down: import.</summary>
    Import,

    /// <summary>Two sheets: copy.</summary>
    Copy,

    /// <summary>Two sheets with a plus: duplicate.</summary>
    Duplicate,

    /// <summary>Scissors: cut.</summary>
    Cut,

    /// <summary>A clipboard with an arrow: paste.</summary>
    Paste,

    /// <summary>A cross: close or clear.</summary>
    Close,

    /// <summary>A check mark.</summary>
    Check,

    /// <summary>A chevron pointing down: expand.</summary>
    Expand,

    /// <summary>A chevron pointing right: next, or collapsed.</summary>
    Next,

    /// <summary>An arrow pointing up: go to the parent folder.</summary>
    Up,

    /// <summary>An arrow pointing left: back to the folder shown before.</summary>
    Back,

    /// <summary>An arrow pointing right: forward again, after going back.</summary>
    Forward,

    /// <summary>An eye: shown.</summary>
    Visible,

    /// <summary>A crossed-out eye: hidden.</summary>
    Hidden,

    /// <summary>Two arrows, up and down: sort.</summary>
    Sort,

    /// <summary>An <c>i</c> in a circle: information.</summary>
    Info,

    /// <summary>An exclamation mark in a triangle: a warning.</summary>
    Warning,

    /// <summary>A padlock: locked or read-only.</summary>
    Locked,

    /// <summary>An arrow leaving a square: open outside the editor.</summary>
    OpenExternal,

    /// <summary>Two floppy disks: save under another name.</summary>
    SaveAs,

    /// <summary>A folder with an arrow going in: open a project.</summary>
    OpenProject,

    /// <summary>A clock turning back: what was opened lately, or the settings that were there before.</summary>
    History,

    /// <summary>An arrow leaving a bracket: quit.</summary>
    Quit,

    /// <summary>A clipboard with a plus: paste under the selected entity.</summary>
    PasteChild,

    /// <summary>Sliders: the editor's preferences.</summary>
    Preferences,

    /// <summary>A dashed square: an entity that has nothing to show.</summary>
    EntityEmpty,

    /// <summary>A bulb: a point or spot light.</summary>
    Light,

    /// <summary>A sun: a directional light.</summary>
    Sun,

    /// <summary>A photo camera: a camera.</summary>
    Camera,

    /// <summary>A cube: a model.</summary>
    Model,

    /// <summary>Four diamonds: any component.</summary>
    Component,

    /// <summary>Four arrows: the move tool.</summary>
    Move,

    /// <summary>An arrow around an axis: the rotate tool.</summary>
    Rotate,

    /// <summary>Axes with handles: the scale tool.</summary>
    Scale,

    /// <summary>Three axes: a transform.</summary>
    Transform,

    /// <summary>A triangle after a bar: one step of a paused game.</summary>
    Step,

    /// <summary>A bug: a debugger.</summary>
    Debugger,

    /// <summary>A triangle, a square and a circle: physics shapes.</summary>
    Shapes,

    /// <summary>Three cubes: the engine's objects.</summary>
    EngineObjects,

    /// <summary>A keyboard: key bindings.</summary>
    Keys,

    /// <summary>A key: the pack key.</summary>
    Key,

    /// <summary>A cross in a circle: an error.</summary>
    Error,

    /// <summary>A video camera: the camera the game looks through.</summary>
    MainCamera,

    /// <summary>A weight: a physics body.</summary>
    Body,

    /// <summary>An ear: an audio listener.</summary>
    Listener,

    /// <summary>A wave: a reverb zone.</summary>
    Reverb,

    /// <summary>A parcel: an instance of a prefab.</summary>
    Prefab,

    /// <summary>A globe: the world's axes (against the object's own).</summary>
    World,

    /// <summary>A magnet: snap to a step.</summary>
    Snap,

    /// <summary>A gauge: a speed.</summary>
    Speed,

    /// <summary>A grid of squares: the orthographic view.</summary>
    Ortho,

    /// <summary>A folder, for the asset browser.</summary>
    FileFolder,

    /// <summary>An open folder, for the asset browser's tree.</summary>
    FileFolderOpen,

    /// <summary>A scene: a tree of nodes.</summary>
    FileScene,

    /// <summary>A prefab: a template.</summary>
    FilePrefab,

    /// <summary>A material: a palette.</summary>
    FileMaterial,

    /// <summary>A data record: a stack of disks.</summary>
    FileData,

    /// <summary>A curve: sliders.</summary>
    FileCurve,

    /// <summary>A string table: a translation sign.</summary>
    FileStrings,

    /// <summary>A font family or a font file: a letter.</summary>
    FileFont,

    /// <summary>A physics material: a drafting compass.</summary>
    FilePhysicsMaterial,

    /// <summary>A model: a cube.</summary>
    FileModel,

    /// <summary>An image or a texture.</summary>
    FileTexture,

    /// <summary>A sound: a note.</summary>
    FileSound,

    /// <summary>A sound event: two notes.</summary>
    FileSoundEvent,

    /// <summary>A particle effect: a flame.</summary>
    FileEffect,

    /// <summary>A shader.</summary>
    FileShader,

    /// <summary>A Luau script: the mark of the language.</summary>
    FileScript,

    /// <summary>An XML document or a UI document: a page with angle brackets.</summary>
    FileXml,

    /// <summary>Any other file: a page with lines.</summary>
    FileDocument,

    /// <summary>A manifest: a cog.</summary>
    FileManifest,

    /// <summary>A pack: a zipped file.</summary>
    FilePack,

    /// <summary>An import's artifact: an arrow going into a tray.</summary>
    FileImported,

    /// <summary>A visual shader: nodes joined by links.</summary>
    FileVisualShader,

    /// <summary>An animation graph: a clapperboard.</summary>
    FileAnimationGraph,

    /// <summary>A skeleton: a robot's face.</summary>
    FileSkeleton,
}
