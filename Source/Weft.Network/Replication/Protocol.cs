namespace Weft.Network.Replication;

/// <summary>The constants of the replication wire format (<c>Docs/engine/network-replication.md</c> has the byte layouts).</summary>
internal static class Protocol
{
    /// <summary>The version of the wire format. Two programs talk only when it is the same: a change to any message raises it.</summary>
    public const ushort Version = 1;

    /// <summary>The first four bytes of a hello: <c>WREP</c>, which a program that is not a Weft game does not send.</summary>
    public const uint Magic = 0x50455257;

    /// <summary>Reliable and in order: the handshake, the component table, spawns and despawns.</summary>
    public const int LaneControl = 0;

    /// <summary>Unreliable, server to client: snapshots.</summary>
    public const int LaneSnapshot = 1;

    /// <summary>Unreliable, client to server: acknowledgements.</summary>
    public const int LaneAck = 2;

    public const int LaneCount = 3;

    /// <summary>The most bytes a snapshot packet is filled to (a packet with one big entity goes over): below the size of a network packet, so that losing a fragment does not lose the snapshot.</summary>
    public const int MaxPacketPayload = 1100;

    // The first byte of a message.
    public const byte MessageHello = 1;
    public const byte MessageWelcome = 2;
    public const byte MessageComponents = 3;
    public const byte MessageSpawn = 4;
    public const byte MessageDespawn = 5;
    public const byte MessageSnapshot = 16;
    public const byte MessageAck = 32;

    // The flags of a spawn.
    public const byte SpawnHasPrefab = 1;

    // The flags of an entity record of a snapshot.
    public const byte RecordHasParent = 1;

    /// <summary>The ticks a client's acknowledgement can name beyond its newest packet: the packets before it, one bit each.</summary>
    public const int AckWindow = 32;

    /// <summary>The packets a connection remembers what they held, to know what an acknowledgement confirms.</summary>
    public const int HistorySize = 128;
}
