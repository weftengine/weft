using System;
using Weft.Reflection;

namespace Weft.UI;

/// <summary>
/// A data model: a script's table tied to documents. <c>&lt;p data-model="stats"&gt;{{score}}&lt;/p&gt;</c> shows <c>score</c> of the table; <c>data-if</c>, <c>data-for</c>, <c>data-class-*</c>, <c>data-style-*</c> and
/// <c>data-value</c> (which writes back what the player types) use it too, and <c>data-event-click="buy(1)"</c> calls the table's function <c>buy</c>. The table is read when RmlUi needs a value: change
/// it and say so with <see cref="Dirty"/> (or change a top-level field with <see cref="Set"/>), and the elements that show it are updated at the next frame.
/// </summary>
/// <remarks>The top-level fields are bound when the model is opened, so each has to exist then (use <c>false</c>, <c>0</c>, <c>""</c> or <c>{}</c> for a value that comes later). A field keeps its kind: a number stays a number, a list a list.</remarks>
[WeftClass]
public sealed partial class UiDataModel : EngineObject
{
    private readonly UiSystem _system;
    private bool _closed;

    internal UiDataModel(UiSystem system, string name, ScriptTable fields, nint context)
    {
        Context = context;
        _system = system;
        ModelName = name;
        Fields = fields;
    }

    internal ScriptTable Fields { get; }

    /// <summary>The RmlUi context the model is in: the screen's, or a panel's.</summary>
    internal nint Context { get; }

    internal string ModelName { get; }

    /// <summary>The name documents use in <c>data-model</c>.</summary>
    [Property]
    public string Name => ModelName;

    /// <summary>Whether the model still exists (it is closed with <see cref="Close"/>, when the module that opened it reloads, and when the UI ends).</summary>
    [Property]
    public bool IsOpen => !_closed;

    /// <summary>Says that the field (a top-level one) or, with no name, everything changed: the elements that show it are updated at the next frame. A change inside a list or struct needs the name of the whole.</summary>
    [Method]
    public void Dirty(string? name = null)
    {
        if (!_closed)
        {
            _system.DirtyModel(this, name);
        }
    }

    /// <summary>Sets a top-level field of the table and marks it dirty.</summary>
    [Method]
    public bool Set(string name, Value value)
    {
        if (_closed || !UiSystem.SetModelField(this, name, value))
        {
            return false;
        }

        _system.DirtyModel(this, name);
        return true;
    }

    /// <summary>Whether the field changed since the last frame updated the documents.</summary>
    [Method]
    public bool IsDirty(string name) => !_closed && _system.IsModelDirty(this, name);

    /// <summary>Removes the model. A document that is still open keeps what it shows and no longer follows the model. A handler of the model's own events may call it.</summary>
    [Method]
    public void Close()
    {
        if (!_closed)
        {
            _closed = true;
            _system.RemoveModel(this);
            Fields.Dispose();
        }
    }

    protected override void OnDestroyed()
    {
        // Letting go of the handle does not close the model: documents use it.
    }
}
