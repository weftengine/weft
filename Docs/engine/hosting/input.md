# Input actions from C\#

The input router outside a session. The actions, contexts, bindings and controllers are described in [Input actions](../../manual/input/index.md) and [Controllers](../../manual/input/controllers.md).

```csharp
var map = new InputActionMap();
map.AddAction("lights", ["vehicle"], ["L"]);
var router = new InputActionRouter { Map = map, Contexts = ["vehicle"] };
using var devices = new InputDevices(router) { KeyboardCaptured = () => imgui.WantsKeyboard };   // after PlatformHost.Initialize

// each frame, after PlatformHost.PumpEvents():
router.Update(InputDevices.Now);           // fires ActionFired, Captured, ControllerConnected and ControllerDisconnected
// …logic reads router.GetStrength("lights") or individual router.GetControllers()…
router.EndFrame();
```

`Press`, `Release`, `Axis` and `Poll` take explicit times in seconds, for tests and replays. `ScriptSession.Progress` calls `Update` itself and `EndFrame` ends the frame.

## Controllers, rumble and joysticks

`InputDevices` opens gamepads and joysticks (unmapped devices, wheels, flight sticks and throttles) from SDL, never opening the same device as both. For each opened device it creates an `InputController` owned by the router:

- `router.GetControllers()` lists connected controllers in plug-in order, including those already attached when `InputDevices` was constructed.
- `router.ControllerConnected` and `router.ControllerDisconnected` fire from `router.Update`, not from inside the SDL event callback.
- `router.LastController` tracks the controller whose input was pressed last and becomes `null` when that controller is unplugged.
- `InputController.GetStrength(input)` and `IsDown(input)` read one device's own state using binding input names (`Joy A`, `Joy LX-`, `Stick Button 3`); unknown names throw `ValueException`.
- `InputController.Rumble(low, high, seconds)`, `RumbleTriggers(left, right, seconds)` and `StopRumble()` delegate through an internal backend seam on `InputDevices`. `router.Rumble` targets `LastController` or the first connected gamepad when none has been pressed yet.
- Rumble stops on window focus loss, on `InputDevices.Dispose()`, and when `EditorProject.IsPaused` is set to `true`.
- Unplugging a controller releases every button and axis it held (for both gamepads and joysticks), keeps the `InputController` object valid with `IsConnected == false`, and creates a new object if the device is plugged back in.
- Joystick axis rest positions are detected lazily with `SDL.GetJoystickAxisInitialState` when the first value arrives; values beyond three quarters of the range on either side are treated as end-resting (`Stick Axis N`, dead zone `0.02`), and the rest as centred (`Stick Axis N-`/`+`, dead zone `0.05`).
- Joystick input base names are cached in static tables so high-frequency wheel events allocate no strings.
