using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;

namespace Weft.Editor.Tests;

/// <summary>One widget the inspector drew: what kind, its label, and what it was shown with.</summary>
internal sealed record DrawnWidget(string Kind, string Label, bool Mixed, bool Disabled, string Text = "", double[] Numbers = null!, IReadOnlyList<string>? Items = null, int Selected = -1, double Speed = 0, double Min = 0, double Max = 0, string Format = "", AssetFieldView? Asset = null);

/// <summary>
/// An <see cref="IInspectorUi"/> that records what was drawn and answers as a person would: a script says which widget the person changed (by its label) and to what. No ImGui, so the drawers and the
/// inspector view are driven without a window.
/// </summary>
internal sealed class FakeInspectorUi : IInspectorUi
{
    private readonly Stack<string> _ids = new();
    private readonly Stack<bool> _disabledStack = new();

    private bool IsDisabled => _disabledStack.Contains(true);

    public List<DrawnWidget> Drawn { get; } = [];

    public List<string> Headings { get; } = [];

    public List<string> Tooltips { get; } = [];

    public List<string> Texts { get; } = [];

    /// <summary>The numbers a drag field is changed to, by label.</summary>
    public Dictionary<string, double[]> DragTo { get; } = [];

    /// <summary>What a checkbox is changed to, by label.</summary>
    public Dictionary<string, bool> ToggleTo { get; } = [];

    /// <summary>Which item of a combo is picked, by label.</summary>
    public Dictionary<string, int> PickIndex { get; } = [];

    /// <summary>The colour a picker is changed to, by label.</summary>
    public Dictionary<string, float[]> ColorTo { get; } = [];

    /// <summary>The entity id a reference is changed to, by label (0 clears it).</summary>
    public Dictionary<string, ulong> EntityTo { get; } = [];

    /// <summary>The file the person picks in an asset field's popup, by label.</summary>
    public Dictionary<string, string> AssetPickTo { get; } = [];

    /// <summary>The file the person drops on an asset field, by label.</summary>
    public Dictionary<string, string> AssetDropTo { get; } = [];

    /// <summary>The asset fields (by label) whose <i>Clear</i> is pressed.</summary>
    public HashSet<string> AssetClear { get; } = [];

    /// <summary>The asset fields (by label) whose <i>Show in assets</i> is chosen.</summary>
    public HashSet<string> AssetShow { get; } = [];

    /// <summary>What an asset field's popup listed (the paths), by label, as of the last frame it was drawn.</summary>
    public Dictionary<string, string[]> PopupListed { get; } = [];

    /// <summary>The text a text field is changed to, by label.</summary>
    public Dictionary<string, string> TextTo { get; } = [];

    /// <summary>The buttons the person presses, by their path: the ids around them joined by <c>/</c>, then the label (<c>tags/1/Remove</c>).</summary>
    public HashSet<string> Pressed { get; } = [];

    /// <summary>The error texts that were drawn.</summary>
    public List<string> Errors { get; } = [];

    /// <summary>The fields (the ids around their context menu, outermost first) on which the person right-clicks and chooses the reset.</summary>
    public HashSet<string> ResetOn { get; } = [];

    /// <summary>The nodes (flags fields) are open.</summary>
    public bool NodesOpen { get; set; } = true;

    /// <summary>The nodes (by id) that are closed all the same.</summary>
    public HashSet<string> ClosedNodes { get; } = [];

    /// <summary>The widgets (by label) the person is still holding: <see cref="ItemActive"/> is true right after one of them is drawn.</summary>
    public HashSet<string> HeldOn { get; } = [];

    /// <summary>The widgets (by label) the person let go of after a change: <see cref="ItemDeactivatedAfterEdit"/> is true right after one of them is drawn.</summary>
    public HashSet<string> ReleasedOn { get; } = [];

    private string _last = "";

    public bool ItemActive => HeldOn.Contains(_last);

    public bool ItemDeactivatedAfterEdit => ReleasedOn.Contains(_last);

    public void PushId(string id)
    {
        _ids.Push(id);
        _last = "";
    }

    public void PopId() => _ids.Pop();

    public void BeginDisabled(bool disabled) => _disabledStack.Push(disabled);

    public void EndDisabled() => _disabledStack.Pop();

    public void Heading(string text) => Headings.Add(text);

    public void Text(string text) => Texts.Add(text);

    public void Tooltip(string text) => Tooltips.Add(text);

    public DrawnWidget Single(string kind, string label) => Drawn.Single(w => w.Kind == kind && w.Label == label);

