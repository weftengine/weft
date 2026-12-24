# Settings

Player settings (window, graphics, audio, input bindings, and custom game/mod options) live in the global `settings` store and persist automatically to `user://settings.xml`. Engine settings apply immediately to their subsystems (except those marked `restart`).

```lua
settings:define("game.show_hints", { type = "bool", default = true, help = "Show hints on day one." })
settings:define("game.fov", { type = "int", default = 90, min = 60, max = 120 })

if settings:get("game.show_hints") then print("Press E to interact.") end
settings:set("game.fov", 100) -- saved automatically

settings.changed:connect(function(key)
	if key == "game.fov" then print("fov:", settings:get(key)) end
end)
```

## Persistence (`user://settings.xml`)

```xml
<settings version="1">
  <value key="audio.volume">0.8</value>
  <value key="window.fullscreen">true</value>
  <value key="mod.coolmod.show_hints">false</value>
  <bindings>
    <action id="jump">Space | Joy A</action>
  </bindings>
</settings>
```

- **Diffs only:** Only values differing from defaults are saved (unchanged games write no file; updated defaults reach untouched players).
- **Safe across mods & errors:** Unknown keys (e.g., disabled mods) are preserved. Invalid values log and revert to defaults; out-of-range numbers clamp; malformed XML is backed up to `settings.bad.xml`. String values trim leading/trailing whitespace.
- **Atomic and debounced:** Writes atomically via `settings.xml.tmp`, debounced to at most once per second during changes and flushed on exit.

## Defining and reading keys

Key names use two or more dot-separated segments of `a-z`, `0-9`, and `_` (e.g., `game.fov`, `mod.coolmod.hints`). Define keys before reading or setting them.

**Spec fields:** `type` (`"bool"`, `"int"`, `"number"`, `"string"`, `"choice"`), `default` (required), `min`/`max` (`int`/`number`), `choices` (list of unique strings for `"choice"`), `restart` (bool), `help` (string). Unknown spec fields raise an error.

| Member | Description |
| --- | --- |
| `settings:define(key, spec)` | Registers a key. Re-defining with the same type (e.g., on hot reload) updates the spec while keeping the saved value; changing type or colliding with another owner errors. |
| `settings:get(key)` | Returns current value (errors if undefined). |
| `settings:set(key, value)` | Updates value (clamps numbers; wrong type, non-integer for `int`, or invalid `choice` errors). |
| `settings:reset(key)` / `reset_all(prefix?)` | Resets one key, keys starting with `prefix`, or all keys to defaults. |
| `settings:keys(prefix?)` | Returns sorted list of defined keys (optionally filtered by `prefix`). |
| `settings:info(key)` | Returns `{ type, default, min, max, choices, restart, help }` (omitting unused fields) or `nil`. |
| `settings:save()` | Forces an immediate save (returns `false` on I/O failure). Usually unnecessary. |
| `settings.changed` | Signal `(key)` fired immediately when a value actually changes. |
| `settings.needs_restart` | `true` if any `restart = true` setting differs from startup. |

## The engine's settings

Scripts cannot redefine built-in keys. CLI flags (`--size 800x600`) override window settings for the current run without modifying saved values; `--headless` ignores window keys.

| Key | Type & Default | Notes |
| --- | --- | --- |
| `window.width`, `window.height` | `int` (`>= 320`, `>= 240`), `<Window>` or `1280`×`720` | Window size; resizes save after 20 idle frames (ignored in fullscreen). |
| `window.fullscreen` | `bool`, `<Window>` or `false` | Live toggle. |
| `graphics.vsync` | `bool`, `true` (`restart`) | Wait for display refresh. |
| `graphics.texture_quality` | `choice` (`low`, `medium`, `high`), `high` (`restart`) | World texture resolution (`high` full, `medium` half, `low` quarter); UI textures stay full-res. |
| `graphics.texture_budget_mb` | `int` (`>= 0`), `0` | World texture VRAM budget in MB (`0` = 50% of GPU memory). Live ([Texture streaming](../graphics/texture-streaming.md)). |
| `graphics.model_budget_mb` | `int` (`>= 0`), `0` | Mesh VRAM budget in MB (`0` = 25% of GPU memory). Live ([Model streaming](../graphics/model-streaming.md)). |
| `graphics.particles` | `bool`, `true` | Draws particle effects (simulation continues). Live ([Particle effects](../graphics/particle-effects.md)). |
| `graphics.shadows` | `bool`, `true` | Directional and local shadow maps. Live. |
| `graphics.ray_traced_shadows` | `bool`, `false` | Ray-traced shadows on RT GPUs. Live ([Ray-traced shadows](../graphics/ray-traced-shadows.md)). |
| `graphics.ray_traced_reflections` | `bool`, `false` | Ray-traced smooth reflections on RT GPUs. Live ([RT reflections](../graphics/ray-traced-reflections.md)). |
| `graphics.ray_traced_ao` | `bool`, `false` | Ray-traced AO on RT GPUs (falls back to GTAO). Live ([RT reflections & AO](../graphics/ray-traced-reflections.md)). |
| `graphics.gi` | `bool`, `true` | Ray-traced `GiVolume` global illumination on RT GPUs. Live ([Global illumination](../graphics/global-illumination.md)). |
| `graphics.gtao` | `bool`, `true` | Screen-space GTAO (caps scene `PostProcess`). Live. |
| `graphics.taa` | `bool`, `true` | Temporal Anti-Aliasing (caps scene `PostProcess`). Live. |
| `graphics.bloom` | `bool`, `true` | HDR bloom (caps scene `PostProcess`). Live. |
| `audio.volume` | `number` (`0`–`1`), `1` | Master audio volume. Live. |
| `audio.hrtf` | `choice` (`auto`, `on`, `off`), `auto` | Binaural headphone audio. Live ([HRTF](../audio/index.md#hrtf)). |
| `audio.bus.<name>` | `number` (game-defined) | Defining `audio.bus.music` automatically binds it to `audio:get_bus("music").volume`. |

## Mods and input bindings

- **Mods:** Can read all keys, but may only define/modify `mod.<id>.*` and `audio.bus.<name>` keys they defined themselves (`reset_all` requires `"mod.<id>."`).
- **Input bindings:** Rebindings made via `input.map:set_bindings`, `reset`, and `reset_all` save automatically under `<bindings>` ([Input actions](../input/index.md#rebinding)). Bindings for actions added later (e.g., by mods) are retained until `add_action` registers them.

## Building an options menu

```lua
for _, key in settings:keys("game.") do
	local info = settings:info(key)
	if info.type == "bool" then
		add_checkbox(key, info.help, settings:get(key), function(v) settings:set(key, v) end)
	elseif info.type == "int" or info.type == "number" then
		add_slider(key, info.help, info.min, info.max, settings:get(key), function(v) settings:set(key, v) end)
	elseif info.type == "choice" then
		add_dropdown(key, info.help, info.choices, settings:get(key), function(v) settings:set(key, v) end)
	end
end
settings.changed:connect(function() show_restart_note(settings.needs_restart) end)
```

**From C\#:** [Settings from C\#](../../engine/hosting/settings.md).
