using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Recast;
using Weft.Physics;
using Weft.Reflection;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

public sealed partial class NavigationSystem
{
    /// <summary>How many agents a crowd has room for to begin with; a crowd that is full is made again with twice as much (up to 1024).</summary>
    private const int FirstCrowdCapacity = 64;

    /// <summary>The longest step the crowd is run for at once, in seconds: a longer frame is run in several steps (and one longer than <see cref="MaxCrowdTime"/> is cut short), because the crowd steers badly in big steps.</summary>
    private const float CrowdStep = 1f / 20;

    private const float MaxCrowdTime = 0.25f;

    /// <summary>An entity that a script moved further than this from where the crowd put it is placed in the crowd again, in metres.</summary>
    private const float TeleportDistance = 1f;

    /// <summary>The speed of an agent that has "stopped", in metres per second (or a tenth of its top speed when that is more), for arriving.</summary>
    private const float ArrivalSpeed = 0.1f;

    /// <summary>How fast a <see cref="NavAgent.FaceMovement"/> agent turns, in radians per second (720 degrees).</summary>
    private const float TurnSpeed = 4 * MathF.PI;

    /// <summary>How far an agent looks for others at most, in metres: the crowd looks at every cell of its grid in that range, for each agent.</summary>
    private const float MaxCrowdRange = 100f;

    private readonly Dictionary<ulong, AgentState> _agents = [];
    private readonly List<AgentState> _agentList = [];
    private readonly HashSet<ulong> _unsupportedAgents = [];
    private readonly HashSet<ulong> _fullCrowds = [];

    /// <summary>Where an agent is in its walk to a destination.</summary>
    private enum Walk
    {
        None,
        Moving,
        Arrived,
    }

    private sealed class AgentState(Entity entity)
    {
        public Entity Entity { get; } = entity;

        public NavAgent Settings;

        /// <summary>The volume whose crowd the agent is in, and the mesh that crowd belongs to (a volume whose mesh was swapped has a different one: the agent is placed again).</summary>
        public VolumeState? Volume;
        public NavMeshInstance? Mesh;
        public int Index = -1;

        /// <summary>Where the entity was after the last update, in the world: an entity that is further from it than <see cref="TeleportDistance"/> has been moved by something else.</summary>
        public Double3 Expected;

        public Walk Walk;
        public Double3 Destination;
        public Vector3 Velocity;

        /// <summary>The link it is being moved over, if any. An agent on one may be in no crowd (<see cref="Index"/> is negative): it joins one again from the link's end. <see cref="Volume"/> is then the one it began in.</summary>
        public Crossing? Crossing;
    }

    /// <summary>How many agents are in a crowd now, in all volumes.</summary>
    [Property]
    public int AgentCount
    {
        get
        {
            int count = 0;
            foreach (VolumeState volume in _ordered)
            {
                count += volume.CrowdAgents;
            }

            return count;
        }
    }

    /// <summary>Emitted once when an agent that was sent somewhere by <c>set_destination</c> gets there: it is within its radius (or 0.1 metres) of the destination and has slowed down. The agent's entity.</summary>
    [Signal]
    public Signal<Entity> Arrived { get; } = new();

    /// <summary>How many agents the crowd of a volume has room for (0 when it has no crowd yet): it starts at 64 and doubles when it is full, up to 1024.</summary>
    public int CrowdCapacity(Entity volume) => _volumes.TryGetValue(volume.Id, out VolumeState? state) && state.Mesh?.Crowd is { } crowd ? crowd.Capacity : 0;

    /// <summary>
    /// Sends the agent on <paramref name="entity"/> to <paramref name="position"/>: it finds its way there on the mesh of its volume, round other agents, and <see cref="Arrived"/> fires once when it is there. The point is moved to the mesh
    /// as a query does (within <see cref="QueryExtents"/>). A new destination replaces the old one.
    /// </summary>
    /// <param name="entity">The entity with a <see cref="NavAgent"/>.</param>
    /// <param name="position">Where to go, in the world.</param>
    /// <returns>False when the point is not on the mesh, or the agent is not on one (no volume with a mesh holds it, or it is disabled): it keeps what it was doing.</returns>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public bool SetDestination(Entity entity, Double3 position)
    {
        ThrowIfDisposed();
        AgentState state = AgentOf(entity);
        if (state.Index < 0 && state.Crossing is not null && state.Volume is { Mesh: { } next } home)
        {
            // On a link between two crowds: it is sent there when it joins the next one.
            if (!next.NearestPoint(DefaultOptions.FilterFor(home.Costs), Local(home, position), QueryExtents, out _))
            {
                return false;
            }

            state.Walk = Walk.Moving;
            state.Destination = position;
            return true;
        }

        if (state.Index < 0 || state.Volume is null || state.Mesh?.Crowd is not { } crowd)
        {
            return false;
        }

        if (!crowd.SetTarget(state.Index, Local(state.Volume, position), QueryExtents))
        {
            return false;
        }

        state.Walk = Walk.Moving;
        state.Destination = position;
        return true;
    }

