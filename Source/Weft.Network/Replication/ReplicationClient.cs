using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

public sealed unsafe partial class ReplicationSystem
{
    // ---- What the client keeps ------------------------------------------------------------------------------------------------------

    /// <summary>An entity the server made, as this client has it.</summary>
    private sealed class ClientEntity(uint netId, Entity entity, bool created)
    {
        public uint NetId { get; } = netId;

        public Entity Entity { get; } = entity;

        /// <summary>True when the client made it for the spawn; false when it was in the scene already and the spawn only named it.</summary>
        public bool Created { get; } = created;

        /// <summary>The newest tick of this entity that was taken in: older news is dropped.</summary>
        public long LastTick { get; set; } = -1;

        public bool NoInterpolation { get; set; }

        /// <summary>The connection number that owns the entity, as the newest snapshot said.</summary>
        public int Owner { get; set; }

        /// <summary>By wire id: what was sent to the server of the components this client owns.</summary>
        public Dictionary<int, OwnedSlot> Owned { get; } = [];

        public InterpolationBuffer Placements { get; } = new();

        /// <summary>This client steps the entity itself: the server's state is where it goes back to before it runs its inputs again.</summary>
        public bool Predicted { get; set; }

        public bool Reconciled { get; set; }

        public bool AuthorityDirty { get; set; }

        /// <summary>The input tick the server's state is after.</summary>
        public uint AuthorityInput { get; set; }

        /// <summary>The server's newest components of a predicted entity, by wire id.</summary>
        public Dictionary<int, byte[]> Authority { get; } = [];

        /// <summary>By wire id: the newest bytes of the components that this program does not have yet (a script that has not run may define them). The server does not send them again while they do not change.</summary>
        public Dictionary<int, byte[]> Unresolved { get; } = [];

        /// <summary>How far the last reconciliation moved the entity, in metres.</summary>
        public float LastCorrection { get; set; }

        /// <summary>By wire id: the newest bytes of a component that names other entities, and the net ids it names (see <see cref="FillReferences"/>).</summary>
        public Dictionary<int, (byte[] Data, uint[] Named)> References { get; } = [];
    }

    /// <summary>A component of the server, as the client resolved it to its own.</summary>
    private sealed class ClientComponent(string name, uint hash)
    {
        public string Name { get; } = name;

        public uint Hash { get; } = hash;

        public ComponentInfo? Info { get; set; }

        public Entity Id { get; set; }

        public bool Mismatched { get; set; }

        public bool OwnerWritable { get; set; }
    }

    /// <summary>News of an entity that is applied when the time it was true at comes (every component but the placement, which is blended).</summary>
    private sealed class PendingUpdate(long tick, ClientEntity known, int wireId, byte[]? data, bool isParent, uint parent)
    {
        public long Tick { get; } = tick;

        public ClientEntity Known { get; } = known;

        public int WireId { get; } = wireId;

        /// <summary>The component's bytes, or null when the component was removed.</summary>
        public byte[]? Data { get; } = data;

        public bool IsParent { get; } = isParent;

        public uint Parent { get; } = parent;
    }

    private sealed class ClientContext(ReplicationSystem owner) : IWireContext
    {
        /// <summary>Where the net ids that are read are noted, when somebody wants to know.</summary>
        public List<uint>? Named { get; set; }

        public uint NetIdOf(Entity entity) => owner._clientByEntity.TryGetValue(entity, out ClientEntity? known) ? known.NetId : 0;

        public Entity EntityOf(uint netId)
        {
            if (netId == 0)
            {
                return default;
            }

            Named?.Add(netId);
            return owner._clientByNetId.TryGetValue(netId, out ClientEntity? known) ? known.Entity : default;
        }

        public void WriteAsset(WireWriter writer, FieldDef field, uint handle) => owner.WriteAssetField(writer, field, handle);

        public uint ReadAsset(ref WireReader reader, FieldDef field) => owner.ReadAssetField(ref reader, field);
    }

