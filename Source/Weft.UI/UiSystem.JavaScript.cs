using System;
using System.Buffers;
using System.Text.Json;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

// JavaScript in pages is run by the native library (Native/rmlui/weft_js.cpp). What it and the engine say to each other is here: values, copied as JSON text.
public sealed unsafe partial class UiSystem
{
    private const int MaxPostBytes = 1024 * 1024;
    private const int MaxPostDepth = 64;

    // What game.post sends: an event of the document, with the name and the JSON text.
    private const string PostEvent = "weftpost";

    /// <summary>
    /// The limits of each page (of every <see cref="UiSystem"/>) whose first JavaScript runs afterwards: the memory its runtime may allocate, its stack, and how long one entry (a script, an event, a timer, with its microtasks) may run. 0 keeps the
    /// default: 64 MiB, 512 KiB and 50 ms. <paramref name="frameTime"/> (8 ms) is the share of each frame that the pages of one owner, the game or one mod, have together for their scripts: timers and messages past it wait for later frames.
    /// </summary>
    public static void SetJavaScriptLimits(long memoryBytes = 0, int stackBytes = 0, TimeSpan time = default, TimeSpan frameTime = default) =>
        Rml.SetJavascriptLimits((ulong)Math.Max(memoryBytes, 0), (uint)Math.Max(stackBytes, 0), Math.Max(time.TotalMilliseconds, 0), Math.Max(frameTime.TotalMilliseconds, 0));

    internal bool PostToPage(UiElement document, string name, Value value)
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

    internal ulong ListenForPost(UiElement element, ulong document, string name, ScriptFunction handler)
    {
        // Events go up from the document, not down to what is in it: the listener is the document's.
        if (document == 0)
        {
            return 0;
        }

        ulong token;
        fixed (byte* t = Utf8.ToZeroTerminated(PostEvent))
        {
            token = Rml.ElementAddListener(document, t, false);
        }

        if (token != 0)
        {
            _listeners[token] = new Listener(handler, PostEvent, name) { Document = FindDocument(element), OriginalToken = token };
        }

        return token;
    }

    private static void DeliverPost(Listener listener, ArEvent* native)
    {
        if (EventString(native, "name"u8) != listener.Post || EventString(native, "json"u8) is not { } json)
        {
            return;
        }

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxPostDepth });
            listener.Handler.Call([ReadJson(parsed.RootElement)], []);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"a handler of '{listener.Post}' values from a page failed: {failure.Message}");
        }
    }

    private static string? EventString(ArEvent* native, ReadOnlySpan<byte> key)
    {
        fixed (byte* k = key) // a u8 literal has a zero after it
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
            case ValueKind.Table when depth < MaxPostDepth && value.ToTable() is ScriptRecord record:
                writer.WriteStartObject();
                foreach ((string name, Value field) in record.Fields)
                {
                    writer.WritePropertyName(name);
                    WriteJson(writer, field, depth + 1);
                }

                writer.WriteEndObject();
                break;
            default:
                throw new ValueException(depth >= MaxPostDepth
                    ? "the value is nested deeper than 64 levels (is it a cycle?)"
                    : "only numbers, strings, booleans, nil, lists and tables of named fields can be posted");
        }
    }

    private static Value ReadJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return Value.Bool(true);
            case JsonValueKind.False:
                return Value.Bool(false);
            case JsonValueKind.Number:
                return element.TryGetInt64(out long integer) ? Value.Int(integer) : Value.Float(element.GetDouble());
            case JsonValueKind.String:
                return Value.String(element.GetString());
            case JsonValueKind.Array:
                var items = new System.Collections.Generic.List<Value>(element.GetArrayLength());
                foreach (JsonElement item in element.EnumerateArray())
                {
                    items.Add(ReadJson(item));
                }

                return Value.List(items);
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

    /// <summary>
    /// Writes the TypeScript definitions (<c>weft-ui.d.ts</c>) for the <c>game</c> global seen by JavaScript running inside UI pages
    /// (<c>game.post</c> and <c>game.on</c>, backed by <c>Native/rmlui/weft_js.cpp</c>). Always uses LF line endings.
    /// </summary>
    public static string WritePageJavaScript()
    {
        return string.Join('\n',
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
}
