# Root motion: clips that move the character

Many clips walk away from where they start: a run, a dodge, a lunge, a climb. With root motion, the character goes where the clip goes, so the feet do not slide.

## Turn it on

Add a **RootMotion** component to the entity with the model and the `Animator`, and set **Joint** to the joint that carries the body: the hips, or a root joint above them. Empty is the first joint of the skeleton.

The engine then moves the entity as the clips move that joint, in the same frame. It goes on across the end of a loop. It works for a clip, an [animation graph](animation-graphs.md) (blended as the poses are) and [actions](animation-actions.md).

| Field | Description |
| --- | --- |
| `Joint` | The joint that carries the body. |
| `HeightInPose` | The body goes up and down over the entity, which stays on its height. |
| `TurnsInPose` | The body turns over the entity, which a script turns. |

In a scene file:

```xml
<RootMotion Joint="#Hips"/>
```

And from a script:

```lua
world:set(hero, world:component("RootMotion"), { Joint = animation:joint("Hips"), HeightInPose = false, TurnsInPose = false })
```

In a [network game](../network/replication.md), the component stays on the machine that has it: the clients see the entity move.

## Clips that stay in place

Not every clip should move the character. Select the model in the Assets panel: under **Clips** in its import settings, each clip says whether it **moves over the ground**, **moves up and down** and **turns**. What you turn off stays in the pose.

- Turn off the first for an idle that sways.
- Turn off the second for a jump, when the physics has the character jump.
- Turn off the third for a clip that looks about.

The settings are in the `.wimp` of the model:

```xml
<Clip name="Jump" height="false"/>
```

## Move it yourself

A script can take the movement and do what it wants with it. Leave the component out, and ask for the movement:

```lua
local Animator, Transform = world:component("Animator"), world:component("Transform")
animation:set_root_motion(hero, true, "Hips", true)    -- the last one: turns too

world:system("Walk", { Animator, Transform }, function(entity, _, transform)
    transform.Position += transform.Rotation * animation:root_motion_delta(entity)
    transform.Rotation *= animation:root_motion_turn(entity)
end, "on_update")
```

`root_motion_delta` is what the clips moved the body by in the last frame, seen from the model: the rotation of the entity turns it, and the scale of the entity makes it bigger. `root_motion_turn` is how they turned it.

## Luau API

| Method | Description |
| --- | --- |
| `animation:set_root_motion(entity, enabled, joint, turn)` | Takes the movement of `joint` out of the poses, and its turns with `turn`, for a script that moves the entity. A `RootMotion` component goes before it. |
| `animation:root_motion_delta(entity)` | What the last frame moved. |
| `animation:root_motion_turn(entity)` | How the last frame turned, a `Quat`. |
