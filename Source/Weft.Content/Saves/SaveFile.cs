using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Formats;

namespace Weft.Content.Saves;

/// <summary>Header metadata stored in a <c>.wsav</c> save file, readable without decompressing the payload.</summary>
public sealed record SaveMetadata(
    int SchemaVersion,
    string Title,
    long SavedUtcUnixSeconds,
    double PlayTimeSeconds,
    IReadOnlyList<string> Mods);

/// <summary>Full contents of a <c>.wsav</c> save file: metadata, serialized ECS scene XML, and key-value state.</summary>
public sealed class SaveData(SaveMetadata metadata, string sceneXml, IReadOnlyDictionary<string, string> values)
{
    /// <summary>Save slot metadata.</summary>
    public SaveMetadata Metadata { get; } = metadata;

    /// <summary>Serialized ECS world scene XML, or empty string.</summary>
    public string SceneXml { get; } = sceneXml;

    /// <summary>Script key-value state.</summary>
    public IReadOnlyDictionary<string, string> Values { get; } = values;
}

/// <summary>
/// Reads and writes <c>.wsav</c> binary save-game files on Weft's <see cref="BinaryAsset"/> container.
/// </summary>
public static class SaveFile
{
    /// <summary>Magic bytes <c>"WSAV"</c> (little-endian).</summary>
    public const uint Magic = 0x56415357;

    /// <summary>Format version 1.</summary>
    public const ushort FormatVersion = 1;

    /// <summary>Payload block FourCC <c>"DATA"</c>.</summary>
    public const uint DataBlock = 0x41544144;

    /// <summary>Maximum key-value entries per save file: with more, <see cref="Write"/> is an error.</summary>
    public const int MaxValues = 16384;

    /// <summary>Maximum mod ids recorded in metadata: the ones after them are left out (the list is only told to the player).</summary>
    public const int MaxMods = 512;

    /// <summary>Serializes <paramref name="data"/> into a <c>.wsav</c> binary container.</summary>
    /// <exception cref="ContentException">There are more than <see cref="MaxValues"/> values.</exception>
    public static byte[] Write(SaveData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(data.Metadata);
        ArgumentNullException.ThrowIfNull(data.SceneXml);
        ArgumentNullException.ThrowIfNull(data.Values);

        var writer = new BinaryAssetWriter(Magic, FormatVersion);
        writer.AddMeta(EncodeMeta(data.Metadata));
        writer.AddBlock(DataBlock, EncodeData(data.SceneXml, data.Values), BlockCodec.Zstd);
        return writer.ToArray();
    }

    /// <summary>Reads only the <see cref="SaveMetadata"/> from <paramref name="bytes"/> without decompressing the payload.</summary>
    public static SaveMetadata ReadMetadata(ReadOnlyMemory<byte> bytes, string origin)
    {
        BinaryAsset asset = BinaryAsset.Read(bytes, origin, Magic);
        if (asset.FormatVersion != FormatVersion)
        {
            throw new ContentException($"'{origin}': unsupported .wsav version {asset.FormatVersion}.");
        }

        return DecodeMeta(asset.Meta.Span, origin);
    }

    /// <summary>Reads and validates the full <see cref="SaveData"/> from <paramref name="bytes"/>.</summary>
    public static SaveData Read(ReadOnlyMemory<byte> bytes, string origin)
    {
        BinaryAsset asset = BinaryAsset.Read(bytes, origin, Magic);
        if (asset.FormatVersion != FormatVersion)
        {
            throw new ContentException($"'{origin}': unsupported .wsav version {asset.FormatVersion}.");
        }

        SaveMetadata meta = DecodeMeta(asset.Meta.Span, origin);
        ReadOnlyMemory<byte> payload = asset.ReadBlock(DataBlock);
        (string sceneXml, Dictionary<string, string> values) = DecodeData(payload.Span, origin);
        return new SaveData(meta, sceneXml, values);
    }

