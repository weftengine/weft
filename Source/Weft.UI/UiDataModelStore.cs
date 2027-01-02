using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

// Manages RmlUi data models, variable node interning, and data event dispatch for UiSystem.
internal sealed unsafe class UiDataModelStore(UiSystem ui)
{
    private readonly UiSystem _ui = ui;
    private readonly Dictionary<ulong, (UiDataModel Model, DataPathSegment[] Path)> _dataNodes = [];
    private readonly Dictionary<(ulong Parent, string? Name, int Index), ulong> _dataNodeIds = [];
    private readonly Dictionary<(nint Context, string Name), UiDataModel> _models = [];
    private readonly Dictionary<ulong, (UiDataModel Model, ScriptFunction Function)> _dataEvents = [];
    private ulong _lastDataNode;
    private ulong _lastDataEvent;
    private byte* _textBuffer;
    private int _textCapacity;

    public (int Nodes, int Functions) Entries => (_dataNodes.Count + _dataNodeIds.Count, _dataEvents.Count);

    public UiDataModel? Open(string name, ScriptTable fields, Entity entity, ArContext* modelContext, UiPanels? panels)
    {
        ArContext* context = entity.IsNull ? modelContext : panels is not null ? panels.ContextForModel(entity) : null;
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

            var model = new UiDataModel(_ui, name, fields, (nint)context);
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

            ScriptScope.OnReload(model.Close);
            return model;
        }
    }

    public void CloseForContext(ArContext* context)
    {
        foreach (UiDataModel model in new List<UiDataModel>(_models.Values))
        {
            if (model.Context == (nint)context)
            {
                model.Close();
            }
        }
    }

    public void Remove(UiDataModel model, bool disposed)
    {
        if (!disposed)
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

    public void CloseAll()
    {
        foreach (UiDataModel model in new List<UiDataModel>(_models.Values))
        {
            model.Close();
        }

        if (_textBuffer != null)
        {
            NativeMemory.Free(_textBuffer);
            _textBuffer = null;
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

    private (UiDataModel Model, DataPathSegment[] Path)? NodeOf(ulong reference) =>
        _dataNodes.TryGetValue(reference, out (UiDataModel Model, DataPathSegment[] Path) node) ? node : null;

    public int GetData(ulong reference, ArVariant* result)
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

    private byte* TextBuffer(string text)
    {
        int needed = Encoding.UTF8.GetByteCount(text) + 1;
        if (needed > _textCapacity)
        {
            _textBuffer = (byte*)NativeMemory.Realloc(_textBuffer, (nuint)needed);
            _textCapacity = needed;
        }

        int written = Encoding.UTF8.GetBytes(text, new Span<byte>(_textBuffer, needed - 1));
        _textBuffer[written] = 0;
        return _textBuffer;
    }

    public int SetData(ulong reference, ArVariant* incoming)
    {
        if (NodeOf(reference) is not { } node)
        {
            return 0;
        }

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
                if (!double.TryParse(value.ToStringValue(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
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

    public int SizeOfData(ulong reference) => NodeOf(reference) is { } node ? node.Model.Fields.LengthAt(node.Path) : 0;

    public ulong ChildOfData(ulong reference, byte* name, int index, int* kind)
    {
        *kind = 0;
        if (NodeOf(reference) is not { } node)
        {
            return 0;
        }

        string? fieldName = name != null ? (Utf8.FromPointer(name) ?? "") : null;
        int segmentIndex = name != null ? 0 : index;
        (ulong, string?, int) cacheKey = (reference, fieldName, segmentIndex);
        if (_dataNodeIds.TryGetValue(cacheKey, out ulong cachedId) && _dataNodes.TryGetValue(cachedId, out (UiDataModel Model, DataPathSegment[] Path) cachedNode))
        {
            ScriptDataKind cachedKind = cachedNode.Model.Fields.KindAt(cachedNode.Path);
            if (cachedKind is not (ScriptDataKind.Scalar or ScriptDataKind.Array or ScriptDataKind.Struct))
            {
                return 0;
            }

            *kind = (int)cachedKind;
            return cachedId;
        }

        DataPathSegment segment = fieldName is not null ? DataPathSegment.Field(fieldName) : DataPathSegment.Element(index);
        DataPathSegment[] path = [.. node.Path, segment];
        ScriptDataKind found = node.Model.Fields.KindAt(path);
        if (found is not (ScriptDataKind.Scalar or ScriptDataKind.Array or ScriptDataKind.Struct))
        {
            return 0;
        }

        *kind = (int)found;
        return Intern(node.Model, reference, segment);
    }

    public void DispatchDataEvent(ulong token, ArEvent* native, ArVariant* arguments, int count)
    {
        if (!_dataEvents.TryGetValue(token, out (UiDataModel Model, ScriptFunction Function) handler))
        {
            return;
        }

        var wrapper = new UiEvent(_ui, native);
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
}
