using System;
using System.Collections.Generic;
using Weft.Content.Assets;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>How a <see cref="ReplicationSystem"/> is made.</summary>
public sealed class ReplicationOptions
{
    /// <summary>The game's version (the manifest's), compared by the handshake: a client of another version is refused with a message that says so. Empty for a game that has none (a script run by itself).</summary>
    public string GameVersion { get; init; } = "";

    /// <summary>How many times a second the server takes a snapshot of the world and sends it (1 to 120).</summary>
    public int TickRate { get; init; } = ReplicationSystem.DefaultTickRate;

    /// <summary>The bytes a second of snapshots one client may be sent; what does not fit waits for the next tick.</summary>
    public int Bandwidth { get; init; } = ReplicationSystem.DefaultBandwidth;

    /// <summary>How far behind the server's time a client shows the world, in seconds: the time to have snapshots on both sides of the moment it shows.</summary>
    public float InterpolationDelay { get; init; } = ReplicationSystem.DefaultInterpolationDelay;

    /// <summary>How many clients a server takes: the next one is refused with a message that says it is full.</summary>
    public int MaxClients { get; init; } = ReplicationSystem.DefaultMaxClients;
}

/// <summary>
/// Shows the server's world to its clients: the entities marked <see cref="Replicated"/>, with their components, spawns and despawns, as the server steps (<c>Docs/manual/network/replication.md</c>; the
/// bytes are in <c>Docs/engine/network-replication.md</c>). The server <see cref="Host"/>s and clients <see cref="Join"/>; the server is authoritative: a client's changes to replicated entities are overwritten by
/// the next snapshot, except the components of an entity it owns (<see cref="OwnerComponents"/>), which go to the server. Both sides call each other's functions by name (<see cref="On"/>, <see cref="CallServer"/>). In scripts it is the global <c>replication</c>, next to <c>net</c> (which it uses: it makes the connections of the <see cref="NetSystem"/> and owns them while they last).
/// </summary>
/// <remarks>
/// A frame calls <see cref="Receive"/> after the network system's <c>Update</c> and before the world is stepped (what arrived is in the world before scripts and systems look), and <see cref="Send"/> after the
/// world was stepped (the server takes its snapshots of the finished frame). Mods cannot use this object: it is the game's.
/// </remarks>
[WeftClass(ModsBlocked = true)]
public sealed partial class ReplicationSystem : EngineObject, IDisposable, INetConnectionHandler
{
    /// <summary>The snapshots a second a server takes unless it is told otherwise.</summary>
    public const int DefaultTickRate = 30;

    /// <summary>The bytes a second of snapshots a client is sent unless it is told otherwise.</summary>
    public const int DefaultBandwidth = 64 * 1024;

    /// <summary>The clients a server takes unless it is told otherwise.</summary>
    public const int DefaultMaxClients = 256;

    // Connections that have not said hello yet, beyond the clients a server takes: more than that at once are turned down without a word.
    private const int MaxNewcomers = 32;

    /// <summary>The seconds a client shows the world behind the server unless it is told otherwise.</summary>
    public const float DefaultInterpolationDelay = 0.1f;

    /// <summary>The version of the wire format (<c>Protocol.Version</c>): programs with another one refuse each other.</summary>
    public static int ProtocolVersion => Protocol.Version;

    private enum Mode
    {
        Off,
        Server,
        Client,
    }

    private enum EventKind
    {
        Requested,
        Connected,
        Message,
        Disconnected,
    }

    private readonly record struct NetEvent(EventKind Kind, NetConnection Connection, byte[]? Bytes, int Lane, string Reason, int Code);

    private readonly World _world;
    private readonly NetSystem _net;
    private readonly string _gameVersion;
    private readonly Queue<NetEvent> _events = new();
    private Mode _mode;
    private int _session; // another number whenever one ends: a script that runs in the middle of a tick may end it
    private int _tickRate;
    private int _port;
    private int _bandwidth;
    private float _interpolationDelay;
    private int _maxClients;
    private float _pendingDt;
    private long _listenUntil; // after a server's Leave, when its port closes (Stopwatch timestamp; 0: it is not waiting to)

