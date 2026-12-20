# Vectors, rotations and positions

The GPU and the shaders see `float`, but the world's positions are `double`, so that a world can be thousands of kilometers wide without jitter. A script sees a position as a `vector` of three floats and a rotation as a `Quat`. This page says what that means for a script. How the double-precision world works is in [Math and the double-precision world](../../engine/core/math.md).

Luau's `vector` is three **floats** (`LUA_VECTOR_SIZE 3`), so scripts see positions as `vector`s: a `Double3` is narrowed when it goes into Luau and widened when it
comes back. A `float` is good to about a millimetre at 8 km from the origin, which is enough for gameplay logic, and nothing is lost where it matters, in the physics and the renderer,
which keep the doubles. A script that needs an exact far position works with offsets from a known place instead.

`Quat` is an immutable userdata:

```lua
local turn = Quat.axisAngle(Vector3(0, 1, 0), math.rad(90))      -- Quat.new(x, y, z, w), Quat.euler(vector(pitch, yaw, roll)), Quat.lookAt(forward, up?)
turn * Vector3(0, 0, 1)                                          -- rotates a vector: (1, 0, 0)
turn * other                                                     -- composes: `other` applies first
turn:inverse(), turn:normalized(), turn:slerp(other, t), turn:dot(other), turn:toEuler()
turn.x, turn.y, turn.z, turn.w; Quat.identity; turn == other
```

The built-in components are reachable by name: `world:component("Transform")` and `world:component("WorldTransform")`, with fields `Position`, `Rotation` and `Scale`.
A component a script defines can have fields of type `"dvec3"` (a `Double3`, seen as a `vector`) and `"quat"`.

## A worked example: a quarter turn, made visible

A rotation is easiest to trust when you can see what it does to a vector. This script rotates a camera's forward direction by 90 degrees and by half of that, and draws the three arrows from the origin with
[`debug_draw`](../graphics/debug-drawing.md#from-a-script) (it uses the [stage module](scripting.md#a-stage-for-the-examples) for the floor and the camera).

```lua
local stage = require("./stage")

stage.set(Vector3(2.5, 6, 5.5), Vector3(-1, 0, -0.5), 50)

local forward = Vector3(0, 0, -1)                       -- what a camera looks along
local turn = Quat.axisAngle(Vector3(0, 1, 0), math.rad(90))
local turned = turn * forward                           -- (-1, 0, 0): a quarter turn about +Y, counterclockwise from above
print(turned)

local halfway = Quat.identity:slerp(turn, 0.5)          -- 45 degrees
local eighth = halfway * forward

task.spawn(function()
	while true do
		debug_draw.arrow(Vector3(0, 0.05, 0), forward * 3, Vector3(0.6, 0.6, 0.6))
		debug_draw.arrow(Vector3(0, 0.05, 0), eighth * 3, Vector3(1, 0.8, 0.2))
		debug_draw.arrow(Vector3(0, 0.05, 0), turned * 3, Vector3(0.2, 0.8, 1))
		debug_draw.axes(Vector3(0, 0.05, 0), 1)
		task.wait()
	end
end)
```

![A top-down view with three arrows from one point: gray along the old forward (0, 0, -1), yellow halfway to it, blue along the turned direction (-1, 0, 0), and the colored axes at the origin](../../assets/screenshots/scripting/math-rotation.jpg){ width="720" }

*Seen from above: forward is up the screen (-Z), a quarter turn about +Y goes counterclockwise to -X (the blue arrow), and `slerp(turn, 0.5)` is the yellow arrow between them. The red, green and blue axes are +X, +Y and +Z.*

The log prints `-0.9999999403953552, 0, 0`: a vector holds floats, so the result of a turn is a float short of the exact `-1`. Compare with a tolerance rather than with `==`.

## Try it

- Print `turn:toEuler()`: it gives `0, 1.570796251296997, 0`, pitch, yaw, roll in radians (a quarter turn about Y is a yaw).
- `Quat.lookAt(Vector3(1, 0, 0), Vector3(0, 1, 0)) * Vector3(0, 0, -1)` is `1.0000001192092896, 0, 0`: a camera that looks along +X has its forward on +X.
- `turn:inverse() * (turn * Vector3(0, 0, 1))` gives `0, 0, 1` back: the inverse undoes the turn, and `turn:inverse() * turn == Quat.identity` is `true`.
- `Vector3(3, 4, 0):length()` is `5` and `:normalized()` is `0.6, 0.8, 0`.
- Change `math.rad(90)` to `math.rad(180)` and the blue arrow points at +Z, opposite to the gray one.

