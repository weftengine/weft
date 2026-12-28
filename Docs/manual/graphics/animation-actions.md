# Actions: attacks, waves, reloads

An action is a clip that plays once over whatever else a character does, and then goes away again. A script starts it; the [graph](animation-graphs.md) or the clip under it needs no state for it.

```lua
animation:play_action(hero, "Slash")
```

It fades in, plays to its end and fades out. The character walks on under it.

## For a part of the body

Give it a part, and the rest of the body goes on with what it does:

```lua
animation:play_action(hero, "Wave", "", 0.2, 1, "Arm.R")   -- entity, clip, slot, fade, speed, mask
```

The part is a [mask](animation.md#skeletons-that-models-share-wskl) of the model's skeleton (`UpperBody`), or a joint with all that hangs from it.

| Argument | Default | Description |
| --- | --- | --- |
| `clip` | | A clip of the model, or one of [another file](animation.md#clips-of-other-files), `res://anims/attacks.glb#Slash`: then it begins when the file has been read. |
| `slot` | `""` | Where it plays ([slots](#slots)). |
| `fade` | `0.15` | How many seconds it takes to show, and to go again at its end. |
| `speed` | `1` | `2` is twice as fast, `-1` plays from the end to the start, `0` holds it still. |
| `mask` | `""` | The part of the body. Empty for the whole body. |

`play_action` returns `false` when the character has no such clip or part; the log says which.

## Slots

A slot has one action at a time. A new one takes the place of the one before, and the pose goes from the one to the other without falling back to the walk between them. Actions of different slots play together:

```lua
animation:play_action(hero, "Reload", "arms", 0.2, 1, "UpperBody")
animation:play_action(hero, "Flinch", "hit", 0.05, 1, "Head")   -- the reload goes on
```

Slot names are yours. The one that has none, `""`, is as good as any other.

## In a graph

An action shows over the whole graph, unless the graph has a place for its slot. Put an **Action Slot** node between the poses and the output, and give it the name of the slot:

![The graph being tried: Sample Clip, Action Slot and Pose Output in a row. In the side panel the character walks and waves; the action is Wave in the slot arms, for the part UpperBody](../../assets/screenshots/graphics/anim-action-slot.png){ width="900" }

- **Part of the body** is the part for each action of the slot that names none itself: the script then only says `play_action(hero, "Wave", "arms")`.
- **Shows** and **Keeps direction** are those of a [layer](animation-graphs.md#blending): *Added to the pose* suits a flinch or a recoil, which should not stop the walk.
- What comes after the node goes over the actions too: a layer that aims, for example.

Tick **Try it** to play a clip in the slot without a script.

## Knowing when it ends

`animation.action_ended` tells each action that ends, with whether it came to its end. It is `false` when it was stopped, or another took its slot.

```lua
animation.action_ended:connect(function(entity, clip, finished)
    if entity == hero and clip == "Draw" and finished then
        animation:play_action(hero, "Aim", "", 0.1, 0)
    end
end)
```

For a combo, do not wait for the end: start the next blow while the first still shows.

```lua
local function attack()
    if animation:action(hero) == "Slash" then
        if animation:action_time(hero) > 0.4 then       -- the blow has landed
            animation:play_action(hero, "BackSlash")
        end
    else
        animation:play_action(hero, "Slash")
    end
end
```

An action at speed `0` stays until you stop it. Move it yourself to show a bow as far as it is drawn:

```lua
animation:play_action(hero, "DrawBow", "", 0.1, 0, "UpperBody")
animation:set_action_time(hero, 0.8 * pull)            -- as the player pulls
animation:stop_action(hero, "", 0.3)                   -- lets go
```

## With root motion

While a character has [root motion](root-motion.md), an action for the whole body moves the character too, blended as the pose is: a lunge steps forward. To have it end exactly at a ledge or an enemy, see [Arrive at a place](root-motion.md#arrive-at-a-place).

## Luau API

| Function / Signal | Description |
| --- | --- |
| `animation:play_action(entity, clip, slot, fade, speed, mask)` | Plays a clip once over what the entity plays. |
| `animation:stop_action(entity, slot, fade)` | Fades out the action of a slot. Returns whether one played. |
| `animation:action(entity, slot)` | The clip that plays in a slot, as it was named; `""` for none. |
| `animation:action_time(entity, slot)` | The second of its clip it is at; `-1` for none. |
| `animation:set_action_time(entity, seconds, slot)` | Has it go on from another second. |
| `animation.action_ended` | Signal `(entity, clip, finished)`, at the end of the frame in which one ended. |

[IK](animation.md#luau-animation-api) and [ragdolls](../physics/ragdolls.md) apply after actions.
