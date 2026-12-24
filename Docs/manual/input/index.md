# Input actions

Weft maps keyboard, mouse, and gamepad events to named **actions** (`jump`, `move_forward`, `lights`) through the global `input` router and its `input.map`. Games and mods query actions instead of physical keys so players can rebind controls freely and any SDL-recognized gamepad works automatically.

![A diagram: keyboard, mouse and gamepad feed InputDevices, which feeds the InputActionRouter; the router also reads input.map and input.contexts and gives action_fired, is_held and get_strength](../../assets/diagrams/input-pipeline.svg){ width="760" }
*Input pipeline: SDL devices feed the router, which evaluates active contexts and bindings to emit signals and strengths.*

```lua
-- Define mutually compatible context groups (situations) and actions
input.map:add_situation({ "world", "on_foot" })
input.map:add_situation({ "world", "vehicle" })
input.map:add_situation({ "menu" })

input.map:add_action("move_forward", { "on_foot", "vehicle" }, { "W", "Joy LY-" }, true) -- analog
input.map:add_action("lights", { "vehicle" }, { "L" }, false, "Toggle headlights")
input.map:add_action("lights_back", { "vehicle" }, { "Alt+L" })

-- Set active contexts each frame
input.contexts = if menu_open then { "menu" } else { "world", "vehicle" }

-- Read analog strength or react to digital actions
local throttle = input:get_strength("move_forward") -- 0..1 (mouse axes: frame pixel delta)
input.action_fired:connect(function(action) print(action) end)
```

## Contexts, situations, and action types

- **Contexts:** Set `input.contexts` each frame to enable only relevant actions (an empty list disables all input). Switching contexts cancels pending holds and double-taps.
- **Situations (conflict detection):** Register context combinations that can be active simultaneously with `add_situation`. Two actions conflict only if they share a situation (or a context when no situations exist) and use the same binding. Query conflicts with `map:get_conflicts(action, binding)` and `map:get_all_conflicts()` (returns `action<TAB>other<TAB>binding`).
- **Digital vs analog:** Analog actions (`analog = true`) are read with `input:get_strength(action)`, never emit `action_fired`, and conflict with any binding on the same input regardless of modifiers. Digital actions emit `action_fired` and support `input:is_held(action)` (`strength >= 0.5`) and `get_strength` (`0` or `1`).

## Binding syntax

Format: `[Hold |Double ][Ctrl+][Shift+][Alt+]input` (case-insensitive on parse; modifiers apply to keyboard/mouse only, not gamepads).

| Device | Valid input names |
| --- | --- |
| **Keyboard** *(US QWERTY physical positions; AZERTY gets ZQSD for WASD)* | `A`–`Z`, `0`–`9`, `F1`–`F24`, `Enter`, `Escape`, `Backspace`, `Tab`, `Space`, `Minus`, `Equal`, `BracketLeft`, `BracketRight`, `Backslash`, `Semicolon`, `Apostrophe`, `Grave`, `Comma`, `Period`, `Slash`, `IntlBackslash`, `CapsLock`, `PrintScreen`, `ScrollLock`, `Pause`, `Insert`, `Home`, `PageUp`, `Delete`, `End`, `PageDown`, `Left`, `Right`, `Up`, `Down`, `NumLock`, `Kp0`–`Kp9`, `KpDivide`, `KpMultiply`, `KpMinus`, `KpPlus`, `KpEnter`, `KpPeriod`, `Menu`, `Ctrl`, `Shift`, `Alt`, `Meta` (left/right combined). |
| **Mouse** | `Mouse Left`, `Mouse Right`, `Mouse Middle`, `Mouse Wheel Up`, `Mouse Wheel Down`, `Mouse Back`, `Mouse Forward`, `Mouse X-`, `Mouse X+`, `Mouse Y-`, `Mouse Y+`. |
| **Gamepad** *(SDL/Xbox layout; works with PlayStation & Steam Input)* | `Joy A`, `Joy B`, `Joy X`, `Joy Y`, `Joy LB`, `Joy RB`, `Joy Back`, `Joy Start`, `Joy Guide`, `Joy L3`, `Joy R3`, `Joy Up`, `Joy Down`, `Joy Left`, `Joy Right`, `Joy LX-`..`Joy RY+` (`Y+` = down), `Joy LT`, `Joy RT`. |

Helper methods on `input.map`: `normalize_binding(text)`, `binding_error(text)` (empty string if valid), and `parse_binding(text)` (returns input, modifier list, and trigger `"press"` / `"hold"` / `"double_tap"`).

## Routing rules

- **Most-specific modifiers win:** Pressing `Shift+Tab` fires only `Shift+Tab`, not `Tab`; holding `Shift` still allows `W` to fire if no `Shift+W` exists.
- **Hold (`0.4` s) & Double tap (`0.3` s):** A key with both press and `Hold` bindings fires press on quick release, or hold after `0.4` s. A key with `Double` waits `0.3` s for a second tap before firing single press.
- **Axes & dead zones:** Sticks and triggers apply a `0.2` dead zone scaled to `0..1`. Stick directions also emit digital presses past `0.5` and release below `0.4`.
- **UI capture & focus:** While the dev overlay or UI captures keyboard/mouse, new presses and mouse motion are suppressed, while releases always deliver (no stuck keys). Losing window focus releases all inputs.

## Rebinding

```lua
input:listen() -- captures next non-modifier input without routing it
input.captured:connect(function(binding)
	input.map:set_bindings("lights", { binding, "Joy RB" })
end)
```

- **Display labels:** Use `input:get_label(action)` (adapts to the player's keyboard layout or last-used gamepad, returning `–` if unbound) or `InputActionRouter.label_binding(text)`.
- **Auto-save:** Calling `set_bindings`, `reset`, or `reset_all` automatically persists changes to `user://settings.xml` ([Settings](../settings/index.md#mods-and-input-bindings)). Bindings for not-yet-registered mod actions are preserved until `add_action` creates them.
- **Manual text serialization:** Use `map:save_text()` / `map:load_text(text)` (`lights = Hold L | Joy RB`) for custom profiles or standalone `InputActionMap.new()` / `InputActionRouter.new()` test routers.

## Limits

Not yet supported: gamepad rumble, touch input, gamepad hot-plug script events, per-device bindings, multi-key chords (only standard modifiers), and native Steam Input action sets.

**From C\#:** [Input actions from C\#](../../engine/hosting/input.md).
