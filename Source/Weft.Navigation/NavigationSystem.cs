using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Navigation;

/// <summary>
/// The navigation meshes of a world, the scripts' <c>navigation</c> global: one mesh for each enabled <see cref="NavMeshVolume"/>, loaded from its <c>.wnav</c> file or baked from the physics world while the game runs, and the
/// path queries on them. See <c>Docs/manual/navigation/navigation.md</c>.
/// </summary>
/// <remarks>
/// <see cref="Update"/> is called once a frame, after the physics world has stepped and before the ECS world progresses: it finds the volumes that appeared, changed or went, loads their meshes and swaps in the bakes that workers
/// finished, carves the dynamic meshes with the obstacles, puts the links in, and moves the agents (their <see cref="Transform"/>s are written, and the ECS world's transform system composes them for the frame).
/// A bake reads the physics world on the thread that starts it and runs on worker threads; everything else, queries included, runs on the thread that calls <see cref="Update"/>. Positions are the world's doubles; a mesh is in
/// floats relative to the centre of its volume, so a volume far from the origin keeps its precision. Dispose it before the ECS world and the physics world.
/// </remarks>
[WeftClass]
public sealed partial class NavigationSystem : EngineObject, IDisposable
{
    private static readonly Vector3 s_defaultExtents = new(2, 4, 2);

    private readonly World _ecs;
    private readonly PhysicsWorld _physics;
    private readonly VirtualFileSystem? _files;
    private readonly ContentLoader? _content;
    private readonly Query<NavMeshVolume> _volumeQuery;
    private readonly Query<NavArea> _areaQuery;
    private readonly Query<NavObstacle> _obstacleQuery;
    private readonly Query<NavAgent> _agentQuery;
    private readonly Query<NavLink> _linkQuery;
    private readonly Dictionary<ulong, VolumeState> _volumes = [];
    private readonly List<VolumeState> _ordered = [];
    private readonly Dictionary<string, uint> _idByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, MeshFile> _meshFiles = [];
    private readonly List<Entity> _baked = [];

    // What a frame finds with its queries, and the actions that find it: kept, so that a frame makes no garbage.
    private readonly List<(Entity Entity, NavMeshVolume Volume)> _foundVolumes = [];
    private readonly List<(NavArea Area, Double3 Position)> _foundAreas = [];
    private readonly List<(Entity Entity, NavObstacle Obstacle, Trs World)> _foundObstacles = [];
    private readonly List<(Entity Entity, NavAgent Agent)> _foundAgents = [];
    private readonly List<FoundLink> _foundLinks = [];
    private readonly HashSet<ulong> _seen = [];
    private readonly EachAction<NavMeshVolume> _findVolume;
    private readonly EachAction<NavArea> _findArea;
    private readonly EachAction<NavObstacle> _findObstacle;
    private readonly EachAction<NavAgent> _findAgent;
    private readonly EachAction<NavLink> _findLink;
    private Random _random = new();
    private uint _nextId = 1;
    private bool _costsDirty = true;
    private bool _disposed;

    /// <summary>What the system keeps for a volume entity.</summary>
    private sealed class VolumeState(Entity entity)
    {
        public Entity Entity { get; } = entity;

        public NavMeshVolume Volume;
        public NavBakeSettings Settings;
        public Double3 Centre;

        /// <summary>The loaded mesh: from a file or from a bake.</summary>
        public NavMeshInstance? Mesh;

        /// <summary>The file (and its version) the mesh was loaded from; 0 when it was baked or there is none.</summary>
        public uint LoadedFile;
        public int LoadedVersion;

        /// <summary>The settings a mismatch with the file's was last warned about, so that it is said once for each change.</summary>
        public NavBakeSettings? WarnedFor;

        /// <summary>The bake that is running, if any.</summary>
        public PendingBake? Pending;

        /// <summary>Whether <see cref="NavMeshVolume.BakeOnStart"/> has had its bake (or failed to start it): one bake for each time the volume appears.</summary>
        public bool AutoBaked;

        /// <summary>What a query pays to walk through an area (index 0 is not used): from the volume's <see cref="NavArea"/> components.</summary>
        public float[] Costs = NewCosts();

