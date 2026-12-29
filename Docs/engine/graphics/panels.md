# Panels in the world

The renderer draws quads with pictures that someone else makes. `Weft.Rendering` knows nothing of the interface: it asks an `IScenePanels` for a list of `ScenePanel` (position, rotation, size, image, luminance, facing, flags) while it builds the frame's graph. `Weft.UI`'s `UiPanels` implements it. The [manual page](../../manual/ui/in-the-world.md) is the game maker's side.

## Hosting

```csharp
var panels = new UiPanels(world, ui) { Blocked = (from, direction, distance, entity) => physics.Raycast(from, direction, distance, ignore: entity).Hit };
var view = new RenderWorld(world, models) { Panels = panels };
```

`ScriptSession` and the hosts do this already. `UiSystem.Update` updates the set of its game world; a world no game updates (an editor, a prefab stage, with `isGame: false`) is brought up to date when it is drawn, and its documents' scripts do not run. Panels need a `UiRenderer` attached to the `UiSystem`, which makes their images.

## Documents and pictures

- Each entity has an RmlUi context of its own, so a data model named in the document can hold different values on each.
- The picture is an RGBA8 image with mip levels, premultiplied sRGB. `UiRenderer` compares the draw operations RmlUi gives with those of the last picture and redraws only when they differ, so a still panel costs one quad.
- RmlUi draws into a flat transient image, which is copied into level 0 and halved into each further level.
- `ui:load_panel` gives a path a number for `UiPanel.Document`; scenes save the path (asset type `uidocument`).

## Drawing

`panels.slang` draws six vertices per panel with the projection without jitter. Depth is not written; the fragment shader reads the frame's depth and drops what is behind.

| `Luminance` | Where | Colour |
| --- | --- | --- |
| above 0 | the HDR picture, after anti-aliasing, between the particle effects by distance | made linear, times luminance and exposure, fogged |
| 0 | over the tone-mapped picture, before the screen's interface | as the document has it |

Panels are sorted far to near. They are not drawn in path-traced frames or views of data, and are not in the acceleration structures.

## The pointer

`UiPanels` keeps the camera of the last picture. A ray through the mouse (or the middle of the screen) meets the panels' planes; the nearest within reach gets RmlUi's mouse events in its own pixels, unless `Blocked` says something is in front. A button that went down on a panel stays with it until it is up. `InputDevices.MouseButtonsCaptured` keeps those clicks from the game's actions while the movement still reaches them.
