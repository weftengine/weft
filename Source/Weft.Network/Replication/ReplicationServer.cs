using System;
using System.Collections.Generic;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

public sealed unsafe partial class ReplicationSystem
{
    // ---- What the server keeps ------------------------------------------------------------------------------------------------------

    /// <summary>One component of a replicated entity as the server last saw it, in wire form.</summary>
    private sealed class ComponentSlot(int wireId, ComponentInfo info, Entity id)
    {
        public int WireId { get; } = wireId;

        public ComponentInfo Info { get; } = info;

        public Entity Id { get; } = id;

        public byte[] Data { get; set; } = [];

        /// <summary>Whether the wire form follows from the bytes in the world alone: not with a field that names an entity or an asset.</summary>
        public bool IsPlain { get; } = ComponentCodec.IsPlain(info);

        /// <summary>The bytes in the world that <see cref="Data"/> was made from, for a plain component.</summary>
        public byte[]? Raw { get; set; }

        public bool Present { get; set; }

        /// <summary>Whether the entity's owner may change it (<see cref="OwnerComponents"/>).</summary>
        public bool OwnerWritable { get; set; }

        public bool Seen { get; set; }

        /// <summary>The tick the bytes last changed, or the tick the component was removed.</summary>
        public long ChangedTick { get; set; }
    }

    /// <summary>A replicated entity: what the server knows of it, shared by every connection.</summary>
    private sealed class EntityTrack(Entity entity, uint netId, long tick)
    {
        public Entity Entity { get; } = entity;

        public uint NetId { get; } = netId;

        public uint ParentNetId { get; set; }

        public string Name { get; set; } = "";

        public string Prefab { get; set; } = "";

        public long ParentChangedTick { get; set; } = tick;

        public long LatestChange { get; set; } = tick;

        public int Stamp { get; set; }

        public int Owner { get; set; }

        /// <summary>The tick <see cref="Owner"/> last changed.</summary>
        public long OwnerChangedTick { get; set; }

        public float Relevance { get; set; }

        /// <summary>Whether the entity has a step (prediction), as of the last tick.</summary>
        public bool Simulated { get; set; }

        public Double3 Position { get; set; }

        public List<ComponentSlot?> Slots { get; } = [];
    }

    /// <summary>What one connection knows about one entity.</summary>
    private sealed class ConnEntity(EntityTrack track, uint spawnControl, long spawnTick)
    {
        public EntityTrack Track { get; } = track;

        /// <summary>The control message that spawned it: snapshots about it wait until the client says it has processed that one.</summary>
        public uint SpawnControl { get; } = spawnControl;

        public long SpawnTick { get; } = spawnTick;

        /// <summary>The newest tick whose state of this entity the client confirmed, or -1.</summary>
        public long AckedTick { get; set; } = -1;

        public long LastSentTick { get; set; } = -1;

        public float Priority { get; set; }
    }

    private struct SentPacket
    {
        public uint Sequence;
        public (ConnEntity Known, long Tick)[] Entities; // the copy itself: one that left and came back under the same net id is another
        public bool Confirmed;
    }

    /// <summary>One client's connection as the server sees it.</summary>
    private sealed class ServerConn(NetConnection connection)
    {
        public NetConnection Connection { get; } = connection;

        public ReplicationPeer? Peer { get; set; }

        public int Number { get; set; }

        /// <summary>How many had joined with it: a call that was made before it joined is not for it.</summary>
        public long Order { get; set; }

        public bool Welcomed { get; set; }

        /// <summary>When the connection was made, on the real clock (<see cref="System.Diagnostics.Stopwatch"/>): how long it has had to say hello is the network's time, not the game's.</summary>
        public long Since { get; } = System.Diagnostics.Stopwatch.GetTimestamp();

        /// <summary>The number of control messages sent after the welcome: the client counts the ones it processed, and says how many.</summary>
        public uint Control { get; set; }

        public uint AckedControl { get; set; }

        public uint Sequence { get; set; }

        public int Announced { get; set; }

        public List<uint> AnnounceControl { get; } = [];

        /// <summary>The reliable messages (calls and corrections) that wait because the transport has as much to send as it takes, or because the spawns before them do.</summary>
        public Queue<byte[]> Waiting { get; } = [];

        public long WaitingBytes { get; set; }

        /// <summary>The client has not been told of every entity yet.</summary>
        public bool SpawnsWait { get; set; }

        public Dictionary<uint, ConnEntity> Entities { get; } = [];

        public double Tokens { get; set; }

        public SentPacket[] History { get; } = new SentPacket[Protocol.HistorySize];

        public bool HasFocus { get; set; }

        public Double3 Focus { get; set; }

        /// <summary>Where the client says it looks, for one that owns nothing.</summary>
        public Double3? ReportedFocus { get; set; }

        public uint OwnerHighest { get; set; }

        public uint OwnerBits { get; set; }

        public bool OwnerAckDue { get; set; }

        /// <summary>How many packets of owner state are still read: a client sends one each tick.</summary>
        public double OwnerCredit { get; set; } = OwnerCreditMost;

        /// <summary>The inputs that wait, by the client's tick.</summary>
        public Dictionary<uint, ScriptRecord> Inputs { get; } = [];

        public bool InputStarted { get; set; }

