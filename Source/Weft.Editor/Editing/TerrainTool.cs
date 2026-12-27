using System;
using System.IO;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Terrain;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>Which file the heightmap buttons of the inspector want.</summary>
public enum TerrainFileRequest
{
    /// <summary>A grey PNG to read the heights from.</summary>
    Import,

    /// <summary>Where to write the heights as a grey PNG.</summary>
    Export,
}

/// <summary>Where a ray from the viewport met the ground of a terrain: which entity, and the point in the terrain's own space (metres from its -x/-z corner, and height).</summary>
/// <param name="Entity">The entity with the <see cref="Terrain"/>.</param>
/// <param name="Local">The point on the ground, in the terrain's space.</param>
/// <param name="Normal">The ground's unit normal there.</param>
/// <param name="Origin">The world position of the terrain's -x/-z corner.</param>
public readonly record struct TerrainPick(Entity Entity, Vector3 Local, Vector3 Normal, Double3 Origin)
{
    /// <summary>The point in the world.</summary>
    public Double3 World => new(Origin.X + Local.X, Origin.Y + Local.Y, Origin.Z + Local.Z);
}

/// <summary>
/// The terrain tool of the editor (Docs/manual/terrain/terrain.md): the brush the person has chosen, whether the viewport paints with it, and the strokes. A stroke is a <see cref="TerrainStroke"/> over the ground of a
/// terrain: each dab changes the ground in memory at once (the renderer uploads only what changed), and the end of the stroke is one step of the undo history (<see cref="TerrainEditCommand"/>) that stores the tiles of the maps it
/// touched, before and after. The ground is written to its files when the scene is saved (<see cref="EditorProject.SaveSceneAs"/>). No ImGui here: the viewport panel gives it the rays and the mouse.
/// </summary>
public sealed class TerrainTool(EditorProject project)
{
    private TerrainStroke? _stroke;
    private Entity _strokeEntity;
    private string? _strokePath;
    private Vector3? _lastDab;

    /// <summary>The brush the person has set up: what it does, its radius, strength, falloff and layer.</summary>
    public TerrainBrush Brush { get; } = new();

    /// <summary>Whether the viewport paints with the brush (the tool is on): a click-drag over a terrain is a stroke and not a selection.</summary>
    public bool Active { get; set; }

    /// <summary>A stroke is going on (<see cref="BeginStroke"/> and not yet <see cref="EndStroke"/>).</summary>
    public bool Stroking => _stroke is not null;

    /// <summary>The last problem of an import or export, for the inspector to show; null when the last one worked.</summary>
    public string? Problem { get; private set; }

    /// <summary>What the last import or export did, for the inspector to show.</summary>
    public string? Status { get; private set; }

    /// <summary>The ground of the terrain on <paramref name="entity"/> and its path, or false when the entity has no terrain or it does not load.</summary>
    public bool TryGround(Entity entity, out TerrainData data, out string path, out Double3 origin)
    {
        data = null!;
        path = "";
        origin = default;
        if (entity.IsNull || !project.World.IsAlive(entity) || !project.World.TryGet(entity, out Terrain terrain) || terrain.Asset == 0 || terrain.Disabled)
        {
            return false;
        }

        TerrainLibrary library = project.Session.Terrain;
        if (library.Find(terrain.Asset) is not { } found || library.PathOf(terrain.Asset) is not { } where)
        {
            return false;
        }

        data = found;
        path = where;
        origin = project.World.ComputeWorldTransform(entity).Position;
        return true;
    }

    /// <summary>Whether the tool has a terrain to work on: the active entity of the selection has a terrain whose ground loads.</summary>
    public bool Available => project.Selected.Active is { } entity && TryGround(entity, out _, out _, out _);

