# Debug views

`RenderSettings.Debug` (`DebugView`) replaces the picture with one part of how it is made; the [manual](../../manual/graphics/view-modes.md) says what each view is for. `DebugViews.All` is the only list of them: the editor's menu, the dev overlay and `debug_draw.set_view` all read it, so a new view is an enum member, a row there and its shader.

## Who chooses

`DebugViewOptions` (`View`, `ShowBounds`, `FreezeCulling`) is one object for a `ScriptSession` (`ScriptSession.DebugView`). `RenderSettings.DebugOptions` refers to it, so `WorldView` and `ViewportRenderer` see a change at the next frame. It is connected to `DebugDrawLibrary.ViewTarget` before the first script runs. The editor keeps its own copy of what was chosen in its menus (`GizmoSettings.ChangeView`) and gives it to the next session (`KeepView`).

## Three kinds of view

| Kind | Views | How it is drawn |
| --- | --- | --- |
| Light | up to `ShadedWireframe` | The usual frame. `shadeForward` changes the surface before it is lit (a grey, a mirror), or colors the result. |
| Data | from `Unlit` (`DebugViews.IsData`) | The forward pass writes `surfaceView(…)` in place of light, with alpha 0, which the exposure does not measure. |
| Geometry | `Wireframe`, `Overdraw` (`IsGeometry`), and the edges of `ShadedWireframe` | *Geometry view* (`SceneRendererDebugViews.cs`, `view_modes.slang`, and `terrainViewVs` in `terrain.slang`) draws again what the cull pass listed for the camera, the blended meshes and the ground. |

What a data view writes is what the display gets. The frame leaves out the anti-aliasing, the sky, the fog, the bloom and the particles (which go on moving; the overdraw counts them), and the tone mapper passes the image on (`Tonemapper` 2, no grading). The path tracer is off in every view. The numbers of the enum are those of `DEBUG_*` in `common.slang`.

- **Edges** are drawn with `GraphicsPipelineDescription.Edges` (`fillModeNonSolid` on Vulkan, `MTLTriangleFillModeLines` on Metal), one pixel wide. A device without it (`GraphicsDevice.SupportsEdges`) draws none, and no overdraw either. The edges over the shaded picture are pulled 0.15 % nearer, so that they lie in front of their surface.
- **Overdraw** adds `OVERDRAW_STEP` for every surface without a depth test. Masked materials count whole.
- **Levels of detail**: the cull pass writes the level of a cluster into the draw command's `vertexOffset`. The field is free: the vertex shaders read their vertices themselves, by `SV_VertexID`, which Slang gives without the base vertex. On Metal the shaders cannot find their draw, so the field stays 0 and every mesh is white.

## Frozen culling

At the first frame with `FreezeCulling` the renderer keeps the camera's position, frustum and basis (`FrozenView`). Every frame after moves that frustum by the way the camera has gone (everything on the GPU is relative to the camera) and gives the same offset to the cull pass (`GpuCullData.Eye`) and to `ClusterLodMath`, so that the errors of the clusters are measured from the old place. Occlusion culling is off meanwhile, because its depth pyramid is of the live camera. The terrain's patches are tested against the frozen frustum but choose their level by the live camera. Shadow views have their own volumes and are not frozen.

*Culling lines* draws the boxes (`boundsVs`: twelve edges for each instance, from its record) and the frozen volume, with the pipelines and the hidden-line rule of the [debug drawing](../../manual/graphics/debug-drawing.md).

## What is missing

- No view of the cost of a shader: neither API gives a number for it that can be compared between materials. The *GPU passes* of the dev overlay time whole passes.
- The bounds are those of meshes, not of terrain patches or clusters.
- The Metal side is written and untested, like the rest of that backend.

## Tests

`DebugViewTests` read exact values of every kind of surface under auto exposure, bloom, TAA and GT7, count overdraw, look for edges and boxes, and freeze the culling. `ClusterLodRenderingTests` check the colors of the levels and the triangles drawn from a frozen place, `GpuTerrainTests` the ground, `RuntimeTests` a view chosen by a script, and `DebugViewChoiceTests` what the editor keeps.