        /// <summary>The client tick whose input was applied last, and the newest one that arrived.</summary>
        public uint InputApplied { get; set; }

        public uint InputNewest { get; set; }

        /// <summary>How many inputs may be applied: one is earned each server tick.</summary>
        public double InputSteps { get; set; }

        public ScriptRecord? LastInput { get; set; }

        /// <summary>The ticks whose input never came.</summary>
        public int MissedInputs { get; set; }
    }

    private sealed class ServerContext(ReplicationSystem owner) : IWireContext
    {
        public uint NetIdOf(Entity entity) => owner._byEntity.TryGetValue(entity, out EntityTrack? track) ? track.NetId : 0;

        public Entity EntityOf(uint netId) => netId != 0 && owner._byNetId.TryGetValue(netId, out EntityTrack? track) ? track.Entity : default;

        public void WriteAsset(WireWriter writer, FieldDef field, uint handle) => owner.WriteAssetField(writer, field, handle);

        public uint ReadAsset(ref WireReader reader, FieldDef field) => owner.ReadAssetField(ref reader, field);
    }

    private readonly Dictionary<Entity, EntityTrack> _byEntity = [];
    private readonly Dictionary<uint, EntityTrack> _byNetId = [];
    private readonly Dictionary<NetConnection, ServerConn> _serverConns = [];
    private readonly List<ReplicationPeer> _serverPeers = [];
    private readonly List<ComponentInfo> _wireInfos = [];
    private readonly Dictionary<string, int> _wireByName = new(StringComparer.Ordinal);
    private readonly List<Entity> _scan = [];
    private readonly List<(Entity Id, ComponentInfo Info)> _found = [];
    private readonly List<EntityTrack> _gone = [];
    private List<EntityTrack> _arrived = [];
    private List<EntityTrack> _announced = [];
    private readonly List<ConnEntity> _candidates = [];
    private readonly HashSet<EntityTrack> _ownedOrAbove = []; // what the connection that is told now owns, and what that is on
    private readonly WireWriter _scratch = new(512);
    private readonly WireWriter _record = new(512);
    private readonly WireWriter _body = new(2048);
    private readonly WireWriter _packet = new(2048);
    private readonly WireWriter _control = new(256);
    private readonly Dictionary<int, Double3> _foci = [];
    private Query<Replicated>? _replicatedQuery;
    private EachAction<Replicated>? _collect;
    private Entity _observer;
    private ServerContext? _serverContext;
    private uint _nextNetId = 1;
    private int _lastNumber;
    private long _joins;
    private int _stamp;
    private long _tick;
    private double _accumulator;
    private int _wireTransform;

    private void InstallServer()
    {
        _serverContext = new ServerContext(this);
        _replicatedQuery = _world.Query<Replicated>();
        _collect = (Entity entity, ref Replicated _) => _scan.Add(entity);

        // A script that adds Replicated reads the net id right after: it is given when the component is set, not at the next tick.
        _observer = _world.AddObserver<Replicated>("ReplicationNetIds", ObserverEvent.OnSet, (Entity entity, ref Replicated replicated) =>
        {
            if (_mode == Mode.Server)
            {
                replicated.NetId = TrackFor(entity, _tick + 1).NetId;
            }
        });
    }

    private void UninstallServer()
    {
        if (!_world.IsDestroyed)
        {
            _replicatedQuery?.Dispose();
            if (_world.IsAlive(_observer))
            {
                _world.Destroy(_observer);
            }
        }

        _replicatedQuery = null;
    }

    private void StartServer()
    {
        _queuedCalls.Clear();
        _droppedCalls = 0;
        ResetPrediction();
        _tick = 0;
        _accumulator = 0;
        _stamp = 0;
        _lastNumber = 0;
        _joins = 0;
        _nextNetId = 1;
        _wireInfos.Clear();
        _wireByName.Clear();
        _wireTransform = 0;
        Scan(first: true);
    }

    private void StopServer()
    {
        foreach (ServerConn conn in _serverConns.Values)
        {
            Goodbye(conn.Connection, "The server closed the session.");
        }

        _serverConns.Clear();
        _queuedCalls.Clear();
        foreach (ReplicationPeer peer in _serverPeers)
        {
            peer.Destroy();
        }

        _serverPeers.Clear();
        _byEntity.Clear();
        _byNetId.Clear();
        _arrived.Clear();
        _announced = []; // it may be the one being told now

        // The library ends the connections that came in through a listen socket, without a word, when the socket is closed: the port stays open for a few real seconds so that the goodbyes get out.
        _listenUntil = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(GoodbyeSeconds * System.Diagnostics.Stopwatch.Frequency);
    }

    private ReplicationPeer[] ServerPeers() => [.. _serverPeers];

    // tick: the tick the entity is first seen at (the next one, for an entity that was marked between ticks).
    private EntityTrack TrackFor(Entity entity, long tick)
    {
        if (!_byEntity.TryGetValue(entity, out EntityTrack? track))
        {
            track = new EntityTrack(entity, _nextNetId++, tick);
            _byEntity[entity] = track;
            _byNetId[track.NetId] = track;
            _arrived.Add(track);
        }

        return track;
    }

    // ---- The connections ------------------------------------------------------------------------------------------------------------

