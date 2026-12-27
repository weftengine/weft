using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

// The traffic from a client to the server: the changes of what it owns, and where it looks.
public sealed unsafe partial class ReplicationSystem
{
    private const double FocusResend = 1.0;

    /// <summary>What a client knows of one component of an entity it owns.</summary>
    private sealed class OwnedSlot
    {
        /// <summary>The bytes of the newest packet that held the component, which packet that is, and when it left.</summary>
        public byte[]? Sent { get; set; }

        public uint SentSequence { get; set; }

        public long SentTick { get; set; }

        /// <summary>The newest packet with the component that the server confirmed: when it is the newest that was sent, the server has <see cref="Sent"/>.</summary>
        public uint AckedSequence { get; set; }
    }

    private struct OwnerPacket
    {
        public uint Sequence;
        public bool Confirmed;
        public (uint NetId, int WireId)[] Entries;
    }

    private readonly OwnerPacket[] _ownerHistory = new OwnerPacket[Protocol.HistorySize];
    private readonly WireWriter _ownerBody = new(512);
    private readonly WireWriter _ownerPacket = new(512);
    private readonly WireWriter _ownerScratch = new(128);
    private readonly List<(uint NetId, int WireId, byte[] Data)> _ownerEntries = [];
    private uint _ownerSequence;
    private long _ownerTick;
    private double _ownerAccumulator;
    private Double3 _focusPoint;
    private bool _hasFocusPoint;
    private bool _focusDirty;
    private double _focusAge;

    /// <summary>
    /// On a client that owns nothing, says where it looks: an entity with a <c>Relevance</c> is only sent to it within that distance of the point, and the nearer entities go first. A client that owns an entity is
    /// judged from that entity instead. Does nothing on a server.
    /// </summary>
    [Method]
    public void SetFocus(Double3 position)
    {
        if (_mode == Mode.Server || (_hasFocusPoint && _focusPoint == position))
        {
            return;
        }

        _focusPoint = position;
        _hasFocusPoint = true;
        _focusDirty = true;
    }

    private void ResetOwnerState()
    {
        Array.Clear(_ownerHistory);
        _ownerSequence = 0;
        _ownerTick = 0;
        _ownerAccumulator = 0;
        _focusDirty = _hasFocusPoint;
        _focusAge = 0;
    }

    private bool OwnedHere(ClientEntity known) => _clientNumber != 0 && known.Owner == _clientNumber;

    // Once a server tick: the components of the owned entities that differ from what the server is known to have.
    private void ClientSend(float dt)
    {
        if (!_welcomed || _serverConnection is not { State: NetState.Connected } connection)
        {
            return;
        }

        double step = 1.0 / _serverTickRate;
        _ownerAccumulator += dt;
        _focusAge += dt;
        if (_ownerAccumulator < step)
        {
            return;
        }

        _ownerAccumulator = Math.Min(_ownerAccumulator - step, step);
        _ownerTick++;

        if (_hasFocusPoint && (_focusDirty || _focusAge >= FocusResend))
        {
            _focusDirty = false;
            _focusAge = 0;
            _ownerPacket.Clear();
            _ownerPacket.WriteByte(Protocol.MessageFocus);
            _ownerPacket.WriteDouble(_focusPoint.X);
            _ownerPacket.WriteDouble(_focusPoint.Y);
            _ownerPacket.WriteDouble(_focusPoint.Z);
            _ = connection.SendBytes(_ownerPacket.Span, reliable: false, Protocol.LaneOwner);
        }

        long resend = Math.Max(3, (long)Math.Ceiling(Math.Max(0, connection.Ping) / 1000.0 * _serverTickRate * 1.5) + 2);
        _ownerBody.Clear();
        _ownerEntries.Clear();
        int entities = 0;
        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (!OwnedHere(known) || !_world.IsAlive(known.Entity) || Simulates(known.Entity))
            {
                continue;
            }

            int first = _ownerEntries.Count;
            foreach (int wireId in _clientComponents.Keys)
            {
                ClientComponent? component = ResolveComponent(wireId);
                if (component is not { OwnerWritable: true } || !_world.Has(known.Entity, component.Id))
                {
                    continue;
                }

                _ownerScratch.Clear();
                if (component.Info!.IsTag)
                {
                    continue;
                }

                ComponentCodec.Encode(component.Info, _world.GetPointer(known.Entity, component.Id), _ownerScratch, _clientContext);
                if (!known.Owned.TryGetValue(wireId, out OwnedSlot? slot))
                {
                    known.Owned[wireId] = slot = new OwnedSlot();
                }

                if (slot.Sent is not null && _ownerScratch.Span.SequenceEqual(slot.Sent) && (slot.AckedSequence >= slot.SentSequence || _ownerTick - slot.SentTick < resend))
                {
                    continue; // the server has it, or it is on its way
                }

                byte[] data = _ownerScratch.ToArray();
                slot.Sent = data;
                slot.SentSequence = _ownerSequence + 1;
                slot.SentTick = _ownerTick;
                _ownerEntries.Add((known.NetId, wireId, data));
            }

            if (_ownerEntries.Count == first)
            {
                continue;
            }

            entities++;
            _ownerBody.WriteVarUInt(known.NetId);
            _ownerBody.WriteVarUInt((uint)(_ownerEntries.Count - first));
            for (int i = first; i < _ownerEntries.Count; i++)
            {
                _ownerBody.WriteVarUInt((uint)_ownerEntries[i].WireId);
                _ownerBody.WriteVarUInt((uint)_ownerEntries[i].Data.Length);
                _ownerBody.WriteBytes(_ownerEntries[i].Data);
            }
        }

