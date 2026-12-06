using System;
using System.Collections.Generic;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Editor.Assets;

namespace Weft.Editor.Exporting;

/// <summary>How much a line of the pre-flight list matters.</summary>
public enum ExportCheckLevel
{
    /// <summary>Something to know; the export is not affected.</summary>
    Info,

    /// <summary>The export can be made, and the person should read this first.</summary>
    Warning,

    /// <summary>The export is refused until this is put right.</summary>
    Error,
}

/// <summary>What the person can do about a line, at once, from the dialog.</summary>
public enum ExportCheckAction
{
    /// <summary>Nothing: the line says what to do.</summary>
    None,

    /// <summary>Save the scene (the export reads the files on disk).</summary>
    SaveScene,

    /// <summary>Choose another runtime folder.</summary>
    ChooseRuntime,
}

/// <summary>One line of the list the Export dialog shows before an export.</summary>
/// <param name="Level">How much it matters.</param>
/// <param name="Text">What it says (never the pack key).</param>
/// <param name="Action">What the person can do about it, if the dialog has a button for it.</param>
public sealed record ExportCheck(ExportCheckLevel Level, string Text, ExportCheckAction Action = ExportCheckAction.None)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Level}: {Text}";
}

/// <summary>What the editor's project gives the Export dialog, as an interface: the dialog talks only to this, so a test drives it with a fake project and only <see cref="EditorExportHost"/> knows the editor.</summary>
public interface IExportHost
{
    /// <summary>The game folder (full path).</summary>
    string GameFolder { get; }

    /// <summary>The game is playing: an export is refused (the game has its files open and the session is about to be replaced).</summary>
    bool IsPlaying { get; }

    /// <summary>The scene has changes that are not in its file.</summary>
    bool SceneDirty { get; }

    /// <summary>The virtual path of the scene's file, or null when it was never saved.</summary>
    string? ScenePath { get; }

    /// <summary>Another import (a dropped file, a re-import) is running or waits to be reported; not counting the gate an export holds itself.</summary>
    bool ImportBusy { get; }

    /// <summary>The importer gate of the game folder: the export holds it while it runs (see <see cref="ExportJob"/>).</summary>
    ImportGate ImportGate { get; }

    /// <summary>The project's files, for looking at what is imported; null when it has none.</summary>
    VirtualFileSystem? Files { get; }

    /// <summary>The importers the game's assets are imported with (a cooked export imports in a copy with the same ones).</summary>
    IReadOnlyList<IAssetImporter> Importers { get; }

    /// <summary>The form of the Project settings window has changes that are not in <c>game.wgam</c> yet.</summary>
    bool ManifestHasUnappliedEdits { get; }

    /// <summary>Saves the scene to its file; false with the reason in <paramref name="problem"/> when it cannot (no file yet, a read-only file).</summary>
    bool TrySaveScene(out string? problem);
}

/// <summary><see cref="IExportHost"/> over the editor's project.</summary>
public sealed class EditorExportHost(EditorProject project) : IExportHost
{
    /// <inheritdoc/>
    public string GameFolder => project.GameFolder;

    /// <inheritdoc/>
    public bool IsPlaying => project.IsPlaying;

    /// <inheritdoc/>
    public bool SceneDirty => project.Dirty;

    /// <inheritdoc/>
    public string? ScenePath => project.ScenePath;

    /// <inheritdoc/>
    public bool ImportBusy => project.ImportBusy;

    /// <inheritdoc/>
    public ImportGate ImportGate => project.ImportGate;

    /// <inheritdoc/>
    public VirtualFileSystem? Files => project.Session.Files;

    /// <inheritdoc/>
    public IReadOnlyList<IAssetImporter> Importers => project.Importers;

    /// <inheritdoc/>
    public bool ManifestHasUnappliedEdits => project.HasManifestEdits;

    /// <inheritdoc/>
    public bool TrySaveScene(out string? problem)
    {
        if (project.ScenePath is null)
        {
            problem = "The scene has no file yet: use File > Save as.";
            return false;
        }

        return project.TrySaveScene(out problem);
    }
}