    private void ServerEvent(NetEvent e)
    {
        switch (e.Kind)
        {
            case EventKind.Connected:
                _serverConns[e.Connection] = new ServerConn(e.Connection);
                break;

            case EventKind.Message:
                if (_serverConns.TryGetValue(e.Connection, out ServerConn? conn) && e.Bytes is not null)
                {
                    try
                    {
                        ServerMessage(conn, e.Bytes, e.Lane);
                    }
                    catch (WireFormatException problem)
                    {
                        // The transport checks what arrives, so this is no accident of the network: a client of ours does not send it. One that does is not listened to any more.
                        Damaged("message", problem, conn.Peer);
                        const string Reason = "It sent data that the server cannot read.";
                        Goodbye(conn.Connection, Reason);
                        Gone(conn.Connection, Reason);
                    }
                }

                break;

            case EventKind.Disconnected:
                Gone(e.Connection, e.Reason);
                break;
        }
    }

    private void Gone(NetConnection connection, string reason)
    {
        if (_serverConns.Remove(connection, out ServerConn? gone) && gone.Peer is { } peer)
        {
            _serverPeers.Remove(peer);
            ReleaseOwned(peer.Number);
            Left.Emit(peer, reason);
            peer.Destroy();
        }
    }

    private void ServerMessage(ServerConn conn, byte[] bytes, int lane)
    {
        var reader = new WireReader(bytes);
        byte type = reader.ReadByte();
        if (type == Protocol.MessageHello && lane == Protocol.LaneControl && !conn.Welcomed)
        {
            Hello(conn, ref reader);
        }
        else if (type == Protocol.MessageGoodbye && lane == Protocol.LaneControl)
        {
            string reason = reader.ReadString(GoodbyeBytes);
            conn.Connection.Close(reason, linger: false);
            Gone(conn.Connection, reason);
        }
        else if (type == Protocol.MessageAck && lane == Protocol.LaneAck && conn.Welcomed)
        {
            Ack(conn, ref reader);
        }
        else if (type == Protocol.MessageCall && lane is Protocol.LaneControl or Protocol.LaneCall && conn.Welcomed)
        {
            ReceiveCall(ref reader, conn.Peer, _serverContext!);
        }
        else if (type == Protocol.MessageOwnerState && lane == Protocol.LaneOwner && conn.Welcomed)
        {
            ReadOwnerState(conn, ref reader);
        }
        else if (type == Protocol.MessageInput && lane == Protocol.LaneOwner && conn.Welcomed)
        {
            ReadInput(conn, ref reader);
        }
        else if (type == Protocol.MessageFocus && lane == Protocol.LaneOwner && conn.Welcomed)
        {
            var focus = new Double3(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            if (double.IsFinite(focus.X) && double.IsFinite(focus.Y) && double.IsFinite(focus.Z))
            {
                conn.ReportedFocus = focus;
            }
        }
    }

    private void Hello(ServerConn conn, ref WireReader reader)
    {
        if (reader.ReadUInt32() != Protocol.Magic)
        {
            throw new WireFormatException("not a replication hello");
        }

        ushort protocol = reader.ReadUInt16();
        string engine = reader.ReadString(64);
        string game = reader.ReadString(64);
        if (protocol != Protocol.Version)
        {
            Refuse(conn, $"Refused: the server speaks replication protocol {Protocol.Version} (Weft {Weft.Core.EngineVersion.Text}), you {protocol} (Weft {engine}).");
            return;
        }

        if (!string.Equals(game, _gameVersion, StringComparison.Ordinal))
        {
            Refuse(conn, $"Refused: the server runs game version \"{_gameVersion}\", you have \"{game}\".");
            return;
        }

        if (_serverPeers.Count >= _maxClients)
        {
            Refuse(conn, $"Refused: the server is full ({_maxClients} clients).");
            return;
        }

        conn.Number = FreeNumber();
        conn.Order = ++_joins;
        conn.Welcomed = true;
        conn.Peer = new ReplicationPeer(conn.Connection, conn.Number);
        conn.Peer.Adopt();
        _serverPeers.Add(conn.Peer);

        _control.Clear();
        _control.WriteByte(Protocol.MessageWelcome);
        _control.WriteUInt16(Protocol.Version);
        _control.WriteUInt16((ushort)conn.Number);
        _control.WriteUInt16((ushort)_tickRate);
        _control.WriteUInt32((uint)_tick);
        _ = conn.Connection.SendBytes(_control.Span, reliable: true, Protocol.LaneControl);
        Joined.Emit(conn.Peer);
    }

    // The number goes on the wire in 16 bits: after 65535 joins they start again at 1, with the ones that nobody has.
    private int FreeNumber()
    {
        do
        {
            _lastNumber = _lastNumber >= ushort.MaxValue ? 1 : _lastNumber + 1;
        }
        while (_serverPeers.Exists(peer => peer.Number == _lastNumber));
        return _lastNumber;
    }

    /// <summary>The number the last client that joined was given: for tests.</summary>
    internal int LastNumber
    {
        get => _lastNumber;
        set => _lastNumber = value;
    }

    // The text of a close is at most 128 bytes in the library, and it is what the client shows.
    private void Refuse(ServerConn conn, string message)
    {
        Goodbye(conn.Connection, message.Length > 120 ? message[..120] : message);
        _ = _serverConns.Remove(conn.Connection);
    }

    private static void Ack(ServerConn conn, ref WireReader reader)
    {
        uint latest = reader.ReadUInt32();
        uint bits = reader.ReadUInt32();
        uint control = reader.ReadUInt32();
        if (control > conn.Control)
        {
            throw new WireFormatException("an acknowledgement names control messages that were never sent");
        }

        conn.AckedControl = Math.Max(conn.AckedControl, control);
        Confirm(conn, latest);
        for (int i = 0; i < Protocol.AckWindow; i++)
        {
            if ((bits & (1u << i)) != 0 && latest > (uint)i + 1)
            {
                Confirm(conn, latest - (uint)i - 1);
            }
        }
    }

    // What the client said it has: the entities of that packet are at the state of its tick.
    private static void Confirm(ServerConn conn, uint sequence)
    {
        ref SentPacket packet = ref conn.History[sequence % Protocol.HistorySize];
        if (packet.Sequence != sequence || packet.Confirmed || packet.Entities is null)
        {
            return;
        }

        packet.Confirmed = true;
        foreach ((ConnEntity known, long tick) in packet.Entities)
        {
            known.AckedTick = Math.Max(known.AckedTick, tick);
        }
    }

    // ---- The tick ----------------------------------------------------------------------------------------------------------------

    private const double HelloSeconds = 10; // how long a new connection has to say hello, in real seconds
    private const double GoodbyeSeconds = 3; // how long the port stays open after the server left, in real seconds: a goodbye that was lost is sent again by the transport in that time

    private void ServerReceiveFrame(double dt)
    {
        for (int i = _serverPeers.Count - 1; i >= 0; i--)
        {
            _serverPeers[i].Advance(dt);
        }

        foreach (ServerConn conn in _serverConns.Values)
        {
            conn.OwnerCredit = Math.Min(conn.OwnerCredit + (dt * _tickRate * 2), OwnerCreditMost);
        }

        // A connection the server closed itself (a script that removes a player) has no event: it is gone all the same.
        List<NetConnection>? closed = null;
        foreach (ServerConn conn in _serverConns.Values)
        {
            if (conn.Connection.State == NetState.Closed)
            {
                (closed ??= []).Add(conn.Connection);
            }
        }

        if (closed is not null)
        {
            foreach (NetConnection connection in closed)
            {
                Gone(connection, "Closed by the server.");
            }
        }

        // A connection that does not say hello in ten seconds is not a client of ours. Real seconds: a game's frames may be slow or fast (a test steps far faster than the network goes, and a hello
        // that the transport sent again after a loss came "late" in its steps), and the hello comes when the network brings it.
        List<ServerConn>? stale = null;
        foreach (ServerConn conn in _serverConns.Values)
        {
            if (!conn.Welcomed && System.Diagnostics.Stopwatch.GetElapsedTime(conn.Since).TotalSeconds > HelloSeconds)
            {
                (stale ??= []).Add(conn);
            }
        }

        if (stale is not null)
        {
            foreach (ServerConn conn in stale)
            {
                Goodbye(conn.Connection, "No hello was sent.");
                _ = _serverConns.Remove(conn.Connection);
            }
        }
    }

    private void ServerSend(float dt)
    {
        double step = 1.0 / _tickRate;
        _accumulator += dt;
        int ticks = 0;
        int session = _session;
        while (_accumulator >= step)
        {
            _accumulator -= step;
            if (++ticks > 4)
            {
                _accumulator = 0; // too far behind to catch up: drop the time
                break;
            }

            _tick++;
            RunTick();
            if (session != _session)
            {
                return;
            }
        }

        ShowServerBodies((float)Math.Clamp(_accumulator / step, 0, 1));
    }

    private void RunTick()
    {
        int session = _session;
        StepSimulated();
        if (session == _session)
        {
            Scan(first: false);
        }

        if (session != _session)
        {
            return; // a script ended it, and may have started another
        }

        foreach (ServerConn conn in _serverConns.Values)
        {
            if (!conn.Welcomed || conn.Connection.State != NetState.Connected)
            {
                continue;
            }

            bool told = SyncComponentTable(conn) && SyncEntities(conn);
            SendWaiting(conn, told);
            SendQueuedCalls(conn);
            SendOwnerAck(conn);
            SendSnapshots(conn);
        }

        _queuedCalls.Clear();
    }

    // ---- Looking at the world --------------------------------------------------------------------------------------------------------

    private void Scan(bool first)
    {
        _scan.Clear();
        _replicatedQuery!.Each(_collect!);
        _stamp++;
        long tick = first ? _tick + 1 : _tick;
        foreach (Entity entity in _scan)
        {
            EntityTrack track = TrackFor(entity, tick);
            track.Stamp = _stamp;
            ref Replicated replicated = ref _world.Ensure<Replicated>(entity);
            if (replicated.NetId != track.NetId)
            {
                replicated.NetId = track.NetId;
            }
        }

        _gone.Clear();
        foreach (EntityTrack track in _byEntity.Values)
        {
            if (track.Stamp != _stamp)
            {
                _gone.Add(track);
            }
        }

        foreach (EntityTrack track in _gone)
        {
            _ = _byEntity.Remove(track.Entity);
            _ = _byNetId.Remove(track.NetId);
        }

        _foci.Clear();
        foreach (Entity entity in _scan)
        {
            EntityTrack track = _byEntity[entity];
            Capture(track, tick);
            if (track.Owner != 0 && !_foci.ContainsKey(track.Owner))
            {
                _foci[track.Owner] = track.Position;
            }
        }

        // The handlers run when all of it is up to date: what they mark or destroy is news of the next tick (so it goes into the other list), and they may even leave the session and host another.
        (_arrived, _announced) = (_announced, _arrived);
        int session = _session;
        int stamp = _stamp;
        foreach (EntityTrack track in _gone)
        {
            Despawned.Emit(track.Entity);
            if (session != _session)
            {
                return;
            }
        }

        foreach (EntityTrack arrived in _announced)
        {
            if (arrived.Stamp != stamp)
            {
                continue;
            }

            Spawned.Emit(arrived.Entity);
            if (session != _session)
            {
                return;
            }
        }

        _announced.Clear();
    }

    // Brings the track up to what the entity is now: the components that changed (in wire form), the ones that went, the parent.
    private void Capture(EntityTrack track, long tick)
    {
        Entity entity = track.Entity;
        if (track.Name.Length == 0 && _world.GetName(entity) is { Length: > 0 } name)
        {
            track.Name = WireWriter.Cut(name, Protocol.MaxEntityNameBytes);
            if (track.Name.Length != name.Length)
            {
                WarnOnce(name, $"The name of an entity is cut to {Protocol.MaxEntityNameBytes} bytes for the clients: {track.Name}");
            }
        }

        if (track.Prefab.Length == 0 && _world.IsPrefabInstance(entity))
        {
            string prefab = _world.PrefabOf(entity) ?? "";
            if (System.Text.Encoding.UTF8.GetByteCount(prefab) > Protocol.MaxPrefabBytes)
            {
                WarnOnce(prefab, $"The clients cannot be told of a prefab whose path is over {Protocol.MaxPrefabBytes} bytes: they get a bare entity in place of {prefab}");
            }
            else
            {
                track.Prefab = prefab;
            }
        }

        Entity parent = _world.GetParent(entity);
        uint parentNetId = !parent.IsNull && _byEntity.TryGetValue(parent, out EntityTrack? parentTrack) ? parentTrack.NetId : 0;
        if (parentNetId != track.ParentNetId)
        {
            track.ParentNetId = parentNetId;
            track.ParentChangedTick = tick;
            track.LatestChange = Math.Max(track.LatestChange, tick);
        }

        foreach (ComponentSlot? slot in track.Slots)
        {
            if (slot is not null)
            {
                slot.Seen = false;
            }
        }

        _world.ComponentsOf(entity, _found);
        foreach ((Entity id, ComponentInfo info) in _found)
        {
            if (!ComponentCodec.IsReplicable(info))
            {
                continue;
            }

            if (System.Text.Encoding.UTF8.GetByteCount(info.Name) > Protocol.MaxComponentNameBytes)
            {
                WarnOnce(info.Name, $"The component {info.Name} is not replicated: its name is over {Protocol.MaxComponentNameBytes} bytes.");
                continue;
            }

            int wireId = WireIdOf(info);
            while (track.Slots.Count <= wireId)
            {
                track.Slots.Add(null);
            }

            ComponentSlot slot = track.Slots[wireId] ??= new ComponentSlot(wireId, info, id);
            slot.Seen = true;
            slot.OwnerWritable = _ownerSet.Contains(info.Name);
            _scratch.Clear();
            if (!info.IsTag)
            {
                byte* data = _world.GetPointer(entity, id);
                var raw = new ReadOnlySpan<byte>(data, info.Size);
                if (slot.Present && slot.IsPlain && raw.SequenceEqual(slot.Raw))
                {
                    continue; // most entities are at rest
                }

                ComponentCodec.Encode(info, data, _scratch, _serverContext!);
                if (slot.IsPlain)
                {
                    slot.Raw ??= new byte[info.Size];
                    raw.CopyTo(slot.Raw);
                }
            }

            if (!slot.Present || !_scratch.Span.SequenceEqual(slot.Data))
            {
                slot.Data = _scratch.ToArray();
                slot.Present = true;
                slot.ChangedTick = tick;
                track.LatestChange = Math.Max(track.LatestChange, tick);
            }
        }

        foreach (ComponentSlot? slot in track.Slots)
        {
            if (slot is { Present: true, Seen: false })
            {
                slot.Present = false;
                slot.Data = [];
                slot.ChangedTick = tick;
                track.LatestChange = Math.Max(track.LatestChange, tick);
            }
        }

        if (_world.TryGet(entity, out Replicated replicated))
        {
            if (track.Owner != replicated.Owner && track.Owner != 0)
            {
                // The last owner was not told these while it had the entity: they go to everyone again, so that it gets the server's.
                foreach (ComponentSlot? slot in track.Slots)
                {
                    if (slot is { Present: true, OwnerWritable: true })
                    {
                        slot.ChangedTick = tick;
                        track.LatestChange = Math.Max(track.LatestChange, tick);
                    }
                }
            }

            if (track.Owner != replicated.Owner)
            {
                track.OwnerChangedTick = tick;
            }

            track.Owner = replicated.Owner;
            track.Relevance = replicated.Relevance;
        }

        track.Position = _world.TryGet(entity, out WorldTransform world) ? world.Position : _world.TryGet(entity, out Transform local) ? local.Position : default;
    }

    private readonly HashSet<string> _warnedNames = new(StringComparer.Ordinal);

    private void WarnOnce(string name, string message)
    {
        if (_warnedNames.Count < 64 && _warnedNames.Add(name))
        {
            Log.Warn("Replication", message);
        }
    }

    private int WireIdOf(ComponentInfo info)
    {
        if (!_wireByName.TryGetValue(info.Name, out int id))
        {
            _wireInfos.Add(info);
            id = _wireInfos.Count;
            _wireByName[info.Name] = id;
            if (info.Name == nameof(Transform))
            {
                _wireTransform = id;
            }
        }

        return id;
    }

    // ---- What a connection is told ----------------------------------------------------------------------------------------------------

    // The names of the components that went on the wire, in the order of their numbers: the client finds its own component for each. False when it has to be tried again at the next tick.
    private bool SyncComponentTable(ServerConn conn)
    {
        if (conn.Announced >= _wireInfos.Count)
        {
            return true;
        }

        int first = conn.Announced;
        int count = _wireInfos.Count - first;
        _control.Clear();
        _control.WriteByte(Protocol.MessageComponents);
        _control.WriteVarUInt((uint)(first + 1));
        _control.WriteVarUInt((uint)count);
        for (int i = first; i < _wireInfos.Count; i++)
        {
            _control.WriteString(_wireInfos[i].Name);
            _control.WriteUInt32(ComponentCodec.LayoutHash(_wireInfos[i]));
            _control.WriteByte(_ownerSet.Contains(_wireInfos[i].Name) ? Protocol.ComponentOwnerWritable : (byte)0);
        }

        if (!SendControl(conn))
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            conn.AnnounceControl.Add(conn.Control);
        }

        conn.Announced = _wireInfos.Count;
        return true;
    }

