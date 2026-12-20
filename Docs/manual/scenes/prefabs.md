# Prefabs

A prefab is a piece of a scene that can be made again and again: one entity with everything below it, saved as an XML document, a `.wprf` file. A lamp with its model and its bulb, a crate with its
lid. A script or a tool instantiates it where it is needed, and every instance starts out the same. Like a [scene](scenes.md) it is XML, so a person can read it, a diff of two versions makes sense, and
it has a [UID](../assets/assets.md#where-a-uid-lives) in its root that survives renaming and moving the file.

This page is the format of a prefab file, the numbers its entities keep, how to make instances and save a prefab from C# and Luau, and how a [scene](scenes.md#prefab-instances) or another prefab
holds an instance: as one element that names the prefab and says only what it changes. An instance is a set of ordinary entities that came from the file: changing them does not change the file, and a
scene saves the changes as *overrides* of the prefab.

```xml
<?xml version="1.0" encoding="utf-8"?>
<Prefab version="1" uid="uid://7h2k4m6p8q0rs" nextId="4">
  <Components>                                  <!-- only components a script defined, as in a scene -->
    <Component name="Flicker"><Field name="speed" kind="Float32"/><Field name="lamp" kind="Entity"/></Component>
  </Components>
  <Entity id="1" name="Lamp">                   <!-- exactly one root entity -->
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <ModelRenderer Model="res://models/lamp.glb|uid://3c5v7b9n1m2kx"/>
    <Entity id="2" name="Bulb">
      <Transform Position="0 1.8 0" Rotation="0 0 0 1" Scale="1 1 1"/>
      <Light Color="1 0.9 0.7" Intensity="80" Range="12" InnerCone="0" OuterCone="0" Kind="1"/>
      <Flicker speed="2" lamp="1"/>             <!-- an Entity field holds an id of this file: 1 is the root -->
    </Entity>
    <Entity id="3" name="Base"><Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
  </Entity>
</Prefab>
```

## In the editor

The [editor](../editor/editor.md) makes and edits prefabs without a line of code. This is a short walk through, with a prop made of two entities.

**Making a prefab.** Select an entity with its children (here `Props`, an empty entity that has the water bottle under it), right click its row in the Hierarchy and choose *Create prefab...*. A small window asks where to save it, with the entity's name as the file's (`res://prefabs/Props.wprf`):

![The right click menu of the Hierarchy, with Create prefab... above Create child](../../assets/screenshots/editor/hierarchy-context-menu.png){ width="310" }

![The Create prefab window: Save the entity and its children as a prefab asset, a path field with res://prefabs/Props.wprf, Create and Cancel](../../assets/screenshots/scenes/create-prefab-dialog.png){ width="310" }

The entity is now an **instance** of the new prefab: its row and the rows of its parts are blue in the Hierarchy, and the Inspector has a header with the prefab's name, *Open*, *Overrides (0)* and *Unpack*.

![The Hierarchy after Create prefab: Props and WaterBottle are blue](../../assets/screenshots/scenes/prefab-hierarchy.png){ width="312" }

![The Inspector's prefab header: Props.wprf, Open, Overrides (0) and Unpack](../../assets/screenshots/scenes/prefab-inspector-banner.png){ width="340" }

**Placing more instances.** Drag `Props.wprf` from the Assets panel into the Viewport (it lands on the ground under the pointer) or onto a row of the Hierarchy (it becomes that entity's child).

**Overrides.** Change a part of an instance, here the bottle's position, and the change is kept in the scene as an *override*: the field is marked with a blue bar and blue text, the header says *Overrides (1)*, and the prefab and the other instances are not touched.

![The WaterBottle, a part of the instance, with its Position marked blue and the header saying Overrides (1)](../../assets/screenshots/scenes/prefab-override.png){ width="345" }

Press *Overrides (1)* to see them all:

![The overrides list: WaterBottle: Transform.Position with Revert and Apply, and below it Revert all and Apply all](../../assets/screenshots/scenes/prefab-overrides-popup.png){ width="345" }

- **Revert** (or *Revert all*) gives the prefab's value back to the instance.
- **Apply** (or *Apply all*) writes the change into the `.wprf` file: every instance of the prefab now has it (the Console says `1 instance(s) brought up to date with res://prefabs/Props.wprf`), and the instance has no override any more. The other instances keep the overrides they have of their own.
- A right click on a field, a name or a component's header offers *Revert to prefab* and *Apply to prefab* for that one thing.

After *Apply*, the prefab file holds the bottle where you put it:

```xml
<?xml version="1.0" encoding="utf-8"?>
<Prefab version="1" uid="uid://53ewb8xegj57y" nextId="3">
  <Entity id="1" name="Props">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Entity id="2" name="WaterBottle">
      <ModelRenderer Model="res://models/WaterBottle.glb|uid://9x21fpfbpdhey" Material="res://Lacquer.wmat|uid://azqkqbnjn81t6"/>
      <Transform Position="2.5 0 0.4000000059604645" Rotation="0 0 0 1" Scale="1 1 1"/>
    </Entity>
  </Entity>
</Prefab>
```

**Prefab mode.** *Open* in the header (or a double click on the `.wprf` in the Assets panel) opens the prefab by itself: the Hierarchy and the Viewport show only its entities, and a bar at the top says `Scene > Props.wprf` with a *Save* button. Click `Scene` to go back. In prefab mode you edit the prefab itself, not an instance of it.

![Prefab mode: the Hierarchy and the Viewport show Props and its WaterBottle, and the bar says Scene > Props.wprf with Save](../../assets/screenshots/scenes/prefab-mode.png){ width="620" }

**Unpack** cuts an instance loose from its prefab: its entities stay in the scene as plain ones.

**Try it: a prop with an override**

1. Make an empty entity `Props`, put a model under it (drag its row onto `Props`), and move the model.
2. Right click `Props`, choose *Create prefab...* and press *Create*.
3. Drag `Props.wprf` into the Viewport twice: you have three instances.
4. In one instance, select the model and change its position: *Overrides (1)* appears on that instance only.
5. Open the prefab, move the model there, press *Save*: the two other instances follow, and the one with the override keeps its position.
6. Press *Overrides (1)* and *Revert all*: the instance goes back to the prefab's.

## The format

A prefab file is a scene with one root and stable ids. Everything inside `<Entity>` (components as elements, a field per attribute, child entities, field text, tags) is exactly the
[scene format](scenes.md#the-format); what differs is the root and the numbers.

- **`<Prefab version="1" uid="…" nextId="…">`** is the root. `version` is the format's version: a file from a newer engine (a larger number) is refused. `uid` is the file's identity, given when it is
  first saved or imported and kept after.
- **One `<Entity>`** is the root of the prefab, with everything else below it. A file with none or with two is a `FormatException`.
- **`<Components>`** is as in a scene: the components that scripts defined, so that the file defines them again when it is instantiated.
- **`id`** is the entity's number in the file: a whole number from 1 up, used once in the file. Entity-typed fields refer to it. Unlike a scene's, **it does not change when the file is saved**
  (see below). The id of the root need not be 1.
- **`name`** is optional, as in a scene. The root's name is the name the instance's root gets (a free one, `Lamp 2`, when its parent already has a `Lamp`).
- **`nextId`** is the id the next new entity takes. It is above every id in the file and is never lowered. A file written by hand without it, or with one that is not above every id, gets it worked out
  from the highest id (and the engine logs a warning), which is only wrong if the last entity was deleted.
- A prefab keeps its instances' references inside it: an Entity field of the file means an entity of the same instance, so two lamps each point at their own root.
- The component names `PrefabInstance` and `PrefabMember` are written by the engine, never to a file; a file that has them is skipped with a warning. `Entity` and `Override` cannot be component names
  (`RegisterComponent` and `DefineComponent` refuse them): `<Entity>` is a child entity, and `<Override>` is how an instance of a prefab will hold its changes.
- An `<Entity>` with a `prefab` attribute is an instance of another prefab inside this one; see [Nested prefabs](#nested-prefabs). Its `id` is in this file's numbering like any entity's.

`prefab.xsd` (embedded in `Weft.Ecs`, and at `Source/Weft.Ecs/Scene/prefab.xsd`) describes the structure; the writer is tested against it.

## Ids stay the same

A scene numbers its entities `1..n` in order every time it is saved, so an id means nothing from one save to the next. A prefab's ids are the opposite on purpose: scenes that instance the prefab will name
its entities by id, and renumbering would silently point them somewhere else.

- Loading a prefab tags every entity it makes with **`PrefabMember { Id, Prefab }`**: its id in the file and the file (a handle of the world's [library](../../engine/hosting/scenes-and-prefabs.md#the-library)). The root also gets **`PrefabInstance { Prefab }`**
  (and is a member of its own file, with the id of the file's root). A prefab nested in another has its own entities tagged with *its* file, and its root is a member of the outer file with the id of the
  instance element there.
- **Saving** (`SavePrefabFile`) keeps the id of every entity that is a member of that file. A new entity (one made in code, or in an editor) takes `nextId` and raises it, and is tagged a member right away, so
  saving again keeps its id. An id that was deleted is never used again: `nextId` is read from the file being overwritten and kept. What is added to a nested instance is numbered in the file too.
- A copy of a member has its original's id until it is saved: the first of two with the same id keeps it, and the other takes a new one.

The two components are plain data and need no remapping: `Clone`, `Snapshot`, `Restore` and undo copy them as they are, and a [snapshot](../../engine/core/ecs.md) names the prefab by its file, as it does a
model, so it is still the same prefab in the next session.

**From C#:** [Scenes and prefabs from C#](../../engine/hosting/scenes-and-prefabs.md#prefabs).

## From Luau

```lua
local lamp = world:instantiate("res://prefabs/lamp.wprf", parent)   -- or "uid://…"; parent is optional
print(world:prefab_of(lamp))     -- res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs
print(world:prefab_of(some))     -- nil: not the root of an instance
```

`instantiate` returns the root. Like `load_scene_file` it reads without the per-mod confinement check of `fs.read_text`: a script can instantiate a prefab of any package or of the game by its path or
UID, in a shipped game too (a pack holds it at the same path). The failures above are Luau errors. There is no Luau call that writes a prefab file.

## Nested prefabs

A prefab can hold instances of other prefabs: an `<Entity>` with a **`prefab`** attribute, the same text an `AssetRef` has (a path, a `uid://…`, or both). Its `id` is its number in the file, like any
entity's, and its `name` is the name the root of the nested instance gets.

```xml
<Prefab version="1" uid="uid://9w1e3r5t7y9ua" nextId="5">
  <Entity id="1" name="Corner">
    <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
    <Entity id="2" name="Lamp" prefab="res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs">   <!-- an instance: its id is in the corner's numbering -->
      <Transform Position="2 0 0"/>                                     <!-- a patch of the lamp's root: only the fields that change -->
      <Override entity="2"><Light Intensity="120"/></Override>          <!-- the lamp's Bulb (entity 2 of the lamp), in the lamp's numbering -->
    </Entity>
    <Entity id="3" name="Lamp 2" prefab="res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs">
      <Transform Position="-2 0 0"/>
      <Override entity="3" remove="true"/>                              <!-- this one has no Base -->
    </Entity>
    <Entity id="4" name="Bench"><Transform Position="0 0 3" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
  </Entity>
</Prefab>
```

Loading a scene or a prefab, and `Instantiate`, expand every instance element by the rules below (`PrefabExpander`, in `Weft.Ecs`) and then create all the entities. Prefabs are read from the world's
[library](../../engine/hosting/scenes-and-prefabs.md#the-library), so an instance names its prefab by a path, a UID or both and finds the same file whichever it uses.

**Addresses.** Ids repeat from one prefab to the next (every lamp has an entity 2), so an entity is named by a path of ids, its **address**: `4` is entity 4 of the document, `4/2` entity 2 of the prefab
instanced as entity 4, `4/3/2` entity 2 of the prefab instanced as entity 3 of the prefab instanced as entity 4. Each id is a whole number from 1 up with no leading zero, and an address has at most 17
segments (the document's, and one for each of the 16 levels of nesting). The root of an instance is the instance's own address; `address/rootId` (the root's id in its own file) is accepted as another name for it.
An address does not follow the hierarchy: if the author of the prefab moves entity 3 under another entity, `…/3` is still entity 3.

**Scopes.** An Entity-typed field means an entity *of the document that holds it*. Inside a prefab file that is an id of the file (`lamp="1"` is the lamp's root), and it becomes an address under wherever the
file is instanced (`5/2` for the lamp that is entity 2 of a corner instanced as 5). Everything an instance element and its overrides hold is written in the scope of the document the instance is in, so a field in
an override inside `corner.wprf` is an id of the corner, and one in a scene is an address of the scene. A field that names nothing (an id nobody has, text that is not an address) stays as it is and, as in
a scene, means no entity.

**Inner before outer.** The instances inside a prefab are expanded first, each with its own patches and overrides; the instance that holds the prefab then applies its overrides on top. An outer override
may reach into a nested instance with a longer address (`2/2` in an instance of the corner is the lamp's bulb).

**Names.** Siblings get unique names the way the scene loader gives them: the members of the prefab in file order, then the entities that were added, and a name that is already taken gets a number after it (`Part`, `Part 2`, `Part 3`…).

## Overrides

An instance element changes its prefab in three ways: component elements directly inside it, `<Entity>` children, and `<Override>` elements for any other entity of the instance.

```xml
<Entity id="2" name="Corner" prefab="res://prefabs/corner.wprf|uid://9w1e3r5t7y9ua">
  <Transform Position="10 0 4"/>                         <!-- a modified field on the root: the other fields stay the prefab's -->
  <Health max="200" current="200" append="true"/>        <!-- a component the prefab does not have, written whole -->
  <Override entity="4" name="Old bench"><Transform remove="true"/></Override>   <!-- a renamed entity, and a removed component -->
  <Override entity="2"><Health max="50" current="50" append="true"/></Override> <!-- a component added to the nested lamp's root -->
  <Override entity="2/2"><Light Intensity="40"/><Flicker lamp="1"/></Override>  <!-- into the nested lamp's bulb; lamp="1" is entity 1 of THIS scene -->
  <Override entity="3" remove="true"/>                   <!-- a removed entity, and everything under it -->
  <Override entity="2/3">                                <!-- an entity added under a member, numbered in this document -->
    <Entity id="3" name="Sign"><Transform Position="0 0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
  </Override>
  <Entity id="4" name="Trash can"/>                      <!-- an entity added directly under the root -->
</Entity>
```

- **`<Override entity="address">`** is required and is an address relative to the instance (the root of the instance is its id in the prefab, `1` for a prefab whose root is entity 1; the root's own patches are component elements directly
  inside the instance element). Its children are component patches and added `<Entity>` elements; `name` renames the
  entity and `remove="true"` removes it with everything under it (not the root of the instance: remove the instance instead).
- **A component element** changes a component the entity has: its attributes replace the prefab's, and the fields it does not name keep the prefab's value. `remove="true"` removes the component.
  `append="true"` adds the component, written whole; if the prefab has (or later gets) the component, the instance's wins. These three words, with `patch`, are the same ones [`DefDatabase.Merge`](../assets/defs.md) uses
  and are never kept in what an instance expands to.
- **Added entities** are ordinary entities of the document that writes them (their ids are numbered there, so a scene's own ids, or the prefab file's), and may themselves be instances. They come after the
  prefab's own children.
- There is no order to override: the prefab's entities come first, in the order of the prefab file, and then the added ones, in the order of their `<Entity>` elements (the editor lets you reorder only the added ones; see [the order of entities](scenes.md#the-order-of-entities)).

**Strict matching.** An override applies only to what is there. The expander reads each element and, when it cannot apply it, keeps it aside instead of guessing:

- an address that names nothing (the prefab lost that entity, or an earlier override removed it), a malformed or missing address, or an `<Override>` with an attribute this version does not know: the whole element;
- a patch of a component the entity does not have (the prefab dropped it: a half component would be made), or a `remove` of one it does not have: that component element, under an `<Override>` with the same
  address (what could apply did);
- an entity added under a member that another override of the same instance removes: its element, under an `<Override>` with the address of the removed member.

Each is logged with its file and line (once per line however many instances there are, and at most 200 lines per load, then one line saying so), and kept as written so that saving the scene does not lose it;
if the prefab gets the entity or component back, the override applies again. A prefab that is not there is the same: the instance is a single entity with nothing in it, and every element of the instance
element is kept. What is kept belongs to the document the expansion was asked for: the leftovers of an instance element inside a *prefab file* are that file's, are logged, and are worked out again at every
expansion, so they do not appear on the scene's instance.

`DefDatabase.Merge` is used for the part it fits: the fields of one component (and the `remove`/`append` words). It is *not* used to find entities, which it would do by name and `id` among direct children only:
an entity that the author moved would stop matching, ids repeat across nested prefabs, and a patch that matches nothing would add a half-made entity. Overrides address entities by path instead.

## Limits

A prefab file is read by anyone who installs a mod, so expansion is bounded and never trusts a file:

- **Nesting depth: 16** (`World.MaxPrefabDepth`). A chain of prefabs (one inside the next) may be 16 long; the 17th is missing (an instance of it is one empty entity, with a warning). Entities may be nested at most 128 deep in what
  results (the limit a document already has), or the whole expansion fails.
- **Cycles.** A prefab that contains itself, directly or through others (`a → b → c → a`), is not followed: the instance that would repeat it is missing, and the warning shows the chain. The rest expands.
- **Entity budget: 262,144** (`World.MaxLoadEntities`, settable). The expansion counts each entity as it is about to make it and stops with a `FormatException` when a load (a scene with all its instances,
  its own entities are not counted: they are the size of the file and cannot multiply, and a scene with more than the limit entities loaded before there were prefabs) would go over, so a few small files that nest
  ten instances sixteen levels deep cost at most the budget, not memory without end. Nothing is made when a load fails. The budget is one number for a whole load, and a save gives each instance a budget of its
  own (the one an `Instantiate` of it had), so a world that was made of many instances can always be saved.
- **Work budget: 64 steps for each entity of the budget (16,777,216).** A file's content is repeated for every instance of it, so entities alone do not bound a load: ten thousand overrides in a prefab
  that a thousand prefabs hold are ten million merges for a handful of entities. Every component or override handled, attribute copied, component merged (by its size) and name tried while making a name
  unique counts, and the expansion stops with a `FormatException` over the limit, with the same effect as the entity budget. An entity may have any number of components within it (the lookup is by name,
  not a scan). A load, each `Instantiate`, and each save (which expands the instances again to see what they changed) takes a new budget; one that failed is spent.
- **Missing prefabs.** A reference that names no file, a file that cannot be read, is not a prefab (another root element, none or two root entities, a repeated id, a newer version), or whose root
  entity is itself an instance of another prefab (an entity would be the root of two instances: put it under an entity of its own) leaves the instance missing, as above.
- **Addresses.** An instance at an address of 17 segments (the longest there is) is missing, since what is in it would need 18. A field that holds text that is not an address means no entity, so a
  loader resolves only text that is a valid address; an entity that nothing can refer to has an address that starts with `~`, which no file can write.
- **Ids.** Ids of entities an `<Override>` adds count in the prefab's numbering like any other: they may not repeat one, and `nextId` stays above them. An entity with no usable id, or one that repeats an
  address, is made but cannot be referred to.

## When the prefab changes

A prefab file changes while worlds hold instances of it: it is edited by hand, an editor saves it, a game that runs with [`--watch`](../running/hot-reload.md) sees it change on disk. The instances follow it **in place**,
and the entities they are made of keep their ids, so a selection, a reference from another entity and a variable in a script stay valid.

```csharp
PrefabReload result = world.Prefabs.Reload("res://prefabs/lamp.wprf");   // reads the file again: Reloaded, Unchanged or Failed (with why)
PrefabUpdate? update = world.ApplyPrefabUpdates();                           // makes the instances follow it, at a point where changing entities is safe
```

`PrefabLibrary.Reload` reads the file again and, when it is a prefab that loads and does not contain itself (directly or through the prefabs it holds), makes it the library's document and raises `Changed`.
A world that follows the library (the world's `Prefabs`, which `world.Prefabs = library` shares between worlds, and a prefab written by `SavePrefabFile` announces itself the same way) writes down which prefab
changed and what it was made from; nothing else happens until **`ApplyPrefabUpdates`**, which a host calls at a frame boundary after it has reloaded every file that changed: all of them are one update. A
running game does this by itself when it is started with `--watch`; a host that must not have entities change under it (a drag, a dialog) sets `HoldPrefabUpdates` and applies when it is ready.

What an update does to an instance, which it finds through the [dependency record](#nested-prefabs) of its expansion (so an instance of a prefab that holds the changed one is updated too, once, and so is an
instance that was missing when its prefab appears):

- What the instance changed is **kept where its target still exists**: a field set to another value stays that value and the rest follows the prefab (the instance has Max 40, the prefab goes from 9 to 90
  and its Regen from 0.5 to 2: the instance has 40 and 2). An entity the instance removed stays removed, a name it changed stays.
- What the prefab **gained** is made in every instance; what it **lost** is destroyed, with what the instance had added below it.
- What an override said about something the prefab lost is **kept aside** in the instance, as when a scene is loaded: it applies again if the entity comes back, and a scene saved in between holds it.
- Components that scenes leave out (`IgnoreInScenes`, a physics body) are not touched, and what an entity outside the instance names inside it keeps naming it. A field outside the instance that named an
  entity the prefab dropped is empty now and remembers what it named, as after a load.
- Entities that stay are changed rather than made again; a field that has the value it should is not set again.

The result is what saving the scene before the change and loading it after would give: an update is a load of the instance's own document that changes the entities in place instead of making new ones, so
the limits (nesting, [`MaxLoadEntities`](#limits) and the budget) are the load's. Nothing the update does can lose what an instance holds, and an instance it cannot update is **left exactly as it was**.

- **A file that is not usable keeps the old prefab.** One that does not parse, is not a prefab, repeats an id, or holds an instance of itself (through a loop of any length, or nested too deep) is not adopted:
  `Reload` says `Failed` and why, nothing is announced, and the instances stay. A file that is **deleted** is the same (an editor that saves by replacing the file, a version control branch that is switched),
  and when it is back unchanged `Reload` says `Unchanged`. A file that was never there and appears makes the instances that were missing whole.
- **An instance that cannot be updated** (the new prefab expands to more than `MaxLoadEntities`, an entity of the instance is not part of what the instance and its prefab say, or anything throws
  while it is being changed: a model that cannot be loaded in an unexpected way, an observer) is put back exactly as it was (the entities that were destroyed come back with their ids), is in
  `PrefabUpdate.Failed` with the reason, and the other instances are updated all the same. The library has the new prefab, so saving it writes the difference as overrides (the old values pinned): nothing is lost.
- **Until the update is applied, everything is made from the old file.** A load, `Instantiate`, `Clone`, a restored snapshot and a save that happen between `Reload` and `ApplyPrefabUpdates` use the document the
  instances were made from, so what they make is what the update expects, and is brought up to date with the rest (a new lamp under a member of a corner included). A snapshot remembers the documents
  its instances were made from: restoring one into a world whose prefab has changed since (Stop after a prefab was edited during Play) asks for the update it needs.
- **An instance saved over its own prefab** (`SavePrefabFile` from an instance of it) has what the file says, and is not updated from the old file: what was added to it is the file's now.
- **References into instances.** An entity field outside the updated instances that named an entity the prefab dropped is emptied and remembers it; one that waits for an entity (emptied by an earlier
  update, or loaded before its prefab had it) is tied to it when an update makes it. This is done once for all instances of one apply.

`PrefabsChanged` (a C# event, and the `PrefabChanged` signal for scripts, with the prefab's path) says what an update did: the prefab files, the instances updated, the entities it made and destroyed, and the
instances it left. **A tool treats an update as a change that did not come from the user and cannot be undone.** An editor with an undo history keeps the history for what the update did not touch, and ends
it (or at least does not undo past the update) for the instances in `Updated`: a command that names an entity in `Destroyed` names nothing now, and one that would bring such an entity back brings it back as a plain
entity. Selections of destroyed entities are cleared, those of the others stay valid.

## How overrides are stored

An instance is saved as the element of [Overrides](#overrides) above, written for you: the world compares each instance with what its prefab expands to on its own, and writes what differs. Nothing is
recorded while you edit, so a change made by the editor, by a script or by code is saved the same way, and a field set back to the prefab's value is no longer an override.

- **What is compared** is the value the loader would make, not the text. `1.0` and `1` are one number, a field an element leaves out is zero, a `true` may be written `1`; an asset reference with a UID and one
  without (or after the file moved) is the same asset, and two references with different UIDs are two assets; an entity field is the entity it names, wherever it is written from. A component is compared
  field by field and only the fields that differ are written, a field that was set to nothing as `""`.
- **Which entities pair up.** The live instance and the expansion are paired from the root down by the id every member keeps (`PrefabMember`). A member the live instance no longer has is written as a removal
  (`<Override entity="…" remove="true"/>`, only the topmost of a removed branch). An entity of the instance that is not a member (made in the scene, or a copy of a member) is an *added entity*, written under the
  override of its parent (or directly in the element for the root's children), and it may itself be an instance. A member moved under another parent by code (the editor does not allow it) is written as both: the
  member removed from where it was, and a plain copy under its new parent. A member of the wrong prefab for its place, or a second entity with a member's id (a copy of its components), is an added entity.
- **The text is stable.** The element is written in a fixed order: the root's changes (components in the prefab's order, those added last), an `<Override>` for each changed entity in the prefab's order (name,
  then components, then entities added below it), the entities added to the root, and the elements kept aside last. A scene that is loaded and saved again is byte for byte the same text.
- **Kept aside is kept.** What an instance element held that could not be applied (see [Overrides](#overrides)) is not in the live entities, so it is stored with the instance root (it travels with
  [snapshots](../../engine/core/ecs.md), which is why Play and Stop keep it, and with a clone of the root) and written back **first**, before what the live entities say: an instance element is applied in the order it
  is written, so an old element that has become applicable (a patch of a component the entity did not have, and has now) cannot win over what was done since. It is written as it was read, except that XML
  comments and layout are not kept, and that the numbers in it follow the scene: an entity it adds gets a number of this save, and an entity field in it that named an entity of the scene (or the instance
  root, and what follows, of an instance whose prefab is missing) is written with that entity's address now, empty if the entity is gone. Fields of components the world does not know (the prefab that defines
  them is missing) cannot be told from numbers and keep the number they had.
- **References to what was not made.** A field of the scene that names an entity inside an instance whose prefab is missing (`2/2`), or one that a kept element would add, loads as no entity; the world
  remembers what it named and writes it back as the address that entity will have, so it names it again when the prefab is back. The same is kept for an asset field that did not load: it is 0, it is not an
  override of the prefab's model, and a plain entity writes the reference it had.
- **A reference that is not one.** A `prefab` attribute that is not an asset reference (a damaged UID, text) makes an empty instance with the text kept as it was written, and everything the element holds kept.
- **A prefab that moved on.** The comparison is with the prefab *as it is now*. New fields, components and entities of the prefab are not overrides when a scene is *loaded* with the new prefab, since the
  instance had nothing to say about them; a deleted entity that the scene had overrides for keeps them aside, and they apply again if the entity returns. The live entities of a world that was running when
  the file changed are [brought up to date](#when-the-prefab-changes) before anything is saved from them; if that is not done (a file changed behind the world's back, with no `Reload`), the next save of an
  instance of it writes every difference as an override: the new entity as a removal, the old value of a changed field pinned.
- **A prefab that cannot be read** while the world holds its instance (the file was deleted, or replaced by one that contains itself) is compared as the single root it expands to: the live entities that
  came from it are written as additions and nothing is dropped. A scene loaded without the prefab keeps its element intact and saves it as it was. An instance whose prefab is missing is only its root: what is
  edited in it (a component added to the root, an entity added below it) is saved, and goes aside again when the scene is loaded again before the prefab is back, so a tool should treat it as read-only.

**What is never an override:** the order of siblings (the prefab's entities first, in the prefab's order, then the added ones), `WorldTransform` and the other components scenes leave out (`IgnoreInScenes`), components the world
cannot describe, a name that was cleared, `PrefabInstance` and `PrefabMember` (the engine makes them), and what the prefab's own nested instances could not apply (that belongs to the prefab's file).

A scene that holds an instance is [version 2](scenes.md#the-format); one without is written as version 1, as before. The schemas (`scene.xsd`, `prefab.xsd`) describe `prefab` and `<Override>`, but
leave what is inside an `<Override>` open: the rules above are what check it when a scene is read.

## From an editor or a tool

An editor that shows an instance (bold fields, an "Overrides" menu, "Apply", "Revert", "Unpack", "Create Prefab") needs to know what the instance changed, and to put it back or write it into the prefab. These
are library functions of `World`, with no interface of their own; `Weft.Host.Editing` has them as steps of an undo history.

```csharp
IReadOnlyList<PrefabOverride> changes = world.PrefabOverrides(root);       // what the instance changed, worked out now
world.IsOverridden(bulb, "Health", "Max");                               // the inspector's mark, for one field of one entity

world.RevertOverride(root, changes[0]);                                  // or RevertOverrides / RevertComponentOverrides / RevertEntityOverrides / RevertAllOverrides
PrefabUpdate? update = world.ApplyOverrides(root, changes, PrefabApplyTarget.InstancePrefab);   // or ApplyOverride / ApplyAllOverrides
PrefabLinkReport report = world.BreakPrefabLink(root, completely: false);
world.CreatePrefab(crate, "res://prefabs/crate.wprf");                // root of the new prefab, and now an instance of it
world.DropUnappliedOverrides(root);
```

**Listing.** `PrefabOverrides(root)` is what a scene would hold for the instance (the same comparison, [see above](#how-overrides-are-stored)), read as a list: a `PrefabOverride` has a `Kind`
(`Field`, `Name`, `AddedComponent`, `RemovedComponent`, `AddedEntity`, `RemovedEntity`, `Unapplied`), a `Target` (the address of the entity in the instance, empty for its root; for an added entity, the
entity it is below), the `Component` and `Field` it is about, the live `Entity` (empty for a removed entity and for `Unapplied`), and the `Element` as the instance would write it. A field is one override
for each attribute that differs, so an inspector marks exactly the fields that are changed; an added component or entity is one override for the whole. `Unapplied` is what the instance keeps aside because
its prefab no longer has what it names. The name of the root is the scene's own, not an override. Nothing is recorded: the list is worked out from the entities each time (a field set back to the prefab's
value is not in it). The root of an instance that is inside another instance has a list too, against its own prefab (what the prefab it is in says about it is a change there). `IsOverridden` works the whole
instance out for each call: to ask about many fields list once and use `PrefabOverride.Concerns(entity, component, field)`.

**Reverting** gives the prefab's value back to a field or a name, takes an added component or entity off and puts a removed one back, and drops what is kept aside. The instance is updated *in place* the way
[a changed prefab](#when-the-prefab-changes) updates it, so the entities that stay keep their ids (the selection stays valid), what is destroyed takes what is below it, and entity fields elsewhere that named
a destroyed entity are emptied. It is all or nothing: an instance that cannot be updated (it would be over `MaxLoadEntities`, an observer throws) is as it was and the call throws
`InvalidOperationException`. A list that is out of date (an override that is not one any more) is an `ArgumentException`. The root of an instance inside another cannot be reverted alone (its changes
are the outer instance's: revert them there, where they have a longer address). An instance whose prefab is missing cannot be reverted either, as it cannot have an override applied: nothing says what it should be
(`DropUnappliedOverrides` still lets go of what it keeps aside). `RevertAllOverrides` reverts everything except what is kept aside and
**where the instance is placed** (the position and rotation of its root: putting an instance back to its prefab does not move it to the prefab's origin); the entities it added are destroyed. Revert the
placement with `RevertOverride`, and any one change by `RevertOverrides`. `ApplyAllOverrides` leaves the placement out the same way, so that placing a lamp does not move every lamp of the game; apply it with
`ApplyOverride` when that is what is meant.

**An instance inside another** lists what the scene changed in it (what is written about it in the instance that holds it), with addresses relative to it, and not what the prefab it is in says: a corner's
own position for its lamps, or the Health it pins, are not changes of the lamp, are not marked by `IsOverridden`, and `ApplyAllOverrides` does not write them into the lamp's file.

**Applying** writes an override into a prefab *file*, so that it is the prefab's and every instance of it follows:

- `ApplyOverrides(root, overrides, target)` takes some overrides of one instance. With `PrefabApplyTarget.InstancePrefab` they go to the prefab the instance names: what is the prefab's own is written into its
  entities, and what is inside a prefab it nests is written as an override in that nested instance's element of the file. With `SourcePrefab` they go to the file that defines each entity (the nested prefab's
  own), which may be several files. For anything the instance's own prefab defines the two are the same. A change a file between the instance and the one written pins (the corner's own override of the
  field of a lamp) keeps overriding it: the override is still in the list afterwards.
- A field or a name is set in the file, a component is added to or taken off the entity (a script's component brings its definition into the file), an entity that was removed is taken out of the prefab (for
  everyone: what other prefabs and scenes say about it is kept aside, as for any entity a prefab loses, and applies again if it comes back), and an entity that was added is written with everything below it as
  entities of the file, each with the next id of its `nextId` (an id is never used twice): the entities stay the same entities and are the prefab's members now.
- **What is written must stand on its own.** An Entity field has to name an entity of the same instance (it is written with the file's id for it); one that names something outside (a scene entity, an entity
  the instance added that is not applied with it) is refused, because the prefab cannot name it. Applying something that would make a prefab hold itself (an added entity that is an instance of the file, directly
  or through another) is refused too: the references of the files written and of the ones they name are followed, together, so a loop is found even when an override of the instance removes what would repeat.
- **Refused before anything is written:** the instance's prefab is missing or unreadable; a file is not in a source that can be written (a mod's, a pack's), or is read-only (for a link, the file it
  leads to: that is where the write goes); the file is not what the library read (it changed on disk: `Reload` it and apply again; nothing is written over what someone else saved); an update is waiting
  (`ApplyPrefabUpdates` first, so that the file is written from entities made from it); what would be written is not a prefab that loads. All of this is checked in memory first, and for every file of the
  call. A value that the file says already is not written: an apply that changes no file returns null.
- **All or nothing.** The files are written by a write that leaves the old file whole when it is interrupted, read back and checked by the library (`PrefabLibrary.Reload`); when anything fails, or an instance
  that holds one of the overrides cannot follow the new file, every file written is put back byte for byte, the instances are as they were, and nobody is told anything changed (`PrefabsChanged` does not
  run for an apply that came to nothing). The other instances of the prefab (and the ones of prefabs that nest it) follow through the usual update, in this world and in every world that shares its library;
  the returned `PrefabUpdate` says which entities that made and destroyed (an editor with an undo history clears or seals it, as it does for any change that came from a file).
- **When a file cannot be put back** (the disk is full, the file was locked), the call throws an `IOException` that names the files that now hold the applied text. The instances then follow the disk, as
  they do a file that changed: the world is what the files say, with the overrides that were applied taken off it, and `PrefabsChanged` tells what that did. Nothing is left that is neither.
- **The file is written as the engine writes prefabs:** comments and layout of a hand-written file are not kept (the content is), as with `SavePrefabFile`. No backup file is made: `PreviewApply` (and
  `PrefabUpdate.Written` for what was written) gives, for each file, what it held byte for byte and `Reformatted`, whether writing it changes more than the change (it holds comments or a layout of its own),
  so that a tool can warn before it does, keep the text, and offer to write it back. Keep a prefab you edit by hand in version control.
- **A race that is not closed.** Between the check that a file is what the library read and the write there are a few milliseconds (the write itself is made to a temporary file, flushed, and renamed over
  the old one). The bytes are compared once more just before the first write, so a save by someone else in that window is the only thing that is lost, and an editor that holds the file open in a buffer and
  saves it afterwards puts the old text back: the instance's override is gone and the file says the old value again. A tool that applies keeps the file out of the way of other editors while it does.
- **What undo does:** nothing. An apply writes a file, which a step of the world's history does not take back, so `Weft.Host.Editing` has no command for it: the tool offers "Apply" as an action, and
  clears its history afterwards, since the update may have made and destroyed entities that older steps name. To take an apply back, the tool writes the earlier text of the file (`Original`) and reloads it.

**Breaking the link** (`BreakPrefabLink`, "Unpack") turns an instance into plain entities: the two components come off, the entities, ids, names and values stay, and a scene saves them as the entities they
are. An instance inside it stays an instance (of its own prefab, with what the outer prefab said about it now a change against that prefab, as the scene holds it) unless `completely`. What the instance kept
aside that names a place inside an instance that stays one goes with that instance (`entity="5/7"` of the unpacked one is `entity="7"` of instance 5, and what it said of 5's root is 5's now); the
rest is dropped and returned in the `PrefabLinkReport` (and logged): it named parts of a prefab nothing is made from now. The command `UnpackPrefabCommand` keeps the report (`Report`) for a tool to show.
An instance that is part of another cannot be unpacked alone.

**Making a prefab** (`CreatePrefab(root, path)`) writes the entity and everything below it as a new prefab file (`SavePrefabFile`) and makes the entities an instance of it, with no overrides except what a
prefab cannot hold (an Entity field that names an entity outside the tree stays as it is, and is an override of the new instance). It is refused for an entity that is an instance (unpack it first: a
prefab of an instance would hold another prefab's entities) or part of one, for a file that already exists (it never writes over one), for a path that cannot be written, and for a tree that holds an instance
of a prefab that names the new file (it would contain itself, even though the file is not there yet).

**As steps of a history.** `PrefabCommands` (in `Weft.Host.Editing`) makes `IEditCommand`s: `Revert`, `RevertAll`, `BreakLink`, `CreatePrefab` (each a `SubtreeEditCommand`) and `Instantiate`
(`InstantiatePrefabCommand`). A `SubtreeEditCommand` takes the branch as it was and as it is, so undoing destroys what the change made and brings back what it destroyed under the ids they had, and redoing
does it again; entity fields outside the branch that named an entity the change destroyed are put back with it. The file `CreatePrefab` wrote stays after an undo (it is an asset of the game): the entities are plain
again, and redoing makes them its instance. A change that is refused throws before it is a step.

## Prefab mode (for tools)

An editor that edits a prefab *as the prefab* (not as an instance in a scene: its own entities, with the scene out of the way) needs a second set of entities next to the scene's. A session can hold only
one script VM, one physics world, one audio and one UI, so the second set is a second `World`, not a second session: `Weft.Host` gives the pieces, and a tool brings the windows.

```csharp
using PrefabStage stage = PrefabStage.Open(session, "res://prefabs/lamp.wprf");   // a path, a uid://…, or both
World world = stage.World;                                  // the prefab's entities: a hierarchy, an inspector and a viewport can show it
Entity root = stage.Root;                                   // the prefab's own root: not an instance
var history = new EditHistory();                            // an undo history of its own: the commands take a WorldRef, which a World converts to
history.Execute(PrefabCommands.Instantiate(world, "res://prefabs/crate.wprf", root));   // …edited like any world
if (stage.CanSave)
{
    PrefabUpdate? update = stage.Save();                    // the file, and then every instance of the prefab in the session's world
}
```

- **`ScriptSession.CreateEditingWorld()`** is the second world: an empty `World` with the session's files, asset database, models and prefab library (so a model or a prefab has one number in
  both worlds, and a prefab saved in one is announced to the other), and nothing else. It is not the `world` global, no script, physics or audio runs on it, `Progress` of the session does not step
  it (a tool steps it with `world.Progress(0)` to compose the transforms, and never more), and it is disposed with the session. A tool that is finished with one disposes it sooner.
- **`PrefabStage.Open(session, path)`** makes one and fills it with `World.LoadPrefabContents(handle)`: the entities of the file *as the file*. `Root` is the file's root and is **not** an instance
  (nothing is made of the prefab: these entities are the prefab), and every entity is an ordinary one, not a member in the sense of `IsPrefabMember`: it can be renamed, moved under another parent,
  deleted, given components. Each has `PrefabMember { Id, Prefab }` with its id in the file, which is what lets `Save` [keep the ids](#ids-stay-the-same). A prefab the file holds
  stays an *instance* (`IsPrefabInstance`), with the changes the file says for it applied, and what is inside it is that prefab's own (members, which cannot be moved), exactly as in a scene; a
  change made inside it is saved as an override in the instance's element, not as copies of its entities. Entity fields have the file's ids as their targets, so they point within the stage.
  `Open` fails like `Instantiate` does and makes nothing: a file that is missing (`FileNotFoundException`), a `uid://` no file has (`ContentException`), not a prefab, too big, or one whose
  root is itself an instance of another prefab (`FormatException`: such a file has no entities of its own to edit; change it by applying overrides to it).
- **`stage.Path`, `stage.Prefab`, `stage.World`, `stage.Root`**: the file's path, its handle in the session's library (the same in the stage's world and in the session's), the world and the root.
  **`CanSave`** is false for a prefab in a source that cannot be written (a mod's, a pack's) or that is read-only on the disk: it opens and can be edited, `Save` refuses.
- **`Save()`** writes the stage's entities back as the file. It is **the write that [Apply](#from-an-editor-or-a-tool) uses**, not another one (`World.SavePrefabContents`): the file is built in memory
  and checked first (it must load as a prefab, must not hold itself, directly or through another prefab: `InvalidOperationException`; the file must be in a source that can be written and not be read-only:
  `UnauthorizedAccessException`; it must be what the library read: a file changed on the disk since is refused, `Reload` it); the bytes are compared once more just before the write; the write leaves the old
  file whole when it is interrupted; and the file is read back and checked before the library, and so any world, is told anything. When something fails the file is put back byte for byte and **no world is
  told that the prefab changed**, so the session's world is never left waiting for a change that did not happen. A file that already says what the entities say is not written at all (a hand-written
  layout with comments stays as it is).
- **What follows a save.** The ids of the entities that were in the file stay (the stage's entities are the same ones; `Save` twice changes nothing), a new entity takes the file's `nextId` and is a member of
  the file from then on, an id that was deleted is never used again. The session's world then follows the file: `Save` calls `ApplyPrefabUpdates` on it, which brings every instance of the prefab, and of the
  prefabs that hold it, up to date in place (what an instance changed is kept, the entities that stay keep their ids), and returns what that did, a `PrefabUpdate` (an editor with an undo history
  clears it, or does not undo past it, as for any change that came from a file). When the session's world holds updates (`HoldPrefabUpdates`) it is left pending for the tool to apply, and `Save`
  returns null. A prefab nested in another changes in the stage's world only when `ApplyPrefabUpdates` is called on it, like any world; `Save` does it for what it wrote.
- **A stage whose file changed meanwhile** (an Apply from the scene wrote it, a hot reload read a new version, someone edited it) is refused by `Save`: it was made from the old file, and saving it
  would take back the change. `Save(overwrite: true)` writes it anyway; a tool offers that, or opens the prefab again.
- **Rules for a tool.** Close every stage before the session is replaced (the editor's Play disposes the session: a stage's world goes with it, and `Save` then throws `ObjectDisposedException`), or do
  not allow Play with a stage open. The stage's history is its own: it is not the scene's, and a prefab update of the stage's world (`PrefabsChanged` on `stage.World`) is a change from outside for it, as for the
  scene's. A stage is *edited*, not played: nothing in it runs.

A file reached by two spellings (`res://packages/core/prefabs/lamp.wprf` and the `mod://core/prefabs/lamp.wprf` the asset database gives the same file) is two library handles when it has a UID, so
open a prefab by the path an instance names it by (`world.PrefabOf(instance)`) or by its `uid://…`.

The `PrefabStageTests` (`Tests/Weft.Host.Tests`) and `PrefabContentsTests` (`Tests/Weft.Ecs.Tests`) cover all of this: ids, instances kept as instances, the session's instances following a save (also
those of an outer prefab), a failing or damaged write, a cycle, a read-only prefab, and the end of the session.

## Cooked builds

A shipped game holds its prefabs in its [packs](../packages/packs.md). `--pack --cooked` (after `--import`, which gives a prefab without a `uid` one) stores each `.wprf` as [cooked XML](../assets/import.md#cooked-xml) in place
of the text, at the same path, and a script or the game reads it exactly as it reads the file: `world:instantiate("mod://core/prefabs/crate.wprf")`, a scene that holds an instance, and a prefab that
holds another all take the text and the cooked form alike, with the same limits ([Limits](#limits)). The format has no parts that only exist in text: the tree of the document is what is stored, so
what an instance makes does not depend on how the file was written down. Nothing in a game needs the sources: the pack of the fixture game of the tests is run with its folder deleted.

The fixture game (`Tests/Fixtures/ShippedGame`) shows it: its scene holds an instance of a crate prefab, which holds a lid prefab, with an override of the lid's handle, and its script instantiates the crate
once more and leaves `user://prefab.txt`. The `ACookedGameInstantiatesPrefabsFromThePack` test (`Tests/Weft.Runtime.Tests`) imports it, packs it `--cooked`, checks that the packed prefabs start with
the magic of cooked XML (`WXMB`), deletes the sources and runs the game from the pack: it must leave the text the game left when it ran from its folder.

## Renaming a prefab

An instance names its prefab by a path and a UID (`res://prefabs/lamp.wprf|uid://…`), in a scene and in the prefab that holds it. Renaming or moving the file keeps the instances working in either way:

- **From a tool:** `AssetDatabase.Move(from, to)` moves the file, and rewrites the path in every scene and prefab that names it, in the instances of a scene and in the prefabs nested in other prefabs
  alike; the UID in each stays. A preview (`dryRun`) lists what would change. `AssetReferences.Find` lists the places that name a prefab (an instance is an `Entity` element, with a `prefab` attribute) before
  that.
- **By hand** (a file manager, a version control checkout): nothing is rewritten and nothing breaks. The path in the references is out of date, so they find the file by its UID, as for any asset
  ([where a UID lives](../assets/assets.md#where-a-uid-lives)); the next time the scene is saved, it writes the path the prefab has now.

A reference with a path and no UID follows only a rename that goes through `Move`. The `PrefabRenameTests` of `Tests/Weft.Ecs.Tests` cover both.

## Files

`.wprf` is an [authored asset](../assets/assets.md#where-a-uid-lives) (`AuthoredAssets.Extensions`): `--import` gives a file without a `uid` one by adding the attribute to its root, the asset database finds a
prefab by its UID, `--pack` stores it (`--cooked` as [cooked XML](../assets/import.md#cooked-xml), at the same path), and renaming or moving it keeps its UID (and what refers to it by `path|uid` still finds it).
