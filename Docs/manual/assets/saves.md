# Save Games

Weft stores save slots in `.wsav` binary files under `user://saves/` (`SaveFile` on the shared `BinaryAsset` container with Zstd compression and CRC32 integrity checks) and exposes them to Luau scripts via the `saves` global (`SaveSystem`).

## Luau API (`saves`)

- **Staged key-value state:** `saves:set(key, value)`, `saves:get(key, defaultValue)`, `saves:has(key)`, `saves:remove(key)`, `saves:clear_values()`. A save holds at most 16,384 values: `set` raises an error for one more key.
- **Slot operations:** `saves:save(slot, title, schemaVersion, playTimeSeconds, includeWorld)`, `saves:load(slot, loadWorld)`, `saves:exists(slot)`, `saves:delete(slot)`.
- **Errors:** `save` and `load` raise an error when the world cannot be saved (entities nested more than about 126 deep) or the save cannot be read; the slot, or the running world and the staged values, stay as they were. Use `pcall` to tell the player.
- **Metadata-only queries:** `saves:slot_count()`, `saves:slot_at(index)`, `saves:slot_title(slot)`, `saves:slot_play_time(slot)`, `saves:slot_schema_version(slot)`. A slot whose file is damaged stays in the list, with an empty title and zeros, and the log says why: only `load` raises an error for it.
- **Mods:** The saves are the game's. A mod can read them (`get`, `has`, the metadata queries, the signals) and stage values whose key starts with `mod.<its id>.`, which the game then saves with its own; `save`, `load`, `delete`, `clear_values` and any other key raise an error in a mod.
- **Signals:** `saves.saved(slot)`, `saves.loaded(slot)`.
