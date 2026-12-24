using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Network.Replication;

/// <summary>
/// What the server asks about a change that an owner sent, before it takes it: true takes it, false refuses it (the owner is told the server's value). <paramref name="values"/> are the component's fields as the owner
/// has them. To take something else than what was sent (to clamp it), write the component in the world here and return false.
/// </summary>
public delegate bool OwnerChangeHandler(ReplicationPeer owner, Entity entity, string component, ScriptRecord values);

public sealed unsafe partial class ReplicationSystem
{
    private readonly HashSet<string> _ownerSet = new(StringComparer.Ordinal) { nameof(Transform) };
    private List<string> _ownerComponents = [nameof(Transform)];

    /// <summary>
    /// The components that the owner of an entity may change: it sends them to the server, and the server's snapshots of them do not overwrite the owner's (by default <c>Transform</c> only). A component that has
    /// replicated properties of a behaviour is named by the behaviour's component. It is part of the session: set it on the server before <see cref="Host"/> (a change while a session runs is ignored and logged); the
    /// clients learn it from the server.
    /// </summary>
    [Property]
    public IReadOnlyList<string> OwnerComponents
    {
        get => _ownerComponents;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Contains(nameof(Replicated)))
            {
                throw new ValueException("owner_components cannot hold Replicated: who owns an entity is the server's to say");
            }

            if (_mode != Mode.Off)
            {
                Log.Warn("Replication", "owner_components is part of a session: set it before host.");
                return;
            }

            _ownerComponents = [.. value];
            _ownerSet.Clear();
            _ownerSet.UnionWith(value);
        }
    }

    /// <summary>The server's judge of the changes owners send (null takes every change of an <see cref="OwnerComponents"/> component).</summary>
    public OwnerChangeHandler? OwnerChange { get; set; }

    /// <summary>
    /// The scripts' <c>replication:on_owner_change(fn(connection, entity, component, values) -> boolean)</c>: the server asks it about each change an owner sends; only <c>true</c> takes it. <c>values</c> is a table of
    /// the component's fields as the owner has them; to clamp, write the component with <c>world:set</c> in the function and return false.
    /// </summary>
    [Method(Name = "on_owner_change")]
    public void SetOwnerChangeFunction(ScriptFunction judge)
    {
        ArgumentNullException.ThrowIfNull(judge);
        OwnerChangeHandler handler = (owner, entity, component, values) =>
        {
            Span<Value> results = new Value[1];
            int count = judge.Call([Value.Object(owner), Value.Entity(entity), Value.String(component), Value.Table(values)], results);
            return count > 0 && results[0].Kind == ValueKind.Bool && results[0].ToBool();
        };
        OwnerChange = handler;
        ScriptScope.OnReload(() =>
        {
            if (ReferenceEquals(OwnerChange, handler))
            {
                OwnerChange = null;
            }
        });
    }

    /// <summary>
    /// On the server, makes a connection the owner of a replicated entity: <paramref name="connection"/> is a <see cref="ReplicationPeer"/> or its number, and nil or 0 gives it back to the server. The entity needs
    /// <c>Replicated</c>.
    /// </summary>
    [Method]
    public void SetOwner(Entity entity, Value connection)
    {
        RequireServer("set_owner");
        int number = connection.Kind switch
        {
            ValueKind.Nil => 0,
            ValueKind.Object => connection.ToObject<ReplicationPeer>().Number,
            _ => connection.ToInt32(),
        };
        if (number != 0 && !_serverPeers.Exists(peer => peer.Number == number))
        {
            throw new ValueException($"set_owner: there is no connection number {number}");
        }

        if (!_world.IsAlive(entity) || !_world.Has<Replicated>(entity))
        {
            throw new ValueException($"set_owner: entity {entity.Id} has no Replicated component");
        }

        _world.Ensure<Replicated>(entity).Owner = number;
    }

    /// <summary>What <see cref="SetOwner(Entity, Value)"/> does, for a connection number.</summary>
    public void SetOwner(Entity entity, int connection) => SetOwner(entity, Value.Int(connection));

    /// <summary>The number that names a replicated entity on the wire (what every program of the session knows it by), or 0 for an entity that has none: what a script sends in a remote call to name an entity.</summary>
    [Method]
    public uint NetIdOf(Entity entity) => _world.IsAlive(entity) && _world.TryGet(entity, out Replicated replicated) ? replicated.NetId : 0;

    /// <summary>The entity of this program that a net id names, or null when it is not spawned here.</summary>
    [Method]
    public Entity? EntityOfNetId(uint netId)
    {
        Entity entity = _mode switch
        {
            Mode.Server => _byNetId.TryGetValue(netId, out EntityTrack? track) ? track.Entity : default,
            Mode.Client => ClientEntityOf(netId),
            _ => default,
        };
        return entity.IsNull || !_world.IsAlive(entity) ? null : entity;
    }
}
