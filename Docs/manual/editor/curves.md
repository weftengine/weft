# Curves

A curve (`.wcur`) is a number that changes over time: how a door eases open, how big a spark is over its life, how much an engine pulls at each speed. The Curve Editor draws and edits it.

![The Curve Editor: a curve with four keys over a grid, one key selected with the handles of its slopes, and its time, value and slopes in the fields at the right](../../assets/screenshots/editor/curve-editor.png){ width="900" }

1. In the [Assets panel](assets-panel.md), choose **New > Curve** and name it.
2. Double-click the file. The editor opens as a tab next to the Viewport.
3. Pick a **Shape** to begin from, or add your own keys.

Every change is saved at once, and what uses the curve follows it: a particle effect in the scene changes while you drag. **Undo** (Ctrl+Z) takes a change back.

## Keys

| To | Do |
| --- | --- |
| Add a key | Double-click. On the curve, the new key leaves its shape as it was. |
| Select keys | Click one, drag a box around several, or Ctrl-click to add one. Ctrl+A selects all. |
| Move keys | Drag one. The other selected keys go along. |
| Keep to the grid, or to one axis | Hold **Ctrl**, or **Shift**, while you drag. |
| Give a key exact numbers | Type them in **Time** and **Value** at the right. |
| Delete keys | **Delete** |

Right-click for the same commands in a menu.

## Between two keys

**To the next** says how the curve goes from the selected key to the one after it:

- **Hold**: it keeps the value, then jumps.
- **Straight**: a straight line.
- **Smooth**: a curved line. The two handles of a selected key set how steeply the curve arrives and leaves. Hold **Alt** while you drag one to turn it alone, which makes a corner.

Three buttons set the slopes for you: **Smooth** takes the corner out of the curve at the key, **Level** makes it flat there, and **Pointed** aims it straight at the keys on both sides.

## Before and after the keys

A curve goes on outside its keys. It **stays as it is** at the first or the last value, **begins again**, or **goes back and forth**. The picture shows that part fainter.

## Shapes

![The list of shapes: level, straight up, straight down, slow at the start, slow at the end, slow at both ends, up and down, past the end and back, steps](../../assets/screenshots/editor/curve-shapes.png){ width="300" }

A shape replaces the keys and keeps the range of times and values that the curve had, so you can try one after another.

## Moving around

The mouse wheel zooms where the pointer is: with **Shift** along the times only, with **Ctrl** along the values only. Drag with the middle or the right button to move. **F** shows the selected keys, or the whole curve.

## Where curves are used

- **Tweens**: `tween` takes a curve as its `ease`. See [Tweens](../scripting/tweens.md#curve-assets-as-easing).
- **Particle effects**: `<SizeOverLife curve="res://…"/>` and `<SpeedOverLife curve="res://…"/>`. See [Particle effects](../graphics/particle-effects.md).
- **Scripts**: `assets:load_curve(path)` gives a curve, and `curve:evaluate(time)` its value at a time.

```lua
local fall = assets:load_curve("res://packages/my_game/fall.wcur")
local volume = fall:evaluate(distance / 20)
```
