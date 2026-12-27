using System;
using System.Collections.Generic;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>A handler of a remote call. <paramref name="caller"/> is the client that called, on the server; null on a client, where the caller is the server.</summary>
/// <param name="caller">The calling connection, or null when the server called.</param>
/// <param name="arguments">The arguments of the call.</param>
public delegate void RemoteCallHandler(ReplicationPeer? caller, IReadOnlyList<Value> arguments);

public sealed partial class ReplicationSystem : IVariadicCalls
{
    private const int MaxNameBytes = 128;

    private sealed record CallHandler(RemoteCallHandler Run, bool FromClients);

    // A call of the server that waits for the next tick, so that it leaves after the spawns of the entities it names.
    private readonly record struct QueuedCall(byte[] Bytes, bool Reliable, int Target, int Except, int MaxNumber);

    private readonly Dictionary<string, CallHandler> _handlers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warnedCalls = new(StringComparer.Ordinal);
    private readonly List<QueuedCall> _queuedCalls = [];
    private readonly WireWriter _call = new(256);

    // ---- Handlers -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sets what runs when the remote call <paramref name="name"/> arrives here (a second handler of a name replaces the first). On the server, a client's call runs only when <paramref name="fromClients"/> is true; a
    /// call that is not open to clients, or that nothing handles, is dropped with one warning for its name.
    /// </summary>
    public void On(string name, RemoteCallHandler handler, bool fromClients = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        CheckName(name);
        _handlers[name] = new CallHandler(handler, fromClients);
        _ = _warnedCalls.Remove(name);
    }

    /// <summary>Takes the handler of <paramref name="name"/> away.</summary>
    public void RemoveHandler(string name) => _ = _handlers.Remove(name);

    /// <summary>
    /// The scripts' <c>replication:on(name, fn)</c>: runs <paramref name="handler"/> when the remote call of that name arrives here. On the server it gets the calling connection first, then the call's arguments; on a
    /// client the arguments only. <paramref name="options"/> may say <c>{ from_clients = true }</c>: without it the server drops a client's call.
    /// </summary>
    [Method(Name = "on")]
    public void OnCall(string name, ScriptFunction handler, ScriptTable? options = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(handler);
        bool fromClients = false;
        if (options is not null)
        {
            foreach (string key in options.KeysAt([]))
            {
                if (key != "from_clients")
                {
                    throw new ValueException($"on: unknown option '{key}' (from_clients)");
                }

                Value value = options.GetAt([DataPathSegment.Field(key)]);
                fromClients = value.Kind == ValueKind.Bool && value.ToBool();
            }
        }

        RemoteCallHandler run = (caller, arguments) =>
        {
            int first = caller is null ? 0 : 1;
            var all = new Value[first + arguments.Count];
            if (caller is not null)
            {
                all[0] = Value.Object(caller);
            }

            for (int i = 0; i < arguments.Count; i++)
            {
                all[first + i] = arguments[i];
            }

            _ = handler.Call(all, []);
        };
        On(name, run, fromClients);
        ScriptScope.OnReload(() =>
        {
            if (_handlers.TryGetValue(name, out CallHandler? current) && ReferenceEquals(current.Run, run))
            {
                RemoveHandler(name);
            }
        });
    }

    private static void CheckName(string name)
    {
        if (name.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            throw new ValueException($"the name of a remote call is 1 to {MaxNameBytes} bytes");
        }
    }

    // ---- Calling --------------------------------------------------------------------------------------------------------------------

    /// <summary>A client calls the server's handler of <paramref name="name"/> (the server must have opened it to clients). Sent at once; a <see cref="ValueException"/> when this program is not joined, the arguments cannot be sent, or a reliable call finds the connection full.</summary>
    public void CallServer(string name, IReadOnlyList<Value> arguments, bool reliable = true)
    {
        if (_mode != Mode.Client || !_welcomed || _serverConnection is null)
        {
            throw new ValueException("call_server is for a client that the server has accepted (after `joined`)");
        }

        byte[] bytes = EncodeCall(name, arguments, _clientContext);
        if (!_serverConnection.SendBytes(bytes, reliable, reliable ? Protocol.LaneControl : Protocol.LaneCall) && reliable && _serverConnection.State == NetState.Connected)
        {
            throw new ValueException("call_server: the connection has more waiting to be sent than it takes (half a megabyte): the call was not sent");
        }
    }

    /// <summary>The server calls one client. It leaves with the next tick, after the spawns of the entities it names.</summary>
    public void CallClient(ReplicationPeer connection, string name, IReadOnlyList<Value> arguments, bool reliable = true)
    {
        ArgumentNullException.ThrowIfNull(connection);
        RequireServer("call_client");
        Queue(name, arguments, reliable, connection.Number, 0);
    }

    /// <summary>The server calls every client that has joined, except <paramref name="except"/> when it is given.</summary>
    public void CallAll(string name, IReadOnlyList<Value> arguments, bool reliable = true, ReplicationPeer? except = null)
    {
        RequireServer("call_all");
        Queue(name, arguments, reliable, 0, except?.Number ?? 0);
    }

