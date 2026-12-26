using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>
/// The simulation that prediction runs: the game's step of an entity (in a game, the behaviours that have <c>on_net_tick</c>). The server runs it for every entity that has one with its owner's input, and the
/// owning client runs it for its own as prediction, then again when the server's state arrives.
/// </summary>
public interface INetSimulation
{
    /// <summary>Whether the entity has a step: only such entities are stepped and predicted.</summary>
    bool Simulates(Entity entity);

    /// <summary>One tick of the entity: <paramref name="input"/> is what its owner gave for the tick, <paramref name="dt"/> the fixed length of a tick in seconds.</summary>
    void Simulate(Entity entity, ScriptRecord input, float dt);
}

// Prediction: the inputs of the owners, the step on both sides, the reconciliation of the client with the server and what is shown between and after the steps.
public sealed partial class ReplicationSystem
{
    /// <summary>The most bytes one tick's input may take on the wire.</summary>
    public const int MaxInputBytes = 256;

    /// <summary>The most bytes a string in an input may have.</summary>
    public const int MaxInputStringBytes = 32;

    private const int InputRedundancy = 6;          // the inputs a packet carries: the newest and the ones before it
    private const int InputHistory = 128;           // the inputs a client keeps to replay (4 s at 30 ticks)
    private const int InputBacklog = 2;             // ticks of input the server lets wait before it applies two a tick
    private const int InputCredit = 6;              // how many ticks of input the server may make up after a stall: never more than real time gave
    private const int InputGap = 30;                // a jump of more ticks than this is not made up
    private const double CorrectionRate = 12.0;     // the visual error of a correction loses e every 1/12 s
    private const double SnapDistance = 2.0;        // a correction larger than this (metres) is shown at once
    private const float SnapAngleCosine = 0.866f;   // and so is one that turns more than 60 degrees (the cosine of half the angle)

    /// <summary>What an entity that is stepped is, and what is shown of it: the last two steps, and on a client the error of a correction that is still being shown.</summary>
    private sealed class SimBody
    {
        public Transform Previous;
        public Transform Current;
        public Transform Shown;
        public Double3 Offset;
        public Quaternion Turn = Quaternion.Identity;
        public bool Started;
    }

    private readonly Dictionary<Entity, SimBody> _bodies = [];
    private readonly List<Entity> _stepping = [];
    private readonly List<Entity> _deadBodies = [];
    private readonly (uint Tick, ScriptRecord Input)[] _inputs = new (uint, ScriptRecord)[InputHistory];
    private readonly WireWriter _inputWriter = new(128);
    private readonly WireWriter _inputPacket = new(1024);
    private readonly ScriptRecord _noInput = new();
    private uint _inputTick;
    private double _inputAccumulator;
    private bool _simulated;
    private bool _inputWarned;

    /// <summary>The step of the entities (in a game, their behaviours' <c>on_net_tick</c>). Null: nothing is stepped or predicted.</summary>
    public INetSimulation? Simulation { get; set; }

    /// <summary>What gives the input of this program's tick (null: an empty one). Scripts use <c>replication:on_input</c>.</summary>
    public Func<ScriptRecord?>? InputProvider { get; set; }

    /// <summary>
    /// Whether what is shown between two ticks is between the last two steps (true), so that 30 ticks a second look smooth at any frame rate. A dedicated server, which shows nothing, sets false.
    /// </summary>
    public bool SmoothSteps { get; set; } = true;

    /// <summary>True while a client runs steps again after the server's state arrived: a step that makes a sound or a call does it only when this is false.</summary>
    [Property]
    public bool IsReplaying { get; private set; }

    /// <summary>
    /// Sets the function that gives the input of each tick: a table of numbers, booleans, vectors and short strings (32 bytes), 256 bytes in all. A client calls it once a tick while it owns an entity that is stepped,
    /// and sends what it returns to the server; the server calls its own for the entities that are its own (<c>Owner</c> 0).
    /// </summary>
    [Method(Name = "on_input")]
    public void OnInput(ScriptFunction provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Func<ScriptRecord?> run = () =>
        {
            Value result = provider.CallForData([]);
            return result.Kind switch
            {
                ValueKind.Nil => null,
                ValueKind.Table when result.ToTable() is ScriptRecord record => record,
                ValueKind.List when result.ToList().Count == 0 => null,
                _ => throw new ValueException("the input is a table with named values"),
            };
        };
        InputProvider = run;
        ScriptScope.OnReload(() =>
        {
            if (ReferenceEquals(InputProvider, run))
            {
                InputProvider = null;
            }
        });
    }

