using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Recast;
using Weft.Reflection;

namespace Weft.Navigation;

public sealed partial class NavigationSystem
{
    /// <summary>How far an end of a link has to move before the link is moved with it, in metres.</summary>
    private const float LinkMoveThreshold = 0.1f;

    private readonly HashSet<ulong> _warnedLinks = [];
    private readonly List<uint> _goneLinks = [];
    private readonly List<(Entity Agent, Entity Link, bool Over)> _linkEvents = [];

    /// <summary>A link that is switched on, with its ends in the world.</summary>
    private readonly record struct FoundLink(Entity Entity, NavLink Link, Double3 Start, Double3 End, bool HasEnd);

    /// <summary>Why a link is not in a mesh.</summary>
    private enum LinkProblem
    {
        None,
        NoTarget,
        NoStart,
        NoEnd,
        TooLong,
    }

    /// <summary>A link of a volume.</summary>
    private sealed class LinkState
    {
        public Entity Entity;
        public NavLink Link;

        /// <summary>The ends as the components say, and the places of the mesh near them, relative to the volume's centre.</summary>
        public Vector3 WantedStart, WantedEnd;
        public Vector3 Start, End;

        public LinkProblem Problem;

        /// <summary>What the mesh was (<see cref="NavMeshInstance.Revision"/>) when no ground was found: it is looked for again when an obstacle has changed it.</summary>
        public int TriedAt;

        public bool Seen;
    }

    /// <summary>An agent's way over a link, in the space of its volume: it needs neither the link nor the crowd or the mesh it began in, which may go before it is over.</summary>
    private sealed class Crossing
    {
        public Entity Link;
        public NavLinkMotion Motion;
        public float JumpHeight;

        /// <summary>Where the agent was when it came to the link, and the ends of the link in the order it crosses it.</summary>
        public Vector3 From, Start, End;

        /// <summary>How long it walks to the start, how long the whole crossing takes, and how much of it is over, in seconds.</summary>
        public float Approach, Duration, Time;

        /// <summary>In metres per second along the link.</summary>
        public float Speed;

        /// <summary>The system does not move the entity: a script, or what an agent that only steers is moved by.</summary>
        public bool ByOthers;

        /// <summary>A script said that it is over.</summary>
        public bool Finished;
    }

    /// <summary>
    /// Emitted when an agent comes to a <see cref="NavLink"/> and starts to cross it: the agent's entity and the link's. Play the jump or the climb here; for a link whose <see cref="NavLink.Motion"/> is
    /// <see cref="NavLinkMotion.Manual"/>, start to move the entity.
    /// </summary>
    [Signal]
    public Signal<Entity, Entity> LinkStarted { get; } = new();

    /// <summary>Emitted when an agent has crossed a <see cref="NavLink"/> and walks on: the agent's entity and the link's.</summary>
    [Signal]
    public Signal<Entity, Entity> LinkEnded { get; } = new();