    /// <summary>The server calls the client that owns <paramref name="entity"/>. Nothing is sent when the server owns it.</summary>
    public void CallOwner(Entity entity, string name, IReadOnlyList<Value> arguments, bool reliable = true)
    {
        RequireServer("call_owner");
        if (!_world.IsAlive(entity) || !_world.TryGet(entity, out Replicated replicated))
        {
            throw new ValueException($"call_owner: entity {entity.Id} has no Replicated component");
        }

        if (replicated.Owner != 0)
        {
            Queue(name, arguments, reliable, replicated.Owner, 0);
        }
    }

    private void RequireServer(string what)
    {
        if (_mode != Mode.Server)
        {
            throw new ValueException($"{what} is for the server (host first)");
        }
    }

    private void Queue(string name, IReadOnlyList<Value> arguments, bool reliable, int target, int except) =>
        _queuedCalls.Add(new QueuedCall(EncodeCall(name, arguments, _serverContext!), reliable, target, except, _nextNumber - 1));

    private byte[] EncodeCall(string name, IReadOnlyList<Value> arguments, IWireContext context)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(arguments);
        CheckName(name);
        _call.Clear();
        _call.WriteByte(Protocol.MessageCall);
        _call.WriteString(name);
        _call.WriteVarUInt((uint)arguments.Count);
        int header = _call.Length;
        foreach (Value argument in arguments)
        {
            CallCodec.Write(_call, argument, context);
        }

        return _call.Length - header > Protocol.MaxCallBytes ? throw CallCodec.TooLarge() : _call.ToArray();
    }

    // The calls of the server that wait for this connection: after its spawns of this tick.
    private void SendQueuedCalls(ServerConn conn)
    {
        foreach (QueuedCall queued in _queuedCalls)
        {
            if (conn.Number <= queued.MaxNumber && (queued.Target == 0 || queued.Target == conn.Number) && queued.Except != conn.Number)
            {
                if (queued.Reliable)
                {
                    SendReliable(conn, queued.Bytes);
                }
                else
                {
                    _ = conn.Connection.SendBytes(queued.Bytes, reliable: false, Protocol.LaneCall);
                }
            }
        }
    }

    void IVariadicCalls.CallVariadic(string method, ReadOnlySpan<Value> arguments)
    {
        bool reliable = !method.EndsWith("_unreliable", StringComparison.Ordinal);
        string call = reliable ? method : method[..^"_unreliable".Length];
        int fixedCount = call is "call_client" or "call_all_except" or "call_owner" ? 2 : 1;
        if (arguments.Length < fixedCount)
        {
            throw new ValueException($"{method} needs {(fixedCount == 1 ? "the name of the call" : "a target and the name of the call")}");
        }

        string name = arguments[fixedCount - 1].Kind == ValueKind.String ? arguments[fixedCount - 1].ToStringValue() : throw new ValueException($"{method}: the name of the call is a string");
        Value[] rest = arguments[fixedCount..].ToArray();
        switch (call)
        {
            case "call_server":
                CallServer(name, rest, reliable);
                break;
            case "call_client":
                CallClient(arguments[0].ToObject<ReplicationPeer>(), name, rest, reliable);
                break;
            case "call_all":
                CallAll(name, rest, reliable);
                break;
            case "call_all_except":
                CallAll(name, rest, reliable, arguments[0].ToObject<ReplicationPeer>());
                break;
            case "call_owner":
                CallOwner(arguments[0].Kind == ValueKind.Entity ? arguments[0].ToEntity() : new Entity((ulong)arguments[0].ToInt64()), name, rest, reliable);
                break;
            default:
                throw new ValueException($"{method} is not a call of replication");
        }
    }

    // ---- Receiving ------------------------------------------------------------------------------------------------------------------

    // The message after its type byte. A call that cannot run is dropped without its arguments being read.
    private void ReceiveCall(ref WireReader reader, ReplicationPeer? caller, IWireContext context)
    {
        string name = reader.ReadString(MaxNameBytes);
        if (!_handlers.TryGetValue(name, out CallHandler? handler))
        {
            WarnCall(name, $"The remote call '{name}' arrived and nothing handles it here (replication:on).");
            return;
        }

        if (caller is not null && !handler.FromClients)
        {
            WarnCall(name, $"A client called '{name}', which is not open to clients (replication:on(name, fn, {{ from_clients = true }})): dropped.");
            return;
        }

        if (reader.Remaining > Protocol.MaxCallBytes + 8)
        {
            throw new WireFormatException("a remote call is larger than the limit");
        }

        int count = reader.ReadCount(1);
        var arguments = new Value[count];
        for (int i = 0; i < count; i++)
        {
            arguments[i] = CallCodec.Read(ref reader, context);
        }

        if (!reader.AtEnd)
        {
            throw new WireFormatException("a remote call has bytes left over");
        }

        try
        {
            handler.Run(caller, arguments);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("Replication", $"The handler of the remote call '{name}' failed: {e.Message}");
        }
    }

    // One warning a name, and no more than a few names: a client cannot fill the log.
    private void WarnCall(string name, string message)
    {
        _droppedCalls++;
        if (_warnedCalls.Count < 64 && _warnedCalls.Add(name))
        {
            _warnedCount++;
            Log.Warn("Replication", message);
        }
    }

    private int _droppedCalls;
    private int _warnedCount;

    /// <summary>The remote calls that arrived and were dropped, and the warnings that said so: for tests and tools.</summary>
    internal (int Dropped, int Warnings) DroppedCalls => (_droppedCalls, _warnedCount);
}
