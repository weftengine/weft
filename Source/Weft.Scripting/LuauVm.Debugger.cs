using System;
using Weft.Core.Collections;
using Weft.Native.Luau;
using Weft.Reflection;
using Weft.Scripting.Debugging;

namespace Weft.Scripting;

public sealed unsafe partial class LuauVm
{
    /// <summary>The debugger attached to this VM, or null.</summary>
    public LuauDebugger? Debugger { get; private set; }

    /// <summary>
    /// Attaches the debugger (once; the thread that calls this is the VM's thread from now on). Scripts that load from now on can have breakpoints set in them at once, and the ones that were
    /// loaded before can too when they are loaded again (a module's hot reload does that).
    /// </summary>
    /// <param name="host">What keeps the game alive while it is stopped (see <see cref="IDebugPauseHost"/>); null does nothing.</param>
    /// <param name="sources">Maps script paths to files; the real file system by default.</param>
    /// <exception cref="InvalidOperationException">A debugger is attached already.</exception>
    public LuauDebugger AttachDebugger(IDebugPauseHost? host = null, IDebugSourceMap? sources = null)
    {
        ThrowIfDisposed();
        if (Debugger is not null)
        {
            throw new InvalidOperationException("A debugger is attached to this VM already.");
        }

        Debugger = new LuauDebugger(this, host, sources ?? new PhysicalDebugSourceMap());
        return Debugger;
    }

    /// <summary>The engine object a userdata stands for, without the checks a script's access has (a debugger looks at everything); null for another value or an object that is gone.</summary>
    internal EngineObject? TryGetObjectUnchecked(State* L, int index)
    {
        var reference = (ObjectRef*)Lua.Touserdatatagged(L, index, ObjectTag);
        return reference is not null && EngineObject.TryGet(new SlotHandle(reference->Index, reference->Generation), out EngineObject? obj) ? obj : null;
    }

    /// <summary>The debugger disposes itself: the VM forgets it.</summary>
    internal void DetachDebugger(LuauDebugger debugger)
    {
        if (ReferenceEquals(Debugger, debugger))
        {
            Debugger = null;
        }
    }
}
