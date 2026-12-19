# Asset identity: paths and UIDs

An asset is named by its **path** (`res://models/car.glb`), which people can read, and has a **UID** (`uid://4k2m9x7q1w3ze`), which stays the same when the file is renamed or moved. A reference holds both, so
that a path which no longer leads to a file can be followed by its UID to where the file went.

```
res://models/car.glb|uid://4k2m9x7q1w3ze
```

The path is tried first and wins while its file exists. When it does not, the UID finds the file (and the engine logs that the reference is out of date, so that whoever saves the document that holds it
writes the new path).

## The values

`AssetUid` and `AssetRef` are in `Weft.Core.Assets`.

- **`AssetUid`** is 64 random bits, never zero (zero is `AssetUid.None`, "no UID"). Its text is `uid://` and 13 characters of lower-case Crockford base32 (`0-9 a-h j k m n p-t v-z`, no `i l o u`): `uid://[0-9a-hjkmnp-tv-z]{13}`.
  Parsing ignores case and refuses anything else, including all zeros.
- **`AssetRef`** is a path and a UID. Its text is `path|uid://…`; a path alone and `uid://…` alone are valid too. A `|` cannot be part of a path, so the text splits without doubt, and a reference moves through
  an XML attribute or a Luau string as one value: a patch that replaces the path replaces the UID with it.

## Where a UID lives

