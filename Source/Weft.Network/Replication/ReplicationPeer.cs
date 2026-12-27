using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>The other end of a replication connection: on a server one of its clients, on a client the server (number 0).</summary>
[WeftClass(ModsBlocked = true)]
public sealed partial class ReplicationPeer : EngineObject
{
    private long _windowBytes;
    private double _windowTime;

    internal ReplicationPeer(NetConnection connection, int number)
    {
        Connection = connection;
        Number = number;
    }

    /// <summary>The connection's number: what <c>Replicated.owner</c> names. The server is 0; clients are numbered 1, 2, 3… in the order they joined. A number is used again only after 65535 have joined, when nobody has it.</summary>
    [Property]
    public int Number { get; internal set; }

    /// <summary>The network connection under it (its address, ping and state).</summary>
    [Property]
    public NetConnection Connection { get; }

    /// <summary>The other side's address.</summary>
    [Property]
    public string Address => Connection.Address;

    /// <summary>The round trip time in milliseconds, or -1 when it is not known yet.</summary>
    [Property]
    public int Ping => Connection.Ping;

    /// <summary>The bytes a second of snapshots sent to this peer (server) or received from it (client), over the last second.</summary>
    [Property]
    public float SnapshotBytesPerSecond { get; private set; }

    /// <summary>How many entities the server has told this peer about (a client counts those it has).</summary>
    [Property]
    public int EntityCount { get; internal set; }

    /// <summary>The bytes of the snapshot of the last tick (on a server), or of the last snapshot packet from the server (on a client).</summary>
    [Property]
    public int SnapshotBytes { get; internal set; }

    /// <summary>On a server, the entities with news that did not fit in the last tick's snapshot for this peer: a number that stays up says the bandwidth is too low.</summary>
    [Property]
    public int EntitiesWaiting { get; internal set; }

    /// <summary>On a client, how far the placements it holds reach beyond the moment it shows, in seconds (0 on a server): near zero says the interpolation delay is too short for the connection.</summary>
    [Property]
    public float InterpolationBufferSeconds { get; internal set; }

    internal void Count(int bytes) => _windowBytes += bytes;

    internal void Advance(double dt)
    {
        _windowTime += dt;
        if (_windowTime >= 1.0)
        {
            SnapshotBytesPerSecond = (float)(_windowBytes / _windowTime);
            _windowBytes = 0;
            _windowTime = 0;
        }
    }

    /// <summary>Everything this peer's snapshot bytes were since the session began: for tests and tools.</summary>
    internal long TotalSnapshotBytes { get; set; }

    /// <summary>How many packets were refused as damaged: for tests and tools.</summary>
    internal int RejectedPackets { get; set; }
}