    /// <summary>The terrain of the selection (the active entity if it has one) that a ray meets first, or null.</summary>
    /// <param name="ray">The ray, in the world.</param>
    /// <param name="maxDistance">How far to look, in metres.</param>
    public TerrainPick? Pick(PickRay ray, float maxDistance = 100000f)
    {
        if (project.Selected.Active is not { } entity || !TryGround(entity, out TerrainData data, out _, out Double3 origin))
        {
            return null;
        }

        // The terrain's space is the world's moved to its corner; the ray's origin is made relative to it in double precision before it becomes a float.
        var local = new Vector3((float)(ray.Origin.X - origin.X), (float)(ray.Origin.Y - origin.Y), (float)(ray.Origin.Z - origin.Z));
        // Through the holes: the brush that fills them has to point at them, and one that cuts must not jump to the ground behind.
        if (!data.Raycast(local, ray.Direction, maxDistance, out TerrainHit hit, throughHoles: true))
        {
            return null;
        }

        return new TerrainPick(entity, hit.Position, hit.Normal, origin);
    }

    /// <summary>Starts a stroke on the terrain of <paramref name="entity"/> with the brush as it is now. False when there is no such terrain or a stroke is going on.</summary>
    public bool BeginStroke(Entity entity)
    {
        if (_stroke is not null || !TryGround(entity, out TerrainData data, out string path, out _))
        {
            return false;
        }

        _stroke = new TerrainStroke(data, Brush);
        _strokeEntity = entity;
        _strokePath = path;
        _lastDab = null;
        project.NoteTerrainEdited(path, data);
        return true;
    }

    /// <summary>
    /// A dab of the stroke at a point of the ground (the terrain's space). Dabs between this and the last one of the stroke are made too, so that a quick drag leaves a line and not dots: no further apart than a
    /// quarter of the brush's radius; <paramref name="scale"/> is the strength of the whole step (a frame's worth), shared out among them.
    /// </summary>
    /// <param name="local">The point, in the terrain's space.</param>
    /// <param name="scale">How many dabs' worth this step is: the frame's duration over a sixtieth of a second, or 1 for one plain dab.</param>
    public void Dab(Vector3 local, float scale = 1f)
    {
        if (_stroke is null)
        {
            return;
        }

        int steps = 1;
        Vector3 from = _lastDab ?? local;
        float distance = new Vector2(local.X - from.X, local.Z - from.Z).Length();
        float spacing = Math.Max(Brush.Radius * 0.25f, 0.01f);
        if (_lastDab is not null)
        {
            steps = Math.Clamp((int)Math.Ceiling(distance / spacing), 1, 64);
        }

        for (int i = 1; i <= steps; i++)
        {
            float t = i / (float)steps;
            _ = _stroke.Dab(from.X + ((local.X - from.X) * t), from.Z + ((local.Z - from.Z) * t), scale / steps);
        }

        _lastDab = local;
    }

    /// <summary>Ends the stroke: what it changed becomes one step of the history ("Sculpt terrain", "Paint terrain"...), which undoes it. Nothing is recorded for a stroke that changed nothing.</summary>
    /// <returns>Whether a step was made.</returns>
    public bool EndStroke()
    {
        if (_stroke is not { } stroke)
        {
            return false;
        }

        _stroke = null;
        TerrainEdit? edit = stroke.Finish();
        string path = _strokePath!;
        _strokePath = null;
        if (edit is null)
        {
            return false;
        }

        project.History.Execute(new TerrainEditCommand(project, path, edit, NameOf(Brush.Mode), alreadyApplied: true));
        project.History.Seal();
        return true;
    }

    /// <summary>Gives a stroke up without a history step (the tool was switched off or the project changed): what it did stays in the ground, so the stroke is ended as normal.</summary>
    public void Cancel() => EndStroke();

    internal static string NameOf(TerrainBrushMode mode) => mode switch
    {
        TerrainBrushMode.Raise => "Raise terrain",
        TerrainBrushMode.Lower => "Lower terrain",
        TerrainBrushMode.Smooth => "Smooth terrain",
        TerrainBrushMode.Flatten => "Flatten terrain",
        TerrainBrushMode.Paint => "Paint terrain",
        TerrainBrushMode.DigHole => "Cut terrain hole",
        _ => "Fill terrain hole",
    };

