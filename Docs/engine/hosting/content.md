# Manifests, hot reload, packs and export from C\#

The game folder side of a program: reading `game.wgam`, watching files, packing and exporting. What each does is in [The game manifest](../../manual/packages/game-manifest.md), [Hot reload](../../manual/running/hot-reload.md), [Packs](../../manual/packages/packs.md) and [Exporting a game](../../manual/export/index.md).

## The game manifest

```csharp
GameManifest? game = GameManifest.Load(folder, out IReadOnlyList<string> problems);   // null and no problems when there is no file
GameManifest.TryParse(text, "game.wgam", out GameManifest? parsed, out problems);       // problems are "file:line: ..." and the manifest is null when there are any
string folder = game!.UserDirectory();                                                  // the player's folder
string xml = game.ToXml();                                                              // every value written out, so that reading it again gives the same manifest
ScriptSession.StartGame(new GameStart { Folder = folder, RealAudio = true });           // reads game.wgam itself
```

`GameManifest.SanitizeFileName` is the rule that makes a name a folder name on every platform.

## Hot reload

```csharp
using var reloader = new HotReloader(files, vm, packages);        // watches every folder behind the mounts
reloader.AssetsChanged += paths => { /* load the assets again */ };
reloader.DocumentsChanged += paths => { /* scenes and prefabs: world.Prefabs.Reload(path) for each .wprf, then world.ApplyPrefabUpdates() */ };

// each frame, on the thread that owns the VM:
ReloadReport report = reloader.Poll();        // modules, DefsReloaded, assets, shaders, documents, NeedsRestart, Failures
```

`VfsWatcher` is the part that notices changes: it reports **virtual paths** (a file in `res://packages/core` is also `mod://core/…`, and both are reported), waits until a path has been quiet
for 150 ms (saving a file is usually several events) and gives each path once. A new folder is scanned, because the operating system starts watching it a moment after it exists.

## Packs

`Weft.Runtime --pack` is a thin command over `GamePacker` in `Weft.Content.Packs`, which an export or a tool calls directly:

```csharp
PackReport report = GamePacker.Pack(new PackRequest
{
    Folder = "Content",                   // the game folder: it is res://
    Output = "build/data/game.wpak",      // the first part; more are game_001.wpak…
    Cooked = true,                        // artifacts instead of sources, cooked documents and GPU textures (needs an import first)
    TextureProfile = TextureProfile.Desktop,   // the form of the textures: what the platform's GPUs sample (an export takes it from the target)
    TextureCache = null,                  // where the cooked textures are kept between packs; null is imported/.cooked in the folder, a relative path is relative to it
    AllowNothingImported = true,          // a game with nothing to import is packed as it is, not an error
    Key = PackKey.FromEnvironment(),      // the caller asks; the packer never reads the environment
    Exclude = ["dev_mods/", "data/"],     // folder-relative prefixes left out
    // Bases, SplitBytes (1536 MiB) and CompressionLevel (12) as for the options above
});
Console.WriteLine($"{report.Added} files, {report.CookedDocuments} cooked, {report.PackedBytes} bytes in {report.Parts.Count} part(s)");

IReadOnlyList<string> paths = GamePacker.PathsOf(request);   // what Pack would pack, without writing: for an export that lists or checks them
```

`Pack` throws a `ContentException` when the folder is not a folder, when a cooked pack has nothing imported (unless `AllowNothingImported`), when a path cannot be in a pack, or when an authored
document does not parse; and an `IOException` when writing fails. `PackReport` says how many files were added, left unchanged and removed (the last two for a patch pack), how many of the added files
were cooked documents, how many portable textures were transcoded for the GPU and how many came from the cache (`TexturesTranscoded`, `TexturesCached`), the bytes before and after compression, and the part files. Packing the same folder twice gives the same files, so a patch pack over a cooked base holds only what changed. A texture that cannot be cooked (a damaged file) is a `ContentException` that names it; a cache folder that cannot be written is a warning in the log, not an error.

## Exporting a game

```csharp
ExportResult result = GameExporter.Export(
    new ExportOptions
    {
        GameFolder = "Game",
        OutputFolder = "Bin/export",
        Target = new ExportTarget("linux", "x64"),
        RuntimeDirectory = null,                 // look for a published runtime
        Cooked = true,                           // also cooks the textures for the target's GPUs
        Cancellation = token,                    // optional: looked at between the steps (and between the materials of the check of their shaders); the export then throws OperationCanceledException
        Key = PackKey.FromEnvironment(),
        Importers = ScriptSession.Importers,     // the importers of the game (models, images, sounds, shaders); null: models, images and sounds (a material with a custom shader is then refused: nothing imports it)
    },
    Console.WriteLine);
foreach (string warning in result.Warnings) { /* ... */ }
```

`ExportResult` has the executable, the game's root and the files written. `ExportException` is the one error an export throws. `IconImages.Load(png)` makes the sizes the platform steps need from the
game's icon (`Rgba(size)`, `Png(size)`: a box filter down, with a warning for an icon below 256 pixels or a size above the image; an icon whose header says more than `IconImages.MaxSize` (8192) pixels on a side is refused before it is decoded).
