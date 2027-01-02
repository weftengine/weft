using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

internal static unsafe class UiPageMessenger
{
    public const int MaxPostBytes = 1024 * 1024;
    public const int MaxPostDepth = 64;
    public const string PostEvent = "weftpost";

    public static bool PostToPage(UiElement document, string name, Value value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = MaxPostDepth }))
        {
            WriteJson(writer, value, 0);
        }

        if (buffer.WrittenCount > MaxPostBytes)
        {
            throw new ValueException("the value is larger than 1 MiB as JSON");
        }

        byte[] json = new byte[buffer.WrittenCount + 1];
        buffer.WrittenSpan.CopyTo(json);
        fixed (byte* n = Utf8.ToZeroTerminated(name))
        fixed (byte* j = json)
        {
            return Rml.DocumentPost(document.Native, n, j);
        }
    }

    public static void DeliverPost(string? postName, ScriptFunction handler, ArEvent* native)
    {
        if (EventString(native, "name"u8) != postName || EventString(native, "json"u8) is not { } json)
        {
            return;
        }

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxPostDepth });
            handler.Call([ReadJson(parsed.RootElement)], []);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"a handler of '{postName}' values from a page failed: {failure.Message}");
        }
    }

    private static string? EventString(ArEvent* native, ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key)
        {
            int length = Rml.EventGetString(native, k, null, 0);
            if (length < 0)
            {
                return null;
            }

            byte[] buffer = new byte[length + 1];
            fixed (byte* b = buffer)
            {
                if (Rml.EventGetString(native, k, b, buffer.Length) != length)
                {
                    return null;
                }
            }

            return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
        }
    }

    private static void WriteJson(Utf8JsonWriter writer, Value value, int depth)
    {
        if (writer.BytesCommitted + writer.BytesPending > MaxPostBytes)
        {
            throw new ValueException("the value is larger than 1 MiB as JSON");
        }

        switch (value.Kind)
        {
            case ValueKind.Nil:
                writer.WriteNullValue();
                break;
            case ValueKind.Bool:
                writer.WriteBooleanValue(value.ToBool());
                break;
            case ValueKind.Int:
                writer.WriteNumberValue(value.ToInt64());
                break;
            case ValueKind.Float:
                double number = value.ToDouble();
                writer.WriteNumberValue(double.IsFinite(number) ? number : throw new ValueException("infinity and NaN cannot be posted"));
                break;
            case ValueKind.String:
                writer.WriteStringValue(value.ToStringValue());
                break;
            case ValueKind.List when depth < MaxPostDepth:
                writer.WriteStartArray();
                foreach (Value item in value.ToList())
                {
                    WriteJson(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;
            case ValueKind.Table when depth < MaxPostDepth:
                if (value.ToTable() is ScriptRecord rec)
                {
                    writer.WriteStartObject();
                    foreach ((string name, Value field) in rec.Fields)
                    {
                        writer.WritePropertyName(name);
                        WriteJson(writer, field, depth + 1);
                    }

                    writer.WriteEndObject();
                }
                else
                {
                    WriteTablePath(writer, value.ToTable(), [], depth);
                }
                break;
            case ValueKind.List or ValueKind.Table:
                throw new ValueException($"the value is nested deeper than {MaxPostDepth} levels");
            default:
                throw new ValueException($"a {value.Kind.ToString().ToLowerInvariant()} cannot be posted to a page");
        }
    }

    private static void WriteTablePath(Utf8JsonWriter writer, ScriptTable table, DataPathSegment[] path, int depth)
    {
        if (depth >= MaxPostDepth)
        {
            throw new ValueException($"the value is nested deeper than {MaxPostDepth} levels");
        }

        switch (table.KindAt(path))
        {
            case ScriptDataKind.Array:
                writer.WriteStartArray();
                int len = table.LengthAt(path);
                for (int i = 0; i < len; i++)
                {
                    WriteTablePath(writer, table, [.. path, DataPathSegment.Element(i)], depth + 1);
                }

                writer.WriteEndArray();
                break;
            case ScriptDataKind.Struct:
                writer.WriteStartObject();
                foreach (string key in table.KeysAt(path))
                {
                    writer.WritePropertyName(key);
                    WriteTablePath(writer, table, [.. path, DataPathSegment.Field(key)], depth + 1);
                }

                writer.WriteEndObject();
                break;
            default:
                WriteJson(writer, table.GetValueAt(path), depth);
                break;
        }
    }

    private static Value ReadJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return default;
            case JsonValueKind.True:
                return Value.Bool(true);
            case JsonValueKind.False:
                return Value.Bool(false);
            case JsonValueKind.Number:
                return element.TryGetInt64(out long integer) ? Value.Int(integer) : Value.Float(element.GetDouble());
            case JsonValueKind.String:
                return Value.String(element.GetString() ?? "");
            case JsonValueKind.Array:
                var list = new List<Value>();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    list.Add(ReadJson(item));
                }

                return Value.List(list);
            case JsonValueKind.Object:
                var record = new ScriptRecord();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    record.With(property.Name, ReadJson(property.Value));
                }

                return Value.Table(record);
            default:
                return default;
        }
    }

    public static string WritePageJavaScript() => string.Join('\n',
        "// TypeScript definitions for JavaScript running inside Weft UI pages.",
        "// Generated by the engine with --luau-defs; do not edit.",
        "",
        "/** A JSON-compatible value sent between UI pages and Luau scripts (at most 1 MiB as JSON and 64 nesting levels). */",
        "type WeftJsonValue =",
        "    | null",
        "    | boolean",
        "    | number",
        "    | string",
        "    | readonly WeftJsonValue[]",
        "    | { readonly [key: string]: WeftJsonValue };",
        "",
        "/** The bridge exposed as `game` to JavaScript inside a UI page. */",
        "declare const game: {",
        "    /**",
        "     * Sends a value to Luau listeners registered on this page with `document:on_post(name, fn)`.",
        "     * The value is serialized as JSON (functions, symbols, BigInt, cyclic objects, > 64 levels, or > 1 MiB JSON throw; `undefined` is sent as `null`).",
        "     */",
        "    post(name: string, value?: WeftJsonValue): void;",
        "",
        "    /**",
        "     * Registers a handler called when Luau sends a value with `document:post(name, value)`.",
        "     * Replaces any existing handler for `name`; passing a non-function such as `null` or `undefined` clears it. At most 256 handlers per page.",
        "     */",
        "    on<T = WeftJsonValue>(name: string, handler: ((value: T) => void) | null | undefined): void;",
        "};") + '\n';
}