        /// <summary>The obstacles of the volume's dynamic mesh, by their entity, and what is waiting to be given to the tile cache.</summary>
        public readonly Dictionary<ulong, ObstacleState> Obstacles = [];
        public readonly Queue<ObstacleOp> ObstacleOps = new();

        /// <summary>The mesh the obstacles were given to: a mesh that was swapped in has none of them, so they are made again.</summary>
        public NavMeshInstance? ObstacleMesh;

        /// <summary>Whether the tile cache has changes that it has not turned into tiles yet.</summary>
        public bool ObstaclesDirty;

        /// <summary>The links that start in the volume, by the id they have in the mesh, and the mesh they were given to (one that was swapped in has none of them).</summary>
        public readonly Dictionary<uint, LinkState> Links = [];
        public NavMeshInstance? LinkMesh;

        /// <summary>The costs the crowd's filter was last given.</summary>
        public float[]? CrowdCosts;

        /// <summary>The agents that stand in this volume's crowd.</summary>
        public int CrowdAgents;
    }

    /// <summary>What a finished bake gives: the data (for a file) and the mesh made from it (made on the worker, which for a dynamic mesh is the slow part).</summary>
    private sealed record BakeResult(NavMeshData Data, NavMeshInstance Mesh);

    private sealed class PendingBake(Task<BakeResult> task, CancellationTokenSource cancel, NavBakeProgress progress)
    {
        public Task<BakeResult> Task { get; } = task;

        public CancellationTokenSource Cancel { get; } = cancel;

        public NavBakeProgress Progress { get; } = progress;
    }

    private sealed class MeshFile(string path)
    {
        public string Path { get; } = path;

        public NavMeshData? Data { get; set; }

        public bool Failed { get; set; }

        public int Version { get; set; }
    }

    /// <summary>Makes the navigation of an ECS world and its physics world. Dispose it before the two.</summary>
    /// <param name="ecs">The world whose <see cref="NavMeshVolume"/> and <see cref="NavArea"/> components it reads.</param>
    /// <param name="physics">The world whose static collision it bakes from.</param>
    /// <param name="files">Where <c>.wnav</c> files are read from; none for a world that only bakes.</param>
    /// <param name="content">Resolves <c>uid://</c> paths; none for paths alone.</param>
    public NavigationSystem(World ecs, PhysicsWorld physics, VirtualFileSystem? files = null, ContentLoader? content = null)
    {
        ArgumentNullException.ThrowIfNull(ecs);
        ArgumentNullException.ThrowIfNull(physics);
        _ecs = ecs;
        _physics = physics;
        _files = files;
        _content = content;
        _ecs.Component<NavMeshVolume>();
        _ecs.Component<NavArea>();
        _ecs.Component<NavObstacle>();
        _ecs.Component<NavAgent>();
        _ecs.Component<NavLink>();
        _volumeQuery = _ecs.Query<NavMeshVolume>();
        _areaQuery = _ecs.Query<NavArea>();
        _obstacleQuery = _ecs.Query<NavObstacle>();
        _agentQuery = _ecs.Query<NavAgent>();
        _linkQuery = _ecs.Query<NavLink>();
        _findVolume = (Entity entity, ref NavMeshVolume volume) =>
        {
            if (!volume.Disabled)
            {
                _foundVolumes.Add((entity, volume));
            }
        };
        _findArea = (Entity entity, ref NavArea area) => _foundAreas.Add((area, _ecs.ComputeWorldTransform(entity).Position));
        _findObstacle = (Entity entity, ref NavObstacle obstacle) => _foundObstacles.Add((entity, obstacle, _ecs.ComputeWorldTransform(entity)));
        _findLink = FindLink;
        _findAgent = (Entity entity, ref NavAgent agent) =>
        {
            if (!agent.Disabled && _ecs.Has<Transform>(entity))
            {
                _foundAgents.Add((entity, agent));
            }
        };
    }

    /// <summary>Makes the navigation of an ECS world and its physics world from a script, with no files (a game's own is the global <c>navigation</c>, which the session keeps up to date). Destroy it, or let the script drop it, before the two worlds go.</summary>
    [Method]
    public static NavigationSystem Create(World ecs, PhysicsWorld physics) => new(ecs, physics);

    /// <summary>Emitted on the frame a bake finishes and its mesh replaces the volume's (or gives it one): the volume's entity.</summary>
    [Signal]
    public Signal<Entity> Baked { get; } = new();

