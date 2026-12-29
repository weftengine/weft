using System;
using System.Collections.Generic;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.RmlUi;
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

public sealed unsafe partial class UiSystem
{
    // What RmlUi's data variables are: refs to places in a model's table, handed out by Intern and read back by the callbacks below.
    private readonly Dictionary<ulong, (UiDataModel Model, DataPathSegment[] Path)> _dataNodes = [];
    private readonly Dictionary<(ulong Parent, string? Name, int Index), ulong> _dataNodeIds = [];
    private readonly Dictionary<(nint Context, string Name), UiDataModel> _models = [];
    private readonly Dictionary<ulong, (UiDataModel Model, ScriptFunction Function)> _dataEvents = [];
    private ulong _lastDataNode;
    private ulong _lastDataEvent;
    private byte* _textBuffer;
    private int _textCapacity;

    /// <summary>
    /// Opens a data model called <paramref name="name"/> over a table: its fields are what documents with <c>data-model="name"</c> show. Null when there is a model of that name already. Open it before the documents
    /// that use it load (a script in the document's head can). With <paramref name="entity"/> the model is for the document of that entity's <see cref="UiPanel"/>, and each panel has models of its own.
    /// </summary>
    [Method]
    public UiDataModel? OpenDataModel(string name, ScriptTable fields, Entity entity = default)
    {
        ArContext* context = entity.IsNull ? ModelContext : Panels is { } panels ? panels.ContextForModel(entity) : null;
        if (context == null)
        {
            Log.Error("UI", $"data model '{name}': the entity has no UiPanel");
            return null;
        }

        if (_models.ContainsKey(((nint)context, name)))
        {
            Log.Error("UI", $"there is a data model called '{name}' already");
            return null;
        }

        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            if (!Rml.DataModelCreate(context, n))
            {
                Log.Error("UI", $"data model '{name}' could not be created");
                return null;
            }

            var model = new UiDataModel(this, name, fields, (nint)context);
            _models[((nint)context, name)] = model;
            ulong root = Intern(model, 0, default, root: true);
            foreach (string key in fields.KeysAt([]))
            {
                DataPathSegment[] path = [DataPathSegment.Field(key)];
                ScriptDataKind kind = fields.KindAt(path);
                fixed (byte* k = Utf8.ToZeroTerminated(key))
                {
                    switch (kind)
                    {
                        case ScriptDataKind.Scalar or ScriptDataKind.Array or ScriptDataKind.Struct:
                            if (!Rml.DataModelBind(context, n, k, Intern(model, root, DataPathSegment.Field(key)), (int)kind))
                            {
                                Log.Warn("UI", $"data model '{name}': '{key}' could not be bound");
                            }

                            break;
                        case ScriptDataKind.Function:
                            ulong token = ++_lastDataEvent;
                            _dataEvents[token] = (model, fields.FunctionAt(path)!);
                            Rml.DataModelBindEvent(context, n, k, token);
                            break;
                    }
                }
            }

            ScriptScope.OnReload(model.Close); // a module that is reloaded opens its models again
            return model;
        }
    }

    private ulong Intern(UiDataModel model, ulong parent, DataPathSegment segment, bool root = false)
    {
        if (root)
        {
            _dataNodes[++_lastDataNode] = (model, []);
            return _lastDataNode;
        }

        (ulong, string?, int) key = (parent, segment.Name, segment.Index);
        if (_dataNodeIds.TryGetValue(key, out ulong known))
        {
            return known;
        }

        _dataNodes[++_lastDataNode] = (model, [.. _dataNodes[parent].Path, segment]);
        _dataNodeIds[key] = _lastDataNode;
        return _lastDataNode;
    }

    internal void DirtyModel(UiDataModel model, string? name)
    {
        fixed (byte* m = Utf8.ToZeroTerminated(model.ModelName))
        fixed (byte* n = name is null ? null : Utf8.ToZeroTerminated(name))
        {
            Rml.DataModelDirty((ArContext*)model.Context, m, n);
        }
    }

    internal bool IsModelDirty(UiDataModel model, string name)
    {
        fixed (byte* m = Utf8.ToZeroTerminated(model.ModelName))
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        {
            return Rml.DataModelIsDirty((ArContext*)model.Context, m, n);
        }
    }

    internal static bool SetModelField(UiDataModel model, string name, Value value) => model.Fields.SetAt([DataPathSegment.Field(name)], value);

    internal void RemoveModel(UiDataModel model)
    {
        if (!_disposed)
        {
            fixed (byte* m = Utf8.ToZeroTerminated(model.ModelName))
            {
                Rml.DataModelRemove((ArContext*)model.Context, m);
            }
        }

        _models.Remove((model.Context, model.ModelName));
        foreach ((ulong id, (UiDataModel of, _)) in _dataNodes)
        {
            if (ReferenceEquals(of, model))
            {
                _dataNodes.Remove(id);
            }
        }

        foreach (((ulong Parent, string? Name, int Index) key, ulong id) in _dataNodeIds)
        {
            if (!_dataNodes.ContainsKey(id))
            {
                _dataNodeIds.Remove(key);
            }
        }

        foreach ((ulong token, (UiDataModel of, _)) in _dataEvents)
        {
            if (ReferenceEquals(of, model))
            {
                _dataEvents.Remove(token);
            }
        }
    }

    /// <summary>What the models that are open keep: their variables and functions, for tests.</summary>
    internal (int Nodes, int Functions) DataModelEntries => (_dataNodes.Count + _dataNodeIds.Count, _dataEvents.Count);

    private void CloseModels()
    {
        foreach (UiDataModel model in new List<UiDataModel>(_models.Values))
        {
            model.Close();
        }

        if (_textBuffer != null)
        {
            System.Runtime.InteropServices.NativeMemory.Free(_textBuffer);
            _textBuffer = null;
        }
    }

    // ---- Callbacks: RmlUi asks for the value, size or child of a variable ----

    private (UiDataModel Model, DataPathSegment[] Path)? NodeOf(ulong reference) =>
        _dataNodes.TryGetValue(reference, out (UiDataModel Model, DataPathSegment[] Path) node) ? node : null;

    private int GetData(ulong reference, ArVariant* result)
    {
        if (NodeOf(reference) is not { } node)
        {
            return 0;
        }

        Value value = node.Model.Fields.GetAt(node.Path);
        *result = default;
        switch (value.Kind)
        {
            case ValueKind.Bool:
                result->Type = 1;
                result->Integer = value.ToBool() ? 1 : 0;
                break;
            case ValueKind.Int or ValueKind.Float:
                double number = value.ToDouble();
                if (number == Math.Floor(number) && Math.Abs(number) < 9007199254740992.0)
                {
                    result->Type = 2;
                    result->Integer = (long)number;
                }
                else
                {
                    result->Type = 3;
                    result->Number = number;
                }

                break;
            case ValueKind.String:
                result->Type = 4;
                result->Text = TextBuffer(value.ToStringValue());
                break;
        }

        return 1;
    }

    /// <summary>The text as UTF-8 in a buffer that stays valid until the next call: RmlUi copies it as soon as the callback returns.</summary>
    private byte* TextBuffer(string text)
    {
        int needed = System.Text.Encoding.UTF8.GetByteCount(text) + 1;
        if (needed > _textCapacity)
        {
            _textBuffer = (byte*)System.Runtime.InteropServices.NativeMemory.Realloc(_textBuffer, (nuint)needed);
            _textCapacity = needed;
        }

        int written = System.Text.Encoding.UTF8.GetBytes(text, new Span<byte>(_textBuffer, needed - 1));
        _textBuffer[written] = 0;
        return _textBuffer;
    }

    private int SetData(ulong reference, ArVariant* incoming)
    {
        if (NodeOf(reference) is not { } node)
        {
            return 0;
        }

        // What the player typed is text; it becomes the kind the field has.
        Value current = node.Model.Fields.GetAt(node.Path);
        Value value = incoming->Type switch
        {
            1 => Value.Bool(incoming->Integer != 0),
            2 => Value.Float(incoming->Integer),
            3 => Value.Float(incoming->Number),
            4 => Value.String(Utf8.FromPointer(incoming->Text) ?? ""),
            _ => default,
        };

        switch (current.Kind)
        {
            case ValueKind.Int or ValueKind.Float when value.Kind == ValueKind.String:
                if (!double.TryParse(value.ToStringValue(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
                {
                    return 0;
                }

                value = Value.Float(parsed);
                break;
            case ValueKind.Bool when value.Kind == ValueKind.String:
                value = Value.Bool(value.ToStringValue() is "true" or "1" or "on");
                break;
            case ValueKind.String when value.Kind is ValueKind.Float or ValueKind.Int or ValueKind.Bool:
                value = Value.String(value.ToString());
                break;
        }

        return node.Model.Fields.SetAt(node.Path, value) ? 1 : 0;
    }

    private int SizeOfData(ulong reference) => NodeOf(reference) is { } node ? node.Model.Fields.LengthAt(node.Path) : 0;

    private ulong ChildOfData(ulong reference, byte* name, int index, int* kind)
    {
        *kind = 0;
        if (NodeOf(reference) is not { } node)
        {
            return 0;
        }

        DataPathSegment segment = name != null ? DataPathSegment.Field(Utf8.FromPointer(name) ?? "") : DataPathSegment.Element(index);
        DataPathSegment[] path = [.. node.Path, segment];
        ScriptDataKind found = node.Model.Fields.KindAt(path);
        if (found is not (ScriptDataKind.Scalar or ScriptDataKind.Array or ScriptDataKind.Struct))
        {
            return 0;
        }

        *kind = (int)found;
        return Intern(node.Model, reference, segment);
    }

    private void DispatchDataEvent(ulong token, ArEvent* native, ArVariant* arguments, int count)
    {
        if (!_dataEvents.TryGetValue(token, out (UiDataModel Model, ScriptFunction Function) handler))
        {
            return;
        }

        var wrapper = new UiEvent(this, native);
        try
        {
            var values = new Value[count + 1];
            values[0] = Value.Object(wrapper);
            for (int i = 0; i < count; i++)
            {
                ArVariant a = arguments[i];
                values[i + 1] = a.Type switch
                {
                    1 => Value.Bool(a.Integer != 0),
                    2 => Value.Float(a.Integer),
                    3 => Value.Float(a.Number),
                    4 => Value.String(Utf8.FromPointer(a.Text) ?? ""),
                    _ => default,
                };
            }

            handler.Function.Call(values, []);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"a data event handler failed: {failure.Message}");
        }
        finally
        {
            wrapper.Invalidate();
            wrapper.Destroy();
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int HostDataGet(void* user, ulong reference, ArVariant* value)
    {
        try
        {
            return s_active?.GetData(reference, value) ?? 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int HostDataSet(void* user, ulong reference, ArVariant* value)
    {
        try
        {
            return s_active?.SetData(reference, value) ?? 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("UI", $"writing a data model failed: {e.Message}");
            return 0;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int HostDataSize(void* user, ulong reference)
    {
        try
        {
            return s_active?.SizeOfData(reference) ?? 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static ulong HostDataChild(void* user, ulong reference, byte* name, int index, int* kind)
    {
        *kind = 0;
        try
        {
            return s_active?.ChildOfData(reference, name, index, kind) ?? 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("UI", $"reading a data model failed: {e.Message}");
            return 0;
        }
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static void HostDataEvent(void* user, ulong token, ArEvent* native, ArVariant* arguments, int count) => s_active?.DispatchDataEvent(token, native, arguments, count);
}
