namespace Weft.Reflection;

/// <summary>What a <see cref="Value"/> holds.</summary>
public enum ValueKind : byte
{
    Nil,
    Bool,

    /// <summary>A 64-bit integer. Scripts only have doubles, so the bridge converts by the declared type.</summary>
    Int,
    Float,
    String,
    Vector3,

    /// <summary>A rotation: the <c>Quat</c> userdata in scripts.</summary>
    Quaternion,
    Enum,
    Object,
    Entity,
    Function,
    List,

    /// <summary>A script's table, kept by reference (<see cref="ScriptTable"/>).</summary>
    Table,

    /// <summary>A block of bytes: the <c>buffer</c> of scripts (<see cref="Value.ToBuffer"/>). Only a few engine calls take one (replication's remote calls); the registry has no member type for it.</summary>
    Buffer,
}
