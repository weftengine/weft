using System;
using System.Collections.Generic;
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

        public InterpolationBuffer Placements { get; } = new();
    }

    /// <summary>A component of the server, as the client resolved it to its own.</summary>
    private sealed class ClientComponent(string name, uint hash)
    {
        public string Name { get; } = name;

        public uint Hash { get; } = hash;

        public ComponentInfo? Info { get; set; }

        public Entity Id { get; set; }

        public bool Mismatched { get; set; }
    }

    /// <summary>News of an entity that is applied when the time it was true at comes (every component but the placement, which is blended).</summary>
    private sealed class PendingUpdate(long tick, uint netId, int wireId, byte[]? data, bool isParent, uint parent)
    {
        public long Tick { get; } = tick;

        public uint NetId { get; } = netId;

        public int WireId { get; } = wireId;

        /// <summary>The component's bytes, or null when the component was removed.</summary>
        public byte[]? Data { get; } = data;

        public bool IsParent { get; } = isParent;

        public uint Parent { get; } = parent;
    }

    private sealed class ClientContext(ReplicationSystem owner) : IWireContext
    {
        public uint NetIdOf(Entity entity) => throw new InvalidOperationException("A client does not write entities.");

        public Entity EntityOf(uint netId) => netId != 0 && owner._clientByNetId.TryGetValue(netId, out ClientEntity? known) ? known.Entity : default;

        public void WriteAsset(WireWriter writer, FieldDef field, uint handle) => throw new InvalidOperationException("A client does not write assets.");

        public uint ReadAsset(ref WireReader reader, FieldDef field)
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
                    if (path.Length == 0 || path.Contains(AssetRef.Separator, StringComparison.Ordinal) || path.StartsWith(AssetUid.Scheme, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new WireFormatException("an asset has a path that cannot be one");
                    }

                    reference = AssetRef.FromPath(path);
                    break;
                default:
                    throw new WireFormatException("an asset is named in a way that is not known");
            }

            return field.AssetType is null ? 0 : owner._world.AssetHandleOf(field.AssetType, reference);
        }
    }

    private readonly Dictionary<uint, ClientEntity> _clientByNetId = [];
    private readonly Dictionary<Entity, ClientEntity> _clientByEntity = [];
    private readonly Dictionary<int, ClientComponent> _clientComponents = [];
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
    }

    private void StopClient()
    {
        _serverConnection?.Close("Left the session.", linger: true);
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
            {
                ReplicationPeer? peer = _serverPeer;
                _serverPeer = null; // the signal gets it alive; it is destroyed after
                EndClient();
                _mode = Mode.Off;
                _events.Clear();
                if (peer is not null)
                {
                    Left.Emit(peer, e.Reason);
                    peer.Destroy();
                }

                break;
            }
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
            }
        }
        else if (lane == Protocol.LaneSnapshot && type == Protocol.MessageSnapshot && _welcomed)
        {
            ReadSnapshot(ref reader, bytes.Length);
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
        int count = reader.ReadCount(5);
        for (int i = 0; i < count; i++)
        {
            string name = reader.ReadString(128);
            uint hash = reader.ReadUInt32();
            _clientComponents[(int)(first + i)] = new ClientComponent(name, hash);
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
        string name = reader.ReadString(256);
        string prefab = (flags & Protocol.SpawnHasPrefab) != 0 ? reader.ReadString(1024) : "";
        if (netId == 0 || _clientByNetId.ContainsKey(netId))
        {
            return;
        }

        Entity parent = parentNetId != 0 && _clientByNetId.TryGetValue(parentNetId, out ClientEntity? parentKnown) && _world.IsAlive(parentKnown.Entity) ? parentKnown.Entity : default;
        Entity entity = default;
        bool created = true;
        if (prefab.Length > 0)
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

        if (entity.IsNull && name.Length > 0)
        {
            // A scene (or the prefab of its parent) has the same entity under the same name: the spawn names it.
            Entity? candidate = _world.FindChild(parent.IsNull ? null : parent, name);
            if (candidate is { } found && _world.IsAlive(found) && !_clientByEntity.ContainsKey(found) && IsWaitingForServer(found))
            {
                entity = found;
                created = false;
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
        if (_world.IsAlive(known.Entity))
        {
            Despawned.Emit(known.Entity);
            _world.Destroy(known.Entity);
        }

        if (_serverPeer is not null)
        {
            _serverPeer.EntityCount = _clientByNetId.Count;
        }
    }

    // ---- Snapshots ---------------------------------------------------------------------------------------------------------------------

    private readonly record struct ParsedComponent(int WireId, int Start, int Length);

    private readonly record struct ParsedRecord(uint NetId, bool HasParent, uint Parent, List<ParsedComponent> Changed, List<int> Removed);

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

            records.Add(new ParsedRecord(netId, hasParent, parent, components, removed));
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
        foreach (ParsedComponent parsed in record.Changed)
        {
            if (ResolveComponent(parsed.WireId) is { Info.ClrType: { } type } component && type == typeof(Replicated))
            {
                Replicated value = default;
                try
                {
                    ComponentCodec.Decode(component.Info!, data.Slice(parsed.Start, parsed.Length), (byte*)&value, _clientContext);
                    known.NoInterpolation = value.NoInterpolation;
                }
                catch (WireFormatException problem)
                {
                    Damaged("component", problem, _serverPeer);
                }
            }
        }

        foreach (ParsedComponent parsed in record.Changed)
        {
            ClientComponent? component = ResolveComponent(parsed.WireId);
            if (component is null)
            {
                continue;
            }

            ReadOnlySpan<byte> payload = data.Slice(parsed.Start, parsed.Length);
            bool isPlacement = component.Info!.ClrType == typeof(Transform);
            if (isPlacement && !known.NoInterpolation)
            {
                try
                {
                    Transform placement = default;
                    ComponentCodec.Decode(component.Info, payload, (byte*)&placement, _clientContext);
                    known.Placements.Add(tickTime, placement);
                }
                catch (WireFormatException problem)
                {
                    Damaged("component", problem, _serverPeer);
                }

                continue;
            }

            if (first)
            {
                ApplyComponent(known, component, payload);
            }
            else
            {
                _pending.Enqueue(new PendingUpdate(tick, known.NetId, parsed.WireId, payload.ToArray(), false, 0), (tick, _pendingOrder++));
            }
        }

        foreach (int wireId in record.Removed)
        {
            _pending.Enqueue(new PendingUpdate(tick, known.NetId, wireId, null, false, 0), (tick, _pendingOrder++));
        }

        if (record.HasParent)
        {
            _pending.Enqueue(new PendingUpdate(tick, known.NetId, 0, null, true, record.Parent), (tick, _pendingOrder++));
        }
    }

    private void ApplyComponent(ClientEntity known, ClientComponent component, ReadOnlySpan<byte> payload)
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
            fixed (byte* p = value)
            {
                ComponentCodec.Decode(info, payload, p, _clientContext);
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
    }

    private void ApplyPending(PendingUpdate update)
    {
        if (!_clientByNetId.TryGetValue(update.NetId, out ClientEntity? known) || !_world.IsAlive(known.Entity))
        {
            return;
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
        if (component is null)
        {
            return;
        }

        if (update.Data is null)
        {
            _world.Remove(known.Entity, component.Id);
            return;
        }

        if (component.Info!.ClrType == typeof(Transform))
        {
            ApplyComponent(known, component, update.Data); // a placement that is not blended (it is shown as it arrives)
            return;
        }

        ApplyComponent(known, component, update.Data);
    }

    // ---- The frame -----------------------------------------------------------------------------------------------------------------------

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

        double renderTime = _clock + _clockOffset - _interpolationDelay;
        while (_pending.TryPeek(out PendingUpdate? next, out _) && next.Tick / (double)_serverTickRate <= renderTime)
        {
            _ = _pending.Dequeue();
            ApplyPending(next);
        }

        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (known.NoInterpolation || known.Placements.Count == 0 || !_world.IsAlive(known.Entity))
            {
                continue;
            }

            if (known.Placements.Sample(renderTime, _latestTickTime, out Transform placement))
            {
                ShowPlacement(known.Entity, in placement);
            }

            known.Placements.Trim(renderTime);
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
