using System;
using System.Numerics;
using Weft.Native.Recast;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

/// <summary>What a <see cref="NavCrowd"/> says about one agent after an update.</summary>
internal readonly record struct NavAgentSnapshot(bool Active, bool Walking, bool HasTarget, bool TargetFailed, bool Partial, Vector3 Position, Vector3 Velocity, float DistanceToTarget, bool OnLink);

/// <summary>
/// The crowd of agents that walk one navigation mesh: Detour's crowd, which finds each agent's path, steers it along it and keeps it clear of the others. Positions are floats relative to the volume's centre, as the mesh's are.
/// It is made for a <see cref="NavMeshInstance"/>, is freed with it (before the mesh), and is used from one thread at a time.
/// </summary>
internal sealed unsafe class NavCrowd : IDisposable
{
    /// <summary>The most agents one crowd has (Recast's own limit for a crowd made through the C API).</summary>
    public const int MaxCapacity = 1024;

    private NvCrowd* _crowd;

    private NavCrowd(NvCrowd* crowd, int capacity)
    {
        _crowd = crowd;
        Capacity = capacity;
    }

    /// <summary>How many agents the crowd has room for.</summary>
    public int Capacity { get; }

    /// <summary>Makes a crowd for <paramref name="mesh"/>; null when the native library refuses (the arguments are out of range).</summary>
    /// <param name="mesh">The mesh the agents walk.</param>
    /// <param name="capacity">The room for agents, 1 to <see cref="MaxCapacity"/>.</param>
    /// <param name="maxRadius">The widest agent the crowd is for (it decides how far from the mesh a starting point may be to count as on it).</param>
    public static NavCrowd? Create(NavMeshInstance mesh, int capacity, float maxRadius)
    {
        NvCrowd* crowd = RecastApi.CrowdCreate(mesh.Mesh, (uint)capacity, maxRadius);
        return crowd == null ? null : new NavCrowd(crowd, capacity);
    }

    public void Dispose()
    {
        if (_crowd != null)
        {
            RecastApi.CrowdDestroy(_crowd);
            _crowd = null;
        }
    }

    /// <summary>Sets filter 0, the one every agent uses, from the costs of the volume's areas.</summary>
    public void SetFilter(in NvFilter filter)
    {
        NvFilter f = filter;
        _ = RecastApi.CrowdSetFilter(_crowd, 0, &f);
    }

    /// <summary>Adds an agent at <paramref name="position"/>; its index, or a negative <see cref="NvStatus"/> (full, or no ground there).</summary>
    public int AddAgent(Vector3 position, in NvAgentParams parameters)
    {
        NvAgentParams p = parameters;
        return RecastApi.CrowdAddAgent(_crowd, ToNative(position), &p);
    }

    /// <summary>Changes the numbers of an agent.</summary>
    public void UpdateAgent(int index, in NvAgentParams parameters)
    {
        NvAgentParams p = parameters;
        _ = RecastApi.CrowdUpdateAgent(_crowd, index, &p);
    }

    /// <summary>Takes an agent out.</summary>
    public void RemoveAgent(int index) => _ = RecastApi.CrowdRemoveAgent(_crowd, index);

    /// <summary>Sends an agent to the point of the mesh nearest to <paramref name="target"/> within <paramref name="extents"/>; false when there is none.</summary>
    public bool SetTarget(int index, Vector3 target, Vector3 extents) => RecastApi.CrowdSetTarget(_crowd, index, ToNative(target), ToNative(extents)) >= 0;

    /// <summary>Stops an agent's movement.</summary>
    public void ResetTarget(int index) => _ = RecastApi.CrowdResetTarget(_crowd, index);

    /// <summary>Moves an agent by <paramref name="offset"/> along the mesh at once; false for one that does not walk on it.</summary>
    /// <param name="index">The agent.</param>
    /// <param name="offset">How far.</param>
    /// <param name="position">Where it is then.</param>
    public bool Move(int index, Vector3 offset, out Vector3 position)
    {
        NvVec3 at;
        bool moved = RecastApi.CrowdMoveAgent(_crowd, index, ToNative(offset), &at) >= 0;
        position = moved ? FromNative(at) : default;
        return moved;
    }

    /// <summary>Moves every agent on by <paramref name="seconds"/>.</summary>
    public void Update(float seconds) => RecastApi.CrowdUpdate(_crowd, seconds);

    /// <summary>Where an agent is and what it is doing now.</summary>
    public NavAgentSnapshot Get(int index)
    {
        NvAgentState state;
        if (RecastApi.CrowdGetAgent(_crowd, index, &state) < 0 || !state.Active)
        {
            return default;
        }

        var target = (NvTargetState)state.TargetState;
        bool hasTarget = target is NvTargetState.Valid or NvTargetState.Requesting or NvTargetState.WaitingForQueue or NvTargetState.WaitingForPath;
        return new NavAgentSnapshot(true, state.State == (int)NvAgentMode.Walking, hasTarget, target == NvTargetState.Failed, state.Partial, FromNative(state.Position), FromNative(state.Velocity), hasTarget ? state.DistanceToTarget : -1f, state.State == (int)NvAgentMode.Offmesh);
    }

    /// <summary>The link an agent stands at (<see cref="NavAgentSnapshot.OnLink"/>): its id and its ends, in the order the agent crosses it. False for an agent that is on none, or whose link is gone.</summary>
    public bool GetLink(int index, out uint id, out Vector3 start, out Vector3 end)
    {
        NvAgentLink link;
        bool found = RecastApi.CrowdGetLink(_crowd, index, &link) >= 0;
        id = found ? link.Id : 0;
        start = found ? FromNative(link.Start) : default;
        end = found ? FromNative(link.End) : default;
        return found;
    }

    /// <summary>Says where an agent on a link is, for the others.</summary>
    public void PlaceOnLink(int index, Vector3 position) => _ = RecastApi.CrowdPlaceOnLink(_crowd, index, ToNative(position));

    /// <summary>Puts an agent that is on a link at the link's end, from where it walks on.</summary>
    public void LeaveLink(int index) => _ = RecastApi.CrowdLeaveLink(_crowd, index);

    /// <summary>The corners of the path an agent follows, from the next one on.</summary>
    public Vector3[] GetCorners(int index)
    {
        NvVec3* buffer = stackalloc NvVec3[8];
        uint count = Math.Min(RecastApi.CrowdGetCorners(_crowd, index, buffer, 8), 8u);
        var corners = new Vector3[count];
        for (int i = 0; i < corners.Length; i++)
        {
            corners[i] = FromNative(buffer[i]);
        }

        return corners;
    }

    private static NvVec3 ToNative(Vector3 v) => new() { X = v.X, Y = v.Y, Z = v.Z };

    private static Vector3 FromNative(NvVec3 v) => new(v.X, v.Y, v.Z);
}
