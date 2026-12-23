using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Host;
using Weft.Host.Editing;
using Weft.Navigation;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// Bakes the navigation mesh of a <see cref="NavMeshVolume"/> from the editor, and puts the result in the scene: the volumes of the scene are baked one at a time (the bake itself uses the machine's cores), each from the
/// collision of a copy of the scene as it is now (<see cref="ScriptSession.CopyCollision"/>: unsaved edits count, and the edited world gets no physics bodies), on a worker thread, so that the editor goes on and the bake can
/// be cancelled. A bake that ends writes the mesh as a <c>.wnav</c> file in the scene's folder, named <c>&lt;scene&gt;.&lt;volume&gt;.wnav</c> (see <see cref="FileNameOf"/>), gives it a <c>.wimp</c> sidecar with a UID when it
/// has none, and sets the volume's <see cref="NavMeshVolume.NavMesh"/> to it as one step to undo (undoing puts the old value back; the file stays). A bake that was cancelled, found no ground or failed writes nothing and
/// changes nothing. Used from the editor's main thread: <see cref="Update"/> is called every frame.
/// </summary>
public sealed class NavigationBaker : IDisposable
{
    private sealed class Job(Entity volume, Task<NavMeshData> task, CancellationTokenSource cancel, NavBakeProgress progress)
    {
        public Entity Volume { get; } = volume;

        public Task<NavMeshData> Task { get; } = task;

        public CancellationTokenSource Cancel { get; } = cancel;

        public NavBakeProgress Progress { get; } = progress;

        /// <summary>The person cancelled it: whatever the worker made is thrown away, even a bake that finished at the same moment.</summary>
        public bool Cancelled { get; set; }

        public int Triangles { get; init; }
    }

    private readonly EditorProject _project;
    private readonly Queue<Entity> _queue = [];
    private readonly Dictionary<ulong, string> _messages = [];
    private Job? _job;
    private bool _disposed;

    /// <summary>Makes the baker of a project. The project makes it by itself (<see cref="EditorProject.NavigationBaker"/>).</summary>
    public NavigationBaker(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        _project = project;
        project.SessionReplacing += CancelAll;
        project.StageChanged += CancelAll;
    }

    /// <summary>The extension of a mesh file.</summary>
    public static string Extension => AssetFormats.NavMesh.Extension;

    /// <summary>A bake runs or volumes wait for one.</summary>
    public bool IsBusy => _job is not null || _queue.Count > 0;

    /// <summary>The bake of <paramref name="volume"/> runs.</summary>
    public bool IsBaking(Entity volume) => _job is { } job && job.Volume == volume;

    /// <summary><paramref name="volume"/> waits for its turn (or is baking now).</summary>
    public bool IsQueued(Entity volume) => IsBaking(volume) || _queue.Contains(volume);

    /// <summary>How far the bake of <paramref name="volume"/> has got, 0 to 1 (0 when it is not baking).</summary>
    public float Progress(Entity volume) => _job is { } job && job.Volume == volume ? job.Progress.Fraction : 0;

    /// <summary>How many volumes are baking or wait for it.</summary>
    public int Pending => _queue.Count + (_job is null ? 0 : 1);

    /// <summary>What the last bake of <paramref name="volume"/> said (it was saved as…, it found no ground, it failed, it was cancelled), or null for one not baked since the session began. The inspector shows it.</summary>
    public string? MessageOf(Entity volume) => _messages.TryGetValue(volume.Id, out string? message) ? message : null;

    // ---- Where the mesh goes ------------------------------------------------------------------------------------------------------

    /// <summary>The scene's volumes in the order they were made (their entity ids).</summary>
    private List<Entity> Volumes()
    {
        var found = new List<Entity>();
        World world = _project.SceneWorld;
        using Query<NavMeshVolume> query = world.Query<NavMeshVolume>();
        query.Each((Entity entity, ref NavMeshVolume _) => found.Add(entity));
        found.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return found;
    }

