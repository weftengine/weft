# Debug drawing

`DebugDraw` (in `Weft.Core`, so anything can add to it without knowing about rendering) is immediate mode: lines and triangles in double-precision world positions that live for one frame.
`Line`, `Triangle`, `Box` (turned, or from two corners), `Circle`, `Sphere`, `Arrow` and `Axes` add them; colors are bytes `r, g, b, a` as a `uint` (`DebugColor.Rgba`, `DebugColor.Red`, ...). It keeps at most `Capacity`
(a million) lines and as many triangles and counts the rest in `Dropped`, so a loop that draws too much costs detail, not memory. Physics adds to it with `PhysicsWorld.DrawDebug` ([physics](../physics/physics.md#debug-drawing));
scripts use the `debug_draw` library (`debug_draw.line(from, to, color)`, `box`, `sphere`, `arrow`, `axes`; a color is a vector of red, green and blue from 0 to 1, white without one), called every frame for as long as the picture should stay.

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