    private readonly Dictionary<uint, ClientEntity> _clientByNetId = [];
    private readonly Dictionary<Entity, ClientEntity> _clientByEntity = [];
    private readonly Dictionary<int, ClientComponent> _clientComponents = [];
    private readonly HashSet<int> _unresolved = []; // the wire ids of the components that some entity has in Unresolved
    private readonly Dictionary<uint, HashSet<(ClientEntity Holder, int WireId)>> _namedBy = []; // by net id: the components whose fields name that entity
    private readonly Dictionary<uint, XmlNode> _sceneCopies = []; // by net id: the entities of the scene that the server took away, which may be out of reach only
    private readonly PriorityQueue<PendingUpdate, (long Tick, long Order)> _pending = new();
    private readonly WireWriter _ack = new(32);
    private readonly ClientContext _clientContext;
    private NetConnection? _serverConnection;
    private ReplicationPeer? _serverPeer;
    private bool _welcomed;
    private bool _helloSent;
    private int _clientNumber;
    private int _serverTickRate = DefaultTickRate;
    private long _latestTick;
    private double _latestTickTime;
    private uint _highestSequence;
    private uint _sequenceBits;
    private uint _processedControl;
    private bool _ackDue;
    private double _clock;
    private double _clockOffset;
    private bool _haveClock;
    private long _pendingOrder;

    private void StartClient(NetConnection connection)
    {
        _serverConnection = connection;
        _ = connection.ConfigureLanes(Protocol.LaneCount);
        _serverPeer = new ReplicationPeer(connection, 0);
        _serverPeer.Adopt();
        _welcomed = false;
        _helloSent = false;
        _clientNumber = 0;
        _serverTickRate = _tickRate;
        _latestTick = 0;
        _latestTickTime = 0;
        _highestSequence = 0;
        _sequenceBits = 0;
        _processedControl = 0;
        _ackDue = false;
        _clock = 0;
        _clockOffset = 0;
        _haveClock = false;
        _pending.Clear();
        _clientComponents.Clear();
        _unresolved.Clear();
        ResetPrediction();
        ResetOwnerState();
    }

    private void StopClient()
    {
        if (_serverConnection is not null)
        {
            Goodbye(_serverConnection, "Left the session.");
        }

        EndClient();
    }

    // What the client made for the session goes with it; what was in the scene stays, without its net id.
    private void EndClient()
    {
        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (!_world.IsAlive(known.Entity))
            {
                continue;
            }

            if (known.Created)
            {
                _world.Destroy(known.Entity);
            }
            else if (_world.Has<Replicated>(known.Entity))
            {
                _world.Ensure<Replicated>(known.Entity).NetId = 0;
            }
        }

