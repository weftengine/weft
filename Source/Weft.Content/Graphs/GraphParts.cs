using System;
using System.Collections.Generic;
using Weft.Content.Animation;
using Weft.Core.Assets;

namespace Weft.Content.Graphs;

/// <summary>Which way data flows through a <see cref="GraphPin"/>.</summary>
public enum GraphPinDirection
{
    /// <summary>The pin receives: a link ends at it.</summary>
    In,

    /// <summary>The pin gives: a link starts at it.</summary>
    Out,
}

/// <summary>
/// A named connection point of a <see cref="GraphNode"/>. A node may have an input and an output pin of one name; two pins of one direction have different names.
/// </summary>
/// <param name="Name">The name, an identifier (<see cref="GraphDocument.IsIdentifier"/>), used by links.</param>
/// <param name="Direction">Whether the pin receives or gives.</param>
/// <param name="Type">What the pin carries, an identifier the consumer defines (<c>float</c>, <c>vec3</c>, <c>flow</c>), or empty when the pin is untyped. The document does not compare the types of the two ends of a link: the registry of the graph's format does.</param>
/// <param name="MaxLinks">For an input pin, how many links may end at it when it is not the graph's <see cref="GraphDocument.InputLinks"/>; null for the graph's number. Always null for an output pin, which accepts any number.</param>
public sealed record GraphPin(string Name, GraphPinDirection Direction, string Type = "", int? MaxLinks = null);

/// <summary>
/// One property of a node: a name and either a text the consumer interprets (<see cref="Text"/>) or an asset the node uses (<see cref="Asset"/>), which a rename or a move of the asset rewrites.
/// </summary>
public sealed record GraphProperty
{
    private GraphProperty(string name, string value, AssetRef reference, bool isReference)
    {
        Name = name;
        Value = value;
        Ref = reference;
        IsRef = isReference;
    }

    /// <summary>The name, an identifier, unique among the properties of the node (those that are text and those that are assets together).</summary>
    public string Name { get; }

    /// <summary>The text, or for an asset property the reference written as text. The graph does not read it: <c>"0.5"</c>, <c>"1 0 0"</c>, <c>"lerp"</c> mean what the node's type says.</summary>
    public string Value { get; }

    /// <summary>The asset an asset property names, or the empty reference for a text property.</summary>
    public AssetRef Ref { get; }

    /// <summary>Whether the property names an asset (written as <c>&lt;Ref&gt;</c>) and not a text (<c>&lt;Property&gt;</c>).</summary>
    public bool IsRef { get; }

    /// <summary>A property that is a text. The value may be empty.</summary>
    public static GraphProperty Text(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        return new GraphProperty(name, value, default, false);
    }

    /// <summary>A property that names an asset.</summary>
    public static GraphProperty Asset(string name, AssetRef reference)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new GraphProperty(name, reference.ToString(), reference, true);
    }
}

/// <summary>One node of a graph.</summary>
/// <param name="Id">The node's identity inside the graph, unique, written by whoever made the node: an integer (<c>"7"</c>) or a name (<c>"base_color"</c>); letters, digits, <c>_</c>, <c>.</c> and <c>-</c>, at most 64 characters. Links name nodes by it.</param>
/// <param name="Type">What the node is, an identifier the consumer defines (<c>math.add</c>, <c>texture</c>, <c>state</c>).</param>
/// <param name="X">Where the editor draws the node, in graph units (editor layout only; no meaning to the graph).</param>
/// <param name="Y">Where the editor draws the node, in graph units.</param>
/// <param name="Pins">The node's pins, in the order they are shown.</param>
/// <param name="Properties">The node's properties, in file order.</param>
public sealed record GraphNode(string Id, string Type, float X, float Y, IReadOnlyList<GraphPin> Pins, IReadOnlyList<GraphProperty> Properties)
{
    /// <summary>A node without pins and properties.</summary>
    public GraphNode(string id, string type, float x = 0, float y = 0)
        : this(id, type, x, y, [], [])
    {
    }

    /// <summary>
    /// The graph inside the node, or null: the states of a state machine, or what a state plays when that is not one clip. Its <see cref="GraphDocument.Uid"/>, <see cref="GraphDocument.Version"/> and
    /// <see cref="GraphDocument.Parameters"/> mean nothing: those are of the document it is in. Only an animation graph has nodes with one.
    /// </summary>
    public GraphDocument? Inner { get; init; }

    /// <summary>What scripts are told while the node plays, in file order. Only an animation graph has them.</summary>
    public IReadOnlyList<GraphEvent> Events { get; init; } = [];

    /// <summary>The pin called <paramref name="name"/> that goes <paramref name="direction"/>, or null.</summary>
    public GraphPin? FindPin(string name, GraphPinDirection direction)
    {
        foreach (GraphPin pin in Pins)
        {
            if (pin.Direction == direction && pin.Name == name)
            {
                return pin;
            }
        }

        return null;
    }

    /// <summary>The property called <paramref name="name"/>, or null.</summary>
    public GraphProperty? FindProperty(string name)
    {
        foreach (GraphProperty property in Properties)
        {
            if (property.Name == name)
            {
                return property;
            }
        }

        return null;
    }
}

/// <summary>A link from an output pin to an input pin.</summary>
/// <param name="FromNode">The id of the node the link starts at.</param>
/// <param name="FromPin">The output pin of that node.</param>
/// <param name="ToNode">The id of the node the link ends at.</param>
/// <param name="ToPin">The input pin of that node.</param>
public sealed record GraphLink(string FromNode, string FromPin, string ToNode, string ToPin);

