# Shipped game fixture

A tiny game for CI: the NativeAOT runtime runs it from its folder, packs it, runs it from the pack, and runs it again with the Slang compiler deleted (a shipped game never loads it). The `aot` jobs also export it (`--export --cooked`, encrypted with a public test key) and run the export headless from another folder, with the key out of the environment and the mod installed in the user folder ([Testing an export](../../../Docs/manual/export/index.md#testing-an-export)). It uses what a shipped game uses: Luau,
a RmlUi document with a script and a data model, ImGui, the shaders, a mod. It is a *test* fixture, not a sample: samples (`Samples/`) are demos that people run by hand and CI never runs them.

`game.wgam` is the game's manifest (name, version 1.0.0, the icon `icon.png`, the window): it sets the folder of the player's files and the game version that the mod's `gameVersion="^1.0"` is checked against.

The base package also has a scene (`scenes/start.wscn`: a camera with a child, an instance of a prefab, and a UID) and a definition file (`data/crates.xml`, listed in its `mod.wmod` as a `Content` folder). `--pack --cooked` stores both as binary XML at
the same paths, and `main.luau` reads them with `world:load_scene_file`, `defs` and `xml.load`, which take the text and the cooked form alike.

The prefabs (`prefabs/crate.wprf`, which holds `prefabs/lid.wprf`, each with a UID of its own so that an import changes nothing) are cooked too. The scene's instance (`stack`) overrides the position of the lid's handle, and `main.luau` instantiates the crate once more with `world:instantiate("mod://core/prefabs/crate.wprf")`.

Three characters (`models/`, one skeleton with the joints in another order in each file) stand in `scenes/characters.wscn`, and the walk of `anims/walk.glb`, a file with no mesh, moves all of them: by the `Animator` of the scene, by
`animation:play` with the file's UID and by an animation graph that the scene names (`anims/walk.wagh`): it goes from standing to walking when the script sets a flag and a trigger, and its walk is in another graph (`anims/legs.wagh`). The squire holds a cap by a joint, which a script gives it, and the knight has a hat in the scene, on a socket of the skeleton
`models/people.wskl`, which the import settings of both name (the one by path and UID, the other by UID alone).

Each run leaves `user://ran.txt` (the base package), `user://scene.txt` and `user://def.txt` (what it read from the scene and the definition), `user://prefab.txt` (what its prefab instances made), `user://animation.txt` (written when the walk has got to its end on the characters, as an action over what they do too), `user://held.txt` (the cap is where the head is), `user://moved.txt` (the clip moved the squire as far as it goes) and, once the game was imported, `user://socket.txt` (the hat is on its socket), `user://document.txt` (its document's script) and `user://moddata/patcher/ran.txt` (the mod) behind, which CI checks. The
`ACookedGameLoadsItsSceneAndDefsFromThePack` test (`Tests/Weft.Runtime.Tests`) imports the fixture, packs it with `--cooked` and an encryption key, deletes the sources and runs it from the pack; `ACookedGameInstantiatesPrefabsFromThePack` does the same for the prefabs and checks that the packed prefab files start with the magic of cooked XML.
