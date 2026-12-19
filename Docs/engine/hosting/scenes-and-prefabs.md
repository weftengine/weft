# Scenes and prefabs from C\#

Saving and loading a world, and making prefab instances, from code. The formats and what a game can do with them are in [Scenes](../../manual/scenes/scenes.md) and [Prefabs](../../manual/scenes/prefabs.md).

## Scenes

```csharp
string text = world.SaveScene();                  // every user entity
string branch = world.SaveScene(crate);           // one entity and everything under it: a prefab, the clipboard
List<Entity> made = world.LoadScene(text);        // in file order, parents first
world.LoadScene(text, parent: holder);            // the scene's entities become children of holder

XmlNode document = world.SaveSceneDocument(world.Roots());   // the same as a tree, to patch or inspect
world.LoadScene(document);
```

`LoadScene` returns the entities it made, so a caller can move or select them. `SaveScene` and `LoadScene` read and write text; the editor and the host decide where it is kept.

## The order of siblings

`world.Children(parent)` and `world.Roots()` list entities in their order: the order they were made in (every `CreateEntity` takes the next place in a count that only goes up: an entity's id says nothing about it, because Flecs gives
the number of a deleted entity to the next one made), or the one `SetChildOrder` and `SetSiblingIndex` gave them. A scene writes its entities in that order and `LoadScene` makes them in the order of the document, so the order survives saving
and loading without being a field of the file. The place is kept in the `SiblingOrder` component, which scenes, the inspector and prefab overrides leave out, and which snapshots keep (an undo of a deletion brings an entity back in its place).

```csharp
world.SetSiblingIndex(lamp, 0);                    // first among its siblings; the others keep their order
world.GetSiblingIndex(lamp);                       // 0
world.SetChildOrder(parent, [b, a]);               // these first, in this order; the other children follow as they were (default parent: the top level)
world.SetParent(lamp, other);                      // an entity moved under another parent becomes its last child
```

An editor asks `world.IsOrderAllowed(parent, order)` before it gives the children of an entity an order: the entities of a prefab instance that come from its prefab (`IsPrefabMember`) must stay first and in the prefab's order, because the instance
is written as its prefab plus what was added, and the added entities follow the prefab's in the file. `Weft.Host.Editing.SiblingMoves` plans a move of entities (a parent and the child to go before) and refuses what the rules do not allow,
and `ChildOrderCommand` is the undoable step (see `EditorProject.Move` and `EditorProject.MoveSelection`).

## Prefabs

```csharp
Entity lamp = world.Instantiate("res://prefabs/lamp.wprf", parent);   // parent is optional
Entity same = world.Instantiate("uid://7h2k4m6p8q0rs");                   // the file that has that UID, wherever it moved to

world.PrefabOf(lamp);                  // "res://prefabs/lamp.wprf|uid://7h2k4m6p8q0rs"; null for an entity that is not an instance root
world.IsPrefabInstance(lamp);          // true
world.InstanceOf(world.Children(lamp)[0]);   // lamp: the instance an entity is part of, or none
world.IsPrefabMember(world.Children(lamp)[0]);   // true: part of an instance without being its root, so it cannot be moved under another parent

world.SavePrefabFile("res://prefabs/crate.wprf", crate);   // one entity and everything under it
```

- **`Instantiate`** takes a path, a `uid://…` or `path|uid://…` (the text form of an [`AssetRef`](../../manual/assets/assets.md)), or a handle (`world.Instantiate(uint prefab)`). It returns the root, and the entities under it are made
  in the order of the file, the prefabs inside it expanded. It reads without a game's per-mod confinement. Errors: a `uid://` no file has is a `ContentException`, a missing file a `FileNotFoundException`, a file
  that is not a prefab (another root, none or two roots, a bad or repeated id, a newer version, a root that is itself an instance of another prefab) or that would make more than `world.MaxLoadEntities` entities a
  `FormatException`, and a world without `Files` an `InvalidOperationException`. Nothing is made when it fails.
- **`SavePrefabFile(path, root)`** writes the entity and everything below it. The path must end in `.wprf`. The file keeps its UID (a new one gets a new UID), the ids are kept as above, and an Entity
  field that points at something outside what is saved is left out. An instance of another prefab inside the tree is written as one element with its [overrides](../../manual/scenes/prefabs.md#how-overrides-are-stored), numbered in this
  file; the root is written as an ordinary entity even when it is an instance (a prefab saved from an instance of itself holds its entities). A tree that holds an instance of the file being written, directly or
  through another prefab (a file that is not there yet counts by the path it will have), is an `InvalidOperationException`, and nothing is written. A path that is not in a writable source is an `UnauthorizedAccessException`.

### The library

`world.Prefabs` is a `PrefabLibrary`: one number per prefab file, the same for a path, a `uid://…` or both. It is made when first asked for from the world's `Files` and `Assets`; a host that runs
several worlds hands them one library, so their numbers agree. `Load(pathOrRef)` gives the handle; `RefOf`, `PathOf` and `Document` go back from it, and a prefab is read from its file once.
A reference that names no file still gets a handle, which keeps its text (and is that file's handle once the file exists), so an instance of a prefab that is missing keeps what it was made from.
The handle is only meaningful in the run that made it: scenes and snapshots hold the reference (the field's `[Property(Asset = "prefab")]` is saved through the world's `prefab` asset type).