    public bool Drag(string label, Span<double> values, double speed, double min, double max, string format, bool mixed)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("drag", label, mixed, IsDisabled, Numbers: values.ToArray(), Speed: speed, Min: min, Max: max, Format: format));
        if (!DragTo.TryGetValue(label, out double[]? to))
        {
            return false;
        }

        to.CopyTo(values);
        return true;
    }

    public bool Toggle(string label, ref bool value, bool mixed)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("toggle", label, mixed, IsDisabled, Numbers: [value ? 1 : 0]));
        if (!ToggleTo.TryGetValue(label, out bool to))
        {
            return false;
        }

        value = to;
        return true;
    }

    public int Combo(string label, string preview, IReadOnlyList<string> items, int selected)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("combo", label, false, IsDisabled, Text: preview, Items: items, Selected: selected));
        return PickIndex.GetValueOrDefault(label, -1);
    }

    public bool BeginNode(string id, string text)
    {
        _last = id;
        Drawn.Add(new DrawnWidget("node", id, false, IsDisabled, Text: text));
        return NodesOpen && !ClosedNodes.Contains(id);
    }

    public void EndNode()
    {
    }

    public bool Color(string label, Span<float> rgb, bool mixed)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("color", label, mixed, IsDisabled, Numbers: rgb.ToArray().Select(c => (double)c).ToArray()));
        if (!ColorTo.TryGetValue(label, out float[]? to))
        {
            return false;
        }

        to.CopyTo(rgb);
        return true;
    }

    public bool EntityReference(string label, string text, ref ulong id, bool mixed)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("entity", label, mixed, IsDisabled, Text: text));
        if (!EntityTo.TryGetValue(label, out ulong to))
        {
            return false;
        }

        id = to;
        return true;
    }

    public AssetFieldResult NameReference(string label, in AssetFieldView view, string title, IReadOnlyList<ListedName> names)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("name", label, view.Mixed, IsDisabled, Text: view.ShownText, Asset: view));
        PopupListed[label] = [.. names.Select(n => new string(' ', n.Depth) + n.Name + (n.Note is null ? "" : $" ({n.Note})"))];
        if (AssetPickTo.TryGetValue(label, out string? picked))
        {
            return new AssetFieldResult(AssetFieldAction.Pick, picked);
        }

        return AssetClear.Contains(label) ? new AssetFieldResult(AssetFieldAction.Clear) : default;
    }

    public AssetFieldResult AssetReference(string label, in AssetFieldView view, AssetPicker picker)
    {
        _last = label;
        Drawn.Add(new DrawnWidget("asset", label, view.Mixed, IsDisabled, Text: view.Text, Asset: view));
        PopupListed[label] = [.. picker.Results.Select(e => e.Path)];
        if (AssetPickTo.TryGetValue(label, out string? picked))
        {
            return new AssetFieldResult(AssetFieldAction.Pick, picked);
        }

        if (AssetDropTo.TryGetValue(label, out string? dropped))
        {
            return new AssetFieldResult(AssetFieldAction.Drop, dropped);
        }

        if (AssetClear.Contains(label))
        {
            return new AssetFieldResult(AssetFieldAction.Clear);
        }

        return AssetShow.Contains(label) ? new AssetFieldResult(AssetFieldAction.Show) : default;
    }

    public bool TextInput(string label, ref string value, bool multiline, string hint = "")
    {
        _last = label;
        if (value.Length == 0 && hint.Length > 0)
        {
            Hints.Add($"{label}: {hint}");
        }

        Drawn.Add(new DrawnWidget("text", label, false, IsDisabled, Text: value, Format: multiline ? "multiline" : "line"));
        if (!TextTo.TryGetValue(label, out string? to))
        {
            return false;
        }

        value = to;
        return true;
    }

    /// <summary>What the empty fields say in grey, each after its label.</summary>
    public List<string> Hints { get; } = [];

    /// <summary>The path of a button: the ids around it, outermost first, then its label.</summary>
    public string PathOf(string label) => string.Join('/', _ids.Reverse().Append(label));

    public bool Button(string label, IconId? icon = null)
    {
        string path = PathOf(label);
        _last = label;
        Drawn.Add(new DrawnWidget("button", path, false, IsDisabled));
        return !IsDisabled && Pressed.Contains(path);
    }

    public void SameLine()
    {
    }

    public void Progress(float fraction, string text)
    {
        _last = text;
        Drawn.Add(new DrawnWidget("progress", text, false, IsDisabled, Text: text, Numbers: [fraction]));
    }

    /// <summary>Whether the person holds Shift (see <see cref="IInspectorUi.ShiftHeld"/>).</summary>
    public bool Shift { get; set; }

    public bool ShiftHeld => Shift;

    public void ErrorText(string text) => Errors.Add(text);

    /// <summary>The context menus drawn, by the ids around them, outermost first: two with the same ids are one popup in ImGui.</summary>
    public List<string> ContextMenus { get; } = [];

    public bool ContextMenuItem(string label)
    {
        string path = string.Join('/', _ids.Reverse());
        ContextMenus.Add(path);
        return ResetOn.Contains(path);
    }

    /// <summary>The fields (the ids around them, outermost first) that have the arrow that puts their default back.</summary>
    public List<string> Arrows { get; } = [];

    /// <summary>The fields whose arrow the person presses.</summary>
    public HashSet<string> ArrowOn { get; } = [];

    private bool _arrow;

    public void BeginResettable(bool changed)
    {
        _arrow = changed;
        if (changed)
        {
            Arrows.Add(string.Join('/', _ids.Reverse()));
        }
    }

    public bool EndResettable() => _arrow && ArrowOn.Contains(string.Join('/', _ids.Reverse()));

    /// <summary>Forgets what was drawn and what the person is doing, for the next frame.</summary>
    public void NextFrame()
    {
        Drawn.Clear();
        ContextMenus.Clear();
        Headings.Clear();
        Tooltips.Clear();
        Texts.Clear();
        DragTo.Clear();
        ToggleTo.Clear();
        PickIndex.Clear();
        ColorTo.Clear();
        EntityTo.Clear();
        AssetPickTo.Clear();
        AssetDropTo.Clear();
        AssetClear.Clear();
        AssetShow.Clear();
        TextTo.Clear();
        Pressed.Clear();
        Errors.Clear();
        ResetOn.Clear();
        Hints.Clear();
        Arrows.Clear();
        ArrowOn.Clear();
        HeldOn.Clear();
        ReleasedOn.Clear();
    }
}
