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