    /// <summary>
    /// A name that is a file name on every system made from an entity's name: letters, digits, spaces, dashes, underscores and dots stay, anything else becomes an underscore, and it does not start or end with a dot or a
    /// space. Nothing (no name, or only characters that go) is <c>volume</c>.
    /// </summary>
    public static string Sanitize(string? name)
    {
        var text = new StringBuilder();
        foreach (char c in name ?? string.Empty)
        {
            text.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : c == ' ' ? '-' : '_');   // no spaces: a path is easier to write in a script or a shell
        }

        string trimmed = text.ToString().Trim('-', '.');
        return trimmed.Length == 0 || trimmed.All(static c => c == '_') ? "volume" : trimmed;
    }

    /// <summary>
    /// The file name of the mesh of <paramref name="volume"/>: <c>&lt;scene file name without its extension&gt;.&lt;the volume's entity name&gt;.wnav</c> (<c>level.nav.wnav</c> for the entity <i>nav</i> of <c>level.wscn</c>), with the name made safe
    /// (<see cref="Sanitize"/>) and, where several volumes have the same name, <c>-1</c>, <c>-2</c>… added in the order they were made. Null while the scene has no file. Naming the volumes keeps the files' names the same from bake to bake.
    /// </summary>
    public string? FileNameOf(Entity volume)
    {
        if (_project.ScenePath is not { } scene)
        {
            return null;
        }

        World world = _project.SceneWorld;
        string baseName = Sanitize(world.GetName(volume));
        List<Entity> same = [.. Volumes().Where(v => string.Equals(Sanitize(world.GetName(v)), baseName, StringComparison.OrdinalIgnoreCase))];
        if (same.Count > 1)
        {
            baseName += "-" + (Math.Max(same.IndexOf(volume), 0) + 1).ToString(CultureInfo.InvariantCulture);
        }

        string sceneName = VfsPath.FileName(scene);
        if (AssetFormats.Scene.Matches(sceneName))
        {
            sceneName = sceneName[..^AssetFormats.Scene.Extension.Length];
        }

        return $"{sceneName}.{baseName}{Extension}";
    }

    /// <summary>The virtual path of the mesh file of <paramref name="volume"/>: in the scene's folder (see <see cref="FileNameOf"/>), or null while the scene has no file.</summary>
    public string? PathOf(Entity volume) =>
        FileNameOf(volume) is { } name && _project.ScenePath is { } scene ? VfsPath.Combine(VfsPath.DirectoryOf(scene), name) : null;

    // ---- What can be baked --------------------------------------------------------------------------------------------------------

    /// <summary>Why nothing can be baked now (the game plays, a prefab is open, the scene has no file or its folder cannot be written to), or null.</summary>
    public string? WhyNotNow()
    {
        if (_project.IsPlaying)
        {
            return "Stop the game to bake: the meshes are saved with the scene, and the scene is the one that is edited.";
        }

        if (_project.InPrefabMode)
        {
            return "Close the prefab to bake: a volume is baked from the scene.";
        }

        if (_project.ScenePath is not { } scene)
        {
            return "Save the scene first: a mesh is saved as a file next to it.";
        }

        if (!_project.Browser.CanWriteAt(VfsPath.Combine(VfsPath.DirectoryOf(scene), "x")))
        {
            return "The scene's folder cannot be written to: a mesh is saved as a file next to the scene.";
        }

        return null;
    }

    /// <summary>Why <paramref name="volume"/> cannot be baked now, or null (<see cref="WhyNotNow"/>, an entity that has no volume, a volume too big for its cells).</summary>
    public string? WhyNot(Entity volume)
    {
        if (WhyNotNow() is { } now)
        {
            return now;
        }

        World world = _project.SceneWorld;
        if (volume.IsNull || !world.IsAlive(volume) || !world.TryGet(volume, out NavMeshVolume component))
        {
            return "The entity has no navigation volume.";
        }

        return component.Resolve().Problem();
    }

    /// <summary>Why <see cref="StartAll"/> would bake nothing, or null when it would bake at least one volume.</summary>
    public string? WhyNotAll()
    {
        if (WhyNotNow() is { } now)
        {
            return now;
        }

        return Volumes().Any(v => WhyNot(v) is null) ? null : "The scene has no navigation volume to bake. Create one in the Entity menu, under Navigation.";
    }

    // ---- Starting and stopping ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Bakes <paramref name="volume"/>: now, or after the volumes that wait before it. A volume that is baking or waiting is left as it is. False, with the reason in <see cref="MessageOf"/>, when it cannot be baked
    /// (<see cref="WhyNot"/>).
    /// </summary>
    public bool Start(Entity volume)
    {
        ThrowIfDisposed();
        if (WhyNot(volume) is { } why)
        {
            _messages[volume.Id] = why;
            return false;
        }

        if (!IsQueued(volume))
        {
            _queue.Enqueue(volume);
            _ = _messages.Remove(volume.Id);
            Pump();
        }

        return true;
    }

    /// <summary>Bakes every volume of the scene that can be baked, one after the other, in the order they were made. Returns how many were started or queued.</summary>
    public int StartAll()
    {
        ThrowIfDisposed();
        int started = 0;
        foreach (Entity volume in Volumes())
        {
            started += Start(volume) ? 1 : 0;
        }

        return started;
    }

    /// <summary>Stops the bake of <paramref name="volume"/> (or takes it out of the queue): the file is not written and the volume does not change.</summary>
    public void Cancel(Entity volume)
    {
        if (_job is { } job && job.Volume == volume)
        {
            job.Cancelled = true;
            job.Cancel.Cancel();
            _messages[volume.Id] = "Cancelled: nothing was saved.";
        }
        else if (_queue.Contains(volume))
        {
            var kept = _queue.Where(v => v != volume).ToList();
            _queue.Clear();
            foreach (Entity v in kept)
            {
                _queue.Enqueue(v);
            }

            _messages[volume.Id] = "Cancelled: nothing was saved.";
        }
    }

    /// <summary>Stops every bake and empties the queue.</summary>
    public void CancelAll()
    {
        _queue.Clear();
        if (_job is { } job)
        {
            job.Cancelled = true;
            job.Cancel.Cancel();
        }

        _messages.Clear();
    }

    private void Pump()
    {
        while (_job is null && _queue.Count > 0)
        {
            Begin(_queue.Dequeue());
        }
    }

    private void Begin(Entity volume)
    {
        if (WhyNot(volume) is { } why)
        {
            _messages[volume.Id] = why;
            return;
        }

        NavBakeInput input;
        try
        {
            // The copy is read now and let go at once: the input holds triangles and no native memory, so the worker needs nothing of it.
            using SceneCollision collision = _project.Session.CopyCollision();
            input = _project.Session.Navigation.Gather(volume, collision.Physics);
        }
        catch (Exception e) when (e is NavigationException or ContentException or ValueException or InvalidOperationException or IOException)
        {
            _messages[volume.Id] = "Could not read the scene's collision: " + e.Message;
            Log.Error("Editor", $"Navigation bake of entity {volume.Id}: {e.Message}");
            return;
        }

        var cancel = new CancellationTokenSource();
        var progress = new NavBakeProgress();
        var options = new NavBakeOptions { Cancellation = cancel.Token, Progress = progress };
        _job = new Job(volume, Task.Run(() => NavMeshBaker.Bake(input, options), cancel.Token), cancel, progress) { Triangles = input.TriangleCount };
        Log.Info("Editor", $"Baking the navigation mesh of {_project.SceneWorld.GetName(volume) ?? "entity " + volume.Id} from {input.TriangleCount} triangles");
    }

    /// <summary>Takes in a bake that ended and starts the next one. Called every frame.</summary>
    public void Update()
    {
        if (_disposed)
        {
            return;
        }

        if (_job is { Task.IsCompleted: true } job)
        {
            _job = null;
            try
            {
                Finish(job);
            }
            finally
            {
                job.Cancel.Dispose();
            }
        }

        Pump();
    }

    private void Finish(Job job)
    {
        Entity volume = job.Volume;
        World world = _project.SceneWorld;
        if (job.Cancelled || job.Task.IsCanceled)
        {
            return;
        }

        if (job.Task.IsFaulted)
        {
            string reason = job.Task.Exception!.GetBaseException().Message;
            _messages[volume.Id] = "The bake failed: " + reason;
            Log.Error("Editor", $"Navigation bake of entity {volume.Id} failed: {reason}");
            return;
        }

        if (_project.IsPlaying || _project.InPrefabMode || !world.IsAlive(volume) || !world.Has<NavMeshVolume>(volume) || PathOf(volume) is not { } path)
        {
            return;    // what was baked for is gone: a session was replaced, the volume deleted
        }

        if (job.Triangles == 0)
        {
            _messages[volume.Id] = "Nothing was baked: the volume's box holds no static collision. Ground is a Collider with no Rigidbody (or a static one); fit the volume to it, or move the volume onto it.";
            return;
        }

        NavMeshData data = job.Task.Result;
        try
        {
            Save(volume, path, data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ContentException or FileNotFoundException or ArgumentException)
        {
            _messages[volume.Id] = $"The mesh could not be saved as {path}: {e.Message}";
            Log.Error("Editor", $"Could not save {path}: {e.Message}");
        }
    }

    private void Save(Entity volume, string path, NavMeshData data)
    {
        VirtualFileSystem files = _project.Session.Files ?? throw new IOException("The game has no file system to save the mesh in.");
        string target = _project.Browser.ResolveWritable(path);   // in a package's mod:// folder, the file is written through its res:// path
        files.WriteAllBytes(target, data.ToBytes());
        string sidecar = target + ImportSidecar.Suffix;
        if (!files.FileExists(sidecar) || ImportSidecar.ReadUid(Encoding.UTF8.GetString(files.ReadAllBytes(sidecar))).IsNone)
        {
            string text = files.FileExists(sidecar) ? Encoding.UTF8.GetString(files.ReadAllBytes(sidecar)) : string.Empty;
            files.WriteAllText(sidecar, ImportSidecar.SetUid(text, AssetUid.New()));
        }

        _project.NoteWritten(target, sidecar);   // the database of UIDs reads the files again

        NavigationSystem navigation = _project.Session.Navigation;
        uint id = navigation.IdOf(path);
        if (id != 0)
        {
            _ = navigation.Reload(path);          // a volume that names it loads the new mesh in the next frame it is drawn
        }
        else
        {
            id = navigation.Load(path);
        }

        World world = _project.SceneWorld;
        Entity component = world.Component<NavMeshVolume>();
        FieldDef field = TypeRegistry.GetComponent<NavMeshVolume>().Fields.First(static f => f.Name == nameof(NavMeshVolume.NavMesh));
        byte[] value = BitConverter.GetBytes(id);
        if (FieldEditCommands.SetBytes(_project.WorldRef, [volume], component, field.Offset, value, "Bake navigation mesh") is { } command)
        {
            _project.History.Execute(command);
            _project.History.Seal();
        }

        string name = VfsPath.FileName(path);
        _messages[volume.Id] = $"Saved {name} ({FormatSize(data.ToBytes().Length)}).";
        Log.Info("Editor", $"Baked the navigation mesh {path}");
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB" : Math.Max(1, bytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB";

    // ---- Is the mesh up to date ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// A line that says the file the volume names was baked with other settings than the volume has now (and so does not match it), or null: the volume has no file, the file does not load, or it matches. The settings of
    /// the file are in it (<see cref="NavMeshData.Settings"/>): a changed size, radius, cell or the like shows, a different agent or box that the bake did not read does not.
    /// </summary>
    public string? StaleWarning(Entity volume)
    {
        World world = _project.SceneWorld;
        if (volume.IsNull || !world.IsAlive(volume) || !world.TryGet(volume, out NavMeshVolume component) || component.NavMesh == 0)
        {
            return null;
        }

        return _project.Session.Navigation.Find(component.NavMesh) is { } data && !data.Settings.Matches(component.Resolve())
            ? "Baked with other settings: bake again."
            : null;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Stops the bake that runs and waits for the worker (a few seconds at most): nothing is written.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _project.SessionReplacing -= CancelAll;
        _project.StageChanged -= CancelAll;
        _queue.Clear();
        if (_job is { } job)
        {
            job.Cancel.Cancel();
            try
            {
                _ = job.Task.Wait(TimeSpan.FromSeconds(10));
            }
            catch (AggregateException)
            {
                // A bake that was cancelled or failed has nothing more to say.
            }

            job.Cancel.Dispose();
            _job = null;
        }
    }
}