    /// <summary>Whether agents can cross the <see cref="NavLink"/> on <paramref name="link"/> now: it is switched on and has ground at both ends, in the mesh of some volume.</summary>
    [Method]
    public bool IsLinkConnected(Entity link)
    {
        ThrowIfDisposed();
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Mesh is { } mesh && volume.LinkMesh == mesh && volume.Links.TryGetValue(LinkId(link), out LinkState? state) && state.Entity == link && state.Problem == LinkProblem.None
                && mesh.IsLinkConnected(LinkId(link)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Why the <see cref="NavLink"/> on <paramref name="link"/> is not connected, as a sentence for the person who makes the level; null when it is connected.</summary>
    public string? WhyNotConnected(Entity link)
    {
        if (IsLinkConnected(link))
        {
            return null;
        }

        if (!_ecs.IsAlive(link) || !_ecs.TryGet(link, out NavLink component))
        {
            return "The entity has no NavLink.";
        }

        if (component.Disabled)
        {
            return "The link is switched off.";
        }

        foreach (VolumeState volume in _ordered)
        {
            if (volume.Links.TryGetValue(LinkId(link), out LinkState? state) && state.Entity == link)
            {
                return Describe(state.Problem);
            }
        }

        return "The link does not start in a navigation volume that has a mesh.";
    }

    private static string Describe(LinkProblem problem) => problem switch
    {
        LinkProblem.NoTarget => "The entity the link leads to is gone.",
        LinkProblem.NoStart => "There is no walkable ground near the start of the link.",
        LinkProblem.NoEnd => "There is no walkable ground near the end of the link.",
        LinkProblem.TooLong => "The link is too long: it reaches no further than the next tile of the mesh. Bake the volume with a bigger TileSize.",
        _ => "Something stands on an end of the link.",
    };

    /// <summary>The link that the agent on <paramref name="entity"/> is crossing now, or none (an entity whose id is 0).</summary>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public Entity GetLink(Entity entity)
    {
        ThrowIfDisposed();
        return AgentOf(entity).Crossing?.Link ?? default;
    }

    /// <summary>
    /// Ends the crossing of a link, for a link whose <see cref="NavLink.Motion"/> is <see cref="NavLinkMotion.Manual"/>: the agent on <paramref name="entity"/> walks on from the link's end in the next update, and is put there if it is not
    /// near it (an agent that is <see cref="NavAgent.SteerOnly"/> is never put anywhere: it goes on from where it is). A crossing of another motion is cut short in the same way.
    /// </summary>
    /// <returns>False when the agent is not on a link.</returns>
    /// <exception cref="ValueException">The entity has no <see cref="NavAgent"/>.</exception>
    [Method]
    public bool FinishLink(Entity entity)
    {
        ThrowIfDisposed();
        if (AgentOf(entity).Crossing is not { } crossing)
        {
            return false;
        }

        crossing.Finished = true;
        return true;
    }

    // What a link is called in the mesh: the part of an entity's id that no other living entity has.
    private static uint LinkId(Entity entity) => (uint)entity.Id;

    private void FindLink(Entity entity, ref NavLink link)
    {
        if (link.Disabled)
        {
            return;
        }

        Trs world = _ecs.ComputeWorldTransform(entity);
        bool hasEnd = link.Target.Id == 0 || _ecs.IsAlive(link.Target);
        Double3 end = link.Target.Id != 0 && hasEnd ? _ecs.ComputeWorldTransform(link.Target).Position : world.Position + Vector3.Transform(link.ResolvedEnd * world.Scale, world.Rotation);
        _foundLinks.Add(new FoundLink(entity, link, world.Position, end, hasEnd));
    }

    // Brings the links of every mesh up to date with the NavLink components.
    private void SyncLinks()
    {
        _foundLinks.Clear();
        _linkQuery.Each(_findLink);
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Mesh is not { } mesh)
            {
                volume.Links.Clear();
                volume.LinkMesh = null;
                continue;
            }

            if (volume.LinkMesh != mesh)
            {
                volume.Links.Clear();
                volume.LinkMesh = mesh;
            }

            if (TrackLinks(volume, mesh))
            {
                GiveLinks(volume, mesh);
            }
        }

        foreach (FoundLink found in _foundLinks)
        {
            WarnOfLink(found);
        }
    }

    // True when the links of the mesh are not the ones the components say any more.
    private bool TrackLinks(VolumeState volume, NavMeshInstance mesh)
    {
        bool changed = false;
        foreach (LinkState state in volume.Links.Values)
        {
            state.Seen = false;
        }

        foreach (FoundLink found in _foundLinks)
        {
            if (!Contains(volume, found.Start))
            {
                continue;
            }

            uint id = LinkId(found.Entity);
            Vector3 start = Local(volume, found.Start), end = Local(volume, found.End);
            bool made = !volume.Links.TryGetValue(id, out LinkState? state);
            if (state is null)
            {
                state = new LinkState();
                volume.Links[id] = state;
            }

            state.Seen = true;
            bool lost = found.HasEnd == (state.Problem == LinkProblem.NoTarget);
            bool moved = Vector3.DistanceSquared(start, state.WantedStart) > LinkMoveThreshold * LinkMoveThreshold || Vector3.DistanceSquared(end, state.WantedEnd) > LinkMoveThreshold * LinkMoveThreshold;
            bool again = state.Problem is LinkProblem.NoStart or LinkProblem.NoEnd && state.TriedAt != mesh.Revision;
            bool other = state.Entity != found.Entity || state.Link.OneWay != found.Link.OneWay || state.Link.Area != found.Link.Area;
            state.Entity = found.Entity;
            state.Link = found.Link;
            if (!made && !lost && !moved && !again && !other)
            {
                continue;
            }

            state.WantedStart = start;
            state.WantedEnd = end;
            bool was = !made && state.Problem == LinkProblem.None;
            state.Problem = found.HasEnd ? Place(state, volume, mesh) : LinkProblem.NoTarget;
            state.TriedAt = mesh.Revision;
            changed |= was || state.Problem == LinkProblem.None;
        }

        _goneLinks.Clear();
        foreach ((uint id, LinkState state) in volume.Links)
        {
            if (!state.Seen)
            {
                _goneLinks.Add(id);
                changed |= state.Problem == LinkProblem.None;
            }
        }

        foreach (uint id in _goneLinks)
        {
            _ = volume.Links.Remove(id);
        }

        return changed;
    }

