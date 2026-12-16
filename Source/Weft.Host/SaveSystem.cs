using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content.FileSystem;
using Weft.Content.Saves;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Host;

/// <summary>
/// Save-game slot manager (<c>.wsav</c> files under <c>user://saves/</c>), exposed to Luau scripts as the <c>saves</c> global.
/// </summary>
[WeftClass]
public sealed partial class SaveSystem : EngineObject
{
    private const string Extension = ".wsav";
    private readonly VirtualFileSystem _files;
    private readonly World _world;
    private readonly IReadOnlyList<string> _activeMods;
    private readonly string _rootFolder;
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    /// <summary>Creates a save system writing slots under <paramref name="rootFolder"/>.</summary>
    public SaveSystem(VirtualFileSystem files, World world, IReadOnlyList<string>? activeMods = null, string rootFolder = "user://saves/")
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(world);
        _files = files;
        _world = world;
        _activeMods = activeMods ?? [];
        _rootFolder = rootFolder.EndsWith('/') ? rootFolder : rootFolder + "/";
    }

    /// <summary>Metadata of the most recently loaded save slot, if any.</summary>
    public SaveMetadata? LastMetadata { get; private set; }

    /// <summary>Emitted after a slot is written.</summary>
    [Signal]
    public Signal<string> Saved { get; } = new();

    /// <summary>Emitted after a slot is loaded.</summary>
    [Signal]
    public Signal<string> Loaded { get; } = new();

    /// <summary>Validates that <paramref name="slot"/> is a safe single-segment slot name (<c>[A-Za-z0-9_-]</c>, 1..64 chars).</summary>
    public static bool IsValidSlotName(string slot)
    {
        if (string.IsNullOrEmpty(slot) || slot.Length > 64)
        {
            return false;
        }

        for (int i = 0; i < slot.Length; i++)
        {
            char c = slot[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sets a key-value entry in the staged save state.</summary>
    [Method]
    public void Set(string key, string value)
    {
        if (!string.IsNullOrEmpty(key))
        {
            _values[key] = value ?? string.Empty;
        }
    }

    /// <summary>Gets a key-value entry from the staged save state, or <paramref name="defaultValue"/>.</summary>
    [Method]
    public string Get(string key, string defaultValue = "") =>
        !string.IsNullOrEmpty(key) && _values.TryGetValue(key, out string? v) ? v : defaultValue;

    /// <summary>Returns whether <paramref name="key"/> exists in the staged save state.</summary>
    [Method]
    public bool Has(string key) => !string.IsNullOrEmpty(key) && _values.ContainsKey(key);

    /// <summary>Removes <paramref name="key"/> from the staged save state.</summary>
    [Method]
    public bool Remove(string key) => !string.IsNullOrEmpty(key) && _values.Remove(key);

    /// <summary>Clears all staged key-value entries.</summary>
    [Method]
    public void ClearValues() => _values.Clear();

    /// <summary>Writes the staged key-value state and (optionally) the ECS world to <paramref name="slot"/>.</summary>
    [Method]
    public bool Save(string slot, string title = "", int schemaVersion = 1, double playTimeSeconds = 0, bool includeWorld = true)
    {
        if (!IsValidSlotName(slot))
        {
            return false;
        }

        string sceneXml = includeWorld ? _world.SaveScene() : string.Empty;
        var meta = new SaveMetadata(
            schemaVersion,
            title ?? string.Empty,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            double.IsFinite(playTimeSeconds) ? Math.Max(0.0, playTimeSeconds) : 0.0,
            _activeMods);
        byte[] bytes = SaveFile.Write(new SaveData(meta, sceneXml, _values));
        _files.WriteAllBytes(SlotPath(slot), bytes);
        LastMetadata = meta;
        Saved.Emit(slot);
        return true;
    }

    /// <summary>Loads <paramref name="slot"/> into the staged key-value state and (optionally) replaces the ECS world.</summary>
    [Method]
    public bool Load(string slot, bool loadWorld = true)
    {
        if (!IsValidSlotName(slot))
        {
            return false;
        }

        string path = SlotPath(slot);
        if (!_files.FileExists(path))
        {
            return false;
        }

        SaveData data = SaveFile.Read(_files.ReadAllBytes(path), path);
        _values.Clear();
        foreach (KeyValuePair<string, string> kv in data.Values)
        {
            _values[kv.Key] = kv.Value;
        }

        LastMetadata = data.Metadata;
        if (loadWorld && !string.IsNullOrEmpty(data.SceneXml))
        {
            foreach (Entity root in _world.Roots())
            {
                _world.Destroy(root);
            }

            _world.LoadScene(data.SceneXml);
        }

        Loaded.Emit(slot);
        return true;
    }

    /// <summary>Returns whether <paramref name="slot"/> exists on disk.</summary>
    [Method]
    public bool Exists(string slot) => IsValidSlotName(slot) && _files.FileExists(SlotPath(slot));

    /// <summary>Deletes <paramref name="slot"/> from disk if it exists.</summary>
    [Method]
    public bool Delete(string slot)
    {
        if (!IsValidSlotName(slot))
        {
            return false;
        }

        string path = SlotPath(slot);
        if (!_files.FileExists(path))
        {
            return false;
        }

        _files.Delete(path);
        return true;
    }

    /// <summary>Returns the number of saved slots.</summary>
    [Method]
    public int SlotCount() => ListSlots().Count;

    /// <summary>Returns the slot name at <paramref name="index"/>, or empty string.</summary>
    [Method]
    public string SlotAt(int index)
    {
        List<string> slots = ListSlots();
        return index >= 0 && index < slots.Count ? slots[index] : string.Empty;
    }

    /// <summary>Reads only the title from <paramref name="slot"/>'s metadata.</summary>
    [Method]
    public string SlotTitle(string slot) => TryReadMeta(slot)?.Title ?? string.Empty;

    /// <summary>Reads only the play time in seconds from <paramref name="slot"/>'s metadata.</summary>
    [Method]
    public double SlotPlayTime(string slot) => TryReadMeta(slot)?.PlayTimeSeconds ?? 0.0;

    /// <summary>Reads only the schema version from <paramref name="slot"/>'s metadata.</summary>
    [Method]
    public int SlotSchemaVersion(string slot) => TryReadMeta(slot)?.SchemaVersion ?? 0;

    private SaveMetadata? TryReadMeta(string slot)
    {
        if (!IsValidSlotName(slot))
        {
            return null;
        }

        string path = SlotPath(slot);
        if (!_files.FileExists(path))
        {
            return null;
        }

        return SaveFile.ReadMetadata(_files.ReadAllBytes(path), path);
    }

    private List<string> ListSlots()
    {
        if (!_files.DirectoryExists(_rootFolder))
        {
            return [];
        }

        return [.. _files.EnumerateFiles(_rootFolder, "*" + Extension, recursive: false)
            .Select(p => Path.GetFileNameWithoutExtension(p))
            .Order(StringComparer.Ordinal)];
    }

    private string SlotPath(string slot) => _rootFolder + slot + Extension;
}
