using System;
using System.Collections.Generic;
using Weft.Editor.Assets;
using Weft.Editor.Icons;

namespace Weft.Editor.Inspector;

/// <summary>
/// The widgets the inspector draws with, as an interface: the drawers and the inspector view only talk to this, so a test drives them with a fake that answers as a person would, and only
/// <see cref="ImGuiInspectorUi"/> knows ImGui. Every widget method returns true when the person changed the value this frame (and has written it into the argument). The calls are immediate-mode:
/// draw, look at <see cref="ItemActive"/>, draw the next.
/// </summary>
public interface IInspectorUi
{
    /// <summary>The last widget is being dragged or typed in: a change is not the end of the gesture yet.</summary>
    bool ItemActive { get; }

    /// <summary>The last widget was let go of after a change: the gesture is over.</summary>
    bool ItemDeactivatedAfterEdit { get; }

    /// <summary>Starts a scope in which ids are unique (a field's name); also forgets the state of the last widget.</summary>
    void PushId(string id);

    /// <summary>Ends the scope of <see cref="PushId"/>.</summary>
    void PopId();

    /// <summary>Greys out and blocks what is drawn until <see cref="EndDisabled"/>.</summary>
    void BeginDisabled(bool disabled);

    /// <summary>Ends <see cref="BeginDisabled"/>.</summary>
    void EndDisabled();

    /// <summary>A heading over a group of fields (a category).</summary>
    void Heading(string text);

    /// <summary>A line of text.</summary>
    void Text(string text);

    /// <summary>A value that is only shown, in the column of the fields, with its label in the column of the labels. A long one goes on in the next lines.</summary>
    void Row(string label, string value) => Text($"{label}: {value}");

    /// <summary>A tooltip for the last widget, shown while it is hovered.</summary>
    void Tooltip(string text);

    /// <summary>
    /// One to four numbers as drag fields (a slider for a single number with both limits). <paramref name="min"/> and <paramref name="max"/> are NaN for no limit. With <paramref name="mixed"/> the
    /// field shows that the selected entities differ instead of a number.
    /// </summary>
    bool Drag(string label, Span<double> values, double speed, double min, double max, string format, bool mixed);

    /// <summary>A checkbox; <paramref name="mixed"/> shows the dash of a field the selected entities disagree on.</summary>
    bool Toggle(string label, ref bool value, bool mixed);

    /// <summary>A combo box that shows <paramref name="preview"/> and lists <paramref name="items"/>; returns the index of the one picked this frame, or -1.</summary>
    int Combo(string label, string preview, IReadOnlyList<string> items, int selected);

    /// <summary>A node that opens to show widgets (the checkboxes of a flags field), with <paramref name="text"/> as its caption and <paramref name="id"/> to tell it apart; call <see cref="EndNode"/> only when it returns true.</summary>
    bool BeginNode(string id, string text);

    /// <summary>Like <see cref="BeginNode(string, string)"/>, and with <paramref name="defaultOpen"/> the node starts open (the person can still close it): for a few checkboxes that are what the field is.</summary>
    bool BeginNode(string id, string text, bool defaultOpen) => BeginNode(id, text);

    /// <summary>Begins a part of a form under a bar with <paramref name="text"/> that folds it away. True while it is open: draw what is in it, then call <see cref="EndSection"/>.</summary>
    bool BeginSection(string id, string text, bool defaultOpen = true) => BeginNode(id, text, defaultOpen);

    /// <summary>Ends what <see cref="BeginSection"/> began, when that returned true.</summary>
    void EndSection() => EndNode();

    /// <summary>A bar that is <paramref name="fraction"/> (0 to 1) full, with <paramref name="text"/> on it: how far a job has got. A widget that cannot draw one draws nothing.</summary>
    void Progress(float fraction, string text)
    {
    }

    /// <summary>Whether the Shift key is held down: a button can do more with it (Stop clears the particles). A widget that cannot tell says no.</summary>
    bool ShiftHeld => false;

    /// <summary>Ends a node that <see cref="BeginNode(string, string)"/> opened.</summary>
    void EndNode();

    /// <summary>A colour picker over three linear floats: values above one are allowed (a light can be brighter than white) and kept.</summary>
    bool Color(string label, Span<float> rgb, bool mixed);

    /// <summary>
    /// A reference to another entity: a button with <paramref name="text"/> that accepts a dropped entity, and a clear button. <paramref name="id"/> is the entity id (0 for none); it changes when an
    /// entity is dropped or cleared.
    /// </summary>
    bool EntityReference(string label, string text, ref ulong id, bool mixed);

    /// <summary>
    /// An asset reference: a button with the file's name (<see cref="AssetFieldView.Text"/>, red when broken, the detail as its tooltip) that opens a popup with a filter box and the files of
    /// <paramref name="picker"/>'s type (only the rows on the screen are drawn), accepts a file dragged from the asset browser, and has a clear button and a <i>Show in assets</i> menu. Returns what the
    /// person did; the drawer decides what it means.
    /// </summary>
    AssetFieldResult AssetReference(string label, in AssetFieldView view, AssetPicker picker);

    /// <summary>
    /// A field that holds one of <paramref name="names"/>: like <see cref="AssetReference"/>, with the names in the popup (<paramref name="title"/> over them, indented as they say until a filter is typed) and nothing to drop.
    /// A <see cref="AssetFieldAction.Pick"/> has the name chosen as its path. A widget that cannot draw one says that nothing was done.
    /// </summary>
    AssetFieldResult NameReference(string label, in AssetFieldView view, string title, IReadOnlyList<ListedName> names) => default;

    /// <summary>
    /// A text field: one line, or with <paramref name="multiline"/> a box of several. Returns true when the person changed the text this frame (and has written it into <paramref name="value"/>).
    /// While a line is empty <paramref name="hint"/> is shown in it, in grey: what it means to leave it so.
    /// </summary>
    bool TextInput(string label, ref string value, bool multiline, string hint = "");

    /// <summary>A small button, with <paramref name="icon"/> before its text when there is one and the editor has it; true when it was pressed this frame. Give buttons of the same label their own id scope (<see cref="PushId"/>).</summary>
    bool Button(string label, IconId? icon = null);

    /// <summary>Puts the next widget on the same line as the last.</summary>
    void SameLine();

    /// <summary>A line of text in the colour of an error (a setter that refused a value).</summary>
    void ErrorText(string text);

    /// <summary>The menu of a right click on the last widget, with one entry; true when it was chosen.</summary>
    bool ContextMenuItem(string label);

    /// <summary>Marks a field as overridden from a prefab (accent bar and text tint).</summary>
    void BeginOverridden(bool overridden) { }

    /// <summary>Begins a field whose value can be put back to its default: with <paramref name="changed"/> it is not the default, and the row has an arrow for that.</summary>
    void BeginResettable(bool changed) { }

    /// <summary>Ends <see cref="BeginResettable"/>; true when the arrow was pressed.</summary>
    bool EndResettable() => false;

    /// <summary>Ends <see cref="BeginOverridden"/>.</summary>
    void EndOverridden(bool overridden) { }

    /// <summary>Begins a multi-item context menu on the last widget; call <see cref="EndFieldContextMenu"/> only when true.</summary>
    bool BeginFieldContextMenu() => false;

    /// <summary>Draws an option inside an open <see cref="BeginFieldContextMenu"/>; true when chosen.</summary>
    bool ContextMenuOption(string label, bool enabled = true) => false;

    /// <summary>Ends a menu opened by <see cref="BeginFieldContextMenu"/>.</summary>
    void EndFieldContextMenu() { }
}