    // Finds the ground at both ends of a link.
    private static LinkProblem Place(LinkState state, VolumeState volume, NavMeshInstance mesh)
    {
        // The mesh keeps the agent's radius from a ledge and from a wall: an end that is right at one still finds it.
        NavBakeSettings settings = mesh.Data.Settings;
        float reach = 2 * (settings.AgentRadius + settings.CellSize);
        var extents = new Vector3(reach, Math.Max(settings.AgentHeight, settings.MaxClimb), reach);
        NvFilter filter = DefaultOptions.FilterFor(volume.Costs);
        if (!mesh.NearestPoint(filter, state.WantedStart, extents, out state.Start))
        {
            return LinkProblem.NoStart;
        }

        if (!mesh.NearestPoint(filter, state.WantedEnd, extents, out state.End))
        {
            return LinkProblem.NoEnd;
        }

        // A tile has its low borders and not its high ones: an end on the outer border of the volume would be in none.
        Vector3 most = (settings.Size / 2) - new Vector3(settings.CellSize / 8);
        state.Start = Inside(state.Start);
        state.End = Inside(state.End);

        float tile = settings.BakeTileSize * settings.CellSize;
        int across = Math.Abs(Column(state.Start.X, settings.Size.X) - Column(state.End.X, settings.Size.X));
        int along = Math.Abs(Column(state.Start.Z, settings.Size.Z) - Column(state.End.Z, settings.Size.Z));
        return across > 1 || along > 1 ? LinkProblem.TooLong : LinkProblem.None;

        int Column(float at, float size) => (int)MathF.Floor((at + (size / 2)) / tile);
        Vector3 Inside(Vector3 at) => new(Math.Clamp(at.X, -most.X, most.X), at.Y, Math.Clamp(at.Z, -most.Z, most.Z));
    }

    private static void GiveLinks(VolumeState volume, NavMeshInstance mesh)
    {
        NavBakeSettings settings = mesh.Data.Settings;
        var links = new List<NvLink>(volume.Links.Count);
        foreach ((uint id, LinkState state) in volume.Links)
        {
            if (state.Problem != LinkProblem.None)
            {
                continue;
            }

            byte area = Math.Clamp(state.Link.Area, (byte)1, (byte)(Weft.Native.Recast.Recast.AreaCount - 1));
            links.Add(new NvLink
            {
                Start = new NvVec3 { X = state.Start.X, Y = state.Start.Y, Z = state.Start.Z },
                End = new NvVec3 { X = state.End.X, Y = state.End.Y, Z = state.End.Z },

                // The ground of a tile that is built again is not to the millimetre where it was; an obstacle on the end takes away more than this.
                Radius = Math.Max(settings.AgentRadius / 2, 2 * settings.CellSize),
                Id = id,
                Flags = NavMeshBaker.FlagsOfArea(area),
                Area = area,
                Bidirectional = !state.Link.OneWay,
            });
        }

        int status = mesh.SetLinks(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(links));
        if (status < 0)
        {
            Log.Warn("Navigation", $"the mesh of the volume {volume.Entity.Id} has no room for all of its links ({(NvStatus)status}).");
        }
    }

    // A link that no mesh could take is told about once: where a level has volumes for agents of several sizes, one that has it is enough.
    private void WarnOfLink(in FoundLink found)
    {
        LinkProblem problem = LinkProblem.None;
        foreach (VolumeState volume in _ordered)
        {
            if (volume.Links.TryGetValue(LinkId(found.Entity), out LinkState? state))
            {
                if (state.Problem == LinkProblem.None)
                {
                    return;
                }

                problem = state.Problem;
            }
        }

        if (problem != LinkProblem.None && _warnedLinks.Add(found.Entity.Id))
        {
            Log.Warn("Navigation", $"the NavLink {found.Entity.Id} is not connected: {Describe(problem)}");
        }
    }

