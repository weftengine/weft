namespace Weft.Network.Replication;

/// <summary>The constants of the replication wire format (<c>Docs/engine/network-replication.md</c> has the byte layouts).</summary>
internal static class Protocol
{
    /// <summary>The version of the wire format. Two programs talk only when it is the same: a change to any message raises it.</summary>
    public const ushort Version = 4;

    /// <summary>The first four bytes of a hello: <c>WREP</c>, which a program that is not a Weft game does not send.</summary>
    public const uint Magic = 0x50455257;

    /// <summary>Reliable and in order: the handshake, the component table, spawns and despawns.</summary>
    public const int LaneControl = 0;

    /// <summary>Unreliable, server to client: snapshots.</summary>
    public const int LaneSnapshot = 1;

    /// <summary>Unreliable, client to server: acknowledgements.</summary>
    public const int LaneAck = 2;

    /// <summary>Unreliable, both ways: remote calls that were sent <c>_unreliable</c>.</summary>
    public const int LaneCall = 3;

    /// <summary>Unreliable, client to server: what the client owns (its changes to its entities, and where it looks).</summary>
    public const int LaneOwner = 4;

    public const int LaneCount = 5;

    /// <summary>The most bytes a snapshot packet is filled to (a packet with one big entity goes over): below the size of a network packet, so that losing a fragment does not lose the snapshot.</summary>
    public const int MaxPacketPayload = 1100;

    // The first byte of a message.
    public const byte MessageHello = 1;
    public const byte MessageWelcome = 2;
    public const byte MessageComponents = 3;
    public const byte MessageSpawn = 4;
    public const byte MessageDespawn = 5;

    /// <summary>A remote call, on the control lane (reliable) or <see cref="LaneCall"/>.</summary>
    public const byte MessageCall = 6;

    /// <summary>Server to client, control lane: the value of a component of an owned entity that the server did not take from its owner.</summary>
    public const byte MessageCorrection = 7;

    /// <summary>Both ways, control lane: the sender ends the session, for the reason that follows. Its layout stays the same in later versions of the protocol, so that a refusal reaches a client of another version.</summary>
    public const byte MessageGoodbye = 8;

    public const byte MessageSnapshot = 16;

    /// <summary>Server to client, on the snapshot lane: which packets of owner state the server has.</summary>
    public const byte MessageOwnerAck = 17;
    public const byte MessageAck = 32;

    /// <summary>Client to server, <see cref="LaneOwner"/>: the changes of the components of the entities the client owns.</summary>
    public const byte MessageOwnerState = 33;

    /// <summary>Client to server, <see cref="LaneOwner"/>: where a client that owns nothing looks (its relevance focus).</summary>
    public const byte MessageFocus = 34;

    /// <summary>Client to server, <see cref="LaneOwner"/>: the inputs of the newest ticks of prediction.</summary>
    public const byte MessageInput = 35;

    /// <summary>The most bytes of an entity's name: a longer one is cut.</summary>
    public const int MaxEntityNameBytes = 256;

    /// <summary>The most bytes of the reference to a prefab.</summary>
    public const int MaxPrefabBytes = 1024;

    /// <summary>The most bytes of a component's name: one with a longer name is not replicated.</summary>
    public const int MaxComponentNameBytes = 128;

    // The flags of a spawn.
    public const byte SpawnHasPrefab = 1;

    // The flags of a component in the table the server announces.
    public const byte ComponentOwnerWritable = 1;

    /// <summary>The most bytes the arguments of one remote call take on the wire.</summary>
    public const int MaxCallBytes = 64 * 1024;

    /// <summary>How deep the tables in the arguments of a remote call may go.</summary>
    public const int MaxCallDepth = 8;

    // The flags of an entity record of a snapshot.
    public const byte RecordHasParent = 1;

    /// <summary>The record is of an entity its receiver predicts: it holds the whole state and the input tick it is after.</summary>
    public const byte RecordPredicted = 2;

    /// <summary>The ticks a client's acknowledgement can name beyond its newest packet: the packets before it, one bit each.</summary>
    public const int AckWindow = 32;

    /// <summary>The packets a connection remembers what they held, to know what an acknowledgement confirms.</summary>
    public const int HistorySize = 128;
}
