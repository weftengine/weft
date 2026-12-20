# Debug drawing

`DebugDraw` (in `Weft.Core`, so anything can add to it without knowing about rendering) is immediate mode: lines and triangles in double-precision world positions that live for one frame.
`Line`, `Triangle`, `Box` (turned, or from two corners), `Circle`, `Sphere`, `Arrow` and `Axes` add them; colors are bytes `r, g, b, a` as a `uint` (`DebugColor.Rgba`, `DebugColor.Red`, ...). It keeps at most `Capacity`
(a million) lines and as many triangles and counts the rest in `Dropped`, so a loop that draws too much costs detail, not memory. Physics adds to it with `PhysicsWorld.DrawDebug` ([physics](../physics/physics.md#debug-drawing));
scripts use the `debug_draw` library (`debug_draw.line(from, to, color)`, `box`, `sphere`, `arrow`, `axes`; a color is a vector of red, green and blue from 0 to 1, white without one), called every frame for as long as the picture should stay.

## From a script

Everything a script draws lives for one frame, so a task that draws every frame keeps a shape on screen and stops drawing the moment the task ends. The script makes a small scene (a floor, a wall, a sun, a sky and a camera, as in [A first scene](index.md#a-first-scene))
and draws one of each shape:

```lua
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Light = world:component("Light")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local SkyEnvironment = world:component("SkyEnvironment")

local function place(name, position, scale, rotation)
	local e = world:create_entity(name)
	world:set(e, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	return e
end
local function show(name, path, position, scale)
	world:set(place(name, position, scale), ModelRenderer, { Model = models:load(path) })
end

show("floor", "res://models/plane.glb", Vector3(0, 0, 0), Vector3(1000, 1, 1000))
show("wall", "res://models/cube.glb", Vector3(0, 1.5, -1.2), Vector3(3, 3, 0.4))
world:set(place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-45), math.rad(30), 0))), Light, { Color = Vector3(1, 0.97, 0.9), Intensity = 100000, Kind = 0, CastsShadows = true })
world:set(place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.3, 0.3, 0.3) })
local eye = place("eye", Vector3(0, 3.2, 8), nil, Quat.lookAt((Vector3(0, 1, 0) - Vector3(0, 3.2, 8)):normalized(), Vector3(0, 1, 0)))
world:set(eye, CameraComponent, { FovDegrees = 50, Near = 0.1, ClusterFar = 100 })
world:add(eye, MainCamera)

-- Debug drawing lives for one frame, so a task draws it again every frame for as long as it should stay.
task.spawn(function()
	while true do
		debug_draw.line(Vector3(-4, 0.1, 2), Vector3(-2, 2.5, 2), Vector3(1, 0.2, 0.2))              -- a color is red, green, blue from 0 to 1
		debug_draw.box(Vector3(-2.5, 0.5, 0), Vector3(0.5, 0.5, 0.5), Vector3(0.2, 1, 0.3))          -- center and half extents
		debug_draw.sphere(Vector3(0, 1.2, 1), 0.8, Vector3(0.3, 0.6, 1))
		debug_draw.arrow(Vector3(2, 0.2, 2), Vector3(3.5, 2, 2), Vector3(1, 0.8, 0.1))
		debug_draw.axes(Vector3(3, 0.1, 0), 1.2)                                                      -- red X, green Y, blue Z
		debug_draw.sphere(Vector3(0, 1.2, -2.5), 0.9, Vector3(1, 0.3, 1))                             -- behind the wall: drawn faintly
		task.wait()
	end
end)
```

![A red line, a green box, a blue sphere, a yellow arrow and a set of axes drawn over a scene; a pink sphere behind a wall is drawn faintly](../../assets/screenshots/graphics/debug-draw-shapes.jpg){ width="720" }

*The shapes of the script. The pink sphere is behind the wall: the part of a line that is hidden is drawn again at a quarter of its strength (`DebugHiddenAlpha`), so that debugging does not need X-ray.*

Lines are 1.5 pixels wide whatever the distance (`RenderSettings.DebugLineWidth`).

## Try it

1. Run the script, then put the wall in front of the blue sphere (`Vector3(0, 1.5, 1.2)`): the part of the sphere behind it turns faint.
2. Draw a ray: `debug_draw.arrow(origin, origin + direction * 5, Vector3(1, 0, 0))` every frame from the position of an entity (`world:get(e, world:component("WorldTransform")).Position`).
3. Draw what [physics](../physics/physics.md#debug-drawing) knows with `physics.debug_draw = true`: the same lines, for every body and joint.

`RenderSettings.DebugDraw` is the instance to draw; the renderer reads it and does not clear it (whoever fills it clears it: the runtime does after every frame). When it is not empty a pass, *Debug draw*,
is added between the forward pass and tone mapping: it loads the HDR image, depth-tests against the scene's depth without writing it, and so draws over the lit picture before the tone mapper, as display-referred colors (the exposure does not change them; `debug_draw.slang` takes the colors as sRGB). The
tone mapper then treats them like any other color: with `Tonemapper.PbrNeutral` they come out as they went in, with GT7 the brightest and most saturated ones are pulled a little towards white.

- **Lines** are quads of two triangles, widened to `RenderSettings.DebugLineWidth` pixels (1.5 by default) in the vertex shader: hardware line width is not portable (Metal has none). A quad cannot be left to the clipper, so the
  shader cuts a line at the near plane itself, and a line wholly behind the camera is not drawn. The part of a line that is behind something is drawn again without the depth test, at `DebugHiddenAlpha` (0.25; 0 hides it).
- **Triangles** are drawn solid with flat shading from a light at the eye, so a face looking at the camera is bright and one seen edge-on is dim.
- **Camera-relative**, like the scene: `DebugDrawRenderer` writes the positions as offsets from the camera, subtracting in double first, so a line 3 000 km out lands on the same pixels as one at the origin
  (`DebugDrawRenderingTests` render both). The buffers are per frame in flight and grow when a frame needs more.

`DebugDrawRenderingTests` read pixels back: a line is a stripe of its color and a wider one covers more, hidden parts follow `DebugHiddenAlpha`, a line behind the camera changes nothing and one crossing the near plane is cut there,
triangles are shaded, and an empty `DebugDraw` adds no pass.
