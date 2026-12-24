using System;

namespace Weft.Reflection;

/// <summary>
/// An engine object with calls that take any number of values after their fixed ones (<c>replication:call_all(name, ...)</c>): the registry cannot describe those, so the scripting layer declares them as native methods of
/// the class (<c>ScriptNatives.Register</c>), reads the script's stack itself and hands the values over here.
/// </summary>
public interface IVariadicCalls
{
    /// <summary>Runs the call that scripts know as <paramref name="method"/> (its script name, <c>call_all</c>) with every argument after <c>self</c>. A mistake in the arguments is a <see cref="ValueException"/>, which the script sees.</summary>
    void CallVariadic(string method, ReadOnlySpan<Value> arguments);
}