    // ---- Both sides ---------------------------------------------------------------------------------------------------------------

    private void ResetPrediction()
    {
        _bodies.Clear();
        Array.Clear(_inputs);
        _inputTick = 0;
        _inputAccumulator = 0;
        _inputWarned = false;
        IsReplaying = false;
    }

    private ScriptRecord SampleInput(IWireContext context)
    {
        if (InputProvider is null)
        {
            return _noInput;
        }

        try
        {
            ScriptRecord record = InputProvider() ?? _noInput;
            string? problem = InputProblem(record, context, _inputWriter);
            if (problem is null)
            {
                return record;
            }

            WarnInput(problem);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            WarnInput(e.Message);
        }

        return _noInput;
    }

    private void WarnInput(string problem)
    {
        if (!_inputWarned)
        {
            _inputWarned = true;
            Log.Error("Replication", $"on_input: {problem} (an empty input is used)");
        }
    }

    // Why this cannot be an input, or null; writes its wire form to the writer.
    private static string? InputProblem(ScriptRecord record, IWireContext context, WireWriter writer)
    {
        foreach ((string name, Value value) in record.Fields)
        {
            bool fine = value.Kind switch
            {
                ValueKind.Bool or ValueKind.Int => true,
                ValueKind.Float => double.IsFinite(value.ToDouble()),
                ValueKind.Vector3 => float.IsFinite(value.ToVector3().LengthSquared()),
                ValueKind.String => Encoding.UTF8.GetByteCount(value.ToStringValue()) <= MaxInputStringBytes,
                _ => false,
            };
            if (!fine || Encoding.UTF8.GetByteCount(name) > MaxInputStringBytes)
            {
                return $"'{name}' is not a finite number, a boolean, a vector or a string of at most {MaxInputStringBytes} bytes";
            }
        }

        writer.Clear();
        CallCodec.Write(writer, Value.Table(record), context);
        return writer.Length > MaxInputBytes ? $"the input takes more than {MaxInputBytes} bytes" : null;
    }

    private bool Simulates(Entity entity) => Simulation is { } simulation && _world.IsAlive(entity) && simulation.Simulates(entity);

    private void RunStep(Entity entity, ScriptRecord input, int tickRate)
    {
        try
        {
            Simulation!.Simulate(entity, input, 1f / tickRate);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("Replication", $"The step of an entity failed: {e.Message}");
        }
    }

    private SimBody BodyOf(Entity entity)
    {
        if (!_bodies.TryGetValue(entity, out SimBody? body))
        {
            _bodies[entity] = body = new SimBody();
        }

        return body;
    }

    // Takes the placement that was shown back to the one of the last step. A placement something else wrote meanwhile is the truth now.
    private void Unshow(Entity entity, SimBody body)
    {
        if (!_world.TryGet(entity, out Transform actual))
        {
            return;
        }

        if (!body.Started || !Same(in actual, in body.Shown))
        {
            body.Previous = body.Current = body.Shown = actual;
            body.Offset = default;
            body.Turn = Quaternion.Identity;
            body.Started = true;
            return;
        }

        if (!Same(in actual, in body.Current))
        {
            _world.Set(entity, in body.Current);
        }

        body.Shown = body.Current;
    }

    // Shows the entity between the last two steps, with what is left of a correction.
    private void Show(Entity entity, SimBody body, float alpha)
    {
        if (!_world.TryGet(entity, out Transform actual) || !body.Started)
        {
            return;
        }

        if (!Same(in actual, in body.Shown))
        {
            body.Previous = body.Current = body.Shown = actual;
            return;
        }

        Transform shown = body.Current;
        if (SmoothSteps)
        {
            shown.Position = body.Previous.Position + ((body.Current.Position - body.Previous.Position) * alpha);
            shown.Rotation = Quaternion.Slerp(body.Previous.Rotation, body.Current.Rotation, alpha);
        }

        shown.Position += body.Offset;
        if (body.Turn != Quaternion.Identity)
        {
            shown.Rotation = Quaternion.Normalize(body.Turn * shown.Rotation);
        }

        body.Shown = shown;
        if (!Same(in actual, in shown))
        {
            _world.Set(entity, in shown);
        }
    }