        if (entities == 0)
        {
            return;
        }

        uint sequence = ++_ownerSequence;
        _ownerPacket.Clear();
        _ownerPacket.WriteByte(Protocol.MessageOwnerState);
        _ownerPacket.WriteUInt32(sequence);
        _ownerPacket.WriteVarUInt((uint)entities);
        _ownerPacket.WriteBytes(_ownerBody.Span);
        _ownerHistory[sequence % Protocol.HistorySize] = new OwnerPacket { Sequence = sequence, Entries = [.. _ownerEntries.Select(static entry => (entry.NetId, entry.WireId))] };
        _ = connection.SendBytes(_ownerPacket.Span, reliable: false, Protocol.LaneOwner);
    }

    private void ReadOwnerAck(ref WireReader reader)
    {
        uint latest = reader.ReadUInt32();
        uint bits = reader.ReadUInt32();
        ConfirmOwner(latest);
        for (int i = 0; i < Protocol.AckWindow; i++)
        {
            if ((bits & (1u << i)) != 0 && latest > (uint)i + 1)
            {
                ConfirmOwner(latest - (uint)i - 1);
            }
        }
    }

    private void ConfirmOwner(uint sequence)
    {
        ref OwnerPacket packet = ref _ownerHistory[sequence % Protocol.HistorySize];
        if (packet.Sequence != sequence || packet.Confirmed || packet.Entries is null)
        {
            return;
        }

        packet.Confirmed = true;
        foreach ((uint netId, int wireId) in packet.Entries)
        {
            if (_clientByNetId.TryGetValue(netId, out ClientEntity? known) && known.Owned.TryGetValue(wireId, out OwnedSlot? slot))
            {
                slot.AckedSequence = Math.Max(slot.AckedSequence, sequence);
            }
        }
    }

    // The server did not take what this client had: its value is the one now.
    private void ReadCorrection(ref WireReader reader)
    {
        uint netId = reader.ReadVarUInt32();
        int wireId = (int)reader.ReadVarUInt32();
        byte[] data = reader.ReadBytes(reader.ReadCount(1)).ToArray();
        if (!_clientByNetId.TryGetValue(netId, out ClientEntity? known) || !_world.IsAlive(known.Entity) || ResolveComponent(wireId) is not { } component)
        {
            return;
        }

        ApplyComponent(known, wireId, component, data);
        known.Placements.Clear();
        if (!known.Owned.TryGetValue(wireId, out OwnedSlot? slot))
        {
            known.Owned[wireId] = slot = new OwnedSlot();
        }

        slot.Sent = data;
        slot.SentSequence = _ownerSequence; // what was sent before is not what the server has
        slot.AckedSequence = _ownerSequence;
    }

    // ---- The server's side -------------------------------------------------------------------------------------------------------

    private readonly record struct OwnerChangeEntry(uint NetId, int WireId, byte[] Data);

    private const double OwnerCreditMost = 60;

    private void ReadOwnerState(ServerConn conn, ref WireReader reader)
    {
        if (conn.OwnerCredit < 1)
        {
            return; // far more than one each tick. It is not confirmed, so a client that means it sends the changes again
        }

        conn.OwnerCredit--;
        uint sequence = reader.ReadUInt32();
        int entities = reader.ReadCount(2);
        var changes = new List<OwnerChangeEntry>();
        var named = new HashSet<(uint NetId, int WireId)>();
        for (int e = 0; e < entities; e++)
        {
            uint netId = reader.ReadVarUInt32();
            int count = reader.ReadCount(2);
            for (int c = 0; c < count; c++)
            {
                int wireId = (int)reader.ReadVarUInt32();
                if (!named.Add((netId, wireId)))
                {
                    throw new WireFormatException("an owner's packet has a component of an entity twice");
                }

                changes.Add(new OwnerChangeEntry(netId, wireId, reader.ReadBytes(reader.ReadCount(1)).ToArray()));
            }
        }

        if (sequence <= conn.OwnerHighest)
        {
            return; // a newer packet was applied already. This one is not confirmed, so the owner sends what it still says again
        }

        NoteOwnerSequence(conn, sequence);
        conn.OwnerAckDue = true;

        foreach (OwnerChangeEntry change in changes)
        {
            ApplyOwnerChange(conn, change);
        }
    }

    private static void NoteOwnerSequence(ServerConn conn, uint sequence)
    {
        uint shift = sequence - conn.OwnerHighest;
        conn.OwnerBits = conn.OwnerHighest == 0 || shift > Protocol.AckWindow ? 0 : (shift >= 32 ? 0 : conn.OwnerBits << (int)shift) | (1u << (int)(shift - 1));
        conn.OwnerHighest = sequence;
    }

    private void ApplyOwnerChange(ServerConn conn, in OwnerChangeEntry change)
    {
        // Only what the connection owns now, and only the components an owner may change: everything else is dropped without a word (an owner that just lost the entity is not cheating).
        if (!_byNetId.TryGetValue(change.NetId, out EntityTrack? track) || change.WireId < 1 || change.WireId > _wireInfos.Count || change.WireId >= track.Slots.Count
            || track.Slots[change.WireId] is not { Present: true, OwnerWritable: true } slot || !_world.IsAlive(track.Entity)
            || !_world.TryGet(track.Entity, out Replicated replicated) || replicated.Owner != conn.Number || !_world.Has(track.Entity, slot.Id) || Simulates(track.Entity))
        {
            return;
        }

        ComponentInfo info = _wireInfos[change.WireId - 1];
        if (info.IsTag)
        {
            return;
        }

        _ownerScratch.Clear();
        ComponentCodec.Encode(info, _world.GetPointer(track.Entity, slot.Id), _ownerScratch, _serverContext!);
        if (_ownerScratch.Span.SequenceEqual(change.Data))
        {
            return; // nothing new
        }

        byte[] value = new ReadOnlySpan<byte>(_world.GetPointer(track.Entity, slot.Id), info.Size).ToArray();
        fixed (byte* p = value)
        {
            ComponentCodec.Decode(info, change.Data, p, _serverContext!);
        }

        if (!IsFinite(info, value))
        {
            return; // a number that is not one (NaN, infinity) is never taken from a client
        }

        if (info.ClrType == typeof(Transform))
        {
            fixed (byte* p = value)
            {
                if (!IsSound(ref *(Transform*)p))
                {
                    return;
                }
            }
        }

        bool taken = true;
        if (OwnerChange is { } judge)
        {
            var values = new ScriptRecord();
            fixed (byte* p = value)
            {
                foreach (FieldDef field in ComponentCodec.WireFields(info))
                {
                    _ = values.With(field.Name, FieldAccess.Read(p, field));
                }
            }

            try
            {
                taken = judge(conn.Peer!, track.Entity, info.Name, values);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Core.Logging.Log.Error("Replication", $"on_owner_change failed: {e.Message}");
                taken = false;
            }
        }

        if (!_world.IsAlive(track.Entity) || !_world.Has(track.Entity, slot.Id))
        {
            return; // the judge destroyed it
        }

        if (taken)
        {
            fixed (byte* p = value)
            {
                _world.SetPointer(track.Entity, slot.Id, info.Size, p);
            }
        }
        else
        {
            SendCorrection(conn, track, slot.Id, info, change.WireId);
        }
    }

    private const double FarthestPosition = 1e9; // metres
    private const float LargestScale = 1e6f;

    /// <summary>
    /// Whether a transform that arrived is one the world can have: every number is one, the position is within a million kilometres and the scale within a million. A rotation that is not of unit length is made so
    /// (one of no length is no rotation): what follows the transform, such as a kinematic body, takes it as it is.
    /// </summary>
    internal static bool IsSound(ref Transform transform)
    {
        Double3 p = transform.Position;
        System.Numerics.Vector3 s = transform.Scale;
        float length = transform.Rotation.Length();
        if (!(Math.Abs(p.X) <= FarthestPosition && Math.Abs(p.Y) <= FarthestPosition && Math.Abs(p.Z) <= FarthestPosition)
            || !(Math.Abs(s.X) <= LargestScale && Math.Abs(s.Y) <= LargestScale && Math.Abs(s.Z) <= LargestScale) || !float.IsFinite(length))
        {
            return false;
        }

        if (Math.Abs(length - 1) > 1e-3f)
        {
            transform.Rotation = length > 1e-6f ? System.Numerics.Quaternion.Normalize(transform.Rotation) : System.Numerics.Quaternion.Identity;
        }

        return true;
    }

    private static bool IsFinite(ComponentInfo info, byte[] value)
    {
        fixed (byte* p = value)
        {
            foreach (FieldDef field in ComponentCodec.WireFields(info))
            {
                byte* at = p + field.Offset;
                bool finite = field.Kind switch
                {
                    FieldKind.Float32 => float.IsFinite(*(float*)at),
                    FieldKind.Float64 => double.IsFinite(*(double*)at),
                    FieldKind.Vector3 => float.IsFinite(((float*)at)[0]) && float.IsFinite(((float*)at)[1]) && float.IsFinite(((float*)at)[2]),
                    FieldKind.Quaternion => float.IsFinite(((float*)at)[0]) && float.IsFinite(((float*)at)[1]) && float.IsFinite(((float*)at)[2]) && float.IsFinite(((float*)at)[3]),
                    FieldKind.Double3 => double.IsFinite(((double*)at)[0]) && double.IsFinite(((double*)at)[1]) && double.IsFinite(((double*)at)[2]),
                    _ => true,
                };
                if (!finite)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void SendCorrection(ServerConn conn, EntityTrack track, Entity component, ComponentInfo info, int wireId)
    {
        _ownerScratch.Clear();
        ComponentCodec.Encode(info, _world.GetPointer(track.Entity, component), _ownerScratch, _serverContext!);
        _control.Clear();
        _control.WriteByte(Protocol.MessageCorrection);
        _control.WriteVarUInt(track.NetId);
        _control.WriteVarUInt((uint)wireId);
        _control.WriteVarUInt((uint)_ownerScratch.Length);
        _control.WriteBytes(_ownerScratch.Span);
        SendReliable(conn, _control.Span);
    }

    private void SendOwnerAck(ServerConn conn)
    {
        if (!conn.OwnerAckDue)
        {
            return;
        }

        conn.OwnerAckDue = false;
        _control.Clear();
        _control.WriteByte(Protocol.MessageOwnerAck);
        _control.WriteUInt32(conn.OwnerHighest);
        _control.WriteUInt32(conn.OwnerBits);
        _ = conn.Connection.SendBytes(_control.Span, reliable: false, Protocol.LaneSnapshot);
    }

    // A connection is gone: what it owned goes back to the server, or goes with it.
    private void ReleaseOwned(int number)
    {
        _scan.Clear();
        _replicatedQuery!.Each(_collect!);
        foreach (Entity entity in _scan.ToArray())
        {
            if (!_world.IsAlive(entity) || !_world.TryGet(entity, out Replicated replicated) || replicated.Owner != number)
            {
                continue;
            }

            if (replicated.DespawnWithOwner)
            {
                _world.Destroy(entity);
            }
            else
            {
                _world.Ensure<Replicated>(entity).Owner = 0;
            }
        }
    }
}