    private static byte[] EncodeMeta(SaveMetadata meta)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(meta.SchemaVersion);
        bw.Write(meta.SavedUtcUnixSeconds);
        bw.Write(meta.PlayTimeSeconds);
        WriteString(bw, meta.Title ?? string.Empty);
        int modCount = Math.Min(meta.Mods?.Count ?? 0, MaxMods);
        bw.Write(modCount);
        for (int i = 0; i < modCount; i++)
        {
            WriteString(bw, meta.Mods![i] ?? string.Empty);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static SaveMetadata DecodeMeta(ReadOnlySpan<byte> span, string origin)
    {
        int offset = 0;
        int schema = ReadInt32(span, ref offset, origin);
        long savedUtc = ReadInt64(span, ref offset, origin);
        double playTime = ReadDouble(span, ref offset, origin);
        string title = ReadString(span, ref offset, origin);
        int modCount = ReadInt32(span, ref offset, origin);
        if (modCount < 0 || modCount > MaxMods)
        {
            throw new ContentException($"'{origin}': invalid mod count {modCount}.");
        }

        var mods = new string[modCount];
        for (int i = 0; i < modCount; i++)
        {
            mods[i] = ReadString(span, ref offset, origin);
        }

        if (offset != span.Length)
        {
            throw new ContentException($"'{origin}': trailing bytes in save metadata.");
        }

        return new SaveMetadata(schema, title, savedUtc, playTime, mods);
    }

    private static byte[] EncodeData(string sceneXml, IReadOnlyDictionary<string, string> values)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteString(bw, sceneXml);
        if (values.Count > MaxValues)
        {
            throw new ContentException($"A save holds at most {MaxValues} values, and this one has {values.Count}: put several of them in one (as text a script reads back).");
        }

        bw.Write(values.Count);
        foreach (KeyValuePair<string, string> kv in values)
        {
            WriteString(bw, kv.Key ?? string.Empty);
            WriteString(bw, kv.Value ?? string.Empty);
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static (string SceneXml, Dictionary<string, string> Values) DecodeData(ReadOnlySpan<byte> span, string origin)
    {
        int offset = 0;
        string sceneXml = ReadString(span, ref offset, origin);
        int count = ReadInt32(span, ref offset, origin);
        if (count < 0 || count > MaxValues)
        {
            throw new ContentException($"'{origin}': invalid value count {count}.");
        }

        var values = new Dictionary<string, string>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            string k = ReadString(span, ref offset, origin);
            string v = ReadString(span, ref offset, origin);
            values[k] = v;
        }

        if (offset != span.Length)
        {
            throw new ContentException($"'{origin}': trailing bytes in save payload.");
        }

        return (sceneXml, values);
    }

    private static void WriteString(BinaryWriter bw, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
    }

    private static int ReadInt32(ReadOnlySpan<byte> span, ref int offset, string origin)
    {
        if (offset + 4 > span.Length)
        {
            throw new ContentException($"'{origin}': unexpected end of save data.");
        }

        int v = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;
        return v;
    }

    private static long ReadInt64(ReadOnlySpan<byte> span, ref int offset, string origin)
    {
        if (offset + 8 > span.Length)
        {
            throw new ContentException($"'{origin}': unexpected end of save data.");
        }

        long v = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(offset, 8));
        offset += 8;
        return v;
    }

    private static double ReadDouble(ReadOnlySpan<byte> span, ref int offset, string origin)
    {
        if (offset + 8 > span.Length)
        {
            throw new ContentException($"'{origin}': unexpected end of save data.");
        }

        double v = BinaryPrimitives.ReadDoubleLittleEndian(span.Slice(offset, 8));
        offset += 8;
        return v;
    }

    private static string ReadString(ReadOnlySpan<byte> span, ref int offset, string origin)
    {
        int len = ReadInt32(span, ref offset, origin);
        if (len < 0 || len > span.Length - offset)
        {
            throw new ContentException($"'{origin}': invalid string length {len}.");
        }

        string s = Encoding.UTF8.GetString(span.Slice(offset, len));
        offset += len;
        return s;
    }
}
