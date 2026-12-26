using System.Threading;
using Weft.Core.Collections;

namespace Weft.Reflection;

/// <summary>
/// The base class of everything scripts can hold. Every object has a <see cref="SlotHandle"/> (index and generation) in one
/// table: scripts keep the handle, never the object, so a destroyed object is recognised and cannot be used by accident.
/// Derived classes are <c>partial</c> and marked <see cref="WeftClassAttribute"/>; the source generator writes <see cref="Class"/>.
/// </summary>
public abstract class EngineObject
{
    private static readonly SlotTable<EngineObject> s_objects = new();
    private static readonly Lock s_lock = new();
    private static long s_destroyed;

    protected EngineObject()
    {
        lock (s_lock)
        {
            Handle = s_objects.Add(this);
        }
    }

    /// <summary>
    /// True once the engine has taken the object over (put it in a world, a scene, a list it owns). An object a script creates is destroyed
    /// when the script no longer holds it, unless the engine adopted it.
    /// </summary>
    public bool IsAdopted { get; private set; }

    /// <summary>Null once the object is destroyed.</summary>
    public SlotHandle Handle { get; private set; }

    public bool IsDestroyed => Handle.IsNull;

    /// <summary>What the registry knows about this object's class.</summary>
    public abstract ClassInfo Class { get; }

    /// <summary>Takes the object over from the script that created it: it now lives until <see cref="Destroy"/>.</summary>
    public void Adopt() => IsAdopted = true;

    /// <summary>Finds a live object by the handle a script holds.</summary>
    public static bool TryGet(SlotHandle handle, out EngineObject item)
    {
        lock (s_lock)
        {
            return s_objects.TryGet(handle, out item);
        }
    }

    // How many objects were destroyed so far: what keeps handles need only look through them when it changed.
    internal static long TotalDestroyed => Interlocked.Read(ref s_destroyed);

    // How many objects are not destroyed: the table keeps each of them, with all it refers to, until it is.
    internal static int LiveCount
    {
        get
        {
            lock (s_lock)
            {
                return s_objects.Count;
            }
        }
    }

    /// <summary>Ends the object's life: its handle stops resolving, in scripts too. Does nothing when it is already destroyed.</summary>
    public void Destroy()
    {
        lock (s_lock)
        {
            if (IsDestroyed)
            {
                return;
            }

            s_objects.Remove(Handle);
            Handle = default;
            s_destroyed++;
        }

        OnDestroyed();
    }

    protected virtual void OnDestroyed()
    {
    }
}
