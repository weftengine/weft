# Animation graphs

An animation graph (`.wagh`) decides what a character plays: a script says how fast it goes and that it jumps, and the graph walks, runs, blends and jumps. It plays the [clips](animation.md) of the character's model and those of other files.

## A first graph

1. In the [Assets panel](../editor/assets-panel.md), choose **+ > Animation graph**, and double-click the new file.
2. Click **Add a parameter** for each thing a script tells the graph.
3. Right-click the canvas (or press `Space` or `Tab`) and add a **State Machine**. Pull its `out` to the *Pose Output*, then double-click it to go to its states.
4. Drop the graph on a character, in the viewport or the Hierarchy. This is the **Graph** field of its `Animator`; the other fields are not used while there is one.
5. Tell it from a script what goes on:

```lua
animation:set_param(hero, "speed", 2.4)       -- a number
animation:set_flag(hero, "grounded", true)    -- yes or no
animation:set_trigger(hero, "jump")           -- once
```

`animation:set_graph(hero, "res://hero.wagh")` gives a character its graph from a script. All the functions are in [the `animation` API](animation.md#luau-animation-api).

## Parameters

| Type | Holds | Set with |
| --- | --- | --- |
| **Number** | How fast, how much | `set_param` |
| **Whole** | Which weapon, how many | `set_param` (rounded to the nearest) |
| **Yes/no** | What is so until you say otherwise: on the ground, hurt | `set_flag` |
| **Trigger** | What happens once: a jump, a hit | `set_trigger` |

The first transition that asks for a trigger uses it up. Until then it stays set: a jump asked for in the air begins on landing, unless you take it back with `reset_trigger`.

Renaming a parameter in the editor renames it everywhere in the graph, but not in your scripts.

## States and transitions

A state machine is in one state at a time, and a transition takes it to another.

![The states of a machine: Idle with a green arrow, Move and Jump, with arrows between them and one from Any State to Jump. The side panel shows that transition: when jump is set and grounded is yes, in 0.10 seconds](../../assets/screenshots/graphics/anim-graph-editor.png){ width="900" }

- **New transition:** pull the dot on the right side of a state to another state, or to the empty canvas for a new state. Right-click a state for one to itself.
- **The start:** the green arrow points at the state the machine starts in. Right-click another state and choose **Start here** to change it.
- **Any State:** a transition from it can begin whatever state plays.
- **A state plays** a clip, or a graph of its own, which can blend clips or hold another state machine. Double-click it to open that graph, and use the names above the canvas to come back.

Click a transition to say when and how it goes:

| Field | Default | Description |
| --- | --- | --- |
| **When** | | Its conditions: all of them must hold. |
| **Wait for the state** | off | It only begins once the state has played for this long: 1 is the whole clip, 0.5 half of it, 2 two loops. A transition needs this or a condition. |
| **Duration** | 0.2 s | How long one pose takes to become the other; 0 cuts. |
| **Curve** | Linear | Whether that goes at one speed, or slowly at first, at the end or both. |
| **Interrupted** | By the next state's | Whose transitions may begin before this one has ended. Those of *Any State* may too, except with *By none*. |
| **In step** | off | The next state begins where this one is in its clip: a walk that becomes a run goes on with the same foot. |

When several could begin, the first one does. The arrows next to a transition's name change the order.

## Blending

![The graph of the state Move: Sample Clip nodes for Walk and Run go into a Blend 1D, which goes to the Pose Output. The side panel says it follows speed, and that Walk plays alone at 0.2 and Run at 3](../../assets/screenshots/graphics/anim-graph-blend.png){ width="900" }

| Node | What it does |
| --- | --- |
| **Sample Clip** | Plays a clip. Type the name of one of the model's (`Walk`), pick one of [any file](animation.md#clips-of-other-files), or drop it on the field. |
| **Blend** | Mixes two poses by a parameter from 0 to 1, or by a fixed share. |
| **Blend 1D** | Mixes poses along a parameter: each has a value where it plays alone. A free input appears when the last one is linked, so there are as many as you need. |
| **Blend 2D** | Mixes poses over two parameters, such as how fast a character goes ahead and aside: each pose has a point where it plays alone, and between three points all three are mixed. |
| **Layer Blend** | Puts a pose over another, for the whole body or a **Part of the body**: the upper body waves while the legs walk. The part is a [mask](animation.md#skeletons-that-models-share-wskl) of the model's skeleton (`UpperBody`), as much as the mask has of each joint, or a joint with those below it. |
| **Action Slot** | Lets the pose through, and shows the [actions](animation-actions.md#in-a-graph) that scripts play in its slot over it: an attack, a wave. |
| **State Machine** | Plays one of its states. |
| **Sub-graph** | Plays another `.wagh`, to use one in several graphs. Its parameters join by name: one of the same name is the same. |

![The menu Add a node: a search field, Sample Clip under Clips, the blends and Action Slot under Blending, State Machine and Sub-graph under Flow, and a Comment frame here button](../../assets/screenshots/graphics/anim-add-node.png){ width="304" }

### Walks in all directions

![A Blend 2D with five clips. The side panel shows its plane: Idle in the middle, Walk ahead of it and to both sides, and Run far ahead](../../assets/screenshots/graphics/anim-graph-blend-2d.png){ width="900" }

The side panel of a **Blend 2D** shows its plane: the first parameter goes across, the second up. Put a stand in the middle and the walks around it, each at the speed it was made for: drag the points, or type them below. Drop a clip on the plane to add it there. While you [try the graph](#trying-it), a green cross shows where the parameters are; drag beside the points to move it. Outside of the points, the nearest edge plays.

### Layers that add, layers that aim

A layer has two more choices:

- **Shows: Added to the pose** leaves what is under it visible, and adds what the clips of the layer do away from their first frame: a breath, a recoil. **Adds: What it is** takes the difference to the rest pose instead, for poses that stand still.
- **Keeps direction** has the part of the body point where the layer has it in the character, whatever the hips do under it: a weapon stays on its target while the character runs.

### How clips play

- **In step**, in a blend, plays clips of different lengths in one rhythm, so that the feet of a walk and a run meet the ground together. Turn it off, or keep the idle in a state of its own, when one of the clips is a long idle: it would slow the others down.
- **Speed**, **Starts at** (a share of the clip, 0.5 is half way) and **Mirrored** are there for each clip and state. *Mirrored* does with the right side what the clip does with the left. It finds the sides by the names of the joints, or by what they are in the [skeleton](animation.md#skeletons-that-models-share-wskl).

## Trying it

Tick **Try it** and the graph plays on a model while you edit it. Drag the green values of the parameters, or click **Set** for a trigger: the state and the transition that play are lit in green.

![The graph being tried: a character runs in the side panel, the parameter speed is 2.4, and the state Move is framed in green](../../assets/screenshots/graphics/anim-graph-try.png){ width="900" }

- **Seen on** chooses another model. By itself the editor takes the one that has the most of the clips.
- Slow the preview down to see a short transition.
- **Action** plays a clip once over the graph, as a script would, in the slot you choose.
- The values you try are not saved. What a parameter starts as is shown when you turn **Try it** off.

A mistake in the graph is named under the canvas; click it to go there. The graph a game has goes on playing until the new one is right.

## Events

An event tells scripts that something happens in the animation: a foot that lands, a blow that hits. Add one to a state (**On entering**, **On leaving**, or at a second of its clip) or to a *Sample Clip*.

```lua
animation.event_fired:connect(function(entity, name)
    if name == "step" then
        -- play a sound where the entity is
    end
end)
```

- An event at a time fires each time the clip comes past it, in either direction. At `0` it also fires when the state is entered.
- In a blend, only the clip that shows the most is heard, so a walk and a run do not both step.
- A state that plays a graph has only *On entering* and *On leaving*; its clips have events of their own.

`animation:state(hero)` is the name of the state that plays.

## Root motion

With root motion on, the clips do not move the root joint: it stays where each clip starts, and `root_motion_delta` is what they moved it by in the last frame, for the script to move the entity with. It goes on across the end of a loop, and is blended as the poses are. It works for a graph, for clips played without one, and for [actions](animation-actions.md).

```lua
local Animator, Transform = world:component("Animator"), world:component("Transform")
animation:set_graph(hero, "res://hero.wagh")
animation:set_root_motion(hero, true, "Hips")

world:system("Walk", { Animator, Transform }, function(entity, _, transform)
    transform.Position += transform.Rotation * animation:root_motion_delta(entity)
end, "on_update")
```

The delta is seen from the model, so the rotation of the entity turns it. A turn of the root stays in the pose, unless you ask for it: then the character walks round a bend as the clip does, and goes on from there when the clip loops.

```lua
animation:set_root_motion(hero, true, "Hips", true)    -- the last one: turns too
-- and in the system, after the position:
transform.Rotation *= animation:root_motion_turn(entity)
```

Not every clip should move the character. Select the model in the Assets panel: under **Clips** in its import settings, each clip says whether it moves over the ground, moves up and down and turns. What you turn off stays in the pose. Turn off the first for an idle that sways, and the second for a jump when the physics has the character jump. The settings are in the `.wimp` of the model:

```xml
<Clip name="Jump" height="false"/>
```

## The file

A graph is readable XML. A state machine holds its states in a `<Graph>`, and so does a state that plays a graph:

```xml
<AnimationGraph version="2" uid="uid://9pk3ftqtpx5b7">
  <Parameter name="speed" type="number"/>
  <Node id="body" type="state.machine" x="0" y="0">
    <Pin name="out" direction="out" type="pose"/>
    <Property name="default" value="idle"/>
    <Graph>
      <Node id="idle" type="state" x="0" y="0">
        <Property name="name" value="Idle"/>
        <Property name="clip" value="Idle"/>
      </Node>
      <Node id="walk" type="state" x="320" y="0">
        <Property name="name" value="Walk"/>
        <Ref name="clip" ref="res://anims/walk.glb#Walk"/>
        <Event at="0.3" name="step"/>
      </Node>
      <Transition from="idle" to="walk" duration="0.2">
        <Condition parameter="speed" is="greater" value="0.1"/>
      </Transition>
      <Transition from="walk" to="idle" duration="0.3" curve="smooth">
        <Condition parameter="speed" is="lessOrEqual" value="0.1"/>
      </Transition>
    </Graph>
  </Node>
  <Node id="out" type="output.pose" x="320" y="0">
    <Pin name="in" direction="in" type="pose"/>
  </Node>
  <Link from="body" fromPin="out" to="out" toPin="in"/>
</AnimationGraph>
```

Save it while the game runs and the characters that have it go on from the states they are in, with their parameters ([Hot reload](../running/hot-reload.md)). Moving a clip or a graph in the Assets panel rewrites the `<Ref>` that names it.