    /// <summary>Whether a bake counts the bodies the game moves (kinematic ones: doors, lifts) as ground and walls, where they are when the bake reads them. Off by default.</summary>
    [Property]
    public bool IncludeKinematic { get; set; }

    /// <summary>The half size of the box round a point that a query looks in for the mesh when it moves the point onto it, in metres (the default is 2 by 4 by 2: a point that is further from the ground than that is not on the mesh).</summary>
    [Property]
    public Vector3 QueryExtents { get; set; } = s_defaultExtents;

    /// <summary>Whether volumes with <see cref="NavMeshVolume.BakeOnStart"/> bake when they appear (on by default). A session that only edits turns it off: nothing runs while a scene is edited.</summary>
    [Property]
    public bool AutoBake { get; set; } = true;

    /// <summary>How many volumes have a mesh now.</summary>
    [Property]
    public int MeshCount
    {
        get
        {
            int count = 0;
            foreach (VolumeState volume in _ordered)
            {
                count += volume.Mesh is null ? 0 : 1;
            }

            return count;
        }
    }

    private static float[] NewCosts()
    {
        var costs = new float[Weft.Native.Recast.Recast.AreaCount];
        Array.Fill(costs, 1f);
        return costs;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    // ---- Mesh files -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The id of the navigation mesh file at <paramref name="path"/> (a <c>.wnav</c>, or its <c>uid://…</c>), which is the same for every call with that path: what <see cref="NavMeshVolume.NavMesh"/> holds. The file has
    /// to exist; it is read when a volume first uses it, and one that does not load is logged once and gives the volume no mesh.
    /// </summary>
    [Method]
    public uint Load(string path)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(path);
        path = _content is not null ? _content.ResolveAssetPath(path) : path;
        string canonical = VfsPath.Normalize(path);
        if (_idByPath.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (_files is null || !_files.FileExists(canonical))
        {
            throw new System.IO.FileNotFoundException($"There is no navigation mesh file at {path}.");
        }

        id = _nextId++;
        _meshFiles[id] = new MeshFile(canonical);
        _idByPath[canonical] = id;
        return id;
    }

    /// <summary>The path the mesh file <paramref name="id"/> was loaded from, or null for an id the system does not know: what a scene saves instead of the number.</summary>
    public string? PathOf(uint id) => _meshFiles.TryGetValue(id, out MeshFile? file) ? file.Path : null;

    /// <summary>The id of the mesh file loaded from <paramref name="path"/>, or 0.</summary>
    public uint IdOf(string path) => _idByPath.TryGetValue(VfsPath.Normalize(path), out uint id) ? id : 0;

    /// <summary>
    /// The mesh with that file id, read now if it has not been; null when there is none (0, or one that was removed) or the file does not load (it is logged once).
    /// </summary>
    public NavMeshData? Find(uint id)
    {
        if (!_meshFiles.TryGetValue(id, out MeshFile? file))
        {
            return null;
        }

        if (file.Data is null && !file.Failed)
        {
            try
            {
                file.Data = NavMeshData.Parse(_files!.ReadAllBytes(file.Path), file.Path);
            }
            catch (Exception e) when (e is ContentException or System.IO.IOException)
            {
                file.Failed = true;
                Log.Error("Navigation", $"{file.Path} does not load: {e.Message}");
            }
        }

        return file.Data;
    }

    /// <summary>Reads the file at <paramref name="path"/> again, if it has an id (a bake saved over it): the volumes that use it take the new mesh in the next <see cref="Update"/>. False when the path has no id.</summary>
    public bool Reload(string path)
    {
        if (!_idByPath.TryGetValue(VfsPath.Normalize(path), out uint id))
        {
            return false;
        }

        MeshFile file = _meshFiles[id];
        file.Data = null;
        file.Failed = false;
        file.Version++;
        return true;
    }

    // ---- Volumes --------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Brings the volumes up to date and takes in the bakes that finished; call it once a frame, after the physics world and the ECS world have progressed (the volumes' positions are their world transforms).
    /// </summary>
    /// <param name="scaledDelta">The frame's time, in game seconds.</param>
    [Method]
    public void Update(float scaledDelta)
    {
        ThrowIfDisposed();
        SyncVolumes();
        TakeBakes();

        _costsDirty = true;
        SyncObstacles();
        SyncLinks();
        UpdateAgents(scaledDelta);
        EmitBaked();
    }

    /// <summary>
    /// Brings the volumes up to date without running the game: a volume that appeared, went or named another <c>.wnav</c> loads its mesh (and drops the old one), and a bake that finished is taken in. The links are put in the meshes; agents do not move and
    /// obstacles carve nothing. An editor that only edits calls it each frame it draws the meshes (<see cref="DrawDebug"/>); a running game calls <see cref="Update"/>.
    /// </summary>
    public void Refresh()
    {
        ThrowIfDisposed();
        SyncVolumes();
        TakeBakes();
        SyncLinks();
        EmitBaked();
    }

    private void TakeBakes()
    {
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Pending is { Task.IsCompleted: true } && TakeBake(volume))
            {
                _baked.Add(volume.Entity);
            }
        }
    }

    // Once the volumes and the agents are up to date: a handler may bake, send agents and make volumes.
    private void EmitBaked()
    {
        if (_baked.Count == 0)
        {
            return;
        }

        Entity[] baked = [.. _baked];
        _baked.Clear();
        foreach (Entity volume in baked)
        {
            if (_ecs.IsAlive(volume))
            {
                Baked.Emit(volume);
            }
        }
    }

    private void SyncVolumes()
    {
        _foundVolumes.Clear();
        _volumeQuery.Each(_findVolume);
        _seen.Clear();
        bool changed = false;
        foreach ((Entity entity, NavMeshVolume volume) in _foundVolumes)
        {
            _seen.Add(entity.Id);
            if (!_volumes.TryGetValue(entity.Id, out VolumeState? state))
            {
                state = new VolumeState(entity);
                _volumes[entity.Id] = state;
                changed = true;
            }

            state.Volume = volume;
            state.Settings = volume.Resolve();
            state.Centre = _ecs.ComputeWorldTransform(entity).Position;
            SyncMesh(state);
        }

        foreach ((ulong id, VolumeState gone) in _volumes)
        {
            if (!_seen.Contains(id))
            {
                Forget(gone);
                _ = _volumes.Remove(id);
                changed = true;
            }
        }

        if (changed)
        {
            _ordered.Clear();
            _ordered.AddRange(_volumes.Values);
            _ordered.Sort(static (a, b) => a.Entity.Id.CompareTo(b.Entity.Id));
        }
    }

    // The mesh a volume names is loaded; a volume that names none and asks for it is baked, once.
    private void SyncMesh(VolumeState state)
    {
        uint file = state.Volume.NavMesh;
        if (file != 0)
        {
            int version = _meshFiles.TryGetValue(file, out MeshFile? known) ? known.Version : 0;
            if (state.LoadedFile != file || state.LoadedVersion != version)
            {
                state.LoadedFile = file;
                state.LoadedVersion = version;
                state.WarnedFor = null;
                LoadFile(state, file);
            }

            WarnIfStale(state, file);
            return;
        }

        if (state.LoadedFile != 0)
        {
            // The volume let go of its file: the mesh that came from it goes too.
            state.LoadedFile = 0;
            state.Mesh?.Dispose();
            state.Mesh = null;
            state.AutoBaked = false;
        }

        if (AutoBake && state.Volume.BakeOnStart && !state.AutoBaked && state.Mesh is null && state.Pending is null)
        {
            state.AutoBaked = true;
            try
            {
                StartBake(state);
            }
            catch (NavigationException e)
            {
                Log.Error("Navigation", $"the volume {state.Entity.Id} cannot be baked: {e.Message}");
            }
        }
    }

    private void LoadFile(VolumeState state, uint file)
    {
        NavMeshData? data = Find(file);
        NavMeshInstance? mesh = null;
        if (data is not null)
        {
            try
            {
                mesh = NavMeshInstance.Create(data);
            }
            catch (NavigationException e)
            {
                Log.Error("Navigation", $"{PathOf(file)} does not load: {e.Message}");
            }
        }

        state.Mesh?.Dispose();
        state.Mesh = mesh;
    }

    // A mesh from a file is used as it is, but a volume whose numbers were changed since the bake is told about it once.
    private void WarnIfStale(VolumeState state, uint file)
    {
        if (state.Mesh is { } mesh && !mesh.Data.Settings.Matches(state.Settings) && state.WarnedFor != state.Settings)
        {
            state.WarnedFor = state.Settings;
            Log.Warn("Navigation", $"{PathOf(file)} was baked with other settings than the volume {state.Entity.Id} has now ({Describe(mesh.Data.Settings)} then, {Describe(state.Settings)} now): bake it again.");
        }
    }

    private static string Describe(NavBakeSettings s) =>
        FormattableString.Invariant($"radius {s.AgentRadius}, height {s.AgentHeight}, climb {s.MaxClimb}, slope {s.MaxSlope}, cell {s.CellSize} by {s.CellHeight}, tile {s.TileSize}, size {s.Size.X} by {s.Size.Y} by {s.Size.Z}{(s.Dynamic ? ", dynamic" : string.Empty)}");

    private static void Forget(VolumeState state)
    {
        CancelBake(state);
        state.Mesh?.Dispose();
        state.Mesh = null;
    }

    // ---- Baking at run time ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts a bake of the volume on <paramref name="volume"/> from the physics world as it is now, on worker threads; the game goes on with the old mesh (or none) until the new one is swapped in, in an <see cref="Update"/>,
    /// and <see cref="Baked"/> fires. A bake that is running is cancelled and started again (the world may have changed). The volume has to be known to the system: call it after the first <see cref="Update"/> that saw it.
    /// </summary>
    /// <param name="volume">The entity with the <see cref="NavMeshVolume"/>.</param>
    /// <exception cref="ValueException">The entity has no enabled volume the system knows of, or the volume cannot be baked (too big for its cells).</exception>
    [Method]
    public void Bake(Entity volume)
    {
        ThrowIfDisposed();
        if (!_volumes.TryGetValue(volume.Id, out VolumeState? state))
        {
            // A volume made since the last Update is found now.
            SyncVolumes();
            if (!_volumes.TryGetValue(volume.Id, out state))
            {
                throw new ValueException($"entity {volume.Id} has no enabled NavMeshVolume");
            }
        }

        try
        {
            StartBake(state);
        }
        catch (NavigationException e)
        {
            throw new ValueException(e.Message);
        }
    }

    /// <summary>Whether the volume on <paramref name="volume"/> has a mesh to ask (a loaded file or a finished bake).</summary>
    [Method]
    public bool IsReady(Entity volume) => _volumes.TryGetValue(volume.Id, out VolumeState? state) && state.Mesh is not null;

    /// <summary>Whether a bake of the volume on <paramref name="volume"/> is running.</summary>
    [Method]
    public bool IsBaking(Entity volume) => _volumes.TryGetValue(volume.Id, out VolumeState? state) && state.Pending is not null;

    /// <summary>How far the bake of the volume has got, 0 to 1 (0 when none is running).</summary>
    [Method]
    public float BakeProgress(Entity volume) => _volumes.TryGetValue(volume.Id, out VolumeState? state) && state.Pending is { } pending ? pending.Progress.Fraction : 0;

    /// <summary>
    /// What a bake of the volume on <paramref name="volume"/> would read now: its settings, the physics world's collision inside the box and the <see cref="NavArea"/>s. Call it on the thread that runs the physics world; bake the result with
    /// <see cref="NavMeshBaker.Bake"/> (the editor saves its mesh as a <c>.wnav</c>).
    /// </summary>
    /// <exception cref="NavigationException">The entity has no <see cref="NavMeshVolume"/>, or the volume is too big for its cells.</exception>
    public NavBakeInput Gather(Entity volume) => Gather(volume, _physics);

    /// <summary>
    /// Like <see cref="Gather(Entity)"/>, reading the collision of <paramref name="physics"/> instead of the system's own physics world: the volume and the <see cref="NavArea"/>s are the ECS world's, the ground is what
    /// <paramref name="physics"/> holds. An editor that does not run physics while a scene is edited gives it a world made from a copy of the scene.
    /// </summary>
    /// <param name="volume">The entity with the <see cref="NavMeshVolume"/>.</param>
    /// <param name="physics">The world whose static collision is read, with the volume's coordinates (the same world space as the ECS world).</param>
    /// <exception cref="NavigationException">The entity has no <see cref="NavMeshVolume"/>, or the volume is too big for its cells.</exception>
    public NavBakeInput Gather(Entity volume, PhysicsWorld physics)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(physics);
        if (!_ecs.IsAlive(volume) || !_ecs.TryGet(volume, out NavMeshVolume component))
        {
            throw new NavigationException($"entity {volume.Id} has no NavMeshVolume");
        }

        NavBakeSettings settings = component.Resolve();
        Double3 centre = _ecs.ComputeWorldTransform(volume).Position;
        return NavMeshBaker.Gather(physics, centre, settings, AreaBoxesIn(centre, settings), IncludeKinematic);
    }

    private void StartBake(VolumeState state)
    {
        NavBakeInput input = Gather(state.Entity);
        CancelBake(state);
        var cancel = new CancellationTokenSource();
        var progress = new NavBakeProgress();
        var options = new NavBakeOptions { Cancellation = cancel.Token, Progress = progress };
        state.Pending = new PendingBake(Task.Run(() =>
        {
            NavMeshData data = NavMeshBaker.Bake(input, options);
            return new BakeResult(data, NavMeshInstance.Create(data));
        }, cancel.Token), cancel, progress);
    }

    private static void CancelBake(VolumeState state)
    {
        if (state.Pending is { } pending)
        {
            pending.Cancel.Cancel();
            state.Pending = null;

            // The worker is told to stop and its result is thrown away, whatever it was at (the mesh it made is freed); its cancellation source goes once it is done with it.
            _ = pending.Task.ContinueWith(static (task, source) =>
            {
                if (task.IsCompletedSuccessfully)
                {
                    task.Result.Mesh.Dispose();
                }

                ((CancellationTokenSource)source!).Dispose();
            }, pending.Cancel, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // True when the volume has the mesh of its bake now.
    private static bool TakeBake(VolumeState state)
    {
        PendingBake pending = state.Pending!;
        state.Pending = null;
        try
        {
            if (pending.Task.IsFaulted)
            {
                Log.Error("Navigation", $"the bake of the volume {state.Entity.Id} failed: {pending.Task.Exception?.GetBaseException().Message}");
                return false;
            }

            if (pending.Task.IsCanceled)
            {
                return false;
            }

            NavMeshInstance mesh = pending.Task.Result.Mesh;
            if (mesh.TileCount == 0)
            {
                Log.Warn("Navigation", $"the bake of the volume {state.Entity.Id} found nothing to walk on: is the ground a static collider inside the volume's box?");
            }

            state.Mesh?.Dispose();
            state.Mesh = mesh;
            return true;
        }
        finally
        {
            pending.Cancel.Dispose();
        }
    }

    // The area boxes of the NavArea components whose centre is inside the volume's box, relative to its centre.
    private List<NavAreaBox> AreaBoxesIn(Double3 centre, NavBakeSettings settings)
    {
        var boxes = new List<NavAreaBox>();
        Vector3 half = settings.Size / 2;
        _areaQuery.Each((Entity entity, ref NavArea area) =>
        {
            Trs world = _ecs.ComputeWorldTransform(entity);
            var at = (Vector3)(world.Position - centre);
            if (MathF.Abs(at.X) > half.X || MathF.Abs(at.Y) > half.Y || MathF.Abs(at.Z) > half.Z)
            {
                return;
            }

            boxes.Add(NavAreaBox.Of(area, world, at));
        });
        return boxes;
    }

    // ---- Lifetime -------------------------------------------------------------------------------------------------------------------

    /// <summary>Ends the system: bakes that are running are cancelled and every mesh is freed.</summary>
    public void Dispose() => Destroy();

    /// <inheritdoc/>
    protected override void OnDestroyed()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var tasks = new List<Task>();
        foreach (VolumeState state in _volumes.Values)
        {
            if (state.Pending is { } pending)
            {
                tasks.Add(pending.Task);
            }

            Forget(state);
        }

        // The workers read nothing of the system, but a test or a game that ends must not leave tiles being baked behind it.
        try
        {
            _ = Task.WaitAll([.. tasks], TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // A bake that failed or was cancelled has nothing more to say.
        }

        _volumes.Clear();
        _ordered.Clear();
    }
}
