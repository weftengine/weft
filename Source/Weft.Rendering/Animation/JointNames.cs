using System;
using System.Collections.Generic;

namespace Weft.Rendering.Animation;

/// <summary>
/// The ids of the names of joints and sockets, for components: those hold numbers, and <see cref="Attachment.Joint"/> is one of these. The same name has the same id for every model of a <see cref="ModelLibrary"/>, whether a model has
/// a joint of that name or not; the ids mean nothing in another run.
/// </summary>
public sealed class JointNames
{
    /// <summary>The longest name that gets an id.</summary>
    public const int MaxLength = 256;

    private readonly List<string> _names = [];
    private readonly Dictionary<string, uint> _ids = new(StringComparer.Ordinal);

    internal JointNames()
    {
    }

    /// <summary>The id of <paramref name="name"/>, which is the same for every call; 0 for the empty name.</summary>
    /// <exception cref="ArgumentException">The name is longer than <see cref="MaxLength"/>.</exception>
    public uint IdOf(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0)
        {
            return 0;
        }

        if (_ids.TryGetValue(name, out uint id))
        {
            return id;
        }

        if (name.Length > MaxLength)
        {
            throw new ArgumentException($"The name of a joint has at most {MaxLength} characters.", nameof(name));
        }

        _names.Add(name);
        id = (uint)_names.Count;
        _ids[name] = id;
        return id;
    }

    /// <summary>The name that has <paramref name="id"/>, or null for 0 and for a number that is no id.</summary>
    public string? NameOf(uint id) => id > 0 && id <= _names.Count ? _names[(int)id - 1] : null;
}