    private static bool Same(in Transform a, in Transform b) => a.Position == b.Position && a.Rotation == b.Rotation && a.Scale == b.Scale;

    private void DropDeadBodies()
    {
        _deadBodies.Clear();
        foreach (Entity entity in _bodies.Keys)
        {
            if (!Simulates(entity))
            {
                _deadBodies.Add(entity);
            }
        }

        foreach (Entity entity in _deadBodies)
        {
            _ = _bodies.Remove(entity);
        }
    }

    /// <summary>
    /// On a client, runs the ticks of prediction that came due: each samples the input, sends it to the server and steps the entities this client owns. A session calls it after its input has been read and before the
    /// world steps; <see cref="Send"/> calls it for a host that did not.
    /// </summary>
    public void Simulate()
    {
        if (_simulated)
        {
            return;
        }

        _simulated = true;
        if (_mode == Mode.Client)
        {
            ClientSimulate(_pendingDt);
        }
    }

    // ---- The client -----------------------------------------------------------------------------------------------------------------

    private bool PredictedHere(ClientEntity known) => OwnedHere(known) && Simulates(known.Entity);

    private void ClientSimulate(float dt)
    {
        if (!_welcomed || Simulation is null)
        {
            return;
        }

        _stepping.Clear();
        foreach (ClientEntity known in _clientByNetId.Values)
        {
            if (known.Predicted && PredictedHere(known))
            {
                _stepping.Add(known.Entity);
            }
        }

        double step = 1.0 / _serverTickRate;
        if (_stepping.Count == 0)
        {
            _inputAccumulator = 0;
            return;
        }

        _inputAccumulator = Math.Min(_inputAccumulator + dt, step * 4);
        int ticks = 0;
        int session = _session;
        while (_inputAccumulator >= step)
        {
            _inputAccumulator -= step;
            if (ticks++ == 0)
            {
                foreach (Entity entity in _stepping)
                {
                    Unshow(entity, BodyOf(entity));
                }
            }

            ScriptRecord input = SampleInput(_clientContext);
            if (session != _session)
            {
                return;
            }

            _inputTick++;
            _inputs[_inputTick % InputHistory] = (_inputTick, input);
            foreach (Entity entity in _stepping)
            {
                if (!Simulates(entity))
                {
                    continue;
                }

                SimBody body = BodyOf(entity);
                body.Previous = body.Current;
                RunStep(entity, input, _serverTickRate);
                if (session != _session)
                {
                    return;
                }

                if (_world.TryGet(entity, out Transform after))
                {
                    body.Current = body.Shown = after;
                }
            }
        }

        if (ticks > 0)
        {
            SendInputs();
        }

        float decay = (float)Math.Exp(-CorrectionRate * dt);
        foreach (Entity entity in _stepping)
        {
            if (!_bodies.TryGetValue(entity, out SimBody? body))
            {
                continue;
            }

            body.Offset *= decay;
            if (body.Offset.LengthSquared() < 1e-8)
            {
                body.Offset = default;
            }

            body.Turn = Math.Abs(body.Turn.W) > 0.99999f ? Quaternion.Identity : Quaternion.Normalize(Quaternion.Slerp(Quaternion.Identity, body.Turn, decay));
            Show(entity, body, (float)(_inputAccumulator / step));
        }
    }

    // The newest inputs, the older ones again: a lost packet costs nothing as long as one of the next few arrives.
    private void SendInputs()
    {
        if (_serverConnection is not { State: NetState.Connected } connection)
        {
            return;
        }

        int count = (int)Math.Min(InputRedundancy, _inputTick);
        _inputPacket.Clear();
        _inputPacket.WriteByte(Protocol.MessageInput);
        _inputPacket.WriteUInt32(_inputTick);
        _inputPacket.WriteByte((byte)count);
        for (uint tick = _inputTick - (uint)count + 1; tick <= _inputTick; tick++)
        {
            _inputWriter.Clear();
            CallCodec.Write(_inputWriter, Value.Table(_inputs[tick % InputHistory].Input ?? _noInput), _clientContext);
            _inputPacket.WriteVarUInt((uint)_inputWriter.Length);
            _inputPacket.WriteBytes(_inputWriter.Span);
        }

        _ = connection.SendBytes(_inputPacket.Span, reliable: false, Protocol.LaneOwner);
    }