    // Sends _control on the reliable lane and numbers it: the client counts the control messages it has processed. False when the transport has as much waiting to be sent as it takes (a client that joins a large world):
    // nothing was sent then, and it is tried again at the next tick.
    private bool SendControl(ServerConn conn)
    {
        if (!conn.Connection.SendBytes(_control.Span, reliable: true, Protocol.LaneControl))
        {
            return false;
        }

        conn.Control++;
        return true;
    }

    private const long MostWaitingBytes = 4 * 1024 * 1024;

    // Sends a reliable message that is not counted, or keeps it for a later tick when the transport does not take it or others wait already.
    private static void SendReliable(ServerConn conn, ReadOnlySpan<byte> message)
    {
        if (conn.Waiting.Count > 0 || conn.SpawnsWait || !conn.Connection.SendBytes(message, reliable: true, Protocol.LaneControl))
        {
            conn.Waiting.Enqueue(message.ToArray());
            conn.WaitingBytes += message.Length;
        }
    }

    // The messages that waited, once the client has been told of every entity (told): a call may name one of them.
    private void SendWaiting(ServerConn conn, bool told)
    {
        conn.SpawnsWait = !told;
        while (told && conn.Waiting.TryPeek(out byte[]? message) && conn.Connection.SendBytes(message, reliable: true, Protocol.LaneControl))
        {
            conn.WaitingBytes -= conn.Waiting.Dequeue().Length;
        }

        if (conn.WaitingBytes > MostWaitingBytes)
        {
            conn.Waiting.Clear();
            Log.Warn("Replication", $"Client {conn.Number} is gone: more than {MostWaitingBytes / (1024 * 1024)} MB of remote calls waited for it.");
            Goodbye(conn.Connection, "The connection is too slow for what the server sends.");
        }
    }