    /// <summary>Makes the replication of <paramref name="world"/> over <paramref name="net"/>. Nothing is opened or sent until <see cref="Host"/> or <see cref="Join"/>.</summary>
    public ReplicationSystem(World world, NetSystem net, ReplicationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(net);
        options ??= new ReplicationOptions();
        _world = world;
        _net = net;
        _gameVersion = options.GameVersion ?? "";
        _tickRate = Math.Clamp(options.TickRate, 1, 120);
        _bandwidth = Math.Max(1024, options.Bandwidth);
        _interpolationDelay = Math.Clamp(options.InterpolationDelay, 0f, 2f);
        MaxClients = options.MaxClients;
        _clientContext = new ClientContext(this);
        InstallServer();
    }

    /// <summary>
    /// Makes a replication of its own over a world and a network system, from a script: for tests, which run a server and its clients in one program (like <c>NetSystem.create</c>). A game's own is the global
    /// <c>replication</c>, which its session steps. A system made here is stepped by <see cref="Update"/>, and ends when the script lets it go.
    /// </summary>
    [Method]
    public static ReplicationSystem Create(World world, NetSystem net) => new(world, net);

    // ---- What scripts see -------------------------------------------------------------------------------------------------------

    /// <summary>True while this program hosts a session.</summary>
    [Property]
    public bool IsServer => _mode == Mode.Server;

    /// <summary>True while this program is joining or has joined a session.</summary>
    [Property]
    public bool IsClient => _mode == Mode.Client;

    /// <summary>The peers: on a server the clients that have joined, on a client the server once it has accepted this one. Empty otherwise.</summary>
    [Property]
    public IReadOnlyList<ReplicationPeer> Connections => _mode switch
    {
        Mode.Server => ServerPeers(),
        Mode.Client => ClientPeers(),
        _ => Array.Empty<ReplicationPeer>(),
    };

    /// <summary>
    /// How many snapshots a second the server takes (1 to 120; 30 by default), whatever the frame rate is. It is part of the session: it can only be changed while this program is neither hosting nor joined (a change
    /// while one runs is ignored and logged); a client uses the server's.
    /// </summary>
    [Property(Min = 1, Max = 120)]
    public int TickRate
    {
        get => _tickRate;
        set
        {
            if (_mode != Mode.Off)
            {
                Log.Warn("Replication", "tick_rate is part of a session: set it before host or join.");
                return;
            }

            _tickRate = Math.Clamp(value, 1, 120);
        }
    }

    /// <summary>How far behind the server's time a client shows replicated placements, in seconds (0.1 by default: 100 ms, three snapshots at 30 a second). More hides more jitter and shows older news.</summary>
    [Property(Min = 0, Max = 2)]
    public float InterpolationDelay
    {
        get => _interpolationDelay;
        set => _interpolationDelay = Math.Clamp(value, 0f, 2f);
    }

    /// <summary>The bytes a second of snapshots the server sends one client at most (65536 by default, at least 1024). What does not fit waits: the nearer and the longer unsent entities go first.</summary>
    [Property(Min = 1024)]
    public int Bandwidth
    {
        get => _bandwidth;
        set => _bandwidth = Math.Max(1024, value);
    }

    /// <summary>How many clients the server takes (256 by default, 1 to 65535): the next one gets <see cref="Left"/> with a message that says the server is full. The ones that are in stay when it is lowered.</summary>
    [Property(Min = 1, Max = 65535)]
    public int MaxClients
    {
        get => _maxClients;
        set => _maxClients = Math.Clamp(value, 1, ushort.MaxValue);
    }

    /// <summary>On a client, its connection number once the server has accepted it (what <c>Replicated.owner</c> names); 0 on the server and before that.</summary>
    [Property]
    public int LocalNumber => _mode == Mode.Client ? _clientNumber : 0;

    /// <summary>The newest snapshot tick: the server's own count, or on a client the newest tick that arrived. Ticks are numbered from 1 when a session starts.</summary>
    [Property]
    public long Tick => _mode == Mode.Server ? _tick : _mode == Mode.Client ? _latestTick : 0;

    /// <summary>The server's time in seconds (<see cref="Tick"/> over <see cref="TickRate"/>): on a client the time it estimates the server is at now, which is ahead of what it shows by <see cref="InterpolationDelay"/>.</summary>
    [Property]
    public double ServerTime => _mode == Mode.Server ? _tick / (double)_tickRate : _mode == Mode.Client && _haveClock ? _clock + _clockOffset : 0;

    /// <summary>A client has joined the session (on a server), or this client was accepted by the server (on a client, with the server as the peer).</summary>
    [Signal]
    public Signal<ReplicationPeer> Joined { get; } = new();

