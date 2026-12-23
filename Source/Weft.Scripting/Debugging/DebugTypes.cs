using System.Collections.Generic;

namespace Weft.Scripting.Debugging;

/// <summary>What the host does while the debugger holds the game: the debugger calls <see cref="Pump"/> about every 16 milliseconds, on the VM's thread.</summary>
public interface IDebugPauseHost
{
    /// <summary>
    /// Keeps the host alive while the game is stopped (a window handles its events so that the system does not take it for hung). Returns false when the host wants to go on
    /// (the window was closed): the debugger then resumes the game.
    /// </summary>
    bool Pump();
}

/// <summary>Maps the names scripts are loaded under (<c>mod://core/main.luau</c>) to the files an editor knows, and back.</summary>
public interface IDebugSourceMap
{
    /// <summary>The file on disk of a script (a full path), or null when it has none (it is in a pack or archive).</summary>
    string? ToFilePath(string scriptPath);

    /// <summary>The text of a script that has no file on disk, or null when it is unknown.</summary>
    string? ReadText(string scriptPath);
}

/// <summary>The default map: a script that was loaded from a path on the real file system is that file.</summary>
public sealed class PhysicalDebugSourceMap : IDebugSourceMap
{
    /// <inheritdoc/>
    public string? ToFilePath(string scriptPath) => System.IO.Path.IsPathRooted(scriptPath) && System.IO.File.Exists(scriptPath) ? scriptPath : null;

    /// <inheritdoc/>
    public string? ReadText(string scriptPath) => null;
}

/// <summary>Why the game stopped.</summary>
public enum StopReason
{
    /// <summary>A breakpoint.</summary>
    Breakpoint,

    /// <summary>A step ended.</summary>
    Step,

    /// <summary>The client asked for a pause.</summary>
    Pause,

    /// <summary>A script error.</summary>
    Exception,
}

/// <summary>A stop: what the client is told.</summary>
/// <param name="Reason">Why.</param>
/// <param name="Text">For an exception, its message.</param>
/// <param name="BreakpointIds">The breakpoints that were hit.</param>
public sealed record StopInfo(StopReason Reason, string? Text, IReadOnlyList<int> BreakpointIds);

/// <summary>A script the debugger knows: where its text is.</summary>
/// <param name="Key">What identifies it (its file path, or its script path when it has no file).</param>
/// <param name="Name">The file name.</param>
/// <param name="Path">The file on disk, or the script's own path when there is none.</param>
/// <param name="Reference">0 when the text is in <paramref name="Path"/> on disk; else the number to ask <see cref="LuauDebugger.GetSourceText"/> with.</param>
public sealed record DebugSource(string Key, string Name, string Path, int Reference);

/// <summary>A breakpoint that was asked for.</summary>
/// <param name="Line">The line (the first with code at or after it is where it stops).</param>
/// <param name="Condition">A Luau expression: the breakpoint stops only when it is true.</param>
/// <param name="HitCondition"><c>N</c> or <c>&gt;=N</c> (from the Nth hit on), <c>==N</c>, <c>&gt;N</c>, <c>&lt;N</c>, <c>&lt;=N</c>, <c>%N</c> (every Nth hit).</param>
/// <param name="LogMessage">A message with <c>{expression}</c> parts: the breakpoint prints it and does not stop.</param>
public sealed record SourceBreakpoint(int Line, string? Condition = null, string? HitCondition = null, string? LogMessage = null);

/// <summary>A breakpoint as it stands.</summary>
/// <param name="Id">Its number.</param>
/// <param name="Verified">True when the script is loaded and has code at <paramref name="Line"/>.</param>
/// <param name="Line">Where it is: the line that was asked for, or the next one with code.</param>
/// <param name="Message">Why it is not verified, if it is not.</param>
public sealed record BreakpointInfo(int Id, bool Verified, int Line, string? Message);

/// <summary>A frame of the stack.</summary>
/// <param name="Id">Its number for <see cref="LuauDebugger.GetScopes"/>.</param>
/// <param name="Name">The function's name, <c>[C] name</c> for an engine function.</param>
/// <param name="Source">The script, null for an engine function.</param>
/// <param name="Line">The line it is at (0 for an engine function).</param>
/// <param name="IsNative">True for an engine function: its code is not Luau, it has no scopes and cannot be stepped.</param>
public sealed record DebugFrame(int Id, string Name, DebugSource? Source, int Line, bool IsNative);

/// <summary>A group of variables of a frame.</summary>
/// <param name="Name">Locals, Upvalues, Globals.</param>
/// <param name="Reference">For <see cref="LuauDebugger.GetVariables"/>.</param>
public sealed record DebugScope(string Name, int Reference);

/// <summary>A variable, a table's field or an object's property.</summary>
/// <param name="Name">What it is called.</param>
/// <param name="Value">What it holds, as one line.</param>
/// <param name="Type">The Luau type (or the class of an engine object).</param>
/// <param name="Reference">Non zero when it can be expanded: for <see cref="LuauDebugger.GetVariables"/>.</param>
/// <param name="Count">How many children an expandable value has (0: unknown or none).</param>
/// <param name="IndexedCount">Of those, how many are the elements of a table's array part (they come first).</param>
public sealed record DebugVariable(string Name, string Value, string Type, int Reference, int Count, int IndexedCount = 0);

/// <summary>What evaluating an expression gave.</summary>
/// <param name="Success">False when it did not compile or failed: <paramref name="Result"/> is the message.</param>
/// <param name="Result">The value as one line, or the message.</param>
/// <param name="Type">Its type.</param>
/// <param name="Reference">Non zero when the value can be expanded.</param>
public sealed record DebugEvaluation(bool Success, string Result, string Type, int Reference);

/// <summary>Which script errors stop the game.</summary>
[System.Flags]
public enum ExceptionStops
{
    /// <summary>None.</summary>
    None = 0,

    /// <summary>An error nothing in the script catches (the one the engine logs as a script error).</summary>
    Uncaught = 1,

    /// <summary>Every error, also one a <c>pcall</c> of the script catches.</summary>
    All = 2,
}
