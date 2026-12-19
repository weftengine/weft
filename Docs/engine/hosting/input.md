# Input actions from C\#

The input router outside a session. The actions, contexts and bindings are described in [Input actions](../../manual/input/index.md).

```csharp
var map = new InputActionMap();
map.AddAction("lights", ["vehicle"], ["L"]);
var router = new InputActionRouter { Map = map, Contexts = ["vehicle"] };
using var devices = new InputDevices(router) { KeyboardCaptured = () => imgui.WantsKeyboard };   // after PlatformHost.Initialize

// each frame, after PlatformHost.PumpEvents():
router.Update(InputDevices.Now);           // fires ActionFired for holds and taps that came due
// …logic reads router.GetStrength("lights")…
router.EndFrame();
```

`Press`, `Release`, `Axis` and `Poll` take explicit times in seconds, for tests and replays. `ScriptSession.Progress` calls `Update` itself and `EndFrame` ends the frame.
