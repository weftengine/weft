namespace Weft.Editor.Inspector;

/// <summary>What an asset field shows, worked out by the drawer so that the widget only draws it.</summary>
/// <param name="Text">What is on the button: the file's name, <c>None</c>, <c>---</c> when the selected entities differ, or for a broken reference the text it was written as.</param>
/// <param name="Detail">The tooltip: the file's full path and its <c>uid://</c>, or what is wrong with a broken reference; null for none.</param>
/// <param name="Broken">The reference names something that is not there (or nothing that can be saved): drawn in red, with its text kept.</param>
/// <param name="Mixed">The selected entities have different values.</param>
/// <param name="CanShow">There is a file to show in the asset browser.</param>
/// <param name="Problem">A message about the last pick (it could not be used), drawn in red under the field; null for none.</param>
/// <param name="Placeholder">What an empty field says in place of <see cref="NoneText"/> (in the same grey): what the field is when it holds nothing, such as the model's own material for a slot; null for <see cref="NoneText"/>.</param>
public readonly record struct AssetFieldView(string Text, string? Detail, bool Broken, bool Mixed, bool CanShow, string? Problem = null, string? Placeholder = null)
{
    /// <summary>The text of a field that holds nothing.</summary>
    public const string NoneText = "None";

    /// <summary>The field holds nothing: there is no Clear button, and the text is grey.</summary>
    public bool Empty => Text == NoneText && Detail is null && !Broken && !Mixed;

    /// <summary>What the button says: <see cref="Text"/>, or for an empty field its <see cref="Placeholder"/> when it has one.</summary>
    public string ShownText => Empty && Placeholder is { } placeholder ? placeholder : Text;

    /// <summary>The path of the file the field names when there is one (the first line of <see cref="Detail"/>), for its picture; null for an empty, mixed or broken field.</summary>
    public string? FilePath => Empty || Mixed || Broken || Detail is null ? null : Detail.Split('\n', 2)[0];
}

/// <summary>What the person did to an asset field this frame.</summary>
public enum AssetFieldAction
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>A file was chosen in the picker popup: <see cref="AssetFieldResult.Path"/> is it.</summary>
    Pick,

    /// <summary>A file was dropped on the field (from the asset browser): <see cref="AssetFieldResult.Path"/> is it.</summary>
    Drop,

    /// <summary>The <i>Clear</i> button.</summary>
    Clear,

    /// <summary><i>Show in assets</i>.</summary>
    Show,
}

/// <summary>A name in the popup of a field that holds one of a list (<see cref="IInspectorUi.NameReference"/>).</summary>
/// <param name="Name">The name, which is what the field holds.</param>
/// <param name="Depth">How far it is indented under the ones before it.</param>
/// <param name="Note">What it is, in grey after it, or null.</param>
public readonly record struct ListedName(string Name, int Depth = 0, string? Note = null);

/// <summary>An action on an asset field, with the virtual path it names for <see cref="AssetFieldAction.Pick"/> and <see cref="AssetFieldAction.Drop"/>.</summary>
public readonly record struct AssetFieldResult(AssetFieldAction Action, string? Path = null);