    // An entity goes with what it is on: it is within reach when its own Relevance and that of every replicated entity above it say so. What the client owns is always there, and so is what that is on.
    private bool IsRelevant(ServerConn conn, EntityTrack track)
    {
        for (EntityTrack? at = track; at is not null && !_ownedOrAbove.Contains(at); at = _byNetId.GetValueOrDefault(at.ParentNetId))
        {
            if (!IsInReach(conn, at))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsInReach(ServerConn conn, EntityTrack track)
    {
        if (track.Relevance <= 0 || !conn.HasFocus)
        {
            return true;
        }

        double limit = track.Relevance * (conn.Entities.ContainsKey(track.NetId) ? 1.1 : 1.0); // a little more to leave than to come, so that the edge does not flicker
        return Double3.DistanceSquared(conn.Focus, track.Position) <= limit * limit;
    }

    // How many of the entities the connection knows are above one of them.
    private static int DepthOf(ServerConn conn, ConnEntity known)
    {
        int depth = 0;
        for (ConnEntity? at = known; conn.Entities.TryGetValue(at.Track.ParentNetId, out at) && depth < conn.Entities.Count;)
        {
            depth++;
        }

        return depth;
    }

    // False when some of it has to be tried again at the next tick.
    private bool SyncEntities(ServerConn conn)
    {
        conn.HasFocus = _foci.TryGetValue(conn.Number, out Double3 focus);
        if (!conn.HasFocus && conn.ReportedFocus is { } reported)
        {
            conn.HasFocus = true;
            focus = reported;
        }

        conn.Focus = focus;
        _ownedOrAbove.Clear();
        foreach (EntityTrack track in _byNetId.Values)
        {
            if (track.Owner == conn.Number)
            {
                for (EntityTrack? at = track; at is not null && _ownedOrAbove.Add(at); at = _byNetId.GetValueOrDefault(at.ParentNetId))
                {
                }
            }
        }

        // Gone, or out of reach.
        List<(uint NetId, int Depth)>? leaving = null;
        foreach ((uint netId, ConnEntity known) in conn.Entities)
        {
            if (!_byNetId.TryGetValue(netId, out EntityTrack? track) || !ReferenceEquals(track, known.Track) || !IsRelevant(conn, track))
            {
                (leaving ??= []).Add((netId, DepthOf(conn, known)));
            }
        }

        if (leaving is not null)
        {
            // From the leaves up: a client that is told of the end of an entity while it has a replicated one on it knows that this one stays.
            leaving.Sort(static (a, b) => b.Depth.CompareTo(a.Depth));
            foreach ((uint netId, _) in leaving)
            {
                _control.Clear();
                _control.WriteByte(Protocol.MessageDespawn);
                _control.WriteVarUInt(netId);
                if (!SendControl(conn))
                {
                    return false;
                }

                _ = conn.Entities.Remove(netId);
            }
        }

        bool told = true;
        foreach (EntityTrack track in _byNetId.Values)
        {
            // One that a handler of this very tick made has not been looked at yet (its name, its prefab): it goes with the next.
            if (track.Stamp == _stamp && !conn.Entities.ContainsKey(track.NetId) && IsRelevant(conn, track) && !Spawn(conn, track))
            {
                told = false;
                break;
            }
        }

        conn.Peer!.EntityCount = conn.Entities.Count;
        return told;
    }

    // Tells the connection about the entity, its parent first (a client needs the parent to put the child under): it is within reach when the child is.
    private bool Spawn(ServerConn conn, EntityTrack track)
    {
        uint parent = track.ParentNetId;
        if (parent != 0 && !conn.Entities.ContainsKey(parent) && !Spawn(conn, _byNetId[parent]))
        {
            return false;
        }

        _control.Clear();
        _control.WriteByte(Protocol.MessageSpawn);
        _control.WriteVarUInt(track.NetId);
        _control.WriteVarUInt(parent);
        _control.WriteByte(track.Prefab.Length > 0 ? Protocol.SpawnHasPrefab : (byte)0);
        _control.WriteString(track.Name);
        if (track.Prefab.Length > 0)
        {
            _control.WriteString(track.Prefab);
        }

        if (!SendControl(conn))
        {
            return false;
        }

        conn.Entities[track.NetId] = new ConnEntity(track, conn.Control, _tick);
        return true;
    }

    // ---- Snapshots ---------------------------------------------------------------------------------------------------------------------

    private const int TransportRate = 256 * 1024; // bytes a second: what the library sends at most, by its default
    private const int MostQueued = 48 * 1024;

    private void SendSnapshots(ServerConn conn)
    {
        int queued = conn.Connection.WaitingUnreliable;
        int ping = Math.Max(0, conn.Connection.Ping);
        long resend = Math.Max(3, (long)Math.Ceiling(((ping / 1000.0 * 1.5) + (queued / (double)TransportRate)) * _tickRate) + 2);
        _candidates.Clear();
        foreach (ConnEntity known in conn.Entities.Values)
        {
            if (known.SpawnControl > conn.AckedControl)
            {
                continue; // the client has not said it has the spawn
            }

            EntityTrack track = known.Track;
            if (track.Simulated && track.Owner == conn.Number)
            {
                // What the client predicts is told every tick (with the input tick the state is after), first and whatever the bandwidth.
                known.Priority = float.MaxValue;
                _candidates.Add(known);
                continue;
            }

            if (track.LatestChange <= known.AckedTick)
            {
                known.Priority = 0; // it has the latest
                continue;
            }

            if (track.LatestChange <= known.LastSentTick && _tick - known.LastSentTick < resend)
            {
                continue; // on its way
            }

            // Nearer to what the client looks at counts for more, and so does every tick it has waited (the priority builds up until it is sent).
            double weight = conn.HasFocus ? 1.0 / (1.0 + (Double3.Distance(conn.Focus, track.Position) / 10.0)) : 1.0;
            known.Priority += (float)weight;
            if (known.AckedTick < 0)
            {
                known.Priority += 100f; // a newcomer: the client has nothing of it
            }

            _candidates.Add(known);
        }

        _candidates.Sort(static (a, b) =>
        {
            int byPriority = b.Priority.CompareTo(a.Priority);
            return byPriority != 0 ? byPriority : a.Track.NetId.CompareTo(b.Track.NetId);
        });

        double perTick = (double)_bandwidth / _tickRate;
        conn.Tokens = Math.Min(conn.Tokens + perTick, (_bandwidth * 0.1) + Protocol.MaxPacketPayload);

        // Whatever the bandwidth is, no more than the transport sends in a moment: what waits in its queue is old when it arrives, and is confirmed after the server has forgotten what was in it.
        conn.Tokens = Math.Min(conn.Tokens, MostQueued - queued);

        _body.Clear();
        conn.Peer!.SnapshotBytes = 0;
        int done = 0;
        List<(ConnEntity, long)> included = [];
        int count = 0;
        int packets = 0;
        foreach (ConnEntity known in _candidates)
        {
            bool predicted = known.Priority == float.MaxValue;
            if (conn.Tokens <= 0 && !predicted)
            {
                break;
            }

            _record.Clear();
            if (!WriteRecord(conn, known, _record))
            {
                done++;
                continue;
            }

            if (count > 0 && _body.Length + _record.Length > Protocol.MaxPacketPayload)
            {
                FlushPacket(conn, count, included);
                packets++;
                _body.Clear();
                included = [];
                count = 0;
                if (conn.Tokens <= 0 && !predicted)
                {
                    break;
                }
            }

            _body.WriteBytes(_record.Span);
            included.Add((known, _tick));
            known.LastSentTick = _tick;
            known.Priority = 0;
            count++;
            done++;
        }

        conn.Peer.EntitiesWaiting = _candidates.Count - done;

        if (count > 0 || packets == 0)
        {
            FlushPacket(conn, count, included); // with nothing to say it is still sent: it tells the client the time and that the server is there
        }
    }

    // One entity of a snapshot: what changed since the client's confirmed state. False when something it needs is not announced to the client yet.
    private static bool WriteRecord(ServerConn conn, ConnEntity known, WireWriter writer)
    {
        EntityTrack track = known.Track;
        bool predicted = track.Simulated && track.Owner == conn.Number;
        long baseline = known.AckedTick;
        long since = predicted ? -1 : baseline; // a predicted entity goes back to the whole state each time
        int changed = 0;
        int removed = 0;
        int withheld = 0;

        // The owner has its own of these, once it has confirmed news from after the entity became its own: until then it is told everything, so that it starts from the server's values.
        bool owner = !predicted && baseline >= 0 && baseline >= track.OwnerChangedTick && track.Owner == conn.Number;
        foreach (ComponentSlot? slot in track.Slots)
        {
            if (slot is null || slot.ChangedTick <= (slot.Present ? since : baseline))
            {
                continue;
            }

            if (owner && slot is { Present: true, OwnerWritable: true })
            {
                withheld++;
                continue;
            }

            if (slot.Present)
            {
                if (conn.AnnounceControl[slot.WireId - 1] > conn.AckedControl)
                {
                    return false;
                }

                changed++;
            }
            else if (conn.AnnounceControl.Count >= slot.WireId && conn.AnnounceControl[slot.WireId - 1] <= conn.AckedControl)
            {
                // With no confirmed state (baseline -1) the record is the whole entity, but the client may still hold what an earlier record it has not confirmed yet gave it: what the entity no
                // longer has is said too, or a component removed meanwhile stays there for good once this record is confirmed. A removal of what the client never had does nothing.
                removed++;
            }
        }

        bool parent = track.ParentChangedTick > Math.Max(baseline, known.SpawnTick);
        if (withheld > 0 && changed == 0 && removed == 0 && !parent)
        {
            known.AckedTick = track.LatestChange; // all that is new is the owner's own: it has nothing to be told
            return false;
        }

        writer.WriteVarUInt(track.NetId);
        writer.WriteByte((byte)((parent ? Protocol.RecordHasParent : 0) | (predicted ? Protocol.RecordPredicted : 0)));
        if (parent)
        {
            writer.WriteVarUInt(conn.Entities.ContainsKey(track.ParentNetId) ? track.ParentNetId : 0);
        }

        if (predicted)
        {
            writer.WriteVarUInt(conn.InputApplied);
        }

        writer.WriteVarUInt((uint)changed);
        foreach (ComponentSlot? slot in track.Slots)
        {
            if (slot is { Present: true } && slot.ChangedTick > since && !(owner && slot.OwnerWritable))
            {
                writer.WriteVarUInt((uint)slot.WireId);
                writer.WriteVarUInt((uint)slot.Data.Length);
                writer.WriteBytes(slot.Data);
            }
        }

        writer.WriteVarUInt((uint)removed);
        if (removed > 0)
        {
            foreach (ComponentSlot? slot in track.Slots)
            {
                if (slot is { Present: false } && slot.ChangedTick > baseline && conn.AnnounceControl.Count >= slot.WireId && conn.AnnounceControl[slot.WireId - 1] <= conn.AckedControl)
                {
                    writer.WriteVarUInt((uint)slot.WireId);
                }
            }
        }

        return true;
    }

    private void FlushPacket(ServerConn conn, int count, List<(ConnEntity Known, long Tick)> included)
    {
        uint sequence = ++conn.Sequence;
        _packet.Clear();
        _packet.WriteByte(Protocol.MessageSnapshot);
        _packet.WriteUInt32(sequence);
        _packet.WriteUInt32((uint)_tick);
        _packet.WriteVarUInt((uint)count);
        _packet.WriteBytes(_body.Span);
        conn.History[sequence % Protocol.HistorySize] = new SentPacket { Sequence = sequence, Entities = [.. included] };

        // One that the transport refuses (too much waits there already) is spent too, or the whole world would be written and sent again on every tick, and keep the connection full.
        conn.Tokens -= _packet.Length;
        if (conn.Connection.SendBytes(_packet.Span, reliable: false, Protocol.LaneSnapshot))
        {
            conn.Peer!.Count(_packet.Length);
            conn.Peer.SnapshotBytes += _packet.Length;
            conn.Peer.TotalSnapshotBytes += _packet.Length;
        }
    }
}
