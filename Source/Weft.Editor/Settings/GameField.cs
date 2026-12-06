using System;

namespace Weft.Editor.Settings;

/// <summary>What a field of the game manifest holds, which decides how it is edited and checked.</summary>
public enum GameFieldKind
{
    /// <summary>One line of text.</summary>
    Text,

    /// <summary>Text of several lines (the description).</summary>
    Multiline,

    /// <summary>A version, <c>major.minor.patch</c>.</summary>
    Version,

    /// <summary>The range of engine versions the game runs on (<c>&gt;=0.2</c>).</summary>
    EngineRange,

    /// <summary>A whole number.</summary>
    Number,

    /// <summary>Yes or no (<c>true</c> or <c>false</c> in the file).</summary>
    Toggle,

    /// <summary>A scene of the game folder, as a path inside it (picked, not typed).</summary>
    Scene,

    /// <summary>A PNG image of the game folder, as a path inside it (picked, not typed).</summary>
    Image,
}

/// <summary>
/// One field of the game manifest as the settings form edits it: the attribute it stands for, the text it holds now and the text the file had, what the engine uses when the file says nothing, and what is wrong with it.
/// Only <see cref="GameSettingsForm"/> changes a field, so every change is checked.
/// </summary>
public sealed class GameField
{
    internal GameField(string id, string label, string section, string help, GameFieldKind kind, string element, string attribute, bool required = false, string defaultText = "")
    {
        Id = id;
        Label = label;
        Section = section;
        Help = help;
        Kind = kind;
        Element = element;
        Attribute = attribute;
        Required = required;
        DefaultText = defaultText;
    }

    /// <summary>A short name that does not change (<c>name</c>, <c>window.width</c>): what tests and the move offer call the field by.</summary>
    public string Id { get; }

    /// <summary>What a person reads next to the field.</summary>
    public string Label { get; }

    /// <summary>The group of fields it is drawn in.</summary>
    public string Section { get; }

    /// <summary>A sentence for the tooltip: what the field is for and what it accepts.</summary>
    public string Help { get; }

    /// <summary>How the field is edited.</summary>
    public GameFieldKind Kind { get; }

    /// <summary>The child element of <c>&lt;Game&gt;</c> the attribute is on (<c>Window</c>), or empty for <c>&lt;Game&gt;</c> itself.</summary>
    public string Element { get; }

    /// <summary>The attribute's name in <c>game.wgam</c>.</summary>
    public string Attribute { get; }

    /// <summary>The game cannot be without it (<c>name</c>, <c>organization</c>, <c>version</c>): it cannot be emptied.</summary>
    public bool Required { get; }

    /// <summary>What the engine uses when the file does not say (<c>1280</c> for the window's width); empty for a field that has none or whose default follows other fields (see <see cref="Placeholder"/>).</summary>
    public string DefaultText { get; }

    /// <summary>The text the field holds now (what is typed or picked; <c>true</c> or <c>false</c> for a toggle, a path inside the game folder for a scene or an image, empty for none).</summary>
    public string Value { get; internal set; } = "";

    /// <summary>The text the file had when it was read (the manifest's own default when the file did not say).</summary>
    public string Original { get; internal set; } = "";

    /// <summary>The value the engine will use when the field is empty and it follows other fields (the executable from the name): shown greyed, never written. Empty when there is none.</summary>
    public string Placeholder { get; internal set; } = "";

    /// <summary>Why the value cannot be written (the manifest's own message, or what the editor found wrong with a file): the form cannot be applied while any field has one. Null when it is fine.</summary>
    public string? Problem { get; internal set; }

    /// <summary>Something worth saying that does not stop a save (an icon smaller than advised, a file that is not there but was not changed). Null for none.</summary>
    public string? Warning { get; internal set; }

    /// <summary>The value is not the one in the file.</summary>
    public bool IsDirty => !string.Equals(Canonical(Value), Canonical(Original), StringComparison.Ordinal);

    /// <summary>The toggle's value; false for a field that is not one.</summary>
    public bool BoolValue => Value == "true";

    /// <summary>A field whose value can be written as none: an optional attribute is taken out, a scene or an icon takes its element out.</summary>
    internal bool Removable => Kind is GameFieldKind.Scene or GameFieldKind.Image || (Element.Length == 0 && !Required);

    /// <summary>The text two values are compared by: surrounding white space does not count for what is not free text, <c>*</c> is the same as no range, and no Steam app id is 0.</summary>
    internal string Canonical(string text) => Kind switch
    {
        GameFieldKind.Text or GameFieldKind.Multiline => text,
        GameFieldKind.EngineRange => text.Trim() == "*" ? "" : text.Trim(),
        GameFieldKind.Number when Id == "steamAppId" => text.Trim() == "0" ? "" : text.Trim(),
        _ => text.Trim(),
    };
}
