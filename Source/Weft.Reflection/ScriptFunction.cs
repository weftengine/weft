using System;

namespace Weft.Reflection;

/// <summary>A function a script handed to the engine (a callback, a system). The scripting layer implements it.</summary>
public abstract class ScriptFunction
{
    /// <summary>Calls the function; returns how many results it wrote to <paramref name="results"/>. A script error is a <see cref="ValueException"/>.</summary>
    public abstract int Call(ReadOnlySpan<Value> arguments, Span<Value> results);

    /// <summary>
    /// Calls the function and returns its first result as data: nil, a boolean, a number, a string, a vector, a list or a record of these (<see cref="ScriptRecord"/>), where <see cref="Call"/> would read a table
    /// as a list only.
    /// </summary>
    public virtual Value CallForData(ReadOnlySpan<Value> arguments)
    {
        Span<Value> results = new Value[1];
        return Call(arguments, results) > 0 ? results[0] : default;
    }
}
