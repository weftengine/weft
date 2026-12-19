# Tasks and tweens from C\#

The Luau scheduler has no clock of its own: the host feeds it time. The scripting side is in [Tasks and game time](../../manual/scripting/tasks.md) and [Tweens](../../manual/scripting/tweens.md).

## Tasks

```csharp
vm.AdvanceTime(gameSeconds: 1.0 / 60, realSeconds: 1.0 / 60);    // one frame; there is no clock inside the VM
vm.RunDeferred();                                                // the end of a frame
ScriptScheduler tasks = vm.Scheduler;                            // Time, RealTime, Count, CountOf(owner), TaskFailed, CancelOwner, CancelAll
```

Disposing the VM cancels every task (and tween). Tweens ([Tweens](../../manual/scripting/tweens.md)) are stepped by the same `AdvanceTime`, after the due tasks, and a task can wait for one with `Tween:wait()`. `LuauTestRunner` calls `AdvanceTime(1/60, 1/60)` after each frame of a Luau test, so the tests of `Tests/Luau/task.test.luau` count frames with `test.frames(n)`.

The yield is made by a function in the native library (`WEFT_LUAU_YIELD` in `Native/luau/weft_luau.h`): run `./build.sh native` after updating, or `Weft.Native.Tests` will say that the library is old.

## Tweens

```csharp
ScriptScheduler tasks = vm.Scheduler;     // TweenCount, TweenCountOf(owner), CancelOwner(owner), CancelAll()
vm.AdvanceTime(1.0 / 60, 1.0 / 60);       // one frame: tasks, then tweens, then the deferred tasks
double eased = Easing.Apply(Ease.QuadInOut, 0.25);
var curve = new Curve([new CurveKey(0, 0, Interpolation: CurveInterpolation.Cubic), new CurveKey(1, 1)]);   // Weft.Core.Numerics
double fraction = curve.Evaluate(0.25);                                  // what a tween that eases with it uses
vm.SetGlobal("ease", new ScriptCurve(curve));                            // a script's tween { ease = ease }
```

`Tween` is an engine class (`Tween.Playing`, `Tween.Cancel()`, `Tween.Completed`…), so it is in the generated definitions and reference. The tests of the library are in
`Tests/Weft.Scripting.Tests/TweenTests.cs` and `Tests/Luau/tween.test.luau`, whose cases count frames at the runner's 60 Hz clock; the curve easing is in the first and in `Tests/Luau/curve.test.luau`.
