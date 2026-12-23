# Rigidbodies and colliders

You can put physics in a scene with data alone, with no script: an entity with a **`Collider`** is a shape that things hit, and an entity that also has a **`Rigidbody`** moves under the simulation. Both are ordinary
components, so they are saved in the `.wscn` file, can be part of a [prefab](../scenes/prefabs.md), and show in the Inspector. The other way to make a body, `BodyDesc` and `physics:add_body` in a script, is described in
[Physics](physics.md); the two work side by side, and everything the scripts can do to a body (`add_force`, `set_linear_velocity`, queries) works on the bodies the components make.

![A pyramid of six crates and a hollow cup with a ball in it, drawn with the collision shapes as colored wireframes over the models](../../assets/screenshots/physics/authored-colliders.jpg){ width="720" }

*The example scene [below](#a-worked-example-crates-and-a-cup), with `physics.debug_draw = true`. The crates and the cup were placed in the air a little over the ground and fell as the game started; the wireframes are what the
physics world has for each of them (a headless run on a software Vulkan driver).*

## How it works

- A **`Collider`** with no `Rigidbody` on its entity or above it is a **static body**: ground, walls, a level. It never moves.
- A **`Rigidbody`** makes a **body** of the colliders on its entity and on its children, so a body of several parts is a rigidbody with a collider on each part. A child that has a `Rigidbody` of its own is a body of its own, with its own colliders. The colliders of one body are
  merged into one shape, each at its own place relative to the rigidbody's entity (a *compound collider*); the entity that has the `Rigidbody` is the body, and a script's `physics:add_force(entity, …)` goes to that entity.
- A `Rigidbody` with no collider has no body (the log says so). Add a collider and the body appears.
- The bodies are made when the game runs: when the scene is loaded and play starts, and when a component is added, changed or removed while it runs (the next frame; `physics:sync_components()` does it at once). Nothing is simulated while you are editing a scene, only in Play and in the game.
- A dynamic body's entity moves with it: the `Transform` of the entity is what the simulation writes (relative to the parent, if the entity has one). A kinematic body goes where its entity's `Transform` goes.
- If a script already made a body for an entity (`physics:add_body`), the script's body wins: the entity's components are not used and the log says so. When the script removes its body, the components are used at the next frame.

## The Collider component

| Field | Meaning |
|---|---|
| `Shape` | What it looks like: `0` box (the default), `1` sphere, `2` capsule, `3` cylinder, `4` model. |
| `Size` | The full size of a box, in the entity's own space. A side of 0 is the size of the model drawn on the entity (its `ModelRenderer`, or `Model` below), and 1 when there is none. |
| `Radius` | Of a sphere, capsule or cylinder. 0 is fitted to the model, and 0.5 without one. |
| `Height` | Of a capsule (end to end, with its caps) or a cylinder, along Y. 0 is the height of the model, and 2 (capsule) or 1 (cylinder) without one. |
| `Center` | Where the shape is, from the entity's origin. A side that was fitted to a model is centered on the model's bounds, and `Center` is added to that. |
| `Rotation` | The shape turned around the entity's origin, as Euler angles in degrees (X, Y, Z). A capsule lying down is turned 90 degrees around Z. |
| `Model` | For shape `4` the model whose collision shape to use, and for a fitted size the model to measure. 0 is the model of the entity's `ModelRenderer`. |
| `IsTrigger` | Does not block: it reports what is inside it instead ([triggers](#triggers)). |
| `Layer` | The collision layer it is in, 0 to 13 (0 is the default layer). |
| `Mask` | The layers it collides with, a bit each (bit 0 is layer 0). 0 is all of them. |
| `Material` | A [`.wphy` physics material](../assets/formats.md#implemented-formats): friction, restitution, density and a surface name. 0 is none (friction 0.5, no bounce, 1000 kg/m³). |

**Every field is made so that 0 is the usual value.** A scene file that leaves a field out gets 0, so `<Collider/>` on an entity that draws a model is a box as big as the model, and `<Rigidbody/>` is a dynamic body with gravity.
The editor adds a new collider with a box of 1 by 1 by 1 (or as big as the model, see [In the editor](#in-the-editor)), and a new rigidbody with the usual damping.

The enums are numbers in a scene file and in a script (`Shape="1"` is a sphere); the editor shows their names.

**Scale.** The scale of the entity (and of its parents) stretches the shape when the body is made: a collider of size 1 on an entity of scale 2 is a 2 meter box. A shape that cannot be stretched that way (a sphere on a scale of
`(1, 2, 1)`) is stretched evenly and the log says so. Changing the scale later does not change the body; set the component again (any change to it) to make the body again.

**Layers and the mask.** Two bodies collide when each is in a layer the other's mask holds (see [Layers](physics.md#layers)). A body that has several colliders is in all of their layers and collides with all of their masks.
To make a collider that collides with nothing, give it a mask of a layer that nothing uses, such as `8192` (layer 13).

**Material.** A body takes the material of its first collider that names one, whole: friction, restitution, density (which gives a mass from the volume when the rigidbody gives none) and the surface name
(`physics:get_surface(entity)`). Different materials on the parts of one body are not possible.

### Which collider for a model

A collider of shape `4` uses the collision shape the model was [imported with](../assets/import.md#model-settings) (`<Collision kind="…"/>` in its `.wimp`), the same shape `assets:load_physics_shape` returns; a model with
none is an error in the log and no body. The table in [Shapes from models](physics.md#shapes-from-models) says which kind to choose: `box` and `convex_hull` for things that are nearly convex, `decomposed` for a concave thing
that moves, and `mesh` for static geometry. **A `mesh` shape can only be on a static or kinematic rigidbody, or on none**; on a dynamic one the collider is skipped and the log says to import it as `decomposed` or `convex_hull`.
For a plain crate you do not need an imported shape at all: a box collider with no size fits the model's bounds.

## The Rigidbody component

| Field | Meaning |
|---|---|
| `Motion` | `0` dynamic (the default), `1` kinematic, `2` static. Dynamic is moved by the simulation, kinematic by the game (it follows the entity's `Transform` and pushes dynamic bodies), static never moves. |
| `Mass` | Kilograms of a dynamic body. 0 takes it from the volume of the colliders and the density of the material (1000 kg/m³ without one). |
| `LinearDamping`, `AngularDamping` | The fraction of speed lost per second, 0 for none. The editor's new rigidbody has 0.05, which is what a body made in a script has; a scene that leaves them out has none. |
| `GravityScale` | How much of the world's gravity pulls: **0 means 1**, the whole of it, so a scene that says nothing has gravity. 0.5 is half, a negative number lifts the body. |
| `NoGravity` | No gravity at all, whatever `GravityScale` says. |
| `LockPosition`, `LockRotation` | The axes of the world the body cannot move along, or turn around: flags, `1` X, `2` Y, `4` Z (`5` is X and Z). A character that must stay upright locks X and Z of the rotation; a side-scrolling crate locks the position along Z. Locking all six leaves a body that does not move at all. |
| `NeverSleep` | The body is simulated even when it has come to rest. Bodies fall asleep by default, which costs nothing. |
| `StartAsleep` | The body is asleep where the scene puts it, until something touches it. |
| `Bullet` | Checks the whole path of a fast body, so that it cannot go through a thin wall. Costs more. |
| `CenterOfMassOffset` | Moves the center of mass by this much, in the body's own space, from where the volume puts it. A low center keeps a vehicle on its wheels. The entity's scale stretches it like the shapes, each axis by its own scale. |
| `InitialLinearVelocity`, `InitialAngularVelocity` | The velocity the body has when it is made. |

Mass, damping, gravity, the locks and the rest are read when the body is made. Change one while the game runs (`world:set(entity, Rigidbody, …)`) and the body is made again with the velocity it had.

## Compound bodies

A body of several parts is a rigidbody with colliders on its children. Each child collider keeps the place it has in the entity tree, relative to the rigidbody:

```xml
<Entity id="1" name="dumbbell">
  <Transform Position="0 3 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Rigidbody/>
  <Entity id="2" name="bar">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Collider Shape="3" Radius="0.05" Height="1.2" Rotation="0 0 90"/>
  </Entity>
  <Entity id="3" name="left weight">
    <Transform Position="-0.6 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Collider Shape="1" Radius="0.2"/>
  </Entity>
  <Entity id="4" name="right weight">
    <Transform Position="0.6 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Collider Shape="1" Radius="0.2"/>
  </Entity>
</Entity>
```

The three parts are one body with one mass (the volume of all three), which falls, rolls and comes to rest as a whole. The children's `Transform`s are the places of the parts, and moving a child later does not move the part
inside the body (the shape is made when the body is). A child with a `Rigidbody` of its own is not part of its parent's body: it is a body of its own, and a dynamic body cannot be under another dynamic body (the log says so
and the child has none); a static or kinematic body under a kinematic one is fine.

## Triggers

A collider with `IsTrigger` does not block anything; it reports the bodies that are inside it. A trigger with no rigidbody is a static zone; a rigidbody whose colliders are all triggers is a moving one. A trigger on a **child** of a body that also has solid colliders becomes a sensor of its own that follows
the body (an aura, a pickup range). A trigger on the same entity as the rigidbody, when the body also has solid colliders on its children, blocks like the others (the log says so): a body cannot be both.

A trigger always reports. The way to hear it is a [behaviour](../scripting/behaviours.md) on the trigger's entity (`on_trigger_enter`, `on_trigger_exit`); the other body's entity hears it too. A script that has no behaviour can use the signals
(`physics.sensor_entered` and `sensor_exited`, with the zone's entity and the other body's):

```lua
physics.sensor_entered:connect(function(zone, other)
	print(world:get_name(other) .. " entered " .. world:get_name(zone))
end)
```

## Collision and trigger events

Bodies made from components tell the behaviours of their entity when they hit something and when they leave it:

| Callback | When | Arguments |
| --- | --- | --- |
| `on_collision_enter(self, other, contact)` | The body started touching another solid body. | `other` entity; `contact` is a table: `point` (where, a vector), `normal` (from `self` toward `other`), `speed` (how fast they came together along the normal, in m/s) and `surface` (the surface name of **the other's** material: `""` when it has none) |
| `on_collision_exit(self, other)` | They stopped touching. | `other` entity |
| `on_trigger_enter(self, other)` | A body came into this entity's trigger, or this entity's body came into a trigger. | `other` entity |
| `on_trigger_exit(self, other)` | It left. | `other` entity |

Both entities hear the same event, each with the other as `other` (and the normal turned around). The callbacks are in [Behaviours](../scripting/behaviours.md#physics-events); this is what the physics does for them:

- **Only the bodies that are listened to report.** A collision is reported when a behaviour on one of the two bodies' entities has `on_collision_enter` or `on_collision_exit` (or the older `on_contact_began` and `on_contact_ended`); a world full of crates that nobody listens
  to pays nothing for events. A behaviour added while the game runs (or removed, or whose file is reloaded) switches the reporting of its body on or off. Triggers always report. A body that a script made with `physics:add_body` reports when its `events` is `true`.
- **The behaviour goes on the entity that has the body**: the one with the `Rigidbody`, or the `Collider` of a static body or of a trigger. The colliders on its children are parts of that body and do not hear anything of their own.
- **One start, one end per pair of bodies.** A body of several colliders that lands on the ground with all of them reports one `on_collision_enter`, and one `on_collision_exit` when the last part leaves. There is no `on_collision_stay`: a body at rest costs nothing, and what must be known every frame
  can be asked (`physics:get_linear_velocity`, a counter in the enter and exit callbacks).
- **A body that falls asleep keeps its contacts.** A crate that comes to rest on the ground has not left it: it hears no exit, and none when it wakes up again.
- **The order is the same on every run**: the events of one step are sorted by the two entities (the one made first, then the other), whatever the number of threads, and the callbacks are called after the step (and after the entities' transforms were written back), so they may change anything.
- **A body that goes ends its pairs.** When a body is removed (its components were removed or changed, or its entity was destroyed), each pair it was in that had been reported ends: the entity that is left hears `on_collision_exit` or `on_trigger_exit` with the `other` that is gone (`world:is_alive(other)` says whether it still exists),
  and an entity that is destroyed hears nothing more. That keeps a count of what is in a zone right. A start that was queued for an entity that was destroyed before it was told is not told at all.
- **A step that makes more events than the queue holds** (`PhysicsOptions.EventCapacity`, 4096 a step) loses the rest: the log says so once and `physics.dropped_events` counts them.

### A worked example: a pickup zone and a crate that thuds

A coin is a trigger zone: whoever has the `Player` component and walks into it gets it. A crate logs how hard it landed, and what it landed on. Both are scene data and one short behaviour each; no script makes a body.

```xml
<!-- scenes/yard.wscn, the parts that matter: the editor also writes a Components block that says which scripts YardPickup and YardThud are -->
<Entity id="1" name="Ground">
  <Transform Position="0 -1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Collider Size="60 2 60" Material="mod://yard/physics/gravel.wphy"/>
</Entity>
<Entity id="2" name="Coin">
  <Transform Position="3 1 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Collider Shape="1" Radius="1" IsTrigger="true"/>
  <YardPickup enabled="true" value="5"/>
</Entity>
<Entity id="3" name="Crate">
  <Transform Position="0 4 0" Rotation="0 0 0 1" Scale="1 1 1"/>
  <Collider Size="1 1 1"/>
  <Rigidbody Mass="20"/>
  <YardThud enabled="true"/>
</Entity>
```

(A behaviour is a component named after its script: *Add component > Behaviour* in the editor adds `YardPickup` and the rest of its block; see [Scenes](../scenes/scenes.md).)

```lua
-- packages/yard/pickup.luau: on the coin
local Pickup = {}
Pickup.properties = { value = { type = "int", default = 1 } }

function Pickup.on_trigger_enter(self, other)
	local Player = world:component("Player")
	if world:has(other, Player) then
		print(`picked up {self.value}`)
		world:destroy(self.entity)
	end
end

return Pickup
```

```lua
-- packages/yard/thud.luau: on the crate
local Thud = {}

function Thud.on_collision_enter(self, other, contact)
	if contact.speed > 2 then
		print(`thud on {contact.surface} at {string.format("%.1f", contact.speed)} m/s, at {contact.point}`)
	end
end

return Thud
```

The crate falls 4 m and logs one line when it lands (about 8 m/s), `thud on gravel at ...` when the ground's material `gravel.wphy` has `surface="gravel"`, and nothing when it settles or sleeps. The coin hears nothing from the crate falling through it:
the crate has no `Player`, so `on_trigger_enter` ignores it.

## A worked example: crates and a cup

A game folder with the models of the [example models](https://github.com/weftengine/weft/tree/main/Docs/assets/examples/models) (`cube.glb`, `plane.glb`, `cup.glb`, `sphere.glb`) in the package's `models` folder, a sidecar
that asks for a decomposition of the cup, a crate prefab and a scene. No script makes a body.

```xml
<!-- models/cup.glb.wimp -->
<Import>
  <Collision kind="decomposed" maxHulls="12" resolution="200000"/>
</Import>
```

```xml
<!-- prefabs/crate.wprf: a crate is its model, a collider as big as the model and a rigidbody of 20 kg -->
<?xml version="1.0" encoding="utf-8"?>
<Prefab version="1" nextId="2">
  <Entity id="1" name="Crate">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="mod://core/models/cube.glb"/>
    <Collider/>
    <Rigidbody Mass="20" LinearDamping="0.05" AngularDamping="0.05"/>
  </Entity>
</Prefab>
```

```xml
<!-- scenes/crates.wscn (the sun, sky and camera are left out: they are as in the [Physics](physics.md) example) -->
<?xml version="1.0" encoding="utf-8"?>
<Scene version="2">
  <!-- The ground: a model scaled to 1000 m, and a collider of size 1 that the scale stretches, with its top at the surface. -->
  <Entity id="1" name="ground">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1000 1 1000"/>
    <ModelRenderer Model="mod://core/models/plane.glb"/>
    <Collider Size="1 1 1" Center="0 -0.5 0"/>
  </Entity>
  <!-- Six crates: instances of the prefab, placed in the air over the ground in a pyramid. -->
  <Entity id="2" name="crate a" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-3.1 0.5 0"/></Entity>
  <Entity id="3" name="crate b" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-2 0.5 0"/></Entity>
  <Entity id="4" name="crate c" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-1 0.5 0"/></Entity>
  <Entity id="5" name="crate d" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-2.6 1.6 0"/></Entity>
  <Entity id="6" name="crate e" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-1.5 1.6 0"/></Entity>
  <Entity id="7" name="crate f" prefab="mod://core/prefabs/crate.wprf"><Transform Position="-2.05 2.7 0"/></Entity>
  <!-- The cup: shape 4 is the model's decomposed collision shape (the model of its ModelRenderer). -->
  <Entity id="8" name="cup">
    <Transform Position="1.6 0.6 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="mod://core/models/cup.glb"/>
    <Collider Shape="4"/>
    <Rigidbody Mass="2"/>
  </Entity>
  <!-- The ball: a sphere collider of radius 0.5 on an entity of scale 0.4 is a sphere of radius 0.2, dropped into the cup. -->
  <Entity id="9" name="ball">
    <Transform Position="1.65 2.4 0.05" Rotation="0 0 0 1" Scale="0.4 0.4 0.4"/>
    <ModelRenderer Model="mod://core/models/sphere.glb"/>
    <Collider Shape="1"/>
    <Rigidbody Mass="0.5"/>
  </Entity>
</Scene>
```

To see the shapes as in the picture, a one-line script in the package (`main.luau`) turns the debug drawing on: `physics.debug_draw = true`. The crates, which were made with a gap, settle into a stack; the cup lands on its base, and
the ball falls into its hollow instead of resting on top, because the cup is several convex hulls and not one.

## In the editor

The Inspector has a form for both components, and the viewport outlines the shapes, so a physics scene can be made without writing the XML above.

![The Inspector of a crate with a box Collider and a dynamic Rigidbody](../../assets/screenshots/physics/inspector-collider-rigidbody.png){ width="345" }

*A crate with a box `Collider` and a dynamic `Rigidbody`: the shape and its fit, the layer and mask, the material and the body.*

**Adding the components.** Select an entity, press *Add component* and open **Physics**: *Rigidbody*, *Collider*, *Rigidbody and box collider* (both at once, one step to undo: if the entity draws a model, the box is fitted to the
model's bounds) and *Joint* (see [Joints](joints.md)). They are left out of the flat list of components until you type in its filter, so that the list has what a scene is made of first. *Create > Physics* in the Hierarchy makes a whole entity: a static box (ground, a wall), and a box,
a sphere or a capsule that falls, and a trigger zone. They have no model, so they are outlined in the viewport (below) and are made visible by adding a Model renderer.

**The Collider form.** Only the fields of the shape you chose are shown: a box has *Size*, a sphere *Radius*, a capsule and a cylinder *Radius* and *Height*, and a *Model* shape has the model and a line that says what it has (*Model collision: 12 hulls, 99 points*;
a model with no shape says to set *Collision* in its [import settings](../assets/import.md#model-settings), and a triangle mesh on a dynamic body is marked as an error). A size of 0 is fitted to the model, and the form says so.
**Fit to model bounds** (next to *Shape*) writes the size, or the radius and height, and the center that match the bounds of the model on the entity, so that you can tune them; it is one step to undo and works on every selected entity.
*Layer* is a list (*Default*, *Layer 1* to *Layer 13*), and *Mask* opens a list of check boxes, one per layer; **all of them checked is stored as 0**, which means every layer, and the last layer cannot be unchecked (a mask of nothing is not
what 0 means). *Material* is a picker for a [`.wphy` material](../assets/formats.md#implemented-formats) and says *default* when it has none.

![The Inspector of a cup with a model Collider that has 12 hulls](../../assets/screenshots/physics/inspector-model-collider.png){ width="345" }

*A model collider: the shape comes from the model's import settings, and the line under *Model* says what it holds.*

**The Rigidbody form.** *Motion* is *Dynamic*, *Kinematic* or *Static*; a kinematic or static body has nothing else to set, and the form says what it does, so the dynamic fields (mass, damping, gravity, the locks, sleeping, the starting velocity)
only show for a dynamic one. *Mass* says what 0 means. *Gravity scale* shows 1 where the file has 0 (0 means 1), and *No gravity* hides it. *Lock position* and *Lock rotation* are a row of check boxes each (X, Y, Z) with a caption
that names the locked axes. Warnings are written in red where the problem is: a rigidbody with no collider on it or its children (no body is made), a model collider whose model has no collision shape, and a triangle mesh on a dynamic body.

![The constraints, sleeping and starting velocity of a Rigidbody in the Inspector](../../assets/screenshots/physics/inspector-rigidbody-settings.png){ width="345" }

*The rest of the Rigidbody form.*

**Seeing the shapes.** The viewport toolbar has a **Colliders** list: *Off*, *Selected* (the default: the colliders of the selected entities in bright green, and for a selected rigidbody those of its children that make up its body) and *All* (the others dimmed).
A trigger is yellow instead of green. The outline is made from the same size, center, rotation and scale as the physics world uses, and a model shape shows its hulls (or its bounding box, for a triangle mesh), so what you see
is what the body will be; no physics world is needed, and it is not the game's `physics.debug_draw`. The choice is kept in the editor's [preferences](../editor/index.md#preferences) and is not a setting of the game.

![The viewport with the colliders of a crate, a ball, a cup and the ground drawn as green outlines](../../assets/screenshots/physics/collider-gizmos.jpg){ width="720" }

*Colliders: All. The crate is selected (bright); the cup shows the 12 hulls of its decomposition.*

**Playing.** Press **Play** and the bodies are made from the components: the crate above falls on the static box of the ground. The selection, the outlines and the Inspector (read only while the game runs) keep working. **Stop** puts every entity
back where the scene has it.

## From a script

The components are the same in a script (the enums are numbers, so are the flags):

```lua
local Transform, Collider, Rigidbody = world:component("Transform"), world:component("Collider"), world:component("Rigidbody")
local barrel = world:create_entity("barrel")
world:set(barrel, Transform, { Position = Vector3(0, 4, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(barrel, Collider, { Shape = 3, Radius = 0.3, Height = 0.9 })            -- a cylinder
world:set(barrel, Rigidbody, { Mass = 40, LockRotation = 5 })                    -- 5 is x and z: it can only spin around Y
physics:sync_components()                                                        -- the body exists now (otherwise, at the next frame)
physics:add_impulse(barrel, Vector3(120, 0, 0))                                  -- the authored body takes the same calls as a scripted one
print(physics:get_mass(barrel), physics.authored_body_count)
```

`physics.authored_body_count` is how many bodies the components made. `BodyDesc` has `lock_position`, `lock_rotation` (lists such as `{ "x", "z" }`) and `start_asleep` too, so a script's body can do what a rigidbody does.
Removing a component (`world:remove(entity, Collider)`) or destroying the entity removes its body.

## What changes live, and what does not

| Change while the game runs | Result |
|---|---|
| Add, set or remove a `Collider` or `Rigidbody` (also on a child collider) | The body of its group is made again at the next frame, with the velocity it had. |
| Destroy the entity | The body goes. |
| Move a dynamic body's entity (`world:set` of its `Transform`) | Nothing: the simulation owns its pose. Use `physics:teleport(entity, position, rotation)`. |
| Move a kinematic body's entity | The body follows. |
| Move a static collider's entity | Nothing: a static body never moves (`physics:teleport` does, slowly). |
| Change the scale of an entity | Nothing until the component is set again. |
| Move an entity to another parent (`set_parent`) | The bodies of the old and the new group are made again at the next frame (a body is made where its entity is then). |
| Edit the `.wphy` file or import the model again | A body that exists keeps what it was made with; a body that is made again takes the new one. |

In the editor, **Play** runs the scene and **Stop** puts everything back: the bodies only exist while the game runs, so what you drag in the scene is where the bodies start.
