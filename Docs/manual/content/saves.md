# Save Games

Weft stores save slots in `.wsav` binary files under `user://saves/` (`SaveFile` on the shared `BinaryAsset` container with Zstd compression and CRC32 integrity checks) and exposes them to Luau scripts via the `saves` global (`SaveSystem`).

## Luau API (`saves`)

- **Staged key-value state:** `saves:set(key, value)`, `saves:get(key, defaultValue)`, `saves:has(key)`, `saves:remove(key)`, `saves:clear_values()`.
- **Slot operations:** `saves:save(slot, title, schemaVersion, playTimeSeconds, includeWorld)`, `saves:load(slot, loadWorld)`, `saves:exists(slot)`, `saves:delete(slot)`.
- **Metadata-only queries:** `saves:slot_count()`, `saves:slot_at(index)`, `saves:slot_title(slot)`, `saves:slot_play_time(slot)`, `saves:slot_schema_version(slot)`.
- **Signals:** `saves.saved(slot)`, `saves.loaded(slot)`.