    // ---- Heightmap files -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Replaces the heights of the terrain on <paramref name="entity"/> with the grey PNG at <paramref name="file"/> (a path of the operating system), resampled to the terrain's samples (16 bits is used as it is, 8 bits is
    /// spread over the range). One step of the history. The sizes and the height range of the terrain do not change: the image's black is the terrain's lowest height and its white the highest.
    /// </summary>
    /// <param name="entity">The entity with the terrain.</param>
    /// <param name="file">The PNG file.</param>
    /// <param name="error">What was wrong, or null.</param>
    public bool TryImportHeightmap(Entity entity, string file, out string? error)
    {
        error = null;
        Problem = null;
        if (project.IsPlaying)
        {
            return Fail("The game is playing: stop it, and import the heights then.", out error); // the file dialog was answered after Play
        }

        if (!TryGround(entity, out TerrainData data, out string path, out _))
        {
            return Fail("The selection has no terrain to import into.", out error);
        }

        if (_stroke is not null)
        {
            return Fail("A stroke is going on.", out error);
        }

        ushort[] heights;
        try
        {
            heights = TerrainHeightmaps.Import(Path.GetFileName(file), File.ReadAllBytes(file), data.Samples);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException)
        {
            return Fail($"{file} could not be read as a heightmap: {e.Message}", out error);
        }

        string stem = Path.GetFileNameWithoutExtension(VfsPath.FileName(path));
        TerrainEdit? edit = TerrainEdit.ReplaceHeights(data, heights, stem);
        project.NoteTerrainEdited(path, data);
        if (edit is null)
        {
            Status = $"{Path.GetFileName(file)} has the heights the terrain already has.";
            return true;
        }

        project.History.Execute(new TerrainEditCommand(project, path, edit, "Import heightmap", alreadyApplied: true));
        project.History.Seal();
        Status = $"Heights replaced by {Path.GetFileName(file)}.";
        Log.Info("Editor", $"Imported the heightmap {file} into {path}");
        return true;
    }

    /// <summary>Writes the heights of the terrain on <paramref name="entity"/> to <paramref name="file"/> (a path of the operating system) as a 16-bit grey PNG.</summary>
    /// <param name="entity">The entity with the terrain.</param>
    /// <param name="file">Where to write; a <c>.png</c> is added when the name has no extension.</param>
    /// <param name="error">What was wrong, or null.</param>
    public bool TryExportHeightmap(Entity entity, string file, out string? error)
    {
        error = null;
        Problem = null;
        if (!TryGround(entity, out TerrainData data, out _, out _))
        {
            return Fail("The selection has no terrain to export.", out error);
        }

        if (Path.GetExtension(file).Length == 0)
        {
            file += ".png";
        }

        try
        {
            File.WriteAllBytes(file, TerrainHeightmaps.Export(data));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail($"{file} could not be written: {e.Message}", out error);
        }

        Status = $"Heights written to {Path.GetFileName(file)}.";
        Log.Info("Editor", $"Exported the heightmap of the terrain to {file}");
        return true;
    }

    private bool Fail(string message, out string? error)
    {
        Problem = message;
        error = message;
        return false;
    }
}

/// <summary>
/// One step of the undo history for an edit of a terrain's maps (a stroke, an imported heightmap): <see cref="TerrainEdit"/> holds the tiles before and after. The ground is found again by the terrain's path each time, because
/// Play and Stop replace the session (and its library); the editor carries the unsaved ground over (<see cref="EditorProject.NoteTerrainEdited"/>).
/// </summary>
public sealed class TerrainEditCommand(EditorProject project, string path, TerrainEdit edit, string name, bool alreadyApplied) : IEditCommand
{
    private bool _skipApply = alreadyApplied;

    /// <inheritdoc/>
    public string Name => name;

    /// <inheritdoc/>
    public void Apply()
    {
        if (_skipApply)
        {
            _skipApply = false;   // the stroke made the change while it went on
            return;
        }

        if (Ground() is { } data)
        {
            edit.Apply(data);
        }
    }

    /// <inheritdoc/>
    public void Undo()
    {
        if (Ground() is { } data)
        {
            edit.Undo(data);
        }
    }

    /// <inheritdoc/>
    public bool TryMerge(IEditCommand following) => false;

    private TerrainData? Ground()
    {
        TerrainLibrary library = project.Session.Terrain;
        uint id = library.Load(path);
        if (library.Find(id) is not { } data)
        {
            return null;
        }

        project.NoteTerrainEdited(path, data);
        return data;
    }
}