    /// <summary>Stops the agent on <paramref name="entity"/>: it slows down where it is, and has no destination (<see cref="HasArrived"/> is false).</summary>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public void Stop(Entity entity)
    {
        ThrowIfDisposed();
        AgentState state = AgentOf(entity);
        state.Walk = Walk.None;
        if (state.Index >= 0)
        {
            state.Mesh?.Crowd?.ResetTarget(state.Index);
        }
    }

    /// <summary>
    /// Moves the agent on <paramref name="entity"/>, and the entity, by <paramref name="offset"/> along the mesh at once, on top of its walk: it stops at the edges of the mesh and keeps its destination. For a push, a dodge, or the movement
    /// of an animation; small steps, frame by frame.
    /// </summary>
    /// <param name="entity">The entity with a <see cref="NavAgent"/>.</param>
    /// <param name="offset">How far, in the world.</param>
    /// <returns>False when the agent is not on a mesh: it was not moved.</returns>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public bool MoveAgent(Entity entity, Vector3 offset)
    {
        ThrowIfDisposed();
        AgentState state = AgentOf(entity);
        if (state.Index < 0 || state.Volume is not { } volume || state.Mesh?.Crowd is not { } crowd || !_ecs.TryGet(entity, out Transform transform))
        {
            return false;
        }

        if (state.Settings.SteerOnly && !Catch(state, volume, crowd, state.Expected))
        {
            return false;
        }

        if (!float.IsFinite(offset.LengthSquared()) || !crowd.Move(state.Index, offset, out Vector3 at))
        {
            return false;
        }

        state.Expected = World(volume, at);
        Entity parent = _ecs.GetParent(entity);
        Trs world = parent.Id == 0 ? transform.ToTrs() : _ecs.ComputeWorldTransform(entity);
        Place(entity, transform, world, parent, state.Expected, world.Rotation);
        return true;
    }

    /// <summary>Whether the agent on <paramref name="entity"/> walks on a mesh now (false for an entity without a <see cref="NavAgent"/>, or one that is disabled or has no mesh under it).</summary>
    public bool IsOnMesh(Entity entity) => _agents.TryGetValue(entity.Id, out AgentState? state) && state.Index >= 0 && state.Mesh?.Crowd is not null;

    /// <summary>How fast and which way the agent on <paramref name="entity"/> moves, in metres per second (zero for an agent that is not in a crowd).</summary>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public Vector3 GetVelocity(Entity entity)
    {
        ThrowIfDisposed();
        return AgentOf(entity).Velocity;
    }

    /// <summary>Whether the agent on <paramref name="entity"/> got to the destination <see cref="SetDestination"/> gave it (until it is given another one or stopped).</summary>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public bool HasArrived(Entity entity)
    {
        ThrowIfDisposed();
        return AgentOf(entity).Walk == Walk.Arrived;
    }

    // The agent of an entity; one that got its component this frame is found now.
    private AgentState AgentOf(Entity entity)
    {
        if (!_agents.TryGetValue(entity.Id, out AgentState? state) || !_ecs.IsAlive(entity))
        {
            SyncVolumes();
            SyncAgents();
            if (!_agents.TryGetValue(entity.Id, out state))
            {
                throw new ValueException(_ecs.IsAlive(entity) && _ecs.TryGet(entity, out NavAgent agent) && agent.Disabled
                    ? $"the NavAgent of entity {entity.Id} is disabled"
                    : $"entity {entity.Id} has no NavAgent");
            }
        }

        return state;
    }

    // ---- The frame -------------------------------------------------------------------------------------------------------------------

