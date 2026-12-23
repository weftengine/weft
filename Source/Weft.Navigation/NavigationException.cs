using System;

namespace Weft.Navigation;

/// <summary>A navigation mesh could not be baked or used: the message says why (a volume that is too big, a native library that did not load, a bake that failed).</summary>
public sealed class NavigationException : Exception
{
    /// <summary>Makes the exception with its message.</summary>
    public NavigationException(string message)
        : base(message)
    {
    }

    /// <summary>Makes the exception with its message and the exception that caused it.</summary>
    public NavigationException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