| Asset | UID in | Example |
| --- | --- | --- |
| An imported file (`.glb`, `.png`, `.slang`…) | the `uid` attribute of its [`<asset>.wimp`](import.md#settings) | `<Import uid="uid://4k2m9x7q1w3ze" srgb="false"/>` |
| An authored file (`.wscn`, `.wprf`, `.wmat`, `.wdat`, `.wcur`, `.wloc`, `.wfnt`, `.wphy`, `.vshd`, `.wagh`) | the `uid` attribute of the document's root | `<Scene version="1" uid="uid://…">`, `<Prefab version="1" uid="uid://…" nextId="4">`, `<Material version="1" uid="uid://…" shader="…">` |
| A file an import makes beside an artifact (a model's texture, `imported/models/car.glb/0.wtex`) | the `UID` field in the header of the [common container](formats.md#the-common-binary-container), copied from the `<SubAsset>` of the source's sidecar | `<SubAsset name="texture/albedo" uid="uid://…"/>` in `car.glb.wimp` |
| The whole project | `imported/assets.xml`, a list written by the import | `<Asset uid="uid://…" path="res://models/car.glb"/>` |

`AuthoredAssets.Extensions` lists the authored kinds: [scenes](scenes.md), [prefabs](prefabs.md), [materials](formats.md#wmat-material), [data records](formats.md#wdat-data-record), [curves](formats.md#wcur-curve), [string tables](formats.md#wloc-string-table), [font families](formats.md#wfnt-font-family), [physics materials](formats.md#wphy-physics-material), [visual shaders and animation graphs](formats.md#vshd-and-wagh-node-graphs). The sidecar and the document are the truth; `assets.xml` is a copy that makes lookups fast. It is rewritten by every import (only when its text changes),
sorted by path, and a pack carries it, so a shipped game finds a UID without scanning. The paths in it are written as the folder looked when it was imported (`res://…`); a package that was imported on its
own and is mounted at `mod://id/` is read with its paths under `mod://id/`. In a `--pack --cooked` pack the list is [cooked XML](import.md#cooked-xml) and is the only record of the imported assets' UIDs
(their sidecars and sources are left out), so `AssetDatabase` believes a cooked list without looking for the files.

A **sub-asset** (a model's texture) has no sidecar of its own: its UID is minted with the others in its source's sidecar, written into the header of its file, and listed in `assets.xml` with the path of the file.
`AssetDatabase.UidOf` reads such a header, `PathOf` finds the file by the list and, when the list is out of date (the file moved), by looking at the files of the `imported/` folders that are not the artifact
of a source and are textures (hidden folders such as the export cache are not looked at, and neither is a cooked root: its list is believed, since reading every texture of a pack to find a UID that is not there would cost
what a game cannot afford); two of them with one UID are a duplicate like two sidecars with one.

## Kinds of files

Which extension is which kind of file is written once, in the table `AssetFormats` (`Weft.Content`); everything that needs an extension or a magic reads it: the importers, the [hot reload](hot-reload.md), the editor's asset lists and file dialogs, the [packer](packs.md) and the move and reference search of this page. A row (`AssetFormat`) has the extension (one extension is one format, found without regard to case), a **kind**, a label, and for an XML format the name of its root element, the newest `version` the engine reads and its embedded schema; for a binary format its four-byte magic; and what a cooked pack does with it.

| Kind | What it is | Rows today |
| --- | --- | --- |
| `Authored` | XML written by people and tools, its own source: the UID is in its root, no sidecar; cooked to binary XML in a cooked pack | `.wscn`, `.wprf`, `.wmat`, `.wdat`, `.wcur`, `.wloc`, `.wfnt`, `.wphy`, `.vshd`, `.wagh` |
| `Manifest` | read from where it is, by name; not an asset | `.wgam`, `.wmod` |
| `Sidecar` | the import settings and the UID of the source beside it | `.wimp` |
| `Source` | made by other tools; an importer makes an artifact of it | `.glb`, `.gltf` (and `.bin`, which a `.gltf` reads), `.png`, `.jpg`, `.jpeg`, `.ktx2`, `.hdr` (an [environment map](../graphics/sky-and-ibl.md#environment-maps)), `.slang` |
| `Imported` | what an importer makes, in `imported/` | `.wmdl`, `.wshd`, `.wtex` |
| `Pack` | a pack | `.wpak` |
| `Cooked` | XML cooked into a tree; it keeps the extension of its source, so it has none | the magic `WXMB` |
| `Plain` | a format everyone knows that the engine reads as it is | `.luau`, `.xml`, `.wav`, `.ogg`, `.flac`, `.mp3`, `.ttf`, `.otf`, `.rml`, `.rcss` |

From C#: `AssetFormats.Find(path)` is the row of a file by its last extension (`x.glb.wimp` is a sidecar), `AssetFormats.IsAuthored(path)`, `AssetFormats.ImportedArtifacts`, `AssetFormats.FindMagic(bytes)`, and `AssetFormats.Register` adds a row (a refused row, such as an extension another row has, changes nothing). `AuthoredAssets.Extensions` and `AuthoredAssets.IsAuthored` are these for the authored kind.

`AuthoredDocument.Read(bytes, format, origin)` reads an authored file, text or cooked, and checks what every authored format shares: the root element is the format's (a format whose `RootVaries`, the `.wdat` data record, has the name of a type its package's schemas declare, and checks that itself), the `version` is a number the engine reads (a missing one is accepted), and, when a schema is given, the document matches it. It returns the tree, the version and the UID. Scenes and prefabs are read through it; what is particular to a format (a prefab has exactly one root entity) is checked by the code that owns the format.

## When a UID is made

- **`Weft.Runtime --import`** (`AssetImporter.Run`) gives a UID to every imported file that has none, by creating or editing its `.wimp`, and to every authored file that has none, by adding the attribute to its root.
  Only those two attributes are written: comments, indentation, quote style, line endings and a byte order mark in the file stay as they were, and an attribute that is already there is never changed.
  The editor's single-asset `Reimport` does the same for its asset.
- **Never at run time, except when a scene is saved.** A game, a mod, a pack or a read-only folder is never written to by the engine. Their assets without a UID simply have none, and a reference to them is by path.
- A file that is not XML (a damaged document) has nowhere to hold a UID and is left alone.

Something that rewrites a `.wimp` (a settings panel) must keep the UID: `ImportSidecar.SetUid(newText, ImportSidecar.ReadUid(oldText))`. Likewise `AuthoredAssets.SetUid` for a document that is saved
over an existing one. `World.SaveSceneFile` does this for scenes: it mints a UID for a new file and keeps the one an existing file has (see [scene files](scenes.md#scene-files-and-their-uid)), and a scene that is saved
from the editor is therefore an authored asset with a UID from its first save, without waiting for an import.

### The UID does not change the import key

An artifact is imported again when its [key](import.md#when-something-is-imported-again) changes, and the key hashes the text of the `.wimp`. A UID is written into that text after the first import, so the key
is made from `ImportSettings.KeyText(text)`: the same text without what the importer writes there: the root's `uid`, `version` and `sourceHash` attributes and the `<SubAsset>` elements (a sidecar that holds only those counts as no sidecar). Minting or changing a UID therefore imports nothing again, and
the keys made before UIDs existed are still valid. Changing a real setting still imports the asset again.

## Moves, deleted sidecars and copies

- **Rename or move** an asset **together with its `.wimp`**: the UID goes with it, and every reference that has it still finds the file (`AssetDatabase.Resolve`).
- **Move without the sidecar:** the file is a new asset with a new UID, and references to the old UID cannot follow. The import says so in the log when UIDs disappeared in a run that made new ones.
- **Delete the sidecar** (and leave the file): the next import makes it again with the **same** UID, from `assets.xml`.
- **Copy an asset with its sidecar:** two files now have one UID. The import keeps the UID on the original (the path `assets.xml` recorded for it, or the first path in order when there is no record) and gives
  the others a new one, and lists them in `ImportReport.Reassigned`. A copy made on a root that cannot be written to keeps the shared UID with a warning; the UID then names the original. The copy's `<SubAsset>` UIDs are renewed too, so that no two files share one.

## From C#

```csharp
var assets = new AssetDatabase(files);        // or new ContentLoader(files).Assets
assets.Roots.Add("mod://cool/");               // res:// is the default; add each mounted package, in load order

AssetRef car = assets.RefOf("res://models/car.glb");          // path and UID
string? where = assets.Resolve(car);                           // the path if the file is there, else wherever the UID's file is, else null
string path = assets.ResolvePath("uid://4k2m9x7q1w3ze");      // a uid:// becomes a path; a path is returned as it is; an unknown uid is a ContentException
AssetUid uid = assets.UidOf("res://textures/ground.png");
```

- The database reads the files and never writes. To find a UID it reads each root's `imported/assets.xml`, checks that the file it names is still there and still has that UID, and otherwise scans the files of its roots
  once. It remembers what it read until `Refresh()` (`ContentLoader.Refresh()` calls it, after an import).
- When two files have the same UID, the one `assets.xml` names wins, or else the first root in the list (load order, for mods), and `Duplicates` lists the group. The files are the sidecars, the authored documents and the sub-asset files in `imported/`.
- **Package paths:** a package under `res://packages/<id>/` (or `res://dev_mods/<id>/`) is also `mod://<id>/`. If `mod://<id>/` is one of the roots, `PathOf` answers with the `mod://` address, the one the rest
  of the engine uses, and the scan does not count the files twice.
- `ContentLoader.ResolveAssetPath(text)` is what a loader that takes "a path or a `uid://`" calls first.

## Renaming and moving assets (for tools)

An editor that renames or moves an asset has two jobs: move the file with its identity, and make the documents that name it say the new path. A reference that carries a UID keeps working
without the second job (the UID finds the file, and the engine logs that the path is out of date), but a path-only reference does not, and out-of-date paths are noise. `AssetDatabase.Move` does both;
`AssetReferences` has the pieces.

```csharp
MoveReport preview = assets.Move("res://models/car.glb", "res://vehicles/truck.glb", defFolders: ["res://data"], dryRun: true);
MoveReport done    = assets.Move("res://models/car.glb", "res://vehicles/truck.glb", defFolders: ["res://data"]);

IReadOnlyList<AssetReferenceSite> uses = AssetReferences.Find(assets, assets.RefOf("res://models/car.glb"), ["res://data"], includeScripts: true);
RewriteReport report = AssetReferences.Rewrite(assets, "res://models/car.glb", "res://vehicles/truck.glb", ["res://data"], dryRun: true);
```

### What is searched

- **Documents:** every authored file (`AuthoredAssets.Extensions`: scenes and prefabs) in the roots of the database, and every `.xml` file under the `defFolders` you name (definitions). Sidecars (`.wimp`) hold settings,
  not references, and are not searched; they move with their asset.
- **References:** an attribute whose whole text is an [`AssetRef`](#the-values). Text inside elements is not rewritten (it is reported, see below).
- **What counts as the asset:** an attribute whose path is the asset's path, or whose UID is the asset's UID and whose path does not lead to some *other* existing file. The second condition is the rule
  of `Resolve` (the path wins while its file is there): a reference that carries the UID of a file and the path of its copy means the copy, and renaming the original must not touch it. When a UID is on two
  files (a copy that was not imported yet), the engine resolves it to the one `PathOf` names; renaming the *other* file does not take a stale-path reference with that UID, only the references that spell its own path.
- **Package files:** the two addresses of a package file, `res://packages/id/x` and `mod://id/x`, are the same path, and a rewritten reference keeps the form it was written in. A `mod://id/x` is searched
  and rewritten as both `res://packages/id/x` and `res://dev_mods/id/x` (the mount does not say which folder backs it): if the same id exists in both folders, their references are treated alike.
- **Scripts:** with `includeScripts` (always, in `Rewrite` and `Move`) the `.luau` files that spell the old path (or, in `Find`, the UID) are listed with an empty `Attribute`. They are **reported and never rewritten**: a
  string in code may be built, compared or logged. A `uid://` in a script follows the file and is not reported by `Rewrite`. The search is linear in the size of the script, and at most 10,000 mentions are listed per script (for all the files of a `MoveMany` together).
- **Paths that are not attribute references:** `RewriteReport.Unrewritable` lists, and `Move` adds a warning for each, the places that name the old path and are **not rewritten**: `<EntryScene path>` and `<Icon path>`
  in `game.wgam`, `<Script path>` in a package's `mod.wmod` (relative paths there; the site's value is the full path), and the text inside an element of a document (`<Model>res://models/car.glb</Model>`; `Attribute` is
  empty). Edit them by hand; they break if the file moves. A path in a `.rml` or `.rcss` file is not looked at.

### What is written

`Rewrite` changes the path part of each matching reference and nothing else. It edits the **text** of the file, so comments, indentation, quote style, line endings, a byte order mark and the order of
every other attribute stay exactly as they were (a scene is under version control, and a diff of a rename should show the renamed paths). Everything from the `|` on stays character for character: a UID written
in capitals is still in capitals. The UID is never changed; a UID alone has nothing to rewrite and
is listed in `Unchanged`, as is a reference that already says the new path. It may be called before the file moves or after (the UID is read from whichever path has the file). A scene that is a **symbolic
link** is written through: the file it leads to is rewritten and the link stays. A file with several **hard links** is replaced by a new file, and the other names keep the old text.

Each edit is checked twice: before it, the attributes found in the text must be the attributes of the parsed document, in the same order with the same names, and a value to change must decode to what the
parse says; after it, the new text is parsed again and must be the old document with only the chosen values changed (same elements, text and attributes). A file that fails a check is skipped.

Every file is written the same way (`DirectorySource`): the new bytes go to a hidden file beside it with a unique name, are flushed to the disk, and are then renamed over the file, so a crash or a full disk leaves
the old file whole and never an empty one. The file keeps its permissions.

### All or nothing

1. Every new text is made and checked in memory first. Nothing is written if the request is wrong: the same path, a missing file, both paths existing, a folder as either path, and for `Move` a target inside the source or inside
   a file, `game.wgam` and `mod.wmod`, and a package's own `imported/`. A rename that only changes the case of a name on a file system that ignores case is refused with that explanation (paths are compared with their case: do it in two steps).
2. Files that cannot be used are **skipped with a reason** in `RewriteReport.Skipped`, never half-written: unreadable, larger than `AssetReferences.MaxDocumentBytes` (64 MB), naming the asset more than
   `AssetReferences.MaxReferencesPerDocument` (100,000) times, over the memory a rewrite may take (`MaxPlannedBytes`, 256 MB for the old and the new text of all the documents; a list of several files over it is refused as a whole, see [Move](#move)), not valid UTF-8 (the text is
   written back, so a replaced byte would be damage; a file that cannot be read as UTF-8 and does not name the asset is no concern), not well-formed XML or with a document type, a cooked document (rewritten from its edited
   source instead), and anything in a read-only root such as a pack or a mod (its references are found, and not rewritten; their UIDs still find the asset).
3. **A skipped document that could have been written refuses the rename.** Its references to the asset would break silently, so `Rewrite` and `Move` throw a `ContentException` before any write or move (a
   `dryRun` does not throw: its `Skipped` list is what to show the user, with `SkippedDocument.Blocking` true for these). Pass `allowSkipped: true` to go on after the user agreed. Documents in read-only roots never
   block: nothing could have rewritten them.
4. Before the first write every file is read again and must be what the plan was made from: a scene the editor saved in between stops the rename, with nothing written. Then the files are written one by one,
   each checked again just before its own write (the editor can save while the earlier ones are being written). If a check fails or a write fails, **whatever the exception**, the ones already written get their old
   bytes back, but only a file that still holds what was written: one saved since is left as the person saved it and named in the error (`saved since, left as it is`), never overwritten with older text. A file that
   cannot be put back is named in the error.
5. `dryRun: true` runs all of it except the writes and returns the same report with `Applied` false: use it for a confirmation dialog.
6. Everything that can go wrong before the first write (a folder that cannot be listed or that is deleted during the scan, a file that cannot be opened, a source of your own that throws) comes out of `Find`,
   `Rewrite` and `Move` as a `ContentException` that says nothing was changed; only a null argument is an `ArgumentNullException`. Listing the project is bounded (24 folders deep, 100,000 folders), so a link that
   leads back to a folder above it ends in an error, not in a tree without end.

### Move

`AssetDatabase.Move(from, to)` is for a file in the game folder (`res://`; a pack or a mod is read-only). It refuses a folder (move the files in it), a `.wimp` (it follows its asset), the
`imported/` cache (also a package's own) and hidden folders, `game.wgam` and `mod.wmod`, and a target that exists. Then, in this order:

1. everything that can be checked is checked and every new text is made, before anything is written;
2. the references in the documents are rewritten;
3. the files move: the asset, its `.wimp` (so the UID goes with it) and the files the import made beside the artifact (a model's textures, `imported/models/car.glb/0.wtex`, which move to the folder of the new name);
4. the import data, a cache, is brought up to date: the artifact moves to the name the importer would give it, and `imported/index.xml` and `imported/assets.xml` say the new paths.

A document that names one of the files of the import (a texture) by its path is rewritten like one that names the asset: those files are targets of the same plan. The **artifact** (`imported/models/car.glb.wmdl`) is not a
target: nothing names it by path, and a document that did would not be rewritten and would find it missing when step 4 moved it. Step 3 is all or nothing, and step 4 is not: the import data is a cache, so if it
cannot be updated that is a warning (naming the asset, or the file that could not be written) and the next import repairs it. The artifact stays valid, because the import key does not depend on the path: nothing imports
again (call `AssetImporter.Reimport` if you want to be sure). `MoveReport.Warnings` also says when another asset reads the moved one by path (a glTF's image), or the moved asset reads others by relative path and
changed folder (not when they move together and keep their places to each other): those imports can fail until their files are updated; and one line for each place in `RewriteReport.Unrewritable`, naming the file that
moved. The paths in a report are the paths the documents had before the move: a scene that moved itself is listed by its old path.

**Many at once.** `AssetDatabase.MoveMany(moves)` is `Move` for several files, and `Move` is `MoveMany` of one. The documents are searched once for all of them (each scene, prefab, definition file and script is read
once, not once per file, and each attribute is looked up in a table of the old and new paths and the UIDs, not compared with each file), each document is rewritten once with every reference it holds, and the files move.
`imported/index.xml` and `imported/assets.xml` are read and written once for the whole list. The cost is one read of the game and a lookup for each reference, not a search per file.

What is checked before anything changes, each with a message that says what to do: the requests that `Move` refuses, the same file or the same new path twice, two new paths that differ only by case (refused on purpose,
also on a file system that tells them apart, because git on Windows and macOS cannot keep two files whose names differ only by case), a new path
that is an old path of another file of the list (a chain, a swap), a new path inside another new path (a file that would also be a folder), two files with the same UID (copies that were not imported yet: which of them a
reference means changes as they move, so they are moved one after the other), two files of the list that are spelled the same way somewhere (`res://dev_mods/p/x` and `res://packages/p/x` are both `mod://p/x`), and a plan of
the documents that would take more memory than `AssetReferences.MaxPlannedBytes` (one budget for the whole list: move fewer files at once). A document that cannot be used (not well-formed, not UTF-8, too big, cooked) refuses
the move unless `allowSkipped` says go on, as for one file. The limit on the references one document may hold (`MaxReferencesPerDocument`) is for each file, as it is when they are moved one by one.

For references whose path and UID agree, within those limits, **the text of every document is what the same moves made one after the other would give**, each one seeing the files as the earlier ones left them: the rule that a
UID is the file only when the path in the reference does not lead to another existing file looks at the files as they are after the earlier moves, including the artifact and the `.wimp`. Two hundred generated games with
overlapping spellings, stale paths, the path of one file with the UID of another, a package file's two addresses, capitals, byte order marks and Windows line ends are compared in the tests.

**When a file cannot move.** Step 3 is all or nothing for the whole list: the files that moved are moved back, the last first, **every one is tried whatever the others do**, the documents are written as they were and the
folders the move made are removed again. If one of them cannot be moved back, the exception says which files are at their new paths and which could not be put back; the documents are then corrected to name every file where
it is (the ones back at their old paths by their old path, the others by their new one), or, if that fails too, the exception says so. An asset and its `.wimp` go back **together or not at all**: if either of them
cannot return, both stay at their new paths and the exception names both (if the `.wimp` had gone back already it is moved forward again; should that fail too, the exception says that the `.wimp` is at its old path and the same
call finishes the move). A file that the move replaces (a file of an earlier import at the new path of a texture or of the artifact) is not deleted first: it is put aside under a hidden temporary name in its folder, deleted
when everything has moved, and put back when something fails (if it cannot be, or its place is taken by a file that could not go back, the exception names where it is). In every case no document names a file that is
not there, except when the exception says that the documents could not be corrected, or the process died.

**Only failures that are caught are put back.** There is no journal: a process that dies (a crash, a power cut, a kill) after the documents were written and before every file has moved cannot put anything back. Until the same
call is run again, the documents name the new paths of files that may still be at their old ones, and a reference that has only a path to such a file is wrong (a reference with a UID still resolves). Running the same call again
finishes the move from any step; see below. The tests stop the move after the documents were written, after each file and before the import data, and finish it by the same call each time.

**Running the same `MoveMany` (or `Move`) again finishes it.** A file that is gone from its old path and is at the new one is an asset already moved, whatever is left of it (its `.wimp`, its import data, the files of its
import): what is left is moved and the import data is brought up to date, and the pairs that are done have nothing to do. So the same call finishes a list that was cut short by a failed undo, by a process that died, or
half way through a folder (the editor builds the list of a folder from the files in it). The editor's rename does the same when it finds the file already at the new path and its settings left at the old one. A request for a file
that is neither at the old path nor at the new one is a mistake and is refused.

A file at the new path is taken for the asset that moved only when nothing says otherwise. Where something records who the asset was, the file must be that asset: the UID in the `.wimp` left at the old path, or else the UID the
list `imported/assets.xml` has for the old path, must be the UID of the file at the new path (its header, or its own `.wimp`). Otherwise it is somebody else's file and the move is refused before anything is written, with a
message that names both UIDs. What cannot be told apart is a file that has no UID of its own, at the new path of an asset that has nothing recorded: nothing stores the bytes of a source file, so it is taken for the moved one.

## From Luau

Everything that loads an asset by path takes a `uid://` as well: `models:load("uid://4k2m9x7q1w3ze")` gives the same id as `models:load("res://models/car.glb")` when that UID names that file, and it follows the file
if it was moved. A `uid://` that no file has is an error. The global `assets` (`AssetLibrary`) is for asking about identity:

```lua
assets:uid_of("res://models/car.glb")            -- "uid://4k2m9x7q1w3ze", or nil when the file does not exist or has none
assets:ref_of("res://models/car.glb")            -- "res://models/car.glb|uid://4k2m9x7q1w3ze": what to store to find it again
assets:resolve("uid://4k2m9x7q1w3ze")            -- "res://models/car.glb"
assets:resolve("res://old/car.glb|uid://4k2m9x7q1w3ze")  -- the path if its file is there, otherwise where the UID's file is; nil if neither
```

```lua
local goblin = assets:load_data("res://packages/core/data/goblin.wdat")   -- a table: goblin.name, goblin.health, goblin.Drop[1].item
local same = assets:load_data("uid://4k2m9x7q1w3ze")                      -- a uid or a reference works as well
local ok, err = pcall(assets.load_data, assets, "res://data/broken.wdat") -- an error names the file and the line
```

`load_data` reads a [typed data asset](formats.md#wdat-data-record) (`.wdat`) and returns its record as a **new** table each time (change it freely): numbers are numbers, `xs:boolean` fields booleans, text and
`xs:assetref` fields (an [asset reference](#the-values) to give to `resolve` or a loader) strings, `xs:vector3` fields `vector`s, child elements that may repeat lists, and nested elements tables, with the
defaults of the schema for what the file leaves out. The file is checked against the schemas of the packages that load every time it is read, so it follows a schema that is edited while the game runs with `--watch`. It raises an error when the
file does not exist, is not a `.wdat`, is of a type no schema declares or is not a record, or does not match its schema; the message has the path and line.

```lua
local ease = assets:load_curve("res://packages/core/curves/pulse.wcur")   -- a Curve: ease:evaluate(0.25), ease.start_time, ease.end_time, ease.key_count
tween.value(0, 100, 1, function(v) bar.width = v end, { ease = ease })    -- the curve as the easing of a tween
```

`load_curve` reads a [curve asset](formats.md#wcur-curve) (`.wcur`) and returns a `Curve` object: `curve:evaluate(t)` is its value at time `t` (between the keys by their interpolation, outside them by the curve's wrap
modes, always a finite number), and `tween` takes one as its `ease` option ([Tweens](../scripting/tweens.md#a-curve-as-the-easing)). A path, a `uid://` or a reference works as for `load_data`. The file is read at
every call, so a curve that was edited shows at the next load; a script that evaluates a curve often keeps the object. It raises an error when the file does not exist, is not a `.wcur` or breaks a rule of the
format (the message has the path and the line).

```lua
local fr = assets:load_strings("res://packages/core/text/fr.wloc")   -- { ["menu.play"] = "Jouer", ["inventory.coins"] = "{count} pièces", ... }
print(fr["menu.play"])
```

`load_strings` reads a [string table](formats.md#wloc-string-table) (`.wloc`) and returns a new table of its texts by id, as the file writes them: the placeholders (`{count}`) are still in them, and an entry with plural forms
has its `other` form. It is the one file as it is, not the language's strings merged over the packages (that is `StringTables`, which the game's text lookup will use), and it is for tools and tests until `tr()` exists.
A path, a `uid://` or a reference works as for `load_data`; the file is read at every call. It raises an error when the file does not exist, is not a `.wloc` or breaks a rule of the format (the message has the path
and the line).

```lua
local ice = assets:load_physics_material("res://packages/core/physics/ice.wphy")   -- friction, restitution, density, surface
local desc = BodyDesc.new()
desc.material = ice
```

`load_physics_material` reads a [physics material](formats.md#wphy-physics-material) (`.wphy`) with its parents laid under it and returns a `PhysicsMaterial` object (`friction`, `restitution`, `density`, `surface`); a `BodyDesc`
takes it as `material` ([Physics](../physics/physics.md#physics-materials)). A path, a `uid://` or a reference works as for `load_data`; the file and its parents are read at every call. It raises an error when the file
does not exist, is not a `.wphy`, or breaks a rule of the format or of its chain of parents (the message has the path).

`resolve` takes a path, a `uid://` or a `path|uid://…` reference and returns a path or nil; text that is none of these is an error. The UIDs are looked for under `res://` and in each package that loads, in load order.
`ModelRenderer.Model` is a number in scripts (`models:load`'s id) and is saved in scenes as such a reference: see [asset fields](../core/ecs.md#asset-fields).

A game cooked with `--pack --cooked` has the artifacts of its imported assets and not their sources. A path that names an imported source still resolves (the pack's index says it was imported), and
`models:load` accepts it, so scenes and scripts written with source paths run the same shipped.

## In the editor

The editor's asset browser renames and moves assets through `AssetDatabase.Move` with a preview of every reference that changes: see [Renaming and moving](../tools/editor.md#renaming-and-moving).

The editor's inspector shows an asset field by the file it names and lets you pick another from a list of the game's files of that kind, or drop one on it: see [Asset fields](../tools/editor.md#asset-fields). What that depends on here:

- A field is saved as the reference of the file the picker chose, `path|uid`, with the UID the file has at that moment (none for a file that has not been imported: the path alone is saved, and the next import gives the file its UID).
- The list is made from the files of `AssetDatabase.Roots` (`res://` first, then the packages in load order), by extension (`AssetKinds`, in `Weft.Host.Editing`: `model`, `texture`, `scene`, and what a package registers), leaving out `imported/`, hidden names and sidecars.
- A reference is **found** when its path has a file, **moved** when only its UID leads to one (the editor says where, and a save writes the new path), and **missing** when neither does: such a field is drawn in red with the text it was written as.
- A scene that named a file that did not load keeps that text (`World.UnresolvedAssetOf`) and writes it back on save, so that the reference works again when the file does. An editor that replaces the field drops the text with `World.SetUnresolvedAsset(entity, component, field, null)`.

## Tests

`Tests/Weft.Core.Tests/AssetRefTests.cs` covers the text forms. `Tests/Weft.Content.Tests/AssetUidTests.cs` covers the UID in sidecars (made, kept, edited in place with comments, quotes, CRLF and a byte order mark), the key that ignores it
(nothing is imported again; a real setting still does), a deleted sidecar, copies and the file that moved with its UID, authored files, `assets.xml`, read-only roots, packages, and an asset that is renamed and
still resolves.

`Tests/Weft.Content.Tests/AssetReferencesTests.cs` covers finding and rewriting references (by path and by a stale path's UID, comments, quotes, CRLF and a byte order mark kept, similar paths left alone, packages, read-only
roots, hostile and cooked files, a writable document that was skipped, a failed write put back for any exception, a file saved since or in between, a file that cannot be put back, symbolic links, reading that goes
wrong, a script with 500,000 mentions, a UID on two files, a UID in capitals, `game.wgam`, `mod.wmod` and element text, previews) and `Move` (sidecar, artifact and lists, a model used by two scenes that still resolves through its UID,
refusals, a failed move put back, a move that cannot be undone and the same call finishing it, an interrupted one finished). `Tests/Weft.Content.Tests/FileSystemTests.cs` covers the durable write and the limits of a listing.

`Tests/Weft.Content.Tests/DataAssetTests.cs` covers typed data assets (`.wdat`: the schema of the type, the UID, references rewritten when an asset moves, the cooked pack and hostile documents) and
`Tests/Weft.Host.Tests/DataAssetScriptTests.cs` and `Tests/Luau/data.test.luau` `assets:load_data`.
`Tests/Weft.Content.Tests/CurveAssetTests.cs` covers curve assets (`.wcur`: the schema, the rules of the keys, the UID, moves, the cooked pack and hostile documents), `Tests/Weft.Core.Tests/CurveTests.cs` the evaluator, and
`Tests/Weft.Host.Tests/CurveAssetScriptTests.cs` and `Tests/Luau/curve.test.luau` `assets:load_curve` and a tween that eases with a curve.
`Tests/Weft.Content.Tests/StringTableTests.cs` covers string tables (`.wloc`: the schema, plural forms, placeholders, the UID, moves, the cooked pack, hostile documents) and their merge in package order with the fallback chain,
and `Tests/Weft.Host.Tests/StringTableScriptTests.cs` and `Tests/Luau/strings.test.luau` `assets:load_strings`.
`Tests/Weft.Content.Tests/FontFamilyAssetTests.cs` covers font families (`.wfnt`: the schema, faces and fallbacks, cycles and depth, the UID, moves of a family and of the font files it names, the cooked pack, hostile documents);
`Tests/Weft.UI.Tests/FontFamilyTests.cs` and `Tests/Weft.Host.Tests/FontFamilyScriptTests.cs` load them into the UI.
`Tests/Weft.Content.Tests/PhysicsMaterialAssetTests.cs` covers physics materials (`.wphy`: the schema and its ranges, parents, cycles and depth, the UID, moves, the cooked pack, hostile documents),
`Tests/Weft.Physics.Tests/PhysicsMaterialTests.cs` the bodies made with one, and `Tests/Weft.Host.Tests/PhysicsMaterialScriptTests.cs` and `Tests/Luau/physicsmaterial.test.luau` `assets:load_physics_material`.
`Tests/Weft.Content.Tests/GraphDocumentTests.cs` covers node graphs (`.vshd` and `.wagh`, one layout: the schema, each rule of validation, cycles, the writer's stable output, a fuzz of valid graphs, the UID, moves of an asset a `<Ref>` names and of a graph, the cooked pack, hostile documents); no script API reads a graph.

`Tests/Weft.Ecs.Tests/SceneAssetTests.cs` covers asset fields in scenes (saved as path and UID, loaded from either, a moved asset found through its UID, an unregistered type, the text of a reference that did not load read and forgotten), `Tests/Weft.Editor.Tests/AssetCatalogTests.cs` and `AssetPickerTests.cs` the editor's list and picker, `GamePackerTests` the path-only reference in a cooked pack,
`Tests/Weft.Rendering.Tests/ModelLibraryPathTests.cs` `uid://` in `ModelLibrary.Load`, and `RuntimeTests.AModelLoadsByUidAndASavedSceneFindsAModelThatWasMoved` the `assets` global and a scene saved by a script that loads after the model moved.