    private void UpdateAgents(float scaledDelta)
    {
        SyncAgents();
        if (!(scaledDelta > 0) || !float.IsFinite(scaledDelta))
        {
            return;
        }

        float time = Math.Min(scaledDelta, MaxCrowdTime);
        int steps = (int)MathF.Ceiling(time / CrowdStep);
        float step = time / steps;
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Mesh?.Crowd is not { } crowd || volume.CrowdAgents == 0)
            {
                continue;
            }

            RefreshCrowdFilter(volume, crowd);
            foreach (AgentState state in _agentList)
            {
                if (state.Volume == volume && state.Index >= 0 && state.Settings.SteerOnly && !Catch(state, volume, crowd, state.Expected))
                {
                    Leave(state); // something took the entity where the agent cannot follow: it joins again from there
                }
            }

            for (int i = 0; i < steps; i++)
            {
                crowd.Update(step);
            }
        }

        List<Entity>? arrived = null;
        foreach (AgentState state in _agentList)
        {
            if (state.Index < 0)
            {
                if (state.Crossing is { } crossing)
                {
                    Cross(state, state.Volume!, null, crossing, time);
                }
            }
            else if (Follow(state, time))
            {
                (arrived ??= []).Add(state.Entity);
            }
        }

        EmitLinks();
        if (arrived is null)
        {
            return;
        }

        // Handlers run when every agent has moved: they may send agents elsewhere or change the world.
        foreach (Entity entity in arrived)
        {
            if (_ecs.IsAlive(entity))
            {
                Arrived.Emit(entity);
            }
        }
    }

    // The crowd's costs are the volume's area costs, as queries have them.
    private void RefreshCrowdFilter(VolumeState volume, NavCrowd crowd)
    {
        RefreshCosts();
        if (volume.CrowdCosts is { } applied && applied.AsSpan().SequenceEqual(volume.Costs))
        {
            return;
        }

        volume.CrowdCosts = [.. volume.Costs];
        crowd.SetFilter(DefaultOptions.FilterFor(volume.Costs));
    }

    // Finds the agents that appeared or went, puts them in or takes them out of their crowds, and notices an entity that something else moved.
    private void SyncAgents()
    {
        List<(Entity Entity, NavAgent Agent)> found = _foundAgents;
        found.Clear();
        _agentQuery.Each(_findAgent);

        // In the order of the entities: the order agents are added to a crowd in decides its numbers, and so the result.
        found.Sort(static (a, b) => a.Entity.Id.CompareTo(b.Entity.Id));
        _seen.Clear();
        foreach ((Entity entity, NavAgent agent) in found)
        {
            _seen.Add(entity.Id);
            if (!_agents.TryGetValue(entity.Id, out AgentState? state))
            {
                // The list is in the order of the entities at every moment: a crowd that grows in the middle of this loop adds the agents it has again in that order.
                state = new AgentState(entity) { Settings = agent };
                _agents[entity.Id] = state;
                int slot = _agentList.BinarySearch(state, AgentOrder.Instance);
                _agentList.Insert(~slot, state);
            }
            else if (!Same(state.Settings, agent))
            {
                state.Settings = agent;
                if (state.Index >= 0)
                {
                    state.Mesh!.Crowd!.UpdateAgent(state.Index, ParamsOf(state, state.Volume!));
                }
            }

            Double3 at = _ecs.ComputeWorldTransform(entity).Position;
            bool byOthers = state.Crossing is { ByOthers: true }; // over a link it may be moved as far as the link goes
            if ((state.Index >= 0 || state.Crossing is not null) && !byOthers && Distance(at, state.Expected) > TeleportDistance)
            {
                Leave(state); // a script put the entity somewhere else: the crowd's own position is not where it is
            }
            else if (state.Index >= 0 && state.Mesh != state.Volume!.Mesh)
            {
                // The mesh was replaced. In the middle of a link there is no ground to join the next one from: it gets to the end first.
                LeaveCrowd(state);
                if (state.Crossing is null)
                {
                    Leave(state);
                }
            }

            if (state.Index < 0 && state.Crossing is null)
            {
                Join(state, at);
            }
            else if (agent.SteerOnly || byOthers)
            {
                state.Expected = at;
            }
        }

        if (_seen.Count != _agentList.Count)
        {
            foreach (AgentState state in _agentList.ToArray())
            {
                if (!_seen.Contains(state.Entity.Id))
                {
                    Leave(state);
                    _ = _agents.Remove(state.Entity.Id);
                    _ = _agentList.Remove(state);
                    _ = _unsupportedAgents.Remove(state.Entity.Id);
                }
            }
        }
    }

    private sealed class AgentOrder : IComparer<AgentState>
    {
        public static readonly AgentOrder Instance = new();

        public int Compare(AgentState? a, AgentState? b) => a!.Entity.Id.CompareTo(b!.Entity.Id);
    }

    private static bool Same(in NavAgent a, in NavAgent b) =>
        a.Radius == b.Radius && a.Height == b.Height && a.MaxSpeed == b.MaxSpeed && a.MaxAcceleration == b.MaxAcceleration && a.Avoidance == b.Avoidance
        && a.SeparationWeight == b.SeparationWeight && a.FaceMovement == b.FaceMovement && a.SteerOnly == b.SteerOnly;

    private static double Distance(Double3 a, Double3 b)
    {
        Double3 d = a - b;
        return Math.Sqrt((d.X * d.X) + (d.Y * d.Y) + (d.Z * d.Z));
    }

    // Takes an agent out of its crowd and off its link; the entity stays where it is.
    private static void Leave(AgentState state)
    {
        LeaveCrowd(state);
        state.Volume = null;
        state.Velocity = default;
        state.Crossing = null;
    }

    private static void LeaveCrowd(AgentState state)
    {
        if (state.Index >= 0 && state.Volume is { } volume)
        {
            if (state.Mesh == volume.Mesh && state.Mesh?.Crowd is { } crowd)
            {
                crowd.RemoveAgent(state.Index);
                volume.CrowdAgents--;
            }
            else
            {
                // The mesh (and its crowd) went with a bake or the volume.
                volume.CrowdAgents = Math.Max(0, volume.CrowdAgents - 1);
            }
        }

        state.Index = -1;
        state.Mesh = null;
    }

    // Puts an agent in the crowd of the first volume with a mesh that holds it and has ground under it. The mesh may reach past its volume's box (a big triangle is not clipped to it): ground that is
    // outside every box still takes an agent, from the first volume whose mesh has it.
    private void Join(AgentState state, Double3 at)
    {
        if (_physics.TryGetMotion(state.Entity, out MotionKind motion) && motion == MotionKind.Dynamic)
        {
            // The physics world would write the entity's transform too.
            if (_unsupportedAgents.Add(state.Entity.Id))
            {
                Log.Warn("Navigation", $"the agent {state.Entity.Id} has a dynamic rigid body, which cannot be driven by a crowd: make the body kinematic. The agent stands still.");
            }

            return;
        }

        for (int pass = 0; pass < 2; pass++)
        {
            foreach (VolumeState volume in _ordered)
            {
                if (volume.Mesh is { } mesh && TryJoin(state, at, volume, mesh, insideBox: pass == 0))
                {
                    return;
                }
            }
        }
    }

    // True when the volume took the agent, or is the one that would and has no room (the agent then stands still); false when the volume does not hold the agent, or has no ground under it.
    private bool TryJoin(AgentState state, Double3 at, VolumeState volume, NavMeshInstance mesh, bool insideBox)
    {
        Vector3 half = volume.Settings.Size / 2;
        Vector3 local = Local(volume, at);
        bool inside = MathF.Abs(local.X) <= half.X && MathF.Abs(local.Y) <= half.Y && MathF.Abs(local.Z) <= half.Z;
        if (inside != insideBox)
        {
            return false;
        }

        NvFilter filter = DefaultOptions.FilterFor(volume.Costs);
        if (!mesh.NearestPoint(filter, local, QueryExtents, out Vector3 ground))
        {
            return false;
        }

        int index = AddToCrowd(volume, mesh, state, ground);
        if (index < 0)
        {
            return true;
        }

        state.Volume = volume;
        state.Mesh = mesh;
        state.Index = index;
        state.Expected = at;
        volume.CrowdAgents++;
        if (state.Walk == Walk.Moving && !mesh.Crowd!.SetTarget(index, Local(volume, state.Destination), QueryExtents))
        {
            state.Walk = Walk.None;
        }

        return true;
    }

    // The index of the agent in the volume's crowd, which is made, or made bigger, when it is not there or full; negative when the crowd cannot take it.
    private int AddToCrowd(VolumeState volume, NavMeshInstance mesh, AgentState state, Vector3 position)
    {
        if (mesh.Crowd is null)
        {
            mesh.Crowd = NavCrowd.Create(mesh, FirstCrowdCapacity, Math.Max(volume.Settings.AgentRadius, 0.5f));
            if (mesh.Crowd is null)
            {
                return -1;
            }

            volume.CrowdCosts = null;
        }

        int index = mesh.Crowd.AddAgent(position, ParamsOf(state, volume));
        if (index == (int)NvStatus.ErrFull)
        {
            if (!GrowCrowd(volume, mesh))
            {
                if (_fullCrowds.Add(volume.Entity.Id))
                {
                    Log.Warn("Navigation", $"the crowd of the volume {volume.Entity.Id} is full ({NavCrowd.MaxCapacity} agents): the others stand still. Use more volumes to have more agents.");
                }

                return -1;
            }

            index = mesh.Crowd.AddAgent(position, ParamsOf(state, volume));
        }

        return index;
    }

    // Makes the volume's crowd again with twice the room, with the agents it has where they are and on their way. False when it cannot be bigger.
    private bool GrowCrowd(VolumeState volume, NavMeshInstance mesh)
    {
        NavCrowd old = mesh.Crowd!;
        if (old.Capacity >= NavCrowd.MaxCapacity)
        {
            return false;
        }

        NavCrowd? bigger = NavCrowd.Create(mesh, Math.Min(old.Capacity * 2, NavCrowd.MaxCapacity), Math.Max(volume.Settings.AgentRadius, 0.5f));
        if (bigger is null)
        {
            return false;
        }

        volume.CrowdCosts = null;
        RefreshCrowdFilter(volume, bigger);
        foreach (AgentState agent in _agentList)
        {
            if (agent.Volume != volume || agent.Index < 0)
            {
                continue;
            }

            if (agent.Crossing is not null)
            {
                LeaveCrowd(agent); // the new crowd has no agent on a link: it joins it from the link's end
                continue;
            }

            NavAgentSnapshot now = old.Get(agent.Index);
            int index = bigger.AddAgent(now.Position, ParamsOf(agent, volume));
            if (index < 0)
            {
                // It stood on ground that the new crowd does not find (it cannot happen on the same mesh): it joins again next frame.
                agent.Index = -1;
                agent.Volume = null;
                agent.Mesh = null;
                volume.CrowdAgents--;
                continue;
            }

            agent.Index = index;
            if (agent.Walk == Walk.Moving)
            {
                _ = bigger.SetTarget(index, Local(volume, agent.Destination), QueryExtents);
            }
        }

        mesh.Crowd = bigger;
        old.Dispose();
        return true;
    }

    // The radius an agent has in a volume: its own, or the one the volume was baked for.
    private static float RadiusOf(AgentState state, VolumeState volume) => Math.Min(Positive(state.Settings.Radius, volume.Settings.AgentRadius), NavBakeSettings.MaxRadius);

    private static float Positive(float value, float fallback) => float.IsFinite(value) && value > 0 ? value : fallback;

    private static NvAgentParams ParamsOf(AgentState state, VolumeState volume)
    {
        NavAgent agent = state.Settings;
        NvAgentParams p = RecastApi.AgentParamsDefault();
        p.Radius = RadiusOf(state, volume);
        p.Height = Positive(agent.Height, volume.Settings.AgentHeight);
        p.MaxSpeed = Positive(agent.MaxSpeed, NavAgent.DefaultMaxSpeed);
        p.MaxAcceleration = Positive(agent.MaxAcceleration, NavAgent.DefaultMaxAcceleration);
        p.SeparationWeight = Positive(agent.SeparationWeight, NavAgent.DefaultSeparationWeight);
        p.CollisionQueryRange = Math.Min(p.Radius * 12, MaxCrowdRange);
        p.PathOptimizationRange = p.Radius * 30;

        // The presets of the crowd: slot 0 is the cheapest quality, 3 the best.
        (int slot, bool avoid) = agent.Avoidance switch
        {
            NavAvoidance.Low => (0, true),
            NavAvoidance.High => (2, true),
            NavAvoidance.Highest => (3, true),
            NavAvoidance.None => (0, false),
            _ => (1, true),
        };
        p.ObstacleAvoidanceType = slot;
        p.UpdateFlags = (uint)(RecastApi.AgentAnticipateTurns | RecastApi.AgentSeparation | RecastApi.AgentOptimizeVis | RecastApi.AgentOptimizeTopo | (avoid ? RecastApi.AgentObstacleAvoidance : 0));
        return p;
    }

    // Puts an agent that only steers where its entity is. False when it cannot get there on the mesh.
    private static bool Catch(AgentState state, VolumeState volume, NavCrowd crowd, Double3 at)
    {
        Vector3 to = Local(volume, at);
        NavAgentSnapshot now = crowd.Get(state.Index);
        if (!now.Walking || !crowd.Move(state.Index, to - now.Position, out Vector3 reached))
        {
            return true; // on a link between meshes: it goes on when it is over
        }

        Vector3 off = to - reached;
        return MathF.Sqrt((off.X * off.X) + (off.Z * off.Z)) <= TeleportDistance;
    }

    // The agent walks in the world: for an entity with a parent its place and turn are put into the parent's space.
    private void Place(Entity entity, in Transform transform, in Trs world, Entity parent, Double3 position, Quaternion rotation)
    {
        Transform moved = parent.Id == 0
            ? new Transform(position, rotation, transform.Scale)
            : Transform.From(new Trs(position, rotation, world.Scale).InLocalOf(_ecs.ComputeParentSpace(entity), transform.ToTrs())) with { Scale = transform.Scale };
        if (moved.Position != transform.Position || moved.Rotation != transform.Rotation)
        {
            _ecs.Set(entity, moved);
        }
    }

    // Writes where the crowd put an agent into its entity. True when it got to its destination.
    private bool Follow(AgentState state, float time)
    {
        NavCrowd crowd = state.Mesh!.Crowd!;
        NavAgentSnapshot now = crowd.Get(state.Index);
        VolumeState volume = state.Volume!;
        if (now.OnLink)
        {
            if (state.Crossing is null && !StartCrossing(state, volume, crowd, now.Position))
            {
                Leave(state); // the link went as the agent came to it: it joins again from where it is
                return false;
            }

            Cross(state, volume, crowd, state.Crossing!, time);
            return false;
        }

        if (!now.Active || !now.Walking)
        {
            return false;
        }

        state.Velocity = now.Velocity;
        Double3 position = World(volume, now.Position);
        if (!_ecs.TryGet(state.Entity, out Transform transform))
        {
            return false;
        }

        Entity parent = _ecs.GetParent(state.Entity);
        Trs world = parent.Id == 0 ? transform.ToTrs() : _ecs.ComputeWorldTransform(state.Entity);
        Quaternion rotation = world.Rotation;
        float speed = MathF.Sqrt((now.Velocity.X * now.Velocity.X) + (now.Velocity.Z * now.Velocity.Z));
        if (state.Settings.FaceMovement && speed > 0.2f)
        {
            rotation = TurnToward(world.Rotation, MathF.Atan2(now.Velocity.X, now.Velocity.Z), time);
        }

        bool steers = state.Settings.SteerOnly;
        if (steers)
        {
            position = world.Position;
        }

        Place(state.Entity, transform, world, parent, position, rotation);
        state.Expected = position;

        if (state.Walk == Walk.Moving && now.HasTarget)
        {
            float radius = Math.Max(RadiusOf(state, volume), 0.1f);
            float top = Positive(state.Settings.MaxSpeed, NavAgent.DefaultMaxSpeed);
            if (now.DistanceToTarget <= radius && (steers || speed <= Math.Max(ArrivalSpeed, top * 0.1f)))
            {
                state.Walk = Walk.Arrived;
                crowd.ResetTarget(state.Index);
                return true;
            }
        }

        return false;
    }

    // The rotation that is turned about the up axis from `current` toward facing `yaw` (+Z is forward, as in glTF), by at most the turn speed for `time` seconds.
    private static Quaternion TurnToward(Quaternion current, float yaw, float time)
    {
        Vector3 forward = Vector3.Transform(Vector3.UnitZ, current);
        float from = MathF.Atan2(forward.X, forward.Z);
        float delta = yaw - from;
        while (delta > MathF.PI)
        {
            delta -= 2 * MathF.PI;
        }

        while (delta < -MathF.PI)
        {
            delta += 2 * MathF.PI;
        }

        float most = TurnSpeed * time;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitY, from + Math.Clamp(delta, -most, most));
    }
}