    /// <summary>
    /// A peer is gone, with the reason's text: a client left or timed out (on a server), or the connection to the server ended (on a client, which also gets it for a join that was refused, with the server's message such as
    /// the versions that do not match). Not emitted for a <see cref="Leave"/> of this program.
    /// </summary>
    [Signal]
    public Signal<ReplicationPeer, string> Left { get; } = new();

    /// <summary>A replicated entity now exists here: on a server at the end of the tick that took it in (what a handler makes comes with the next tick), on a client when its spawn was applied (the entity is made, with its components coming in the first snapshots).</summary>
    [Signal]
    public Signal<Entity> Spawned { get; } = new();

    /// <summary>A replicated entity is about to go: on a server when it died or lost <c>Replicated</c>, on a client when the server despawned it (the entity is destroyed right after).</summary>
    [Signal]
    public Signal<Entity> Despawned { get; } = new();

    /// <summary>On a server, the UDP port it listens on; 0 otherwise.</summary>
    [Property]
    public int Port
    {
        get => _mode == Mode.Server ? _port : 0;
        private set => _port = value;
    }

    /// <summary>
    /// Starts a session as its server: listens on the UDP port (0 chooses a free one) and returns the port, or 0 when it could not be opened, the network is not installed, or a session is already running here. Entities
    /// that have <c>Replicated</c> already get their net ids now.
    /// </summary>
    [Method]
    public int Host(int port = 0)
    {
        if (_mode != Mode.Off || !_net.IsActive)
        {
            return 0;
        }

        int bound = _net.Listen(port, this);
        if (bound == 0)
        {
            return 0;
        }

        _listenUntil = 0;

        _mode = Mode.Server;
        Port = bound;
        StartServer();
        return bound;
    }

    /// <summary>Joins the session of a server at <c>host:port</c>. Returns false when the address cannot be used, the network is not installed, or a session is already running here; the outcome is <see cref="Joined"/> or <see cref="Left"/>.</summary>
    [Method]
    public bool Join(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (_mode != Mode.Off || !_net.IsActive)
        {
            return false;
        }

        NetConnection? connection = _net.Connect(address, this);
        if (connection is null)
        {
            return false;
        }

        _mode = Mode.Client;
        StartClient(connection);
        return true;
    }

    /// <summary>
    /// Ends the session here: a server closes its clients' connections and stops listening (the entities stay, without net ids), a client closes its connection and its replicated entities that the server made are destroyed.
    /// Nothing is signalled for what this call does.
    /// </summary>
    [Method]
    public void Leave()
    {
        switch (_mode)
        {
            case Mode.Server:
                StopServer();
                break;
            case Mode.Client:
                StopClient();
                break;
        }

        _mode = Mode.Off;
        _session++;
        _events.Clear();
        ResetPrediction();
    }

    // ---- The frame ----------------------------------------------------------------------------------------------------------------

    /// <summary>Takes in what arrived (after <see cref="NetSystem.Update"/>) and, on a client, puts the replicated world as it is at the moment being shown into the world (before the world steps).</summary>
    /// <param name="deltaSeconds">The real time since the last frame.</param>
    public void Receive(float deltaSeconds)
    {
        _pendingDt += deltaSeconds;
        double dt = deltaSeconds;
        if (_listenUntil != 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= _listenUntil)
        {
            _listenUntil = 0;
            _net.StopListening(this);
        }

        while (_events.Count > 0)
        {
            NetEvent e = _events.Dequeue();
            if (_mode == Mode.Server)
            {
                ServerEvent(e);
            }
            else if (_mode == Mode.Client)
            {
                ClientEvent(e);
            }
        }

        if (_mode == Mode.Server)
        {
            ServerReceiveFrame(dt);
        }
        else if (_mode == Mode.Client)
        {
            ClientReceiveFrame(dt);
        }
    }

    /// <summary>
    /// Sends what is due (after the world has stepped): on a server the snapshots that came due since the last call (a fixed number a second, however long the frames are) with the calls that wait, on a client the changes
    /// of what it owns.
    /// </summary>
    public void Send()
    {
        Simulate();
        _simulated = false;
        float dt = _pendingDt;
        _pendingDt = 0;
        if (_mode == Mode.Server)
        {
            ServerSend(dt);
        }
        else if (_mode == Mode.Client)
        {
            ClientSend(dt);
        }
    }

