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

## See where a clip goes

Select the model in the Assets panel and click a clip: a line shows its way over the ground, and the text under the picture says how far and how fast. A character that a script moves at that speed does not slide.

![A character in the middle of a step, a blue line on the ground from its feet to where the clip ends, and the text: The clip moves 1.50 m, at 1.36 m/s](../../assets/screenshots/graphics/root-motion-preview.png){ width="624" }

## Characters, agents and bodies

What moves the entity takes the movement:

| The entity has | What happens |
| --- | --- |
| Nothing of these | Its `Transform` moves, through walls too. A kinematic body goes with it. |
| A [character controller](../physics/physics.md#character-controller) | The character walks it: walls stop it, and it stays on the ground. It comes on top of `desired_velocity`. |
| A [NavAgent](../navigation/navigation.md#agents-and-crowds) | The agent goes along the navigation mesh and stops at its edges. |
| A dynamic `Rigidbody`, or a limp [ragdoll](../physics/ragdolls.md) | The physics moves it, and its clips do not. |

A character and an agent stay on the ground, so the ups and downs of their clips stay in the pose: a jump looks like one. For a clip that climbs, turn the gravity of the character off while it plays:

```lua
character.use_gravity = false
animation:play_action(hero, "Climb")
animation.action_ended:connect(function(entity, clip)
    if entity == hero and clip == "Climb" then character.use_gravity = true end
end)
```

By default, an agent walks by itself, and its clips add to that: right for a walk that stays in place, with a lunge that moves. For a walk that moves the character, turn on **SteerOnly** in its `NavAgent`. The agent then only finds the way, and the clips move the character along it. Play the walk while `navigation:get_velocity(entity)` is not zero, and turn on **FaceMovement** so that the character turns to its way.

## Arrive at a place

A clip that climbs onto a ledge was made for one height. `warp_action` bends the movement of an [action](animation-actions.md), so that the character is exactly at a place at one moment of the clip:

```lua
character.use_gravity = false
animation:play_action(hero, "Climb")
animation:warp_action(hero, edge, 0.2, 0.7)                 -- from 0.2 s to 0.7 s of the clip: up to the edge
animation:warp_action(hero, top, 0.7, 1.1, facing)          -- then onto it, turned to `facing`
```

- `edge` and `top` are places in the world, of the feet: find them with [raycasts](../physics/physics.md).
- What the clip lacks, or has too much of, is spread evenly between the two moments. The rest of the clip plays as it was made.
- Go up first, and then over: a character controller is stopped by the wall that it climbs.
- For a target that moves, such as an enemy, call it in each frame with the same two moments.

It also works for a short way over the ground: a finishing blow that ends one step from the enemy, or a hand on a door handle.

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
| `animation:warp_action(entity, position, from, to, rotation, slot)` | Has the action of a slot bring the entity to a place, between two seconds of its clip. Returns whether an action plays there, on an entity with root motion. |
| `animation:root_motion_delta(entity)` | What the last frame moved. |
| `animation:root_motion_turn(entity)` | How the last frame turned, a `Quat`. |
