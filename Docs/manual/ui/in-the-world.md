# Panels in the world

A UI document can stand in the world as well as lie over the screen: a terminal on a wall, a sign, a health bar over a head. It is the same HTML, CSS, Luau scripts and data models as the rest of the [user interface](index.md), and the player can click it.

![Two panels titled Reactor 2 standing in a stone hall, each with text, a green bar and an orange button; the right one is turned and partly hidden by a pillar](../../assets/screenshots/ui/in-the-world.jpg)

*Left: drawn over the picture. Right: part of the scene, with a brightness. Scene: "Sponza 2022" by Frank Meinl and others, Intel, CC BY 4.0.*

## Make one

In the editor, select an `.html` file in **Assets** and choose **Create ▸ UI panel**, or drag the file into the viewport. The entity gets a `UiPanel` component. While you edit, the panel shows its document without running its scripts; they run when you press Play.

From Luau:

```lua
local Transform = world:component("Transform")
local UiPanel = world:component("UiPanel")

local screen = world:create_entity("screen")
world:set(screen, Transform, { Position = Vector3(0, 1.5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(screen, UiPanel, { Document = ui:load_panel("res://ui/reactor.html"), Width = 512, Height = 256, Interactive = true })
```

The panel goes when the component or the entity does. A field left at 0 takes the usual value.

| Field | Default | What it does |
| --- | --- | --- |
| `Document` | | The document, from `ui:load_panel(path)`. Scenes save its path. |
| `Width`, `Height` | 512, 256 | The document's size in pixels: what its `body` is laid out in. |
| `PixelsPerMeter` | 256 | Pixels of the document in a metre of the world. The entity's scale stretches it further. |
| `Facing` | 0 | 0: as the entity is turned (the front is its +Z). 1: parallel to the screen. 2: upright, turned toward the camera. |
| `Luminance` | 0 | 0: the document's exact colours, over the finished picture. Above 0: how bright white is, in cd/m2 (a monitor is about 200). |
| `OnTop` | false | Seen through walls. |
| `TwoSided` | false | Seen from behind too, mirrored back so that text still reads. |
| `MaxDistance` | 0 | Not drawn beyond this many metres. 0 is no limit. |
| `Interactive` | false | The player can point at it and click. |
| `Reach` | 3 | How far away it can be clicked, in metres. |

## Its colours and its light

With `Luminance` 0 a panel belongs to the interface: a marker or a name tag that must look the same day and night. Walls still hide it.

With a `Luminance` it belongs to the scene: the camera's exposure dims and brightens it, fog covers it and bright parts bloom. In a bright scene a small value looks dark, and very bright things behind a half-transparent background show through it, so give text an opaque background there.

## Scripts and data

Each panel has a document of its own, also when many show the same file. Its scripts see the panel's entity as `entity`:

```html
<head>
  <script>
    document:listen("load", function()
      document:by_id("title").inner_html = world:get_name(entity)
    end)
  </script>
</head>
```

A data model is for one panel when you name its entity. The models of two panels can then have the same name in the document and different values:

```lua
local model = ui:open_data_model("reactor", { heat = 40 }, screen)
```

`ui:panel_document(screen)` gives the document from outside, to change its elements or `listen` to them.

## Pointing and clicking

An `Interactive` panel within `Reach` gets the mouse pointer: hover, clicks, the wheel and dragging work as on the screen. While it does, the clicks are the panel's and [input actions](../input/index.md) do not get them; the mouse still moves the camera. The screen's own interface comes first, and solid things in the way block the panel.

| Luau | What it is |
| --- | --- |
| `ui.aim_from_center` | Set it to true in a first-person game: the middle of the screen points, not the mouse pointer. |
| `ui.aimed_panel` | The entity of the panel pointed at, to show a prompt. |
| `ui.wants_panel_pointer` | True while the pointer is on an element of a panel. |
| `ui:press_panel(down, button)` | Clicks what is pointed at, for a key or a gamepad button. |

```lua
ui.aim_from_center = true
input.action_fired:connect(function(action, value)
  if action == "use" then ui:press_panel(value > 0) end
end)
```

## Not there yet

- Typing into a text field of a panel, and moving through it with a gamepad.
- Panels in reflections, and in a path-traced picture or a debug view.

How they are drawn: [Panels in the world](../../engine/graphics/panels.md).