    // The server's state of a predicted entity has arrived: go back to it, run the inputs that came after it again, and show the difference fading away.
    private void Reconcile(ClientEntity known)
    {
        known.AuthorityDirty = false;
        SimBody body = BodyOf(known.Entity);
        Unshow(known.Entity, body);
        Transform before = body.Current;
        Double3 lastStep = body.Previous.Position - body.Current.Position;
        int replayed = 0;
        bool fresh = !known.Reconciled;
        known.Reconciled = true;
        foreach ((int wireId, byte[] data) in known.Authority)
        {
            if (ResolveComponent(wireId) is { } component)
            {
                ApplyComponent(known, wireId, component, data);
            }
        }

        if (!_world.TryGet(known.Entity, out Transform authority))
        {
            return;
        }

        body.Previous = body.Current = body.Shown = authority;
        uint first = known.AuthorityInput + 1;
        if (_inputTick >= InputHistory)
        {
            first = Math.Max(first, _inputTick - InputHistory + 1);
        }

        int session = _session;
        IsReplaying = true;
        try
        {
            for (uint tick = first; tick <= _inputTick && Simulates(known.Entity); tick++)
            {
                (uint stored, ScriptRecord input) = _inputs[tick % InputHistory];
                if (stored != tick)
                {
                    continue;
                }

                body.Previous = body.Current;
                replayed++;
                RunStep(known.Entity, input, _serverTickRate);
                if (session != _session)
                {
                    return;
                }

                if (_world.TryGet(known.Entity, out Transform after))
                {
                    body.Current = body.Shown = after;
                }
            }
        }
        finally
        {
            IsReplaying = false;
        }

        if (fresh)
        {
            body.Offset = default;
            body.Turn = Quaternion.Identity;
            body.Previous = body.Current;
            return;
        }

        if (replayed == 0)
        {
            body.Previous.Position = body.Current.Position + lastStep; // the step being shown goes on: the server has every input already
        }

        Double3 error = before.Position - body.Current.Position;
        known.LastCorrection = (float)error.Length();
        body.Offset += error;
        Quaternion turn = Quaternion.Normalize(before.Rotation * Quaternion.Inverse(body.Current.Rotation));
        if (Math.Abs(turn.W) < 0.99999f) // smaller than the rounding of a rotation on the wire
        {
            body.Turn = Quaternion.Normalize(body.Turn * turn);
        }

        if (body.Offset.LengthSquared() > SnapDistance * SnapDistance)
        {
            body.Offset = default;
        }

        if (Math.Abs(body.Turn.W) < SnapAngleCosine)
        {
            body.Turn = Quaternion.Identity;
        }
    }

    // ---- The server ---------------------------------------------------------------------------------------------------------------------

    private void ReadInput(ServerConn conn, ref WireReader reader)
    {
        uint newest = reader.ReadUInt32();
        int count = reader.ReadByte();
        if (count < 1 || count > 16 || newest < count)
        {
            throw new WireFormatException("an input packet names ticks that cannot be");
        }

        uint oldest = newest - (uint)count + 1;
        var inputs = new ScriptRecord[count];
        for (int i = 0; i < count; i++)
        {
            int length = (int)reader.ReadVarUInt32();
            if (length > MaxInputBytes)
            {
                throw new WireFormatException("an input is too large");
            }

            var body = new WireReader(reader.ReadBytes(length));
            Value value = CallCodec.Read(ref body, _serverContext!);
            if (value.Kind != ValueKind.Table || value.ToTable() is not ScriptRecord record || InputProblem(record, _serverContext!, _inputWriter) is not null)
            {
                throw new WireFormatException("an input holds what an input cannot");
            }

            inputs[i] = record;
        }

        if (!conn.InputStarted || (oldest > conn.InputApplied && oldest - conn.InputApplied > InputGap))
        {
            conn.InputStarted = true;
            conn.InputApplied = oldest - 1;
            conn.InputNewest = oldest - 1;
            conn.Inputs.Clear();
        }

        if (newest > conn.InputApplied + InputHistory)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            uint tick = oldest + (uint)i;
            if (tick > conn.InputApplied)
            {
                _ = conn.Inputs.TryAdd(tick, inputs[i]);
            }
        }

