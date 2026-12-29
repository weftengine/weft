using Weft.Content.FileSystem;
using Weft.Editor.Editing;
using Weft.Host.Editing;

namespace Weft.Editor.Editing;

/// <summary>
/// One open prefab in prefab mode: its <see cref="PrefabStage"/> (the editing world holding the prefab's own entities), its <see cref="EditHistory"/>, its <see cref="Selection"/>, and a <see cref="WorldRef"/>
/// pointing at its world. An editor keeps a stack of these when a nested prefab is opened from inside another.
/// </summary>
public sealed class PrefabStageEntry
{
    internal PrefabStageEntry(PrefabStage stage)
    {
        Stage = stage;
        WorldRef = new WorldRef(() => Stage.World);
        History = new EditHistory();
        History.MarkSaved();
        Selected = new Selection(() => Stage.World);
        Marks = new ViewportMarks(() => Stage.World);
    }

    /// <summary>The prefab stage (its world, root entity, handle and file path).</summary>
    public PrefabStage Stage { get; }

    /// <summary>A reference to <see cref="PrefabStage.World"/> for the edit commands of <see cref="History"/>.</summary>
    public WorldRef WorldRef { get; }

    /// <summary>The undo history of this prefab stage, kept separate from the scene's and from any outer stage's.</summary>
    public EditHistory History { get; }

    /// <summary>The entities selected in this stage.</summary>
    public Selection Selected { get; }

    /// <summary>The entities hidden or locked in the Viewport for this stage.</summary>
    public ViewportMarks Marks { get; }

    /// <summary>The virtual path of the prefab file being edited (<c>res://prefabs/lamp.wprf</c>).</summary>
    public string Path => Stage.Path;

    /// <summary>The file name of the prefab (<c>lamp.wprf</c>), for breadcrumbs and titles.</summary>
    public string DisplayName => VfsPath.FileName(Stage.Path);

    /// <summary>Whether the prefab's file can be written to disk.</summary>
    public bool CanSave => Stage.CanSave;

    /// <summary>Whether the stage has changes that have not been saved to its file.</summary>
    public bool Dirty => !History.IsAtSavePoint;
}