        _clientByNetId.Clear();
        _clientByEntity.Clear();
        _namedBy.Clear();
        _sceneCopies.Clear();
        _pending.Clear();
        _serverPeer?.Destroy();
        _serverPeer = null;
        _serverConnection = null;
        _welcomed = false;
        _haveClock = false;
    }

    private ReplicationPeer[] ClientPeers() => _welcomed && _serverPeer is not null ? [_serverPeer] : [];

    // ---- Messages -------------------------------------------------------------------------------------------------------------------

    private void ClientEvent(NetEvent e)
    {
        if (!ReferenceEquals(e.Connection, _serverConnection))
        {
            return;
        }

        switch (e.Kind)
        {
            case EventKind.Connected:
                SendHello();
                break;

            case EventKind.Message:
                if (e.Bytes is not null)
                {
                    try
                    {
                        ClientMessage(e.Bytes, e.Lane);
                    }
                    catch (WireFormatException problem)
                    {
                        Damaged("message", problem, _serverPeer);
                    }
                }

                break;

            case EventKind.Disconnected:
                ServerEnded(e.Reason);
                break;
        }
    }

    // The server closed the connection (or said goodbye first, which is closed here).
    private void ServerEnded(string reason)
    {
        ReplicationPeer? peer = _serverPeer;
        _serverPeer = null; // the signal gets it alive; it is destroyed after
        _serverConnection?.Close(reason, linger: false);
        EndClient();
        _mode = Mode.Off;
        _session++;
        _events.Clear();
        if (peer is not null)
        {
            Left.Emit(peer, reason);
            peer.Destroy();
        }
    }

    private void SendHello()
    {
        if (_helloSent || _serverConnection is null)
        {
            return;
        }

        _helloSent = true;
        _control.Clear();
        _control.WriteByte(Protocol.MessageHello);
        _control.WriteUInt32(Protocol.Magic);
        _control.WriteUInt16(Protocol.Version);
        _control.WriteString(Weft.Core.EngineVersion.Text);
        _control.WriteString(_gameVersion);
        _ = _serverConnection.SendBytes(_control.Span, reliable: true, Protocol.LaneControl);
    }

    private void ClientMessage(byte[] bytes, int lane)
    {
        var reader = new WireReader(bytes);
        byte type = reader.ReadByte();
        if (lane == Protocol.LaneControl)
        {
            switch (type)
            {
                case Protocol.MessageGoodbye:
                    ServerEnded(reader.ReadString(GoodbyeBytes));
                    return;
                case Protocol.MessageWelcome when !_welcomed:
                    Welcome(ref reader);
                    return;
                case Protocol.MessageComponents when _welcomed:
                    _processedControl++;
                    ReadComponentTable(ref reader);
                    _ackDue = true;
                    return;
                case Protocol.MessageSpawn when _welcomed:
                    _processedControl++;
                    ReadSpawn(ref reader);
                    _ackDue = true;
                    return;
                case Protocol.MessageDespawn when _welcomed:
                    _processedControl++;
                    ReadDespawn(ref reader);
                    _ackDue = true;
                    return;
                case Protocol.MessageCall when _welcomed:
                    ReceiveCall(ref reader, null, _clientContext);
                    return;
                case Protocol.MessageCorrection when _welcomed:
                    ReadCorrection(ref reader);
                    return;
            }
        }
        else if (lane == Protocol.LaneSnapshot && type == Protocol.MessageSnapshot && _welcomed)
        {
            ReadSnapshot(ref reader, bytes.Length);
        }
        else if (lane == Protocol.LaneSnapshot && type == Protocol.MessageOwnerAck && _welcomed)
        {
            ReadOwnerAck(ref reader);
        }
        else if (lane == Protocol.LaneCall && type == Protocol.MessageCall && _welcomed)
        {
            ReceiveCall(ref reader, null, _clientContext);
        }
    }

    private void Welcome(ref WireReader reader)
    {
        ushort protocol = reader.ReadUInt16();
        if (protocol != Protocol.Version)
        {
            throw new WireFormatException("the server answered with another protocol version");
        }

        _clientNumber = reader.ReadUInt16();
        _serverTickRate = Math.Clamp((int)reader.ReadUInt16(), 1, 120);
        _tickRate = _serverTickRate;
        uint tick = reader.ReadUInt32();
        _latestTick = tick;
        _latestTickTime = tick / (double)_serverTickRate;
        _welcomed = true;
        _serverPeer!.Number = 0;
        Joined.Emit(_serverPeer);
    }

    private void ReadComponentTable(ref WireReader reader)
    {
        uint first = reader.ReadVarUInt32();
        int count = reader.ReadCount(6);
        for (int i = 0; i < count; i++)
        {
            string name = reader.ReadString(Protocol.MaxComponentNameBytes);
            uint hash = reader.ReadUInt32();
            byte flags = reader.ReadByte();
            _clientComponents[(int)(first + i)] = new ClientComponent(name, hash) { OwnerWritable = (flags & Protocol.ComponentOwnerWritable) != 0 };
        }
    }

    private ClientComponent? ResolveComponent(int wireId)
    {
        if (!_clientComponents.TryGetValue(wireId, out ClientComponent? component) || component.Mismatched)
        {
            return null;
        }

        if (component.Info is not null)
        {
            return component;
        }

        Entity id = _world.FindComponent(component.Name);
        ComponentInfo? info = id.IsNull ? null : _world.GetComponentInfo(id);
        if (info is null && TypeRegistry.FindComponent(component.Name) is { } registered)
        {
            info = registered;
            id = _world.RegisterComponent(registered);
        }

        if (info is null)
        {
            return null; // the component may be defined by a script that has not run yet: asked again next time
        }

        if (ComponentCodec.LayoutHash(info) != component.Hash)
        {
            component.Mismatched = true;
            Log.Warn("Replication", $"The component {component.Name} is not the same here as on the server (other fields): it is not replicated.");
            return null;
        }

        component.Info = info;
        component.Id = id;
        return component;
    }

    private void ReadSpawn(ref WireReader reader)
    {
        uint netId = reader.ReadVarUInt32();
        uint parentNetId = reader.ReadVarUInt32();
        byte flags = reader.ReadByte();
        string name = reader.ReadString(Protocol.MaxEntityNameBytes);
        string prefab = (flags & Protocol.SpawnHasPrefab) != 0 ? reader.ReadString(Protocol.MaxPrefabBytes) : "";
        if (netId == 0 || _clientByNetId.ContainsKey(netId))
        {
            return;
        }

        Entity parent = parentNetId != 0 && _clientByNetId.TryGetValue(parentNetId, out ClientEntity? parentKnown) && _world.IsAlive(parentKnown.Entity) ? parentKnown.Entity : default;
        Entity entity = default;
        bool created = true;
        if (name.Length > 0 && _world.FindChild(parent.IsNull ? null : parent, name) is { } found && _world.IsAlive(found) && !_clientByEntity.ContainsKey(found) && IsWaitingForServer(found)
            && (prefab.Length == 0 || _world.PrefabOf(found) == prefab))
        {
            // A scene (or the prefab of its parent) has the same entity under the same name: the spawn names it.
            entity = found;
            created = false;
        }
        else if (_sceneCopies.Remove(netId, out XmlNode? copy))
        {
            // It was in the scene and out of reach until now: it comes back with what the server does not send.
            try
            {
                entity = _world.LoadScene(copy, parent)[0];
                created = false;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Warn("Replication", $"The scene's entity {name} could not be made again ({e.Message}): it is made as one that the scene does not have.");
            }
        }

        if (entity.IsNull && prefab.Length > 0)
        {
            try
            {
                entity = _world.Instantiate(prefab, parent);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log.Warn("Replication", $"The prefab {prefab} of a spawned entity could not be made here ({e.Message}): a bare entity stands in.");
            }
        }

        if (entity.IsNull)
        {
            entity = _world.CreateUniqueEntity(name.Length > 0 ? name : null, parent.IsNull ? null : parent);
        }

        _world.Ensure<Replicated>(entity).NetId = netId;
        var known = new ClientEntity(netId, entity, created);
        _clientByNetId[netId] = known;
        _clientByEntity[entity] = known;
        FillReferences(known);
        if (_serverPeer is not null)
        {
            _serverPeer.EntityCount = _clientByNetId.Count;
        }

        Spawned.Emit(entity);
    }

    // An entity that the client has already and the server may mean: it carries Replicated (a scene or a prefab put it there; the net id it may hold is from a session that is over), or it is made by a prefab instance.
    private bool IsWaitingForServer(Entity entity) => _world.Has<Replicated>(entity) || _world.IsPrefabMember(entity);

    private void ReadDespawn(ref WireReader reader)
    {
        uint netId = reader.ReadVarUInt32();
        if (!_clientByNetId.Remove(netId, out ClientEntity? known))
        {
            return;
        }

        _ = _clientByEntity.Remove(known.Entity);
        _ = _bodies.Remove(known.Entity);
        foreach (int wireId in known.References.Keys)
        {
            ForgetReferences(known, wireId);
        }

        if (_world.IsAlive(known.Entity))
        {
            LetGoOfReplicated(known.Entity);
            if (!known.Created)
            {
                _sceneCopies[netId] = _world.SaveSceneDocument([known.Entity]);
            }

            Despawned.Emit(known.Entity);
            if (_world.IsAlive(known.Entity))
            {
                _world.Destroy(known.Entity);
            }
        }

        if (_serverPeer is not null)
        {
            _serverPeer.EntityCount = _clientByNetId.Count;
        }
    }

    // The server ends what is on an entity before the entity. What is still on it stays, then: it was taken off (which a snapshot tells a moment later), and must not go with it.
    private void LetGoOfReplicated(Entity entity)
    {
        foreach (Entity child in _world.Children(entity))
        {
            if (_clientByEntity.ContainsKey(child))
            {
                _world.Reparent(child, null, keepWorldTransform: true);
            }
            else
            {
                LetGoOfReplicated(child);
            }
        }
    }

    // ---- References ---------------------------------------------------------------------------------------------------------------------

    // A field may name an entity that this client does not have (yet, or for now: it is out of reach). What the component said is kept, for when the entity comes.
    private void KeepReferences(ClientEntity known, int wireId, ReadOnlySpan<byte> data, List<uint> named)
    {
        ForgetReferences(known, wireId);
        if (named.Count == 0)
        {
            return;
        }

        known.References[wireId] = (data.ToArray(), [.. named]);
        foreach (uint netId in named)
        {
            if (!_namedBy.TryGetValue(netId, out HashSet<(ClientEntity, int)>? holders))
            {
                _namedBy[netId] = holders = [];
            }

            _ = holders.Add((known, wireId));
        }
    }

    private void ForgetReferences(ClientEntity known, int wireId)
    {
        if (!known.References.Remove(wireId, out (byte[] Data, uint[] Named) kept))
        {
            return;
        }

        foreach (uint netId in kept.Named)
        {
            if (_namedBy.TryGetValue(netId, out HashSet<(ClientEntity, int)>? holders) && holders.Remove((known, wireId)) && holders.Count == 0)
            {
                _ = _namedBy.Remove(netId);
            }
        }
    }

    // The entity came: the fields that name it, and hold nothing (or what it was before it went), hold it now.
    private void FillReferences(ClientEntity arrived)
    {
        if (!_namedBy.TryGetValue(arrived.NetId, out HashSet<(ClientEntity Holder, int WireId)>? holders))
        {
            return;
        }

        foreach ((ClientEntity holder, int wireId) in holders)
        {
            if (!_world.IsAlive(holder.Entity) || ResolveComponent(wireId) is not { Info: { } info } component || !_world.Has(holder.Entity, component.Id))
            {
                continue;
            }

            byte[] said = new byte[info.Size];
            byte[] value = new ReadOnlySpan<byte>(_world.GetPointer(holder.Entity, component.Id), info.Size).ToArray();
            bool filled = false;
            fixed (byte* p = said)
            {
                ComponentCodec.Decode(info, holder.References[wireId].Data, p, _clientContext);
            }

            foreach (FieldDef field in ComponentCodec.WireFields(info))
            {
                if (field.Kind == FieldKind.Entity && BitConverter.ToUInt64(said, field.Offset) == arrived.Entity.Id && !_world.IsAlive(new Entity(BitConverter.ToUInt64(value, field.Offset))))
                {
                    filled |= BitConverter.TryWriteBytes(value.AsSpan(field.Offset), arrived.Entity.Id);
                }
            }

            if (filled)
            {
                fixed (byte* p = value)
                {
                    _world.SetPointer(holder.Entity, component.Id, info.Size, p);
                }
            }
        }
    }

    // ---- Snapshots ---------------------------------------------------------------------------------------------------------------------

    private readonly record struct ParsedComponent(int WireId, int Start, int Length);

    private readonly record struct ParsedRecord(uint NetId, bool HasParent, uint Parent, bool Predicted, uint InputTick, List<ParsedComponent> Changed, List<int> Removed);

    private void ReadSnapshot(ref WireReader reader, int size)
    {
        uint sequence = reader.ReadUInt32();
        uint tick = reader.ReadUInt32();
        int count = reader.ReadCount(4);

        // Read the whole packet before anything of it is used: a damaged one is dropped as a whole.
        var records = new List<ParsedRecord>(count);
        ReadOnlySpan<byte> rest = reader.ReadBytes(reader.Remaining);
        var body = new WireReader(rest);
        for (int i = 0; i < count; i++)
        {
            uint netId = body.ReadVarUInt32();
            byte flags = body.ReadByte();
            bool hasParent = (flags & Protocol.RecordHasParent) != 0;
            uint parent = hasParent ? body.ReadVarUInt32() : 0;
            bool predicted = (flags & Protocol.RecordPredicted) != 0;
            uint inputTick = predicted ? body.ReadVarUInt32() : 0;
            int changed = body.ReadCount(2);
            var components = new List<ParsedComponent>(changed);
            for (int c = 0; c < changed; c++)
            {
                int wireId = (int)body.ReadVarUInt32();
                int length = (int)body.ReadVarUInt32();
                int start = body.Position;
                _ = body.ReadBytes(length);
                components.Add(new ParsedComponent(wireId, start, length));
            }

            int removedCount = body.ReadCount(1);
            var removed = new List<int>(removedCount);
            for (int r = 0; r < removedCount; r++)
            {
                removed.Add((int)body.ReadVarUInt32());
            }

            records.Add(new ParsedRecord(netId, hasParent, parent, predicted, inputTick, components, removed));
        }

        _ackDue = true;
        NoteSequence(sequence);
        double tickTime = tick / (double)_serverTickRate;
        if (tick > _latestTick)
        {
            _latestTick = tick;
            _latestTickTime = tickTime;
        }

        // The server's clock, as this client's clock reads: a snapshot that came sooner than the estimate says moves the estimate up at once, a later one pulls it down slowly.
        double sample = tickTime - _clock;
        if (!_haveClock)
        {
            _clockOffset = sample;
            _haveClock = true;
        }
        else if (sample > _clockOffset)
        {
            _clockOffset = sample;
        }
        else
        {
            _clockOffset += (sample - _clockOffset) * 0.02;
        }

        _serverPeer?.Count(size);
        if (_serverPeer is not null)
        {
            _serverPeer.SnapshotBytes = size;
        }

        if (_serverPeer is not null)
        {
            _serverPeer.TotalSnapshotBytes += size;
        }

        foreach (ParsedRecord record in records)
        {
            ApplyRecord(record, tick, tickTime, rest);
        }
    }

    private void NoteSequence(uint sequence)
    {
        if (sequence > _highestSequence)
        {
            uint shift = sequence - _highestSequence;
            if (_highestSequence == 0 || shift > Protocol.AckWindow)
            {
                _sequenceBits = 0;
            }
            else
            {
                _sequenceBits = (shift >= 32 ? 0 : _sequenceBits << (int)shift) | (1u << (int)(shift - 1));
            }

            _highestSequence = sequence;
        }
        else if (sequence < _highestSequence)
        {
            uint behind = _highestSequence - sequence;
            if (behind <= Protocol.AckWindow)
            {
                _sequenceBits |= 1u << (int)(behind - 1);
            }
        }
    }

    private void ApplyRecord(ParsedRecord record, long tick, double tickTime, ReadOnlySpan<byte> data)
    {
        if (!_clientByNetId.TryGetValue(record.NetId, out ClientEntity? known) || !_world.IsAlive(known.Entity) || tick <= known.LastTick)
        {
            return;
        }

        bool first = known.LastTick < 0;
        known.LastTick = tick;

        // The placement options come first: they decide where a placement in this record goes.
        bool wasMine = OwnedHere(known);
        foreach (ParsedComponent parsed in record.Changed)
        {
            if (ResolveComponent(parsed.WireId) is { Info.ClrType: { } type } component && type == typeof(Replicated))
            {
                Replicated value = default;
                try
                {
                    ComponentCodec.Decode(component.Info!, data.Slice(parsed.Start, parsed.Length), (byte*)&value, _clientContext);
                    known.NoInterpolation = value.NoInterpolation;
                    if (value.Owner != known.Owner)
                    {
                        known.Owner = value.Owner;
                        known.Owned.Clear();
                        StopPredicting(known);
                    }
                }
                catch (WireFormatException problem)
                {
                    Damaged("component", problem, _serverPeer);
                }
            }
        }

        // What this client predicts is not applied as it comes: it is kept, and the entity goes back to it and runs on from there (Reconcile).
        bool predicted = record.Predicted && PredictedHere(known);
        if (predicted)
        {
            if (!known.Predicted)
            {
                known.Predicted = true;
                known.Reconciled = false;
                known.Placements.Clear();
            }

            foreach (ParsedComponent parsed in record.Changed)
            {
                known.Authority[parsed.WireId] = data.Slice(parsed.Start, parsed.Length).ToArray();
            }

            foreach (int wireId in record.Removed)
            {
                _ = known.Authority.Remove(wireId);
                ForgetReferences(known, wireId);
                if (ResolveComponent(wireId) is { } gone)
                {
                    _world.Remove(known.Entity, gone.Id);
                }
            }

            known.AuthorityInput = record.InputTick;
            known.AuthorityDirty = true;
            if (record.HasParent)
            {
                _pending.Enqueue(new PendingUpdate(tick, known, 0, null, true, record.Parent), (tick, _pendingOrder++));
            }

            return;
        }

        StopPredicting(known);

        // An entity that just became this client's starts from the newest placement the server sent, not the one being shown, which is a moment old.
        bool takeOver = !wasMine && OwnedHere(known);
        if (takeOver && !first && OwnedTransform && known.Placements.Sample(known.Placements.LastTime, _latestTickTime, out Transform newest))
        {
            ShowPlacement(known.Entity, in newest);
            known.Placements.Clear();
        }

        foreach (ParsedComponent parsed in record.Changed)
        {
            ClientComponent? component = ResolveComponent(parsed.WireId);
            if (component is null)
            {
                if (_clientComponents.TryGetValue(parsed.WireId, out ClientComponent? unknown) && !unknown.Mismatched)
                {
                    known.Unresolved[parsed.WireId] = data.Slice(parsed.Start, parsed.Length).ToArray();
                    _ = _unresolved.Add(parsed.WireId);
                }

                continue;
            }

            _ = known.Unresolved.Remove(parsed.WireId);

            // What this client owns it decides itself: after the entity's first news, the server's copy of it is not applied (a correction is a message of its own).
            bool mine = component.OwnerWritable && OwnedHere(known);
            if (mine && !first && !takeOver)
            {
                continue;
            }

            ReadOnlySpan<byte> payload = data.Slice(parsed.Start, parsed.Length);
            bool isPlacement = component.Info!.ClrType == typeof(Transform);
            if (isPlacement && !known.NoInterpolation && !mine)
            {
                try
                {
                    Transform placement = default;
                    ComponentCodec.Decode(component.Info, payload, (byte*)&placement, _clientContext);
                    if (IsSound(ref placement))
                    {
                        known.Placements.Add(tickTime, placement);
                    }
                }
                catch (WireFormatException problem)
                {
                    Damaged("component", problem, _serverPeer);
                }

                continue;
            }

            if (first || mine)
            {
                ApplyComponent(known, parsed.WireId, component, payload);
            }
            else
            {
                _pending.Enqueue(new PendingUpdate(tick, known, parsed.WireId, payload.ToArray(), false, 0), (tick, _pendingOrder++));
            }
        }

        foreach (int wireId in record.Removed)
        {
            _ = known.Unresolved.Remove(wireId);
            _pending.Enqueue(new PendingUpdate(tick, known, wireId, null, false, 0), (tick, _pendingOrder++));
        }

        if (record.HasParent)
        {
            _pending.Enqueue(new PendingUpdate(tick, known, 0, null, true, record.Parent), (tick, _pendingOrder++));
        }
    }

    private void StopPredicting(ClientEntity known)
    {
        if (known.Predicted)
        {
            known.Predicted = false;
            known.AuthorityDirty = false;
            known.Authority.Clear();
            _ = _bodies.Remove(known.Entity);
        }
    }

    private void ApplyComponent(ClientEntity known, int wireId, ClientComponent component, ReadOnlySpan<byte> payload)
    {
        ComponentInfo info = component.Info!;
        try
        {
            if (info.IsTag)
            {
                _world.Add(known.Entity, component.Id);
                return;
            }

            byte[] value = new byte[info.Size];
            if (info.IsBehaviour)
            {
                // Only the replicated properties travel, over what the entity has; an entity that lacks the behaviour here (it was not made from the same prefab or scene) is left alone.
                if (!_world.Has(known.Entity, component.Id))
                {
                    return;
                }

                new ReadOnlySpan<byte>(_world.GetPointer(known.Entity, component.Id), info.Size).CopyTo(value);
            }

            fixed (byte* p = value)
            {
                List<uint> named = [];
                _clientContext.Named = named;
                ComponentCodec.Decode(info, payload, p, _clientContext);
                KeepReferences(known, wireId, payload, named);
                if (info.ClrType == typeof(Replicated))
                {
                    ((Replicated*)p)->NetId = known.NetId; // the entity's number is the server's and never changes here
                }

                _world.SetPointer(known.Entity, component.Id, info.Size, p);
            }
        }
        catch (WireFormatException problem)
        {
            Damaged("component", problem, _serverPeer);
        }
        finally
        {
            _clientContext.Named = null;
        }
    }

    private void ApplyPending(PendingUpdate update)
    {
        ClientEntity known = update.Known;
        if (!_world.IsAlive(known.Entity) || !ReferenceEquals(_clientByNetId.GetValueOrDefault(known.NetId), known))
        {
            return; // it left, and may have come back as another copy
        }

        if (update.IsParent)
        {
            Entity parent = update.Parent != 0 && _clientByNetId.TryGetValue(update.Parent, out ClientEntity? parentKnown) && _world.IsAlive(parentKnown.Entity) ? parentKnown.Entity : default;
            if (_world.GetParent(known.Entity) != parent && (parent.IsNull || _world.ReparentProblem(known.Entity, parent) is null))
            {
                _world.Reparent(known.Entity, parent.IsNull ? null : parent);
            }

            return;
        }

        ClientComponent? component = ResolveComponent(update.WireId);
        if (component is null || known.Predicted)
        {
            return;
        }

        if (update.Data is null)
        {
            ForgetReferences(known, update.WireId);
            _world.Remove(known.Entity, component.Id);
            return;
        }

        if (component.OwnerWritable && OwnedHere(known))
        {
            return; // news from before the entity was this client's
        }

        ApplyComponent(known, update.WireId, component, update.Data);
    }

    // Components that came before this program had them, and that it has now.
    private void ApplyUnresolved()
    {
        foreach (int wireId in _unresolved.ToArray())
        {
            ClientComponent? component = ResolveComponent(wireId);
            if (component is null && _clientComponents.TryGetValue(wireId, out ClientComponent? unknown) && !unknown.Mismatched)
            {
                continue;
            }

            _ = _unresolved.Remove(wireId);
            foreach (ClientEntity known in _clientByNetId.Values)
            {
                if (known.Unresolved.Remove(wireId, out byte[]? data) && component is not null && _world.IsAlive(known.Entity))
                {
                    ApplyComponent(known, wireId, component, data);
                }
            }
        }
    }

    // ---- The frame -----------------------------------------------------------------------------------------------------------------------

    // Whether the server lets owners move their entities.
    private bool OwnedTransform => _clientComponents.Values.Any(static component => component is { OwnerWritable: true, Name: nameof(Transform) });

    private void ClientReceiveFrame(double dt)
    {
        if (_mode != Mode.Client)
        {
            return;
        }

        _clock += dt;
        _serverPeer?.Advance(dt);
        if (_ackDue && _serverConnection is { State: NetState.Connected } connection && _welcomed)
        {
            _ackDue = false;
            _ack.Clear();
            _ack.WriteByte(Protocol.MessageAck);
            _ack.WriteUInt32(_highestSequence);
            _ack.WriteUInt32(_sequenceBits);
            _ack.WriteUInt32(_processedControl);
            _ = connection.SendBytes(_ack.Span, reliable: false, Protocol.LaneAck);
        }

        if (!_welcomed || !_haveClock)
        {
            return;
        }

        ApplyUnresolved();
        double renderTime = _clock + _clockOffset - _interpolationDelay;
        while (_pending.TryPeek(out PendingUpdate? next, out _) && next.Tick / (double)_serverTickRate <= renderTime)
        {
            _ = _pending.Dequeue();
            ApplyPending(next);
        }

        int session = _session;
        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (known.AuthorityDirty && _world.IsAlive(known.Entity))
            {
                Reconcile(known); // runs the game's step
                if (session != _session)
                {
                    return;
                }
            }
        }

        bool ownedTransform = OwnedTransform;
        double lead = 0;
        int leading = 0;
        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (known.NoInterpolation || known.Predicted || known.Placements.Count == 0 || !_world.IsAlive(known.Entity))
            {
                continue;
            }

            if (ownedTransform && OwnedHere(known))
            {
                known.Placements.Clear();
                continue;
            }

            if (known.Placements.Sample(renderTime, _latestTickTime, out Transform placement))
            {
                ShowPlacement(known.Entity, in placement);
            }

            known.Placements.Trim(renderTime);
            lead += Math.Max(0, known.Placements.LastTime - renderTime);
            leading++;
        }

        if (_serverPeer is not null)
        {
            _serverPeer.InterpolationBufferSeconds = leading == 0 ? 0 : (float)(lead / leading);
        }
    }

    // Writes the placement only when it is not what the entity has: a write wakes the observers of the world.
    private void ShowPlacement(Entity entity, in Transform placement)
    {
        if (_world.TryGet(entity, out Transform current) && current.Position == placement.Position && current.Rotation == placement.Rotation && current.Scale == placement.Scale)
        {
            return;
        }

        _world.Set(entity, in placement);
    }

    /// <summary>The entities the client has of the server, by net id: for tests and tools.</summary>
    internal Entity ClientEntityOf(uint netId) => _clientByNetId.TryGetValue(netId, out ClientEntity? known) ? known.Entity : default;

    /// <summary>The time the client shows the world at, in server seconds (<see cref="ServerTime"/> minus <see cref="InterpolationDelay"/>): for tests and tools.</summary>
    internal double RenderTime => _haveClock ? _clock + _clockOffset - _interpolationDelay : 0;
}
