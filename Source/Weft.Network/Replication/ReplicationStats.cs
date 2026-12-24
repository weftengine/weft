using System.Collections.Generic;

namespace Weft.Network.Replication;

/// <summary>What one connection of a session costs and holds, at one moment.</summary>
/// <param name="Number">The connection's number (0: the server, as a client sees it).</param>
/// <param name="Address">The other side's address.</param>
/// <param name="PingMilliseconds">The round trip time, or -1 when not known yet.</param>
/// <param name="Quality">0 to 1: the share of packets that arrive, or a negative number when not known.</param>
/// <param name="BytesInPerSecond">Bytes a second received on the connection, everything included.</param>
/// <param name="BytesOutPerSecond">Bytes a second sent on the connection, everything included.</param>
/// <param name="SnapshotBytesPerSecond">Bytes a second of snapshots sent to the peer (server) or received from it (client).</param>
/// <param name="SnapshotBytes">The bytes of the snapshot of the last tick (server), or of the last snapshot packet that arrived (client).</param>
/// <param name="Entities">The entities the peer has been told of (server), or that this client has.</param>
/// <param name="Waiting">On a server, the entities with news that did not fit in the last tick's snapshot.</param>
/// <param name="InterpolationBufferSeconds">On a client, how far the placements it holds reach beyond the moment it shows, in seconds, on average over the entities that move; 0 on a server.</param>
public readonly record struct ReplicationPeerStats(
    int Number,
    string Address,
    int PingMilliseconds,
    float Quality,
    float BytesInPerSecond,
    float BytesOutPerSecond,
    float SnapshotBytesPerSecond,
    int SnapshotBytes,
    int Entities,
    int Waiting,
    float InterpolationBufferSeconds);

/// <summary>The state of a replication session, for a debug overlay or a game's own readout (<see cref="ReplicationSystem.Stats"/>).</summary>
/// <param name="IsServer">True for the server, false for a client.</param>
/// <param name="Tick">The newest snapshot tick.</param>
/// <param name="TickRate">The server's ticks a second.</param>
/// <param name="InterpolationDelaySeconds">How far behind the server a client shows the world.</param>
/// <param name="Peers">The connections: a server's clients, or a client's server.</param>
public sealed record ReplicationStats(bool IsServer, long Tick, int TickRate, float InterpolationDelaySeconds, IReadOnlyList<ReplicationPeerStats> Peers);

public sealed partial class ReplicationSystem
{
    /// <summary>What the session looks like now, or null when this program is neither hosting nor joined.</summary>
    public ReplicationStats? Stats()
    {
        if (_mode == Mode.Off)
        {
            return null;
        }

        var peers = new List<ReplicationPeerStats>();
        foreach (ReplicationPeer peer in Connections)
        {
            NetConnection connection = peer.Connection;
            peers.Add(new ReplicationPeerStats(
                peer.Number,
                peer.Address,
                peer.Ping,
                connection.Quality,
                connection.BytesIn,
                connection.BytesOut,
                peer.SnapshotBytesPerSecond,
                peer.SnapshotBytes,
                peer.EntityCount,
                peer.EntitiesWaiting,
                peer.InterpolationBufferSeconds));
        }

        return new ReplicationStats(IsServer, Tick, _mode == Mode.Client ? _serverTickRate : _tickRate, _interpolationDelay, peers);
    }
}