        conn.InputNewest = Math.Max(conn.InputNewest, newest);
    }

    // One server tick: the next input of each client (two when they wait, never more ticks than have passed), and the server's own.
    private void StepSimulated()
    {
        if (Simulation is null)
        {
            return;
        }

        _stepping.Clear();
        foreach (EntityTrack track in _byNetId.Values)
        {
            track.Simulated = Simulates(track.Entity) && _world.Has<Replicated>(track.Entity);
            if (track.Simulated)
            {
                _stepping.Add(track.Entity);
            }
        }

        DropDeadBodies();
        if (_stepping.Count == 0)
        {
            return;
        }

        foreach (Entity entity in _stepping)
        {
            Unshow(entity, BodyOf(entity));
        }

        int session = _session;
        foreach (ServerConn conn in _serverConns.Values)
        {
            conn.InputSteps = Math.Min(conn.InputSteps + 1, InputCredit);
            if (!conn.Welcomed || !conn.InputStarted || conn.InputNewest <= conn.InputApplied)
            {
                continue;
            }

            int steps = conn.InputNewest - conn.InputApplied > InputBacklog ? 2 : 1;
            for (int i = 0; i < steps && conn.InputSteps >= 1 && conn.InputNewest > conn.InputApplied; i++)
            {
                uint tick = ++conn.InputApplied;
                conn.InputSteps--;
                if (conn.Inputs.Remove(tick, out ScriptRecord? input))
                {
                    conn.LastInput = input;
                }
                else
                {
                    conn.MissedInputs++; // lost, and every repeat of it: the last one again
                }

                StepOwned(conn.Number, conn.LastInput ?? _noInput);
                if (session != _session)
                {
                    return;
                }
            }
        }

        bool mine = false;
        foreach (Entity entity in _stepping)
        {
            mine |= _world.IsAlive(entity) && _world.TryGet(entity, out Replicated replicated) && replicated.Owner == 0;
        }

        if (mine)
        {
            StepOwned(0, SampleInput(_serverContext!));
        }
    }

    private void StepOwned(int owner, ScriptRecord input)
    {
        int session = _session;
        foreach (Entity entity in _stepping)
        {
            if (!_world.IsAlive(entity) || !_world.TryGet(entity, out Replicated replicated) || replicated.Owner != owner || !Simulates(entity))
            {
                continue;
            }

            SimBody body = BodyOf(entity);
            body.Previous = body.Current;
            RunStep(entity, input, _tickRate);
            if (session != _session)
            {
                return;
            }

            if (_world.TryGet(entity, out Transform after))
            {
                body.Current = body.Shown = after;
            }
        }
    }

    private void ShowServerBodies(float alpha)
    {
        foreach ((Entity entity, SimBody body) in _bodies)
        {
            if (_world.IsAlive(entity))
            {
                Show(entity, body, alpha);
            }
        }
    }

    // ---- For tests and tools ----------------------------------------------------------------------------------------------------------

    /// <summary>The placement of the last step of a stepped entity, which is not always the one shown.</summary>
    internal Transform? SteppedTransformOf(Entity entity) => _bodies.TryGetValue(entity, out SimBody? body) && body.Started ? body.Current : null;

    /// <summary>What is left to show of the corrections of a predicted entity, in metres.</summary>
    internal double CorrectionOffsetOf(Entity entity) => _bodies.TryGetValue(entity, out SimBody? body) ? body.Offset.Length() : 0;

    /// <summary>On a client, how far the last reconciliation moved a predicted entity, in metres.</summary>
    internal float LastCorrectionOf(Entity entity) => _clientByEntity.TryGetValue(entity, out ClientEntity? known) ? known.LastCorrection : 0;

    /// <summary>On a server, the input ticks of a client that never came (the one before them was repeated).</summary>
    internal int MissedInputsOf(int number)
    {
        foreach (ServerConn conn in _serverConns.Values)
        {
            if (conn.Number == number)
            {
                return conn.MissedInputs;
            }
        }

        return 0;
    }
}
