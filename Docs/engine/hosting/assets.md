# The asset database from C\#

Asset identity (paths and UIDs) from code. What a UID is and when it is made is in [Asset identity](../../manual/assets/assets.md).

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
