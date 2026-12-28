# Reaching with IK

A clip was made without knowing where the door handle is, or how long the rifle is. With an `IkGoal`, a hand, a foot or a tail reaches for a place in the scene, and the joints above it bend to get there. It works on top of whatever the character plays: a clip, a [graph](animation-graphs.md) and [actions](animation-actions.md).

## Have a hand reach for something

1. Create an entity under the character in the Hierarchy, and add an **IkGoal** component to it.
2. Click **Joint** and pick what reaches, such as the left hand. A [socket](animation.md#things-in-hands-joints-and-sockets) works too: the palm is then at the place, instead of the wrist.
3. Move the entity to where the hand should be. A green line goes from the joint to it.
4. Press Play: the character is only posed while the game runs.

| Field | Description |
| --- | --- |
| `Joint` | The joint or the socket that reaches. |
| `Target` | Another entity to reach for, anywhere in the scene. Empty is the entity itself. |
| `Pole` | An entity that the elbow or the knee points at. Empty keeps it on the side that the animation has it. |
| `Bones` | How many joints above it turn. 0 is a limb: the whole arm of a hand, the whole leg of a foot. |
| `TurnJoint` | The joint turns as the entity is turned, such as a hand around a grip. |
| `Release` | 0 reaches, 1 leaves the joint to the animation. Between them is a part of the way. |

A place that is too far away is not reached: the arm is stretched towards it. Bones never get longer.

In a [network game](../network/replication.md), the component stays on the machine that has it: add it on each one that shows the character.

## Two hands on a rifle

The rifle hangs from the right hand with an [Attachment](animation.md#things-in-hands-joints-and-sockets). Put the goal of the left hand under the rifle, at its grip: the left hand then goes with the rifle in every clip.

```xml
<Entity id="1" name="hero">
  <ModelRenderer Model="res://models/hero.glb"/>
  <Entity id="2" name="rifle">
    <ModelRenderer Model="res://models/rifle.glb"/>
    <Attachment Joint="#RightHand"/>
    <Entity id="3" name="grip">
      <Transform Position="0 0.02 0.35" Rotation="0 0 0 1" Scale="1 1 1"/>
      <IkGoal Joint="#LeftHand" TurnJoint="true"/>
    </Entity>
  </Entity>
</Entity>
```

The goal is for the nearest character above it that has the joint. The goals of a character are reached from the top of the Hierarchy down, so one can aim the right hand, and the left hand still finds the grip.

## From a script

Change `Release` over a few frames, so that the hand does not jump:

```lua
local IkGoal = world:component("IkGoal")
local reach = world:create_entity("reach", hero)
local hand = animation:joint("RightHand")
local release = 1

world:system("Reach", { IkGoal }, function(entity, goal)
    if entity ~= reach then return end
    release = math.clamp(release + (if near_door then -4 else 4) * world.delta_time, 0, 1)    -- a quarter of a second
    goal.Release = release
end, "on_update")

world:set(reach, IkGoal, { Joint = hand, Target = door_handle, Release = 1 })
```

## Tails, trunks and spines

Set `Bones` to how many joints should bend, up to 64. For a tail of six joints, pick the last one and set `Bones` to 5: the first one stays where it is, and the others curve towards the goal. A `Pole` says to which side they curve.
