using Weft.Reflection;

namespace Weft.Network.Replication;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// Marks an entity that the server shows to its clients: put it on an entity of the server's world (in a scene, a prefab or from a script) and every client of the session gets the same entity, with the components it
/// has (<c>Docs/manual/network/replication.md</c>). Its components follow it while this one is there; when the entity dies or this component is removed, the clients' copies are destroyed. The component itself is
/// replicated too, so a client can read <see cref="Owner"/>. On a client it is the engine's: what a client changes on a replicated entity is overwritten by the next snapshot.
/// </summary>
[Component]
public struct Replicated
{
    /// <summary>The number that names the entity on the wire: given by the server when the component is added (0 until then, and on a server that is not hosting), the same on every client. It is never reused in a session.</summary>
    [Property(ReadOnly = true)]
    public uint NetId;

    /// <summary>The connection that owns the entity (<c>ReplicationPeer.number</c>); 0 is the server. Owning is what makes an entity's surroundings matter more to a client (priority and relevance count from it).</summary>
    [Property(Min = 0, Category = "Replication")]
    public int Owner;

    /// <summary>In metres: a client whose owned entity is farther than this from the entity does not get it. 0 sends it to every client. A client that owns nothing gets everything.</summary>
    [Property(Min = 0, Step = 1, Category = "Replication")]
    public float Relevance;

    /// <summary>True shows a new placement as it arrives instead of blending between the two around the moment being shown: for what teleports or is not smooth by nature (a hit marker, a door that is either open or shut).</summary>
    [Property(Category = "Replication")]
    public bool NoInterpolation;
}

#pragma warning restore CA1051
