using System.Diagnostics;
using Weft.Core.Logging;

namespace Weft.Scripting;

/// <summary>
/// Whose code is running: the base game or one mod. Everything an owner's scripts allocate is counted in the owner's memory
/// category of the VM, and its calls get the owner's time budget, so one mod cannot use up the memory or the frame of the others.
/// </summary>
public sealed class ScriptOwner
{
    internal ScriptOwner(LuauVm vm, int index, string id, bool isMod, int category, long memoryLimit, int timeBudgetMilliseconds)
    {
        Vm = vm;
        Index = index;
        Id = id;
        IsMod = isMod;
        Category = category;
        MemoryLimit = memoryLimit;
        TimeBudgetMilliseconds = timeBudgetMilliseconds;
    }

    internal LuauVm Vm { get; }

    /// <summary>Position in the VM's list; the thread data of the owner's threads is this plus one.</summary>
    internal int Index { get; }

    public string Id { get; }

    /// <summary>True for a mod. Mods cannot use classes marked <c>ModsBlocked</c>, and (with packages, later) are confined to their own files.</summary>
    public bool IsMod { get; }

    /// <summary>The memory category (1 to 255) of this owner's objects; the base game's is 0.</summary>
    public int Category { get; }

    /// <summary>A soft limit in bytes (0: none): going over it is a memory error in this owner's code, at every call or loop iteration until a collection frees enough (so <c>pcall</c> does not get past it).</summary>
    public long MemoryLimit { get; }

    /// <summary>
    /// The time one call of this owner's code may take, in milliseconds (0: the VM's default). A mod's systems and behaviours together, and its tasks together, also stop for the rest of the frame once they took this long.
    /// </summary>
    public int TimeBudgetMilliseconds { get; }

    // The time budget is for one call, and nothing says how many calls a mod's scripts get in a frame: what runs them in a loop (systems, behaviours, tasks) asks here first whether the mod has time left. The
    // systems and behaviours of a frame share one allowance, as long as the time budget, and the tasks another. The base game is not held to it, nor is anyone while a debugger can stop the scripts.
    private struct Allowance
    {
        public long Frame;
        public long Used;
        public bool Told;
    }

    private Allowance _world;
    private Allowance _tasks;

    internal bool HasFrameLimit => IsMod && TimeBudgetMilliseconds > 0 && Vm.Debugger is null;

    /// <summary>Whether the systems and behaviours of this owner may still run in the frame.</summary>
    internal bool HasTimeInFrame(long frame) => HasTime(ref _world, frame, "its other systems and behaviours are skipped for this frame");

    /// <summary>Whether another task of this owner may be resumed in the step.</summary>
    internal bool HasTimeForTasks(long step) => HasTime(ref _tasks, step, "its other tasks go on in the next frame");

    /// <summary>Counts what the owner ran since <paramref name="start"/> (a <see cref="Stopwatch"/> timestamp).</summary>
    internal void CountInFrame(long frame, long start) => Count(ref _world, frame, start);

    internal void CountTask(long step, long start) => Count(ref _tasks, step, start);

    private static void Count(ref Allowance allowance, long frame, long start)
    {
        if (allowance.Frame != frame)
        {
            allowance = new Allowance { Frame = frame };
        }

        allowance.Used += Stopwatch.GetTimestamp() - start;
    }

    private bool HasTime(ref Allowance allowance, long frame, string consequence)
    {
        if (allowance.Frame != frame || !HasFrameLimit || allowance.Used < TimeBudgetMilliseconds * (Stopwatch.Frequency / 1000))
        {
            return true;
        }

        if (!allowance.Told)
        {
            allowance.Told = true;
            Log.Warn("Script:" + Id, $"The scripts of {Id} took more than {TimeBudgetMilliseconds} ms of the frame: {consequence}.");
        }

        return false;
    }

    /// <summary>Bytes the owner's objects take now.</summary>
    public long MemoryUsed => Vm.MemoryUsed(this);

    public override string ToString() => Id;
}