    // ---- Crossing --------------------------------------------------------------------------------------------------------------------

    // The crowd has stopped the agent at a link of its path: from here on it is moved over it. False when the link is not there any more.
    private bool StartCrossing(AgentState state, VolumeState volume, NavCrowd crowd, Vector3 at)
    {
        if (!crowd.GetLink(state.Index, out uint id, out Vector3 start, out Vector3 end) || !volume.Links.TryGetValue(id, out LinkState? link))
        {
            return false;
        }

        float top = Positive(state.Settings.MaxSpeed, NavAgent.DefaultMaxSpeed);
        float speed = Positive(link.Link.Speed, top);
        float approach = Vector3.Distance(at, start) / top;
        state.Crossing = new Crossing
        {
            Link = link.Entity,
            Motion = link.Link.Motion,
            JumpHeight = link.Link.ResolvedJumpHeight,
            From = at,
            Start = start,
            End = end,
            Approach = approach,
            Duration = approach + (Vector3.Distance(start, end) / speed),
            Speed = speed,
            ByOthers = link.Link.Motion == NavLinkMotion.Manual || state.Settings.SteerOnly,
        };
        _linkEvents.Add((state.Entity, link.Entity, false));
        return true;
    }

    // Moves an agent on over its link. Without a crowd (its own went with a bake, or was made bigger) it only gets to the end, and joins one from there.
    private void Cross(AgentState state, VolumeState volume, NavCrowd? crowd, Crossing crossing, float time)
    {
        if (!_ecs.TryGet(state.Entity, out Transform transform))
        {
            return;
        }

        Entity parent = _ecs.GetParent(state.Entity);
        Trs world = parent.Id == 0 ? transform.ToTrs() : _ecs.ComputeWorldTransform(state.Entity);
        Vector3 here = Local(volume, world.Position);
        Quaternion rotation = world.Rotation;
        Vector3 along = crossing.End - crossing.Start;
        if (state.Settings.FaceMovement && (along.X * along.X) + (along.Z * along.Z) > 0.01f)
        {
            rotation = TurnToward(rotation, MathF.Atan2(along.X, along.Z), time);
        }

        Vector3 position;
        bool over;
        if (crossing.ByOthers)
        {
            // What it should do, for the one that moves it.
            Vector3 left = crossing.End - here;
            float distance = left.Length();
            over = crossing.Finished || distance <= Math.Max(RadiusOf(state, volume), 0.1f);
            position = here;
            state.Velocity = over || distance == 0 ? default : left / distance * crossing.Speed;
            if (over)
            {
                crowd?.LeaveLink(state.Index);

                // It walks on from where it is, if that is about the end of the link. One that only steers is wherever what moves it says.
                Vector3 reached = here;
                bool near = distance <= TeleportDistance && (crowd is null || crowd.Move(state.Index, here - crossing.End, out reached));
                position = state.Settings.SteerOnly ? here : near ? reached : crossing.End;
            }
        }
        else
        {
            crossing.Time += time;
            over = crossing.Finished || crossing.Time >= crossing.Duration;
            position = over ? crossing.End
                : crossing.Time < crossing.Approach ? Vector3.Lerp(crossing.From, crossing.Start, crossing.Time / crossing.Approach)
                : NavLink.PointOn(crossing.Motion, crossing.Start, crossing.End, crossing.JumpHeight, (crossing.Time - crossing.Approach) / (crossing.Duration - crossing.Approach));
            state.Velocity = (position - here) / time;
            if (over)
            {
                crowd?.LeaveLink(state.Index);
            }
        }

        if (over)
        {
            state.Crossing = null;
            _linkEvents.Add((state.Entity, crossing.Link, true));
        }
        else
        {
            crowd?.PlaceOnLink(state.Index, position);
        }

        Double3 at = position == here ? world.Position : World(volume, position);
        Place(state.Entity, transform, world, parent, at, rotation);
        state.Expected = at;
    }

    // Once every agent has moved: a handler may send agents elsewhere or change the world.
    private void EmitLinks()
    {
        if (_linkEvents.Count == 0)
        {
            return;
        }

        (Entity Agent, Entity Link, bool Over)[] events = [.. _linkEvents];
        _linkEvents.Clear();
        foreach ((Entity agent, Entity link, bool over) in events)
        {
            if (_ecs.IsAlive(agent))
            {
                (over ? LinkEnded : LinkStarted).Emit(agent, link);
            }
        }
    }
}
