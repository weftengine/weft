# Reaching and looking (IK)

A clip was made without knowing where the door handle is, or who comes into the room. With three components, a character fits its pose to the scene, on top of whatever it plays: a clip, a [graph](animation-graphs.md) and [actions](animation-actions.md).

- **IkGoal**: a hand, a foot or a tail reaches for a place, and the joints above it bend to get there.
- **LookAt**: the head turns to something, with the neck and the chest.
- **FootIk**: the feet stand on stairs and slopes.

What every character with a skeleton does, wherever it stands, is said in the skeleton: [joints that go by other joints](#joints-that-go-by-other-joints), and [hair and tails that swing](#hair-tails-and-antennas-that-swing).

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

## Look at something

Add a **LookAt** component to the character, and set its **Target** to an entity. When the target is another person, the character looks at its face.

| Field | Description |
| --- | --- |
| `Target` | What it looks at. Empty leaves the head to the animation. |
| `Joint` | What looks, for anything but a person: see [Turrets](#turrets-and-other-machines). Empty is the head. |
| `Bones` | How many joints share the turn. 0 is the head, the neck and the chest; 1 is the head alone. |
| `SideDegrees` | How far it turns to each side. 0 is 75 degrees. |
| `UpDegrees` | How far it turns up and down. 0 is 45 degrees. |
| `Seconds` | About how long it takes to turn to another target. 0 is 0.3 seconds. |
| `Release` | 0 looks at the target, 1 leaves the head to the animation. |

What goes behind the back is let go, and the head comes back to the animation until the target is in front again.

From a script, change the target and the head turns there smoothly:

```lua
local LookAt = world:component("LookAt")
world:set(guard, LookAt, { Target = player })
world:set(guard, LookAt, {})                    -- and away again
```

Removing the component lets go at once. The sides and the up are those of the body as the clip has it, so a character that crouches or leans turns its head as far as one that stands.

### Turrets and other machines

`Joint` can be any joint. It then turns alone, unless `Bones` says more. A joint looks to where the front of the model (+Z) is in its rest pose. For a barrel that is beside its joint, pick a socket at the muzzle: its +Z then points exactly at the target.

```xml
<LookAt Target="4" Joint="#muzzle" SideDegrees="180" UpDegrees="60" Seconds="0.5"/>
```

## Feet on the ground

Clips are made for flat ground. Add a **FootIk** component to the character, and each foot stands on what is under it: on its own step of a staircase, and turned with a slope. The hips go down as far as the lower foot needs.

It works for a person: the hips, the legs and the feet are known from the [skeleton](animation.md#skeletons-that-models-share-wskl). The ground is every collider under the feet, but not those of the character and of what it carries.

| Field | Description |
| --- | --- |
| `Layers` | The physics layers that are ground. All of them at first: take out what one walks through, such as grass. |
| `Reach` | How far above and below the character a foot finds the ground, in metres. 0 is half the length of a leg. |
| `SlopeDegrees` | How far a foot turns with the ground. 0 is 45 degrees. |
| `FreeFeet` | Feet may slide. |
| `Release` | 0 puts the feet on the ground, 1 leaves them to the animation. |

While a clip has a foot stand, the foot stays exactly where it is. So an idle character that turns does not slide on its feet: they come along when it has turned far enough. The same hides a small difference between the speed of a walk and the speed of the character. For a large one, use [root motion](root-motion.md), or turn on `FreeFeet`.

The feet of a character that jumps or falls are left to its clips. A [character controller](../physics/physics.md#character-controller) says when that is. Without one, set `Release` to 1 while the character is in the air:

```lua
world:set(hero, world:component("FootIk"), { Release = if jumping then 1 else 0 })
```

A character controller goes up a step in an instant. With `FootIk`, the body follows smoothly.

## Let go in a graph

A jump has no use for the ground, and a hand that reloads does not hold the rifle. In an [animation graph](animation-graphs.md), put a **Release Goal** node after the pose, and choose what it lets go of:

- **The ground**: the feet of the `FootIk`.
- **What it looks at**: the target of the `LookAt`.
- **A goal**: an `IkGoal`, by the joint that it names, such as `LeftHand`.

While the pose shows, the character does not reach for that goal. It fades as the pose does: a transition to the jump of 0.2 seconds takes 0.2 seconds to let go. The **Amount** can follow a parameter.

Behind a [Layer Blend](animation-graphs.md#blending) for a part of the body, the node counts for the layer: a reload on the upper body frees the left hand, and the feet stay on the ground.

A graph can release up to 8 goals.

## Joints that go by other joints

When a hand turns, the skin of the wrist wrings like a towel, unless the forearm turns a little too. Many models have a joint for that, a twist joint, and nothing in the clips that moves it. A **constraint** does: it has one joint go by another one, on every character with the skeleton.

1. Double-click the [skeleton](animation.md#skeletons-that-models-share-wskl) (`.wskl`) to open the [Skeleton Editor](animation.md#the-skeleton-editor), and select the joint that is to move, such as `LeftForeArmTwist`.
2. Under **Constraints**, click **Go by** and choose the other joint, such as `LeftHand`.
3. Choose what it **does**, and how much of it. Pick a clip under **Seen on** to see it in motion.

| Does | The joint |
| --- | --- |
| **Twist** | Takes a **share** of the turn of the other joint about the bone they are on, and nothing of its bending. 0.5 is right for a twist joint in the middle of a forearm. |
| **Follow** | Moves and turns along with the other joint, as if it hung from it: a scabbard that follows the thigh. |
| **Follow rotation** | Only turns with it. With a weight of 0.5, a helper of the knee or the elbow turns half as far as the joint bends. |
| **Follow position** | Only moves with it. |
| **Aim** | Keeps pointing at the other joint: the two halves of a piston, each at the other. |

- All of it is measured from the pose that the model rests in. There, a constraint changes nothing, so there are no axes to choose.
- **At the shoulder** the twist joint hangs from the upper arm, which already turns too far there. Give it a negative share: -1 takes all of the turn back.
- A twist joint takes its rotation from the constraint alone. A clip that moves it as well does not turn it twice.
- A joint cannot go by one that hangs from it. A model that does not have one of the two joints does without the constraint.
- The order of the constraints does not matter: one that goes by a joint that another one moves sees it moved.

In the file, a constraint is one line:

```xml
<Constraint joint="LeftForeArmTwist" kind="Twist" source="LeftHand" weight="0.5"/>
```

## Hair, tails and antennas that swing

A ponytail that is stiff while its character runs looks like wood. With a **spring** in the skeleton, a joint swings with all that hangs from it, on every character with the skeleton, whatever plays. It takes no clip and no script.

1. Open the skeleton in the [Skeleton Editor](animation.md#the-skeleton-editor), and select the first joint that is to swing, such as the root of the ponytail.
2. Under **Swing**, click **Have it swing**. The joints below it swing too.
3. Click **Shake**, or pick a clip under **Seen on**, and change the numbers until it looks right.

| Field | Description |
| --- | --- |
| **Frequency** | How many times it swings in a second. 1 or 2 is long, heavy hair, 10 a stiff antenna. |
| **Damping** | How soon it comes to rest. 0 swings on and on, 1 goes back without swinging. |
| **Gravity** | How much of its weight it feels when the body leans. 0 is nothing. |
| **Limit** | How far each joint turns from the animation at most, in degrees. 0 is no limit. |
| **Thickness** | The radius it has for the colliders, in metres. |
| **Tip** | Where the last joint ends, in metres along its axes. With zeros, it goes on as the bone before it does. A single joint, such as an ear, needs a tip. |

- It swings about the pose that the animation gives it, and comes to rest there. Hair that was made to hang is not pulled down a second time.
- To have the end swing differently from the start, select a joint farther down and click **Swing another way from here**.
- The entity needs an `Animator`, even when no clip plays.
- Bones never get longer.

### Keep it out of the body

A **collider** stops what swings: a sphere on the head, a capsule along the back.

1. Select the joint that it is on, such as the head, and click **Add a collider** under **Colliders**. Its outline is in the picture.
2. Set its **Radius** and **Position**. For a neck or a back, turn on **Capsule** and place its **End**.

These colliders are only for the springs of the same character. The physics does not know them, and the springs do not know the walls. Hair that is inside a collider in the rest pose may stay as deep as it is there. A collider on a joint that swings itself stops nothing.

In the file:

```xml
<Collider joint="Head" radius="0.11" position="0 0.08 0"/>
<Collider joint="Spine" radius="0.12" end="0 0.4 0"/>
<Spring joint="Ponytail" frequency="1.5" damping="0.25" limit="70"/>
```

### When a character is put elsewhere

A character that is moved more than a metre in one frame takes its hair along without a jerk. For a shorter cut, have it hang still from a script:

```lua
animation:reset_springs(hero)
```

## What comes first

Each frame, a character is posed in this order: its clips and its graph, actions, [root motion](root-motion.md), the feet, looking, reaching, a [ragdoll](../physics/ragdolls.md), the constraints of its skeleton, its springs, and last what is [attached](animation.md#things-in-hands-joints-and-sockets) to it. So a hand still finds its goal when the hips go down or the chest turns, and the forearm twists with a hand that a goal has turned.
