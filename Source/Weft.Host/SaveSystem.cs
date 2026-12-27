using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Saves;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Scripting;

namespace Weft.Host;

/// <summary>
/// Save-game slot manager (<c>.wsav</c> files under <c>user://saves/</c>), exposed to Luau scripts as the <c>saves</c> global. The saves are the game's: a mod reads them and stages values of its own
/// (<c>mod.&lt;its id&gt;.…</c>), which the game's saves then carry, but only the base game writes, loads and deletes slots; a mod that tries gets an error.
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
    private readonly HashSet<string> _unreadable = new(StringComparer.Ordinal); // the slots whose details could not be read, so that a menu that asks each frame logs it once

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

    /// <summary>Sets a key-value entry in the staged save state. A mod sets the ones whose key starts with <c>mod.&lt;its id&gt;.</c>. An error for one more key than a save holds (16,384).</summary>
    [Method]
    public void Set(string key, string value)
    {
        RequireOwn(key);
        if (_values.Count >= SaveFile.MaxValues && !string.IsNullOrEmpty(key) && !_values.ContainsKey(key))
        {
            throw new ValueException($"saves:set('{key[..Math.Min(key.Length, 64)]}'): a save holds at most {SaveFile.MaxValues} values. Remove some, or put several of them in one.");
        }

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

    /// <summary>Removes <paramref name="key"/> from the staged save state. A mod removes the ones whose key starts with <c>mod.&lt;its id&gt;.</c>.</summary>
    [Method]
    public bool Remove(string key)
    {
        RequireOwn(key);
        return !string.IsNullOrEmpty(key) && _values.Remove(key);
    }

    /// <summary>Clears all staged key-value entries. Only for the base game.</summary>
    [Method]
    public void ClearValues()
    {
        RequireGame();
        _values.Clear();
    }

    /// <summary>Writes the staged key-value state and (optionally) the ECS world to <paramref name="slot"/>. Only for the base game. An error when the world cannot be saved (entities nested too deep): the slot then keeps what it had.</summary>
    [Method]
    public bool Save(string slot, string title = "", int schemaVersion = 1, double playTimeSeconds = 0, bool includeWorld = true)
    {
        RequireGame();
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

    /// <summary>Loads <paramref name="slot"/> into the staged key-value state and (optionally) replaces the ECS world. Only for the base game. An error when the save cannot be read: the world and the values are then as they were.</summary>
    [Method]
    public bool Load(string slot, bool loadWorld = true)
    {
        RequireGame();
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
        if (loadWorld && !string.IsNullOrEmpty(data.SceneXml))
        {
            _world.ReplaceScene(data.SceneXml);
        }

        // Nothing of the save is taken before its scene is known to load.
        _values.Clear();
        foreach (KeyValuePair<string, string> kv in data.Values)
        {
            _values[kv.Key] = kv.Value;
        }

        LastMetadata = data.Metadata;
        Loaded.Emit(slot);
        return true;
    }

    /// <summary>Returns whether <paramref name="slot"/> exists on disk.</summary>
    [Method]
    public bool Exists(string slot) => IsValidSlotName(slot) && _files.FileExists(SlotPath(slot));

    /// <summary>Deletes <paramref name="slot"/> from disk if it exists. Only for the base game.</summary>
    [Method]
    public bool Delete(string slot)
    {
        RequireGame();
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

    /// <summary>Reads only the title from <paramref name="slot"/>'s metadata; empty when there is no such slot, or its file cannot be read (logged).</summary>
    [Method]
    public string SlotTitle(string slot) => TryReadMeta(slot)?.Title ?? string.Empty;

    /// <summary>Reads only the play time in seconds from <paramref name="slot"/>'s metadata; 0 when there is no such slot, or its file cannot be read (logged).</summary>
    [Method]
    public double SlotPlayTime(string slot) => TryReadMeta(slot)?.PlayTimeSeconds ?? 0.0;

    /// <summary>Reads only the schema version from <paramref name="slot"/>'s metadata; 0 when there is no such slot, or its file cannot be read (logged).</summary>
    [Method]
    public int SlotSchemaVersion(string slot) => TryReadMeta(slot)?.SchemaVersion ?? 0;

    /// <summary>The script that is calling, when it is a mod's.</summary>
    private static ScriptOwner? CallingMod => ScriptCaller.Current is ScriptOwner { IsMod: true } mod ? mod : null;

    private static void RequireGame()
    {
        if (CallingMod is { } mod)
        {
            throw new ValueException($"the saves are the game's: the mod '{mod.Id}' can only read them");
        }
    }

    private static void RequireOwn(string key)
    {
        if (CallingMod is { } mod && key?.StartsWith($"mod.{mod.Id}.", StringComparison.Ordinal) != true)
        {
            throw new ValueException($"a mod can only change its own values in a save (mod.{mod.Id}.…)");
        }
    }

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

        try
        {
            return SaveFile.ReadMetadata(_files.ReadAllBytes(path), path);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            // One damaged save is not the end of the game's list of them.
            if (_unreadable.Add(slot))
            {
                Log.Warn("Saves", $"The slot '{slot}' cannot be read: {e.Message}");
            }

            return null;
        }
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