/// <summary>A free-floating note: a text on a rectangle. It belongs to no node and the graph does not read it.</summary>
/// <param name="X">The left edge, in graph units.</param>
/// <param name="Y">The top edge, in graph units.</param>
/// <param name="Width">The width, above 0.</param>
/// <param name="Height">The height, above 0.</param>
/// <param name="Text">The note, at most <see cref="GraphDocument.MaxTextLength"/> characters; line breaks are kept.</param>
public sealed record GraphComment(float X, float Y, float Width, float Height, string Text);

/// <summary>A titled frame drawn behind the nodes it covers: it groups them for the eye and holds none (the nodes inside are the ones whose position is inside).</summary>
/// <param name="Title">The title, at most <see cref="GraphDocument.MaxTitleLength"/> characters.</param>
/// <param name="X">The left edge, in graph units.</param>
/// <param name="Y">The top edge, in graph units.</param>
/// <param name="Width">The width, above 0.</param>
/// <param name="Height">The height, above 0.</param>
public sealed record GraphGroup(string Title, float X, float Y, float Width, float Height);

#pragma warning disable CA1720 // names follow the format and what they hold (Integer)
/// <summary>What a <see cref="GraphParameter"/> holds.</summary>
public enum GraphParameterType : byte
{
    /// <summary>A number.</summary>
    Number,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>Yes or no.</summary>
    Boolean,

    /// <summary>A yes that is taken back by the transition that uses it: a jump, a hit.</summary>
    Trigger,
}
#pragma warning restore CA1720

/// <summary>A value that scripts set and an animation graph reads.</summary>
/// <param name="Name">The name scripts use, at most <see cref="GraphDocument.MaxNameLength"/> characters. Used once in a graph.</param>
/// <param name="Type">What it holds.</param>
/// <param name="Value">What it is until a script sets it: a number, <c>true</c> or <c>false</c>; empty for 0 or no.</param>
public sealed record GraphParameter(string Name, GraphParameterType Type, string Value = "");

/// <summary>One condition of a <see cref="GraphTransition"/>.</summary>
/// <param name="Parameter">The name of the parameter it looks at.</param>
/// <param name="Compare">How the parameter compares to <paramref name="Value"/>.</param>
/// <param name="Value">A number, <c>true</c> or <c>false</c>.</param>
public sealed record GraphCondition(string Parameter, TransitionCompare Compare = TransitionCompare.Equal, string Value = GraphCondition.True)
{
    /// <summary>What a condition compares to when it does not say: a yes/no parameter that is yes, a trigger that is set.</summary>
    public const string True = "true";
}

/// <summary>How a transition goes from one pose to the other.</summary>
public enum TransitionCurve : byte
{
    /// <summary>At one speed.</summary>
    Linear,

    /// <summary>Slow at both ends.</summary>
    Smooth,

    /// <summary>Slow at first.</summary>
    EaseIn,

    /// <summary>Slow at the end.</summary>
    EaseOut,
}

/// <summary>Which transitions may begin while another goes on. Those of any state may, unless none may.</summary>
[Flags]
public enum TransitionInterrupt : byte
{
    /// <summary>None: it is always finished.</summary>
    None = 0,

    /// <summary>Those of the state it goes to.</summary>
    Target = 1,

    /// <summary>Those of the state it leaves.</summary>
    Source = 2,

    /// <summary>Those of both; the state it goes to is looked at first.</summary>
    Both = Target | Source,
}

/// <summary>A way from one state of a state machine to another. When several could begin, the first in the file does.</summary>
/// <param name="From">The id of the state it leaves, or of the node for any state.</param>
/// <param name="To">The id of the state it goes to.</param>
public sealed record GraphTransition(string From, string To)
{
    /// <summary>The seconds a transition takes when it does not say.</summary>
    public const float DefaultDuration = 0.2f;

    /// <summary>What has to hold for it to begin: all of them.</summary>
    public IReadOnlyList<GraphCondition> Conditions { get; init; } = [];

    /// <summary>How long one pose takes to become the other, in seconds.</summary>
    public float Duration { get; init; } = DefaultDuration;

    /// <summary>How it goes from one pose to the other.</summary>
    public TransitionCurve Curve { get; init; }

    /// <summary>How much of the state has to have played: 1 is its whole length, 0.5 half of it, 2 two loops. Null when it does not wait.</summary>
    public float? Exit { get; init; }

    /// <summary>Which transitions may begin while this one goes on.</summary>
    public TransitionInterrupt Interrupt { get; init; } = TransitionInterrupt.Target;

    /// <summary>Whether the state it goes to begins where the one it leaves is, as a share of their lengths: a walk that becomes a run goes on with the same foot.</summary>
    public bool Sync { get; init; }
}

/// <summary>When a <see cref="GraphEvent"/> happens.</summary>
public enum GraphEventMoment : byte
{
    /// <summary>When the clip comes past <see cref="GraphEvent.Time"/>.</summary>
    Time,

    /// <summary>When the state is entered.</summary>
    Enter,

    /// <summary>When the state is left.</summary>
    Leave,
}

/// <summary>Something that scripts are told while a node plays.</summary>
/// <param name="Name">What scripts get.</param>
/// <param name="Moment">When.</param>
/// <param name="Time">For <see cref="GraphEventMoment.Time"/>, the time of the clip in seconds.</param>
public sealed record GraphEvent(string Name, GraphEventMoment Moment, float Time = 0f);
