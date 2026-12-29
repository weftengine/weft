# Controllers

Each plugged-in gamepad, wheel, flight stick, throttle or joystick is an `InputController` owned by the global `input` router. Use `input:get_controllers()` to list connected devices in plug-in order, and connect `input.controller_connected` and `input.controller_disconnected` to handle hot-plugging. Devices already plugged in when the session starts are in `input:get_controllers()` immediately and are announced at the first update.

| Member | Description |
| --- | --- |
| `controller.name` | Cleaned device name (at most 64 characters; matches bracketed bindings). |
| `controller.kind` | `"gamepad"`, `"wheel"`, `"flight_stick"`, `"throttle"`, or `"joystick"`. |
| `controller.is_connected` | `true` while plugged in; stays valid as `false` after unplugging. |
| `controller.can_rumble` | `true` when the connected device reports rumble support. |
| `controller:rumble(low, high, seconds)` | Vibrates low/high motors (`0..1`, `NaN` is `0`; `0..60` s). Replaces any running rumble. Returns `false` if unavailable. |
| `controller:rumble_triggers(left, right, seconds)` | Vibrates trigger motors where supported. |
| `controller:stop_rumble()` | Stops rumble and trigger rumble on this device. |
| `controller:get_strength(input)` | Reads one binding input name (for example `"Joy A"`, `"Joy LX-"`, `"Stick Button 3"`) on this device alone (`0..1`). |
| `controller:is_down(input)` | `true` while that input is held on this device alone (axes count as down past half way). |

After a device is unplugged its `InputController` object stays valid: `is_connected` is `false`, reads return `0` or `false`, and rumble returns `false`. Plugging it in again creates a new object.

## Rumble on a hit

`input:rumble(low, high, seconds)` vibrates `input.last_controller`, or the first connected gamepad if no controller input was pressed yet. Rumble stops automatically when the window loses focus, when the session ends, and when the editor pauses Play.

```lua
local function on_player_hit(strength: number)
	input:rumble(strength, strength * 0.5, 0.2)
end

-- Or rumble a specific controller directly:
local pad = input.last_controller
if pad ~= nil and pad.can_rumble then
	pad:rumble(0.8, 0.4, 0.15)
	pad:rumble_triggers(0.3, 0.3, 0.1)
end
```

## Wheels, pedals and joysticks

Devices without a gamepad mapping, as well as devices that report themselves as a wheel, flight stick or throttle (even when they have a gamepad mapping), are opened as joysticks and use `Stick` binding names:

- **Buttons:** `Stick Button 1` to `Stick Button 128`.
- **Hats:** `Stick Hat 1 Up|Down|Left|Right` up to hat `4` (diagonals report both directions).
- **Centred axes:** `Stick Axis 1-`, `Stick Axis 1+` up to axis `16` (`0.05` dead zone).
- **End-resting axes (pedals, throttles):** `Stick Axis 1` up to axis `16` with no sign (`0.02` dead zone, `0` at rest to `1` at full travel).

Append a device name in brackets to match only that device (ignoring case), for example `Stick Axis 1 (Logitech G29)`. Without brackets, the binding matches any joystick. `input:listen()` captures joystick inputs with their device name included so a wheel and separate pedals that both have axis 1 stay distinct.

```lua
input.map:add_action("steer_left", { "vehicle" }, { "A", "Joy LX-", "Stick Axis 1- (Logitech G29)" }, true)
input.map:add_action("steer_right", { "vehicle" }, { "D", "Joy LX+", "Stick Axis 1+ (Logitech G29)" }, true)
input.map:add_action("throttle", { "vehicle" }, { "W", "Joy RT", "Stick Axis 1 (ClubSport Pedals)" }, true)
input.map:add_action("brake", { "vehicle" }, { "S", "Joy LT", "Stick Axis 2 (ClubSport Pedals)" }, true)
```

Device names are cleaned by turning `|`, `(`, `)`, `=`, tabs and line breaks into spaces, collapsing runs of spaces, trimming, cutting to 64 characters, and using `"Joystick"` if nothing is left.

## Two players on one computer

Read each `InputController` directly so players' sticks and buttons stay separate:

```lua
local players: { InputController } = {}

input.controller_connected:connect(function(controller)
	table.insert(players, controller)
end)

input.controller_disconnected:connect(function(controller)
	local idx = table.find(players, controller)
	if idx ~= nil then
		table.remove(players, idx)
	end
end)

-- Each frame:
for i, pad in players do
	local move_x = pad:get_strength("Joy LX+") - pad:get_strength("Joy LX-")
	local jump = pad:is_down("Joy A")
	update_player(i, move_x, jump)
end
```

Actions on `input` also track devices separately: an idle second pad does not reset the first pad's stick, a shared button stays held until both devices release it, and unplugging a device releases everything it held (including pushed axes).

See [Input actions](index.md) for actions, contexts, conflicts and rebinding.