    /// <summary>Runs a whole frame: <see cref="Receive"/> and <see cref="Send"/>, for a host that has nothing to put between them (the tests). A game's session steps its own: do not call this on the global <c>replication</c>.</summary>
    [Method]
    public void Update(float deltaSeconds)
    {
        Receive(deltaSeconds);
        Send();
    }

    // ---- The connections' events ---------------------------------------------------------------------------------------------------

    bool INetConnectionHandler.NeedsPort => _mode == Mode.Server;

    void INetConnectionHandler.ConnectionRequested(NetConnection connection, string address)
    {
        if (_mode != Mode.Server || _net.CountOf(this) > _maxClients + MaxNewcomers)
        {
            connection.Refuse(); // the port is still open for a moment after the session ended
            return;
        }

        _events.Enqueue(new NetEvent(EventKind.Requested, connection, null, 0, address, 0));
    }

    void INetConnectionHandler.Connected(NetConnection connection)
    {
        // The lanes are set before anything is sent on the connection (the client set them when it asked for the connection).
        if (connection.IsIncoming)
        {
            _ = connection.ConfigureLanes(Protocol.LaneCount);
        }

        _events.Enqueue(new NetEvent(EventKind.Connected, connection, null, 0, "", 0));
    }

    void INetConnectionHandler.Received(NetConnection connection, byte[] bytes, int lane) =>
        _events.Enqueue(new NetEvent(EventKind.Message, connection, bytes, lane, "", 0));

    void INetConnectionHandler.Disconnected(NetConnection connection, string reason, int code) =>
        _events.Enqueue(new NetEvent(EventKind.Disconnected, connection, null, 0, reason, code));

    // ---- Lifetime -----------------------------------------------------------------------------------------------------------------

    /// <summary>Ends the session and lets go of the world: call it before the world is disposed.</summary>
    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        Leave();
        if (_listenUntil != 0)
        {
            _listenUntil = 0;
            _net.StopListening(this);
        }

        UninstallServer();
    }

    private void WriteAssetField(WireWriter writer, FieldDef field, uint handle)
    {
        AssetRef? reference = field.AssetType is null ? null : _world.AssetRefOf(field.AssetType, handle);
        if (reference is not { } named)
        {
            writer.WriteByte(0);
        }
        else if (!named.Uid.IsNone && !(named.HasPath && AssetPart.TrySplit(named.Path, out _, out _))) // a clip of a file is named by its path: the UID is the file's
        {
            writer.WriteByte(1);
            writer.WriteUInt64(named.Uid.Value);
        }
        else
        {
            writer.WriteByte(2);
            writer.WriteString(named.Path);
        }
    }

    private uint ReadAssetField(ref WireReader reader, FieldDef field)
    {
        byte kind = reader.ReadByte();
        AssetRef reference;
        switch (kind)
        {
            case 0:
                return 0;
            case 1:
                reference = AssetRef.FromUid(new AssetUid(reader.ReadUInt64()));
                break;
            case 2:
                string path = reader.ReadString();
                if (!AssetRef.TryParse(path, out reference) || !reference.HasPath || !reference.Uid.IsNone)
                {
                    throw new WireFormatException("an asset has a path that cannot be one");
                }

                break;
            default:
                throw new WireFormatException("an asset is named in a way that is not known");
        }

        return field.AssetType is null ? 0 : _world.AssetHandleOf(field.AssetType, reference);
    }

    private int _damaged;

    // The library's own close is one packet: when it is lost, a peer that sends nothing hears of it only with its next keep-alive, seconds later. The goodbye goes first on the
    // reliable lane, which is sent again until it arrives (the connection lingers for it), so that the other side knows at once.
    private const int GoodbyeBytes = 512;

    private void Goodbye(NetConnection connection, string reason)
    {
        _control.Clear();
        _control.WriteByte(Protocol.MessageGoodbye);
        _control.WriteString(reason);
        _ = connection.SendBytes(_control.Span, reliable: true, Protocol.LaneControl);
        connection.Close(reason, linger: true);
    }

    private void Damaged(string where, WireFormatException problem, ReplicationPeer? peer)
    {
        _damaged++;
        if (peer is not null)
        {
            peer.RejectedPackets++;
        }

        if (_damaged is 1 or 100 or 10000)
        {
            Log.Warn("Replication", $"A damaged {where} was dropped ({problem.Message}); {_damaged} so far.");
        }
    }

    /// <summary>How many packets were dropped as damaged since this system was made: for tests and tools.</summary>
    internal int DamagedPackets => _damaged;
}
