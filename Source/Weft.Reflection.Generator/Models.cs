using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Weft.Reflection.Generator;

// What the analyzer reads, as plain data that compares by value: the compiler runs the generator again after every edit, and what is equal to what it was needs no code written. So nothing here may hold a
// symbol, a syntax node, a Location or a Diagnostic: those are other objects each time, and keep the whole compilation alive.

/// <summary>A list that equals another with the same items.</summary>
internal sealed class ValueList<T> : List<T>, IEquatable<ValueList<T>>
{
    public bool Equals(ValueList<T>? other) => other is not null && this.SequenceEqual(other);

    public override bool Equals(object? obj) => Equals(obj as ValueList<T>);

    public override int GetHashCode()
    {
        int hash = Count;
        foreach (T item in this)
        {
            hash = unchecked((hash * 31) + (item?.GetHashCode() ?? 0));
        }

        return hash;
    }
}

/// <summary>Where something is in the source.</summary>
internal sealed record Place
{
    public string File { get; set; } = "";

    public TextSpan Span { get; set; }

    public LinePositionSpan Lines { get; set; }

    public static Place? Of(Location? location) =>
        location is { IsInSource: true } ? new Place { File = location.SourceTree!.FilePath, Span = location.SourceSpan, Lines = location.GetLineSpan().Span } : null;

    public Location ToLocation() => Location.Create(File, Span, Lines);
}

/// <summary>A diagnostic to report.</summary>
internal sealed record Problem
{
    public DiagnosticDescriptor Descriptor { get; set; } = null!;

    public Place? Where { get; set; }

    public ValueList<object> Arguments { get; } = [];

    public Diagnostic ToDiagnostic() => Diagnostic.Create(Descriptor, Where?.ToLocation() ?? Location.None, [.. Arguments]);
}

/// <summary>What a member's type is to the registry.</summary>
internal enum Shape
{
    Bool,
    Int,
    Float,
    String,
    Vector3,
    Quaternion,
    Enum,
    Object,
    Entity,
    Function,
    Table,
    List,
    Any,
}

internal enum ListKind
{
    Array,
    List,
    ReadOnlyList,
}

/// <summary>A C# type that the registry supports, with what the generated code needs to convert it to and from a <c>Value</c>.</summary>
internal sealed record TypeModel
{
    public Shape Shape { get; set; }

    /// <summary>The fully qualified C# name, without a nullable annotation.</summary>
    public string CsType { get; set; } = "";

    public bool Nullable { get; set; }

    public bool IsValueType { get; set; }

    /// <summary>For <see cref="Shape.Int"/>: the suffix of the <c>Value.ToXxx</c> method (Int32, UInt64…).</summary>
    public string IntegerName { get; set; } = "";

    public bool IsUnsigned64 { get; set; }

    /// <summary>For <see cref="Shape.String"/>: true for <c>Weft.Core.Assets.AssetRef</c>, which scripts see as its text form.</summary>
    public bool IsAssetRef { get; set; }

    /// <summary>For <see cref="Shape.Float"/>: true for <c>double</c>.</summary>
    public bool IsDouble { get; set; }

    /// <summary>For <see cref="Shape.Vector3"/>: true for <c>Double3</c>, a world position that scripts see as a float vector.</summary>
    public bool IsDouble3 { get; set; }

    /// <summary>For <see cref="Shape.Enum"/> and <see cref="Shape.Object"/>: the registry name.</summary>
    public string RegistryName { get; set; } = "";

    /// <summary>For <see cref="Shape.Enum"/>: the key into the generated enum cache.</summary>
    public string EnumKey { get; set; } = "";

    public TypeModel? Element { get; set; }

    public ListKind ListKind { get; set; }
}

internal sealed record EnumModel
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public bool IsFlags { get; set; }

    public string? Doc { get; set; }

    /// <summary>Where the enum is declared, for a diagnostic about it; null for an enum of another assembly.</summary>
    public Place? Location { get; set; }

    public ValueList<KeyValuePair<string, long>> Members { get; } = [];
}

internal sealed record ParameterModel
{
    public string Name { get; set; } = "";

    public TypeModel Type { get; set; } = null!;

    /// <summary>The source text of the default value, or null when the parameter is required.</summary>
    public string? Default { get; set; }
}

internal sealed record PropertyModel
{
    public string Name { get; set; } = "";

    public string ScriptName { get; set; } = "";

    public TypeModel Type { get; set; } = null!;

    public bool CanWrite { get; set; }

    public string? Doc { get; set; }

    /// <summary>The C# expression of its <c>InspectorMeta</c>, or null when the property carries no hints.</summary>
    public string? Meta { get; set; }
}

internal sealed record MethodModel
{
    public string Name { get; set; } = "";

    public string ScriptName { get; set; } = "";

    public bool IsStatic { get; set; }

    public ValueList<ParameterModel> Parameters { get; } = [];

    /// <summary>Empty for <c>void</c>; one per item for a tuple.</summary>
    public ValueList<TypeModel> Results { get; } = [];

    public bool ReturnsTuple { get; set; }

    public string? Doc { get; set; }
}

internal sealed record SignalModel
{
    public string Name { get; set; } = "";

    public string ScriptName { get; set; } = "";

    public ValueList<TypeModel> Parameters { get; } = [];

    public string? Doc { get; set; }
}

internal sealed record FieldModel
{
    public string Name { get; set; } = "";

    /// <summary>The <c>FieldKind</c> member.</summary>
    public string Kind { get; set; } = "";

    public string CsType { get; set; } = "";

    public int Alignment { get; set; }

    public string? Doc { get; set; }

    /// <summary>The C# expression of its <c>InspectorMeta</c>, or null when the field carries no hints.</summary>
    public string? Meta { get; set; }

    /// <summary>For the <c>AssetRef</c> kind: the asset type from <c>[Property(Asset = "…")]</c>; null for every other kind.</summary>
    public string? AssetType { get; set; }

    /// <summary>For an integer field that holds an enum's values: the registry name of the enum (<c>FieldDef.Enum</c>); null for every other field.</summary>
    public string? Enum { get; set; }
}

internal enum DescribedKind
{
    Class,
    Component,
    Library,
}

/// <summary>A type with one of our attributes, as plain data.</summary>
internal sealed record Described
{
    public DescribedKind Kind { get; set; }

    public string Namespace { get; set; } = "";

    /// <summary>The containing types, outermost first, as declaration keywords: <c>class Outer</c>.</summary>
    public ValueList<string> Containers { get; } = [];

    public string TypeName { get; set; } = "";

    /// <summary>The declaration keyword and name: <c>class Foo</c>, <c>struct Bar</c>.</summary>
    public string Declaration { get; set; } = "";

    public string FullName { get; set; } = "";

    public string RegistryName { get; set; } = "";

    public string BaseName { get; set; } = "EngineObject";

    public bool Scriptable { get; set; } = true;

    public bool ModsBlocked { get; set; }

    public bool Creatable { get; set; }

    /// <summary>For a component: <c>[Component(Local = true)]</c>.</summary>
    public bool Local { get; set; }

    public string? Doc { get; set; }

    public ValueList<PropertyModel> Properties { get; } = [];

    public ValueList<MethodModel> Methods { get; } = [];

    public ValueList<SignalModel> Signals { get; } = [];

    public ValueList<FieldModel> Fields { get; } = [];

    public ValueList<EnumModel> Enums { get; } = [];

    public ValueList<Problem> Diagnostics { get; } = [];

    public bool HasErrors { get; set; }
}
