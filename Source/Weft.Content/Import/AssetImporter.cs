using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Weft.Content.Assets;
using Weft.Content.Audio;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Formats;
using Weft.Content.Models;
using Weft.Content.Packages;
using Weft.Content.Textures;
using Weft.Core.Diagnostics;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;

namespace Weft.Content.Import;

/// <summary>One artifact of the import: the source it came from, what it was made from, and the file.</summary>
/// <param name="Source">The path of the asset relative to <c>res://</c> (<c>models/car.glb</c>).</param>
/// <param name="Artifact">The path of the result, relative to <c>res://</c> (<c>imported/models/car.glb.wmdl</c>).</param>
/// <param name="Key">A hash of everything that affects the result (see <see cref="AssetImporter"/>): when it is the same, the artifact is still good.</param>
/// <param name="Dependencies">The other files the import read (a glTF's buffers and textures), relative to <c>res://</c>.</param>
/// <param name="SubAssets">The files that belong to the artifact and are not in it (a model's textures); none for most.</param>
public sealed record ImportEntry(string Source, string Artifact, string Key, IReadOnlyList<string> Dependencies, IReadOnlyList<ImportedSubAsset>? SubAssets = null)
{
    /// <summary>The files that belong to the artifact and are not in it (a model's textures), each with the name its sidecar lists it by; they are written, moved and deleted with the artifact.</summary>
    public IReadOnlyList<ImportedSubAsset> SubAssets { get; init; } = SubAssets ?? [];
}

/// <summary>A file that an artifact is made of besides itself: a model's texture, <c>imported/models/car.glb/0.wtex</c>.</summary>
/// <param name="Name">The sub-asset's name in the sidecar (<c>texture/albedo</c>).</param>
/// <param name="Path">The file, relative to <c>res://</c> (or to the root of the package that was imported).</param>
public sealed record ImportedSubAsset(string Name, string Path);

/// <summary>Where one asset stands: what an asset browser shows next to a file.</summary>
public enum AssetStatus
{
    /// <summary>No importer takes the file (a script, a text file): nothing to import.</summary>
    NotImportable,

    /// <summary>An importer takes it and there is no artifact yet (or its file is gone).</summary>
    NotImported,

    /// <summary>The artifact is made from the file as it is now.</summary>
    UpToDate,

    /// <summary>The file (or what the import read, or its <c>.wimp</c>) changed since the artifact was made.</summary>
    Stale,
}

/// <summary>What <see cref="AssetImporter.Run"/> did.</summary>
/// <param name="Imported">The assets that were imported.</param>
/// <param name="UpToDate">The assets whose artifact was already good.</param>
/// <param name="Removed">The artifacts that were deleted because their source is gone.</param>
/// <param name="Failed">The assets that could not be imported, with the reason.</param>
/// <param name="Reassigned">The assets that shared their UID with another (a copy of an asset and its <c>.wimp</c>) and were given a new one: the path relative to <c>res://</c>, the UID it had and the one it has now.</param>
public sealed record ImportReport(IReadOnlyList<string> Imported, IReadOnlyList<string> UpToDate, IReadOnlyList<string> Removed, IReadOnlyList<(string Source, string Message)> Failed, IReadOnlyList<(string Path, AssetUid Old, AssetUid New)>? Reassigned = null)
{
    public bool Success => Failed.Count == 0;

    /// <summary>The assets that were given a new UID because another had the same (see the constructor's parameter); empty when none.</summary>
    public IReadOnlyList<(string Path, AssetUid Old, AssetUid New)> Reassigned { get; init; } = Reassigned ?? [];
}

/// <summary>
/// Turns the assets of a game into the engine's own formats. It is a small registry: each <see cref="IAssetImporter"/> takes some extensions (models, images, shaders…) and writes an artifact for
/// each asset, in <c>res://imported/</c> beside an <c>index.xml</c> that says which source each came from (<see cref="ContentLoader"/> reads it). Artifacts are kept: an asset is imported
/// again only when its <em>key</em> changes, the SHA-256 of the importer's name and fingerprint, the asset's <c>.wimp</c> settings, the asset, and every file the import read for it (a model's
/// buffers and textures, the modules a shader imports). Artifacts whose source is gone are deleted. Importers run in the order of the list, and a file that an earlier import read (a model's
/// image) is not imported on its own, and neither is a map of a terrain (<see cref="Terrain.TerrainMaps"/>: a PNG named like one beside its <c>.wter</c>), which is data of that terrain. <c>res://</c> has to be writable.
/// <para>
/// Importing also gives assets their UID (<see cref="AssetUid"/>): an imported file gets one in its <c>.wimp</c> (made if there is none), an authored one (<see cref="AuthoredAssets"/>) in its root,
/// and <c>imported/assets.xml</c> lists them all for <see cref="AssetDatabase"/>. The UID is not part of the key (<see cref="ImportSettings.KeyText"/>), so minting one never imports anything again.
/// A UID that is already there is never changed, except to tell a copy from its original.
/// </para>
/// </summary>
public sealed class AssetImporter(VirtualFileSystem files, IReadOnlyList<IAssetImporter>? importers = null)
{
    /// <summary>Bumped when the key or the index changes, so that old artifacts are made again.</summary>
    public const int ImporterVersion = 8;

    public const string CacheFolder = "imported";

    private readonly IReadOnlyList<IAssetImporter> _importers = importers ?? Defaults;

    /// <summary>
    /// Where an import says how far it is (<c>texture 12/72: floor.png</c>, from any thread): a model with many textures takes minutes, and the editor shows this beside the asset's name. It names the part, not the asset, so a
    /// listener adds the asset itself. Null (the default) for no listener.
    /// </summary>
    public Action<string>? Progress { get; set; }

    /// <summary>How often a run writes what it has done to the index, so that one that is killed goes on from there the next time.</summary>
    internal TimeSpan SaveEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The importers of the content library: models, then images, then sounds, then environment maps.</summary>
    public static IReadOnlyList<IAssetImporter> Defaults { get; } = [new ModelImporter(), new ImageImporter(), new AudioImporter(), new EnvironmentImporter()];

    /// <summary>What the index in <paramref name="files"/> says has been imported (empty when there is none).</summary>
    public static IReadOnlyList<ImportEntry> LoadIndex(VirtualFileSystem files) => [.. ImportIndex.Load(files).Entries];

    /// <summary><see cref="LoadIndex"/> by source (<see cref="ImportEntry.Source"/>): what <see cref="StatusOf(string, IReadOnlyDictionary{string, ImportEntry})"/> takes.</summary>
    public static IReadOnlyDictionary<string, ImportEntry> LoadIndexBySource(VirtualFileSystem files) => ImportIndex.Load(files).BySource;

    /// <summary>Imports what needs it. <paramref name="force"/> imports everything again.</summary>
    public ImportReport Run(bool force = false)
    {
        ImportIndex index = ImportIndex.Load(files);
        var uids = new UidRun(WithoutCache(AssetDatabase.Load(files)));
        var imported = new List<string>();
        var upToDate = new List<string>();
        var failed = new List<(string, string)>();
        var kept = new Dictionary<string, ImportEntry>(StringComparer.Ordinal);
        var consumed = new HashSet<string>(StringComparer.Ordinal);

        var terrainMaps = new Terrain.TerrainMapFinder(files);
        List<string> sources = [.. files.EnumerateFiles("res://", "*", recursive: true)
            .Select(p => p["res://".Length..])
            .Where(p => !p.StartsWith(CacheFolder + "/", StringComparison.Ordinal) && !p.Split('/').Any(segment => segment.StartsWith('.')) && !terrainMaps.IsMap("res://" + p))];

        // Copies of an asset and its sidecar are told apart before anything is imported, so that a copy is imported once, with the UIDs it keeps.
        List<(string, AssetUid, AssetUid)> reassigned = PreassignCopies(sources, index, uids);

        // In the order of the list: what an importer reads is part of its asset, and is not imported on its own by a later one.
        bool finished = false;
        long saved = System.Diagnostics.Stopwatch.GetTimestamp();
        void SaveWhatIsDone()
        {
            ImportIndex.Save(files, kept.Values.Concat(index.Entries.Where(e => !kept.ContainsKey(e.Source))).OrderBy(e => e.Source, StringComparer.Ordinal));
            saved = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        try
        {
            foreach (IAssetImporter importer in _importers)
            {
                foreach (string source in sources.Where(s => Has(s, importer.Extensions) && !consumed.Contains(s)))
                {
                    int before = imported.Count;
                    Import(importer, source, index, force, imported, upToDate, failed, kept, consumed, uids);
                    if (imported.Count > before && System.Diagnostics.Stopwatch.GetElapsedTime(saved) >= SaveEvery)
                    {
                        SaveWhatIsDone();
                    }
                }
            }

            finished = true;
        }
        finally
        {
            if (!finished)
            {
                // Stopped halfway (cancelled, out of memory): what is done is not done again by the next run.
                SaveWhatIsDone();
            }
        }

        // Authored files are not imported (they are already in the engine's format), but they need a UID too.
        List<string> authored = [.. sources.Where(AuthoredAssets.IsAuthored)];
        foreach (string source in authored)
        {
            MintAuthoredUid(source, uids, failed);
        }

        // A failed import keeps its old artifact and entry: the game still has something to load until the source is fixed.
        foreach (ImportEntry entry in index.Entries.Where(e => failed.Any(f => f.Item1 == e.Source)))
        {
            kept[entry.Source] = entry;
        }

        var removed = new List<string>();
        HashSet<string> owned = OwnedPaths(kept.Values);
        foreach (ImportEntry stale in index.Entries.Where(e => !kept.ContainsKey(e.Source)))
        {
            try
            {
                DeleteArtifact(stale, owned);
                removed.Add(stale.Artifact);
            }
            catch (System.IO.IOException e)
            {
                // A file that cannot be deleted now (another program has it open) is not a reason to stop: the entry stays, and the next run tries again.
                Log.Warn(LogCategory, $"{stale.Source}: what was made of it could not be deleted ({e.Message}).");
                kept[stale.Source] = stale;
            }
            catch (UnauthorizedAccessException e)
            {
                Log.Warn(LogCategory, $"{stale.Source}: what was made of it could not be deleted ({e.Message}).");
                kept[stale.Source] = stale;
            }
        }

        // The UIDs as the files say now (what was just minted, and what failed imports still have), with copies told apart, then written to the project's list.
        Dictionary<string, AssetUid> current = CurrentUids(kept.Keys, authored);
        List<(string, AssetUid, AssetUid)> later = ReassignCopies(current, uids);
        foreach ((string path, _, _) in later)
        {
            // What got a UID back from the list (its sidecar was deleted) and turned out to be a copy: its sidecar has new sub-asset UIDs that its files (the model names them, and each texture has its own in its
            // header) do not have yet, so it is made again, the one case where a sidecar's change imports an asset a second time. Nothing else in the key changed.
            if (kept.TryGetValue(path, out ImportEntry? copy) && ImporterOf(path) is { } importer && (copy.SubAssets.Count > 0 || !HeaderUid("res://" + copy.Artifact).IsNone))
            {
                Import(importer, path, index, force: true, [], [], failed, kept, new HashSet<string>(StringComparer.Ordinal), uids);
            }
        }

        reassigned.AddRange(later);
        ImportIndex.Save(files, kept.Values.OrderBy(e => e.Source, StringComparer.Ordinal));
        ReportLostUids(current, uids);
        AssetDatabase.Save(files, current.Concat(SubAssetUids(kept.Values)));
        return new ImportReport(imported, upToDate, removed, failed, reassigned);
    }

    /// <summary>
    /// Gives new UIDs to the copies among the sidecars of the assets that an importer takes, before any of them is imported: an asset whose sidecar has the UID of another (<see cref="ReassignCopies"/>), and one whose
    /// sidecar lists sub-assets with the UIDs of another's (a model copied with its sidecar, then given a new UID of its own by a tool that did not know the sub-assets). Of two assets that share sub-asset UIDs the one that
    /// has been imported before keeps them. What is written is the sidecar; the files are made (or, for a copy that was imported already, made again: <see cref="HeadersMatch"/>) by the import that follows.
    /// </summary>
    private List<(string, AssetUid, AssetUid)> PreassignCopies(List<string> sources, ImportIndex index, UidRun uids)
    {
        List<string> sidecars = [.. sources.Where(s => ImporterOf(s) is not null && files.FileExists("res://" + s + ImportSidecar.Suffix))];
        var current = new Dictionary<string, AssetUid>(StringComparer.Ordinal);
        foreach (string source in sidecars)
        {
            if (SidecarUid(source) is { IsNone: false } uid)
            {
                current["res://" + source] = uid;
            }
        }

        List<(string, AssetUid, AssetUid)> reassigned = ReassignCopies(current, uids);

        var owners = new Dictionary<AssetUid, List<string>>();
        var genuine = new HashSet<string>(StringComparer.Ordinal); // the assets whose files have the sub-asset UIDs their sidecar lists: the ones that were imported with them
        foreach (string source in sidecars)
        {
            try
            {
                ImportSubAsset[] listed = [.. ImportSettings.Parse(ReadText("res://" + source + ImportSidecar.Suffix), source + ImportSidecar.Suffix).SubAssets];
                foreach (ImportSubAsset sub in listed)
                {
                    if (!owners.TryGetValue(sub.Uid, out List<string>? list))
                    {
                        owners[sub.Uid] = list = [];
                    }

                    list.Add(source);
                }

                if (index.Find(source) is { } entry && entry.SubAssets.Any(a => listed.Any(l => l.Uid == HeaderUid("res://" + a.Path))))
                {
                    genuine.Add(source);
                }
            }
            catch (ContentException)
            {
                // A sidecar that is wrong is the import's to report.
            }
        }

        foreach (List<string> group in owners.Values.Where(g => g.Count > 1))
        {
            // The one whose files have the UIDs is the original (a copy that was imported has its own in its files); failing that the one that was imported, and the first in order.
            List<string> ordered = [.. group.Order(StringComparer.Ordinal)];
            string keeper = ordered.FirstOrDefault(genuine.Contains) ?? ordered.FirstOrDefault(g => index.Find(g) is not null) ?? ordered[0];
            foreach (string source in group.Where(g => g != keeper))
            {
                try
                {
                    string path = "res://" + source + ImportSidecar.Suffix;
                    files.WriteAllText(path, ImportSidecar.RenewSubAssetUids(ReadText(path)));
                    Log.Info(LogCategory, $"{source} had sub-asset UIDs that {keeper} has, and has new ones.");
                }
                catch (Exception e) when (e is ContentException or System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Warn(LogCategory, $"{source} has sub-asset UIDs that {keeper} has, and they cannot be changed: {e.Message}");
                }
            }
        }

        return reassigned;
    }

    /// <summary>Where the asset <paramref name="source"/> (relative to <c>res://</c>: <c>models/car.glb</c>) stands, from the index and the file as it is now. It reads the files, so it is for a person looking at one, not for every file every frame.</summary>
    public AssetStatus StatusOf(string source) => StatusOf(source, LoadIndexBySource(files));

    /// <summary><see cref="StatusOf(string)"/> for more than one asset: <paramref name="index"/> is what <see cref="LoadIndexBySource"/> read once for all of them.</summary>
    public AssetStatus StatusOf(string source, IReadOnlyDictionary<string, ImportEntry> index)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (ImporterOf(source) is not { } importer || !files.FileExists("res://" + source))
        {
            return AssetStatus.NotImportable;
        }

        byte[] sourceBytes = files.ReadAllBytes("res://" + source);
        if (!importer.Takes(source, sourceBytes))
        {
            return AssetStatus.NotImportable;
        }

        if (!index.TryGetValue(source, out ImportEntry? entry) || !IsComplete(entry))
        {
            return AssetStatus.NotImported;
        }

        return KeyOf(importer, source, SettingsTextOf(source), sourceBytes, entry.Dependencies) == entry.Key ? AssetStatus.UpToDate : AssetStatus.Stale;
    }

    /// <summary>Imports one asset again whether or not it changed, and leaves the rest of the index as it is. A file no importer takes is reported as failed.</summary>
    public ImportReport Reimport(string source)
    {
        if (ImporterOf(source) is not { } importer)
        {
            return new ImportReport([], [], [], [(source, "no importer takes this file")]);
        }

        ImportIndex index = ImportIndex.Load(files);
        var imported = new List<string>();
        var upToDate = new List<string>();
        var failed = new List<(string, string)>();
        var kept = index.Entries.ToDictionary(e => e.Source, StringComparer.Ordinal);
        Dictionary<string, AssetUid> listed = AssetDatabase.Load(files);
        Import(importer, source, index, force: true, imported, upToDate, failed, kept, new HashSet<string>(StringComparer.Ordinal), new UidRun(WithoutCache(listed)));
        ImportIndex.Save(files, kept.Values.OrderBy(e => e.Source, StringComparer.Ordinal));

        // Only this asset's row of the project's list changes (the copies of the other assets are told apart by Run, which looks at all of them).
        bool authored = AuthoredAssets.IsAuthored(source); // its UID is in the file, not in a sidecar
        listed.Remove("res://" + source);
        foreach (KeyValuePair<string, AssetUid> row in CurrentUids(authored ? [] : [source], authored && files.FileExists("res://" + source) ? [source] : []))
        {
            listed[row.Key] = row.Value;
        }

        foreach (string row in listed.Keys.Where(k => k.StartsWith($"res://{CacheFolder}/{source}/", StringComparison.Ordinal)).ToList())
        {
            listed.Remove(row); // the files the last import made from this asset: what it made now is added back
        }

        if (kept.TryGetValue(source, out ImportEntry? entry))
        {
            foreach (KeyValuePair<string, AssetUid> row in SubAssetUids([entry]))
            {
                listed[row.Key] = row.Value;
            }
        }

        AssetDatabase.Save(files, listed);
        return new ImportReport(imported, upToDate, [], failed);
    }

    /// <summary>The longest side a texture keeps by default (<c>&lt;ImportDefaults maxSize/&gt;</c> of the game's <c>game.wgam</c>), 0 for none, and for a game with no manifest or one the engine refuses (that is reported where the manifest is read).</summary>
    private int GameMaxSize() => GameManifestOrNull()?.ImportMaxSize ?? 0;

    /// <summary>Whether the game's textures go through RDO by default (<c>&lt;ImportDefaults rdo="true"/&gt;</c>), false for a game with no manifest or one the engine refuses.</summary>
    private bool GameRdo() => GameManifestOrNull()?.ImportRdo ?? false;

    private GameManifest? GameManifestOrNull()
    {
        string path = "res://" + GameManifest.FileName;
        try
        {
            return files.FileExists(path) && GameManifest.TryParse(files.ReadAllText(path).TrimStart('\uFEFF'), path, out GameManifest? manifest, out _) ? manifest : null;
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The text of the asset's <c>.wimp</c>, empty when it has none. An authored asset (a node graph an importer takes) has no settings: its UID is in the file itself, and it never gets a sidecar.</summary>
    private string SettingsTextOf(string source)
    {
        string path = "res://" + source + ImportSidecar.Suffix;
        return !AuthoredAssets.IsAuthored(source) && files.FileExists(path) ? files.ReadAllText(path) : "";
    }

    private IAssetImporter? ImporterOf(string source) =>
        source.StartsWith(CacheFolder + "/", StringComparison.Ordinal) || source.Split('/').Any(segment => segment.StartsWith('.')) || IsTerrainMap(source) ? null : _importers.FirstOrDefault(i => Has(source, i.Extensions));

    // A PNG that a terrain keeps its heights, layer weights or holes in is a file of the terrain, not a texture: nothing imports it.
    private bool IsTerrainMap(string source) => Terrain.TerrainMaps.IsMapOf("res://" + source, files);

    private void Import(IAssetImporter importer, string source, ImportIndex index, bool force, List<string> imported, List<string> upToDate, List<(string, string)> failed, Dictionary<string, ImportEntry> kept, HashSet<string> consumed, UidRun uids)
    {
        using ProfilerZone zone = Profiler.Zone("Import asset");
        zone.Text(source);
        try
        {
            // An authored asset an importer takes (a node graph) keeps its UID in the file and has no settings and no sidecar: the import makes its artifact and nothing else.
            bool authored = AuthoredAssets.IsAuthored(source);
            string settingsPath = "res://" + source + ImportSidecar.Suffix;
            string settingsText = SettingsTextOf(source);
            ImportSettings settings = settingsText.Length > 0 ? ImportSettings.Parse(settingsText, settingsPath) : new ImportSettings();
            if (settings.MaxSize is null && importer.UsesMaxSize(source) && GameMaxSize() is > 0 and int gameMax)
            {
                settings = settings with { MaxSize = gameMax }; // the asset does not say: the game's default
            }

            if (settings.Rdo is null && importer.UsesRdo(source) && GameRdo())
            {
                settings = settings with { Rdo = true };
            }

            byte[] sourceBytes = files.ReadAllBytes("res://" + source);
            if (!importer.Takes(source, sourceBytes))
            {
                return;
            }

            ImportEntry? previous = index.Find(source);
            List<ImportSubAsset> recovered = previous is null ? [] : RecoveredSubAssets(previous, settings);

            if (!force && previous is not null && IsComplete(previous) && KeyOf(importer, source, settingsText, sourceBytes, previous.Dependencies) == previous.Key && HeadersMatch(previous, settings))
            {
                kept[source] = previous;
                consumed.UnionWith(previous.Dependencies);
                if (!authored)
                {
                    EnsureSidecar(source, sourceBytes, uids, recovered); // a project imported before UIDs, hashes or version 2 existed gets them here, without importing anything
                }

                upToDate.Add(source);
                return;
            }

            var context = new ImportContext(files, source, sourceBytes, settings, recovered) { ProgressSink = Progress };
            if (importer.Import(context) is not { } result)
            {
                return;
            }

            List<string> dependencies = [.. context.Read.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
            string artifactPath = $"{CacheFolder}/{source}{result.ArtifactExtension}";
            string folder = $"{CacheFolder}/{source}/";
            List<ImportedSubAsset> subAssets = SubAssetsOf(source, artifactPath, folder, result);

            // Everything is worked out before the first file is written, so that an import that fails (a texture that cannot be encoded, a sidecar that cannot be edited) leaves nothing behind. The sidecar is written
            // after the import (the UID, the hash of the source, the sub-assets that were minted), and the key is made from it as it is now: what is written is not part of the key, but the text that people wrote may
            // have changed its shape around it (a root that had no content has some now).
            string sidecarBefore = !authored && files.FileExists(settingsPath) ? ReadText(settingsPath) : "";
            string sidecar = authored ? "" : SidecarText(source, sidecarBefore, sourceBytes, uids, context.NewSubAssets, context.RequestedSubAssets);
            bool edited = !authored && ImportSettings.KeyText(WithoutByteOrderMark(sidecarBefore)) != ImportSettings.KeyText(settingsText); // while the asset was imported: the artifact is of the settings that were read, and out of date
            string key = KeyOf(importer, source, edited ? settingsText : WithoutByteOrderMark(sidecar), sourceBytes, dependencies, context.ReadHashes);
            if (result.StampHeaders)
            {
                StampHeaders(result, ImportSidecar.ReadUid(sidecar), Convert.FromHexString(key));
            }

            // The sidecar is written first: it records the UIDs that the files carry, so that no file has a UID that the sidecar does not list (a minted UID that no file carries is harmless). Then the files that belong to
            // the artifact and the artifact last, and if one write fails the ones before it are put back as they were.
            using var writes = new WriteSet(files);
            try
            {
                if (sidecar != sidecarBefore)
                {
                    writes.Write(settingsPath, new System.Text.UTF8Encoding(false).GetBytes(sidecar));
                }

                for (int i = 0; i < subAssets.Count; i++)
                {
                    writes.Write("res://" + subAssets[i].Path, result.SubAssets[i].Bytes);
                }

                writes.Write("res://" + artifactPath, result.Bytes);
            }
            catch (Exception)
            {
                writes.Undo();
                throw;
            }

            writes.Commit();

            // What an earlier version of the importer made of it (an image was a .ktx2 once) and the files of a texture that the model no longer has are not kept beside the new artifact.
            if (previous is not null)
            {
                DeleteLeftovers(previous, artifactPath, subAssets);
            }

            kept[source] = new ImportEntry(source, artifactPath, key, dependencies, subAssets);
            consumed.UnionWith(dependencies);
            imported.Add(source);
        }
        catch (Exception e) when (e is ContentException or System.IO.IOException or UnauthorizedAccessException)
        {
            failed.Add((source, e.Message));
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            // An importer that did not foresee what is wrong with its file: still the failure of this asset, and not of the run.
            failed.Add((source, $"{e.GetType().Name}: {e.Message}"));
        }
    }

    /// <summary>The sub-asset files of a result as the index lists them, checked: a name that is one file name, none twice, none the artifact's.</summary>
    private static List<ImportedSubAsset> SubAssetsOf(string source, string artifactPath, string folder, ImportResult result)
    {
        var subAssets = new List<ImportedSubAsset>(result.SubAssets.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ImportSubFile file in result.SubAssets)
        {
            if (!VfsPath.IsValidSegment(file.FileName, out string? problem) || file.FileName.StartsWith('.') || !seen.Add(file.FileName) || folder + file.FileName == artifactPath)
            {
                throw new ContentException($"'{source}': '{file.FileName}' is not a name for a file of its artifact{(problem is null ? " (it is used twice)" : ": " + problem)}.");
            }

            subAssets.Add(new ImportedSubAsset(file.Name, folder + file.FileName));
        }

        return subAssets;
    }

    /// <summary>Fills in the headers of a result on the common container: the asset's UID in the artifact, each sub-asset's own in its file, and the first 16 bytes of the import key in all of them.</summary>
    private static void StampHeaders(ImportResult result, AssetUid uid, byte[] key)
    {
        BinaryAsset.Stamp(result.Bytes, uid, key);
        foreach (ImportSubFile file in result.SubAssets)
        {
            if (!AuthoredAssets.IsAuthored(file.FileName))
            {
                BinaryAsset.Stamp(file.Bytes, file.Uid, key);
            }
        }
    }

    /// <summary>Whether everything an entry lists is there: the artifact and its sub-asset files.</summary>
    private bool IsComplete(ImportEntry entry) => files.FileExists("res://" + entry.Artifact) && entry.SubAssets.All(s => files.FileExists("res://" + s.Path));

    /// <summary>The UID in the header of a file on the common container; none when there is none, the file is not one, or it cannot be read.</summary>
    private AssetUid HeaderUid(string path)
    {
        try
        {
            if (!files.FileExists(path))
            {
                return AssetUid.None;
            }

            using System.IO.Stream stream = files.OpenRead(path);
            return AuthoredAssets.IsAuthored(path) ? AuthoredAssets.ReadUid(stream) : BinaryAsset.ReadUid(stream);
        }
        catch (System.IO.IOException)
        {
            return AssetUid.None;
        }
    }

    /// <summary>
    /// Whether the UIDs in the files of an entry are the ones the sidecar says: the artifact's header (when it has one) the asset's UID, and each sub-asset file's the UID the sidecar lists for its name. The key leaves
    /// UIDs out, so this is what finds a copy that was given new UIDs after it was imported, or an import that did not finish with the sidecar.
    /// </summary>
    private bool HeadersMatch(ImportEntry entry, ImportSettings settings)
    {
        if (!settings.Uid.IsNone && HeaderUid("res://" + entry.Artifact) is { IsNone: false } artifact && artifact != settings.Uid)
        {
            return false;
        }

        foreach (ImportedSubAsset sub in entry.SubAssets)
        {
            ImportSubAsset? listed = settings.SubAssets.FirstOrDefault(s => s.Name == sub.Name);
            if (listed is not null && HeaderUid("res://" + sub.Path) != listed.Uid)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The sub-assets of the last import that the sidecar does not list (it was deleted, or lost them): each with the UID its file has, so that the name keeps it.</summary>
    private List<ImportSubAsset> RecoveredSubAssets(ImportEntry previous, ImportSettings settings)
    {
        var recovered = new List<ImportSubAsset>();
        foreach (ImportedSubAsset sub in previous.SubAssets.Where(s => s.Name.Length > 0 && !settings.SubAssets.Any(l => l.Name == s.Name)))
        {
            if (HeaderUid("res://" + sub.Path) is { IsNone: false } uid && !settings.SubAssets.Any(l => l.Uid == uid))
            {
                recovered.Add(new ImportSubAsset(sub.Name, uid));
            }
        }

        return recovered;
    }

    /// <summary>How a path is compared to see whether two spellings are one file: a file system may fold case, and may spell a name composed or decomposed.</summary>
    private static string FileKey(string path) => path.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();

    /// <summary>The artifact and sub-asset paths of entries, as <see cref="FileKey"/>s: what no deletion may touch.</summary>
    private static HashSet<string> OwnedPaths(IEnumerable<ImportEntry> entries)
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (ImportEntry entry in entries)
        {
            owned.Add(FileKey(entry.Artifact));
            owned.UnionWith(entry.SubAssets.Select(s => FileKey(s.Path)));
        }

        return owned;
    }

    /// <summary>
    /// Deletes a file the index lists, only if it is a file (never a folder: an index is a cache that can be wrong) and no entry that is kept owns it. A file system that folds case or normalizes names (a rename of
    /// <c>Car.glb</c> to <c>car.glb</c> there) makes the old entry's files the new ones: they stay (on a file system that tells them apart, the leftover is a cache file nothing lists).
    /// </summary>
    private void DeleteFile(string path, HashSet<string> owned)
    {
        if (!owned.Contains(FileKey(path)) && files.FileExists("res://" + path))
        {
            files.Delete("res://" + path);
        }
    }

    /// <summary>Deletes what an import left that its replacement does not have: an artifact under another name, and sub-asset files that the new import does not make.</summary>
    private void DeleteLeftovers(ImportEntry replaced, string artifactPath, List<ImportedSubAsset> subAssets)
    {
        try
        {
            HashSet<string> owned = [FileKey(artifactPath), .. subAssets.Select(s => FileKey(s.Path))];
            DeleteFile(replaced.Artifact, owned);
            foreach (ImportedSubAsset old in replaced.SubAssets)
            {
                DeleteFile(old.Path, owned);
            }

            DeleteFolderIfEmpty(replaced);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Log.Warn(LogCategory, $"{replaced.Source}: what an earlier import made of it could not be deleted ({e.Message}).");
        }
    }

    /// <summary>Deletes the artifact of an entry and its sub-asset files (files only), and the folder they were in when nothing else is.</summary>
    private void DeleteArtifact(ImportEntry entry, HashSet<string> owned)
    {
        DeleteFile(entry.Artifact, owned);
        foreach (ImportedSubAsset sub in entry.SubAssets)
        {
            DeleteFile(sub.Path, owned);
        }

        DeleteFolderIfEmpty(entry);
    }

    private void DeleteFolderIfEmpty(ImportEntry entry)
    {
        string folder = $"res://{CacheFolder}/{entry.Source}";
        if (files.DirectoryExists(folder) && files.EnumerateFiles(folder, "*", recursive: true).Count == 0)
        {
            files.Delete(folder); // the folder the importer made for this asset, and it has no file in it
        }
    }

    /// <summary>The UID of every sub-asset file of <paramref name="entries"/>, by <c>res://</c> path, as the headers of the files say (the files are the truth); a file that is not there or has none is left out.</summary>
    private Dictionary<string, AssetUid> SubAssetUids(IEnumerable<ImportEntry> entries)
    {
        var rows = new Dictionary<string, AssetUid>(StringComparer.Ordinal);
        foreach (ImportedSubAsset sub in entries.SelectMany(e => e.SubAssets))
        {
            string path = "res://" + sub.Path;
            if (HeaderUid(path) is { IsNone: false } uid)
            {
                rows[path] = uid;
            }
        }

        return rows;
    }

    /// <summary>The rows of the project's list that are sources (what the import cache holds is added from the index).</summary>
    private static Dictionary<string, AssetUid> WithoutCache(Dictionary<string, AssetUid> rows) =>
        rows.Where(r => !r.Key.StartsWith("res://" + CacheFolder + "/", StringComparison.Ordinal)).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);

    /// <summary>
    /// The files of one import, written one after the other: before a file is replaced a copy of it is kept beside it (a hidden file, one at a time, so that nothing is held in memory), so that <see cref="Undo"/> puts every
    /// file back as it was and deletes the ones that were new, and <see cref="Commit"/> deletes the copies. Writing a single file is atomic already (<see cref="IFileSource.WriteAllBytes"/> writes beside it and
    /// renames); this makes the several files of a model one thing, for as long as the process lives.
    /// </summary>
    private sealed class WriteSet(VirtualFileSystem files) : IDisposable
    {
        private readonly List<(string Path, string? Backup)> _written = [];
        private bool _done;

        public void Write(string path, byte[] bytes)
        {
            string? backup = null;
            if (files.FileExists(path))
            {
                backup = VfsPath.Combine(VfsPath.DirectoryOf(path), $".{VfsPath.FileName(path)}.{Guid.NewGuid():N}.bak");
                files.WriteAllBytes(backup, files.ReadAllBytes(path));
            }

            try
            {
                files.WriteAllBytes(path, bytes);
            }
            catch (Exception)
            {
                // A write that fails changes nothing (it is a rename onto the file): only the copy is left to remove.
                DeleteQuietly(backup);
                throw;
            }

            _written.Add((path, backup));
        }

        public void Commit()
        {
            _done = true;
            foreach ((_, string? backup) in _written)
            {
                DeleteQuietly(backup);
            }
        }

        public void Undo()
        {
            _done = true;
            for (int i = _written.Count - 1; i >= 0; i--)
            {
                (string path, string? backup) = _written[i];
                try
                {
                    if (backup is null)
                    {
                        files.Delete(path);
                    }
                    else
                    {
                        files.WriteAllBytes(path, files.ReadAllBytes(backup));
                        files.Delete(backup);
                    }
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Warn(LogCategory, $"{path} could not be put back after a failed import ({e.Message}).");
                }
            }

            foreach (string folder in _written.Select(w => VfsPath.DirectoryOf(w.Path)).Where(f => f.StartsWith("res://" + CacheFolder + "/", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
            {
                try
                {
                    if (files.DirectoryExists(folder) && files.EnumerateFiles(folder, "*", recursive: true).Count == 0)
                    {
                        files.Delete(folder);
                    }
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                {
                    // An empty folder is not worth a message.
                }
            }
        }

        /// <summary>A set that was neither committed nor undone (an exception that is not the import's to catch) is undone.</summary>
        public void Dispose()
        {
            if (!_done)
            {
                Undo();
            }
        }

        private void DeleteQuietly(string? path)
        {
            if (path is null)
            {
                return;
            }

            try
            {
                files.Delete(path);
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
            {
                Log.Warn(LogCategory, $"{path} could not be deleted ({e.Message}).");
            }
        }
    }

    private static string WithoutByteOrderMark(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    private const string LogCategory = "Content";

    /// <summary>What one run knows about UIDs: the list the last import wrote, and what this run did with it.</summary>
    private sealed class UidRun(IReadOnlyDictionary<string, AssetUid> listed)
    {
        /// <summary>The UID the last import recorded for each path (<c>res://…</c>).</summary>
        public IReadOnlyDictionary<string, AssetUid> Listed => listed;

        /// <summary>The paths that got a UID that was not in a file of theirs: a new one, or the one the list had for them.</summary>
        public HashSet<string> Given { get; } = new(StringComparer.Ordinal);

        /// <summary>The paths that got the UID the list had for them (a sidecar that was deleted): they must not take the UID from a file that has it now.</summary>
        public HashSet<string> Recovered { get; } = new(StringComparer.Ordinal);

        /// <summary>The UID for a path that has none: the list's, if it had one for the path (the sidecar was deleted: the asset stays what it was), or a new one.</summary>
        public AssetUid Make(string path)
        {
            Given.Add(path);
            if (listed.TryGetValue(path, out AssetUid recorded))
            {
                Recovered.Add(path);
                return recorded;
            }

            return AssetUid.New();
        }
    }

    // Not ReadAllText: that drops a byte order mark, and the file is written back.
    private string ReadText(string path) => Encoding.UTF8.GetString(files.ReadAllBytes(path));

    private AssetUid SidecarUid(string source) => files.FileExists("res://" + source + ImportSidecar.Suffix) ? ImportSidecar.ReadUid(ReadText("res://" + source + ImportSidecar.Suffix)) : AssetUid.None;

    /// <summary>
    /// Brings an imported asset's <c>.wimp</c> up to date after it was imported or found current: the UID if it has none (the one the project's list has for the path when the sidecar was deleted, so deleting
    /// a sidecar loses nothing of the asset's own identity, a new one otherwise; the sub-assets whose files have UIDs are recovered by the caller), <c>version="2"</c> (so a version 1 sidecar becomes a version 2 one: the same file), <c>sourceHash</c> as the source is now, and a <c>&lt;SubAsset&gt;</c> for each of
    /// <paramref name="newSubAssets"/>. A sidecar that exists has its text kept (only those attributes and elements are added or replaced), and one that does not is made. The key ignores all of it, so nothing imports again.
    /// The file is written only when the text changes.
    /// </summary>
    private void EnsureSidecar(string source, byte[] sourceBytes, UidRun uids, IReadOnlyList<ImportSubAsset> newSubAssets)
    {
        string path = "res://" + source + ImportSidecar.Suffix;
        string text = files.FileExists(path) ? ReadText(path) : "";
        string updated = SidecarText(source, text, sourceBytes, uids, newSubAssets);
        if (updated != text)
        {
            files.WriteAllText(path, updated);
        }
    }

    /// <summary>The text <see cref="EnsureSidecar"/> would write, without writing it.</summary>
    private static string SidecarText(string source, string text, byte[] sourceBytes, UidRun uids, IReadOnlyList<ImportSubAsset> newSubAssets, IReadOnlySet<string>? requested = null)
    {
        string updated = ImportSidecar.ReadUid(text).IsNone ? ImportSidecar.SetUid(text, uids.Make("res://" + source)) : text;
        return ImportSidecar.Refresh(updated, Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant(), newSubAssets, requested);
    }

    /// <summary>Gives an authored file (a scene) a UID in its root element if it has none. A file that is not XML (a damaged document) has nowhere to put one and is left alone.</summary>
    private void MintAuthoredUid(string source, UidRun uids, List<(string, string)> failed)
    {
        string path = "res://" + source;
        try
        {
            byte[] bytes = files.ReadAllBytes(path);
            if (!AuthoredAssets.ReadUid(bytes).IsNone)
            {
                return;
            }

            string text = Encoding.UTF8.GetString(bytes);
            if (!text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith('<'))
            {
                return;
            }

            files.WriteAllText(path, AuthoredAssets.SetUid(text, uids.Make(path)));
        }
        catch (Exception e) when (e is ContentException or System.IO.IOException or UnauthorizedAccessException)
        {
            failed.Add((source, e.Message));
        }
    }

    /// <summary>The UID of every imported asset in <paramref name="imported"/> and every authored file in <paramref name="authored"/> (relative paths) that has one, by <c>res://</c> path, as the files say now.</summary>
    private Dictionary<string, AssetUid> CurrentUids(IEnumerable<string> imported, IEnumerable<string> authored)
    {
        var current = new Dictionary<string, AssetUid>(StringComparer.Ordinal);
        foreach (string source in imported)
        {
            if (SidecarUid(source) is { IsNone: false } uid)
            {
                current["res://" + source] = uid;
            }
        }

        foreach (string source in authored)
        {
            using System.IO.Stream stream = files.OpenRead("res://" + source);
            if (AuthoredAssets.ReadUid(stream) is { IsNone: false } uid)
            {
                current["res://" + source] = uid;
            }
        }

        return current;
    }

    /// <summary>
    /// Gives a new UID to every asset that shares its UID with another one, which is what copying an asset together with its <c>.wimp</c> (or a folder of them) does. Of each group one file
    /// keeps the UID, and it is the original:
    /// <list type="number">
    /// <item>A path that was just given the UID the list had for it (its sidecar was deleted) never keeps it against a file that has it in a file of its own: that file moved, with its sidecar.</item>
    /// <item>Among the others, the path the list recorded for the UID (the file that had it before this import, wherever the copy sorts), and failing that the first path in ordinal order.</item>
    /// </list>
    /// The others get a new UID in their sidecar or root (only the attribute changes, so nothing imports again). If one cannot be written to it keeps the shared UID with a warning; the database
    /// then reports the group in <see cref="AssetDatabase.Duplicates"/>.
    /// </summary>
    private List<(string, AssetUid, AssetUid)> ReassignCopies(Dictionary<string, AssetUid> current, UidRun uids)
    {
        var reassigned = new List<(string, AssetUid, AssetUid)>();
        foreach (IGrouping<AssetUid, string> group in current.GroupBy(c => c.Value, c => c.Key).Where(g => g.Count() > 1).OrderBy(g => g.Key.Value))
        {
            List<string> paths = [.. group.Order(StringComparer.Ordinal)];
            List<string> candidates = [.. paths.Where(p => !uids.Recovered.Contains(p))];
            if (candidates.Count == 0)
            {
                candidates = paths;
            }

            string keeper = candidates.Find(p => uids.Listed.TryGetValue(p, out AssetUid recorded) && recorded == group.Key) ?? candidates[0];
            foreach (string path in paths.Where(p => p != keeper))
            {
                AssetUid replacement = AssetUid.New();
                try
                {
                    files.WriteAllText(
                        AuthoredAssets.IsAuthored(path) ? path : path + ImportSidecar.Suffix,
                        AuthoredAssets.IsAuthored(path) ? AuthoredAssets.SetUid(ReadText(path), replacement) : ImportSidecar.RenewSubAssetUids(ImportSidecar.SetUid(ReadText(path + ImportSidecar.Suffix), replacement))); // a copy shares no sub-asset UIDs with its original either
                }
                catch (Exception e) when (e is ContentException or System.IO.IOException or UnauthorizedAccessException)
                {
                    Log.Warn(LogCategory, $"{path} has the same UID as {keeper} ({group.Key}) and cannot be given another: {e.Message}");
                    continue;
                }

                current[path] = replacement;
                reassigned.Add((path["res://".Length..], group.Key, replacement));
                Log.Info(LogCategory, $"{path} had the UID of {keeper} (a copy?) and has a new one, {replacement}.");
            }
        }

        return reassigned;
    }

    /// <summary>Says so when UIDs disappeared in a run that made new ones: the likely cause is a file that was moved without its <c>.wimp</c>, which is a new asset to the engine.</summary>
    private static void ReportLostUids(Dictionary<string, AssetUid> current, UidRun uids)
    {
        HashSet<AssetUid> present = [.. current.Values];
        List<string> lost = [.. uids.Listed.Where(l => !present.Contains(l.Value)).Select(l => l.Key).Order(StringComparer.Ordinal)];
        List<string> made = [.. uids.Given.Except(uids.Recovered).Order(StringComparer.Ordinal)];
        if (lost.Count > 0 && made.Count > 0)
        {
            Log.Info(LogCategory, $"New UIDs were made for {string.Join(", ", made)} while {string.Join(", ", lost)} no longer exist: if one was moved without its .wimp it is a new asset now, and references to its old path or UID do not follow it. Move the .wimp together with the file.");
        }
    }

    /// <summary>The hash of everything the result depends on.</summary>
    private string KeyOf(IAssetImporter importer, string source, string settingsText, byte[] sourceBytes, IReadOnlyList<string> dependencies, IReadOnlyDictionary<string, byte[]>? hashed = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(ReadOnlySpan<byte> bytes) => hash.AppendData(bytes);
        void AddText(string text) => hash.AppendData(Encoding.UTF8.GetBytes(text + "\n"));

        AddText($"weft-import-{ImporterVersion}");
        AddText(importer.Name);
        AddText(importer.Fingerprint);
        AddText(ImportSettings.KeyText(settingsText)); // without the uid: minting one must not import the asset again
        if (importer.UsesMaxSize(source) && !ImportSettings.SaysMaxSize(settingsText) && GameMaxSize() is > 0 and int gameMax)
        {
            AddText("game maxSize " + gameMax.ToString(System.Globalization.CultureInfo.InvariantCulture)); // the game's default applies to this asset, so it is what it is made from; no default, no line: the keys are the ones they were
        }

        if (importer.UsesRdo(source) && !ImportSettings.SaysRdo(settingsText) && GameRdo())
        {
            AddText("game rdo"); // likewise: only a game that turns it on has this line
        }

        Add(SHA256.HashData(AuthoredAssets.IsAuthored(source) ? AuthoredAssets.WithoutUid(sourceBytes) : sourceBytes)); // an authored file's UID is written by the import: not part of what it is made from
        foreach (string dependency in dependencies)
        {
            AddText(dependency);
            Add(hashed is not null && hashed.TryGetValue(dependency, out byte[]? known) ? known : files.FileExists("res://" + dependency) ? SHA256.HashData(files.ReadAllBytes("res://" + dependency)) : []);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool Has(string path, IReadOnlyList<string> extensions) => extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
}

/// <summary><c>res://imported/index.xml</c>: which source each artifact came from.</summary>
internal sealed class ImportIndex
{
    private readonly Dictionary<string, ImportEntry> _entries = new(StringComparer.Ordinal);

    public const string Path = "res://" + AssetImporter.CacheFolder + "/index.xml";

    public IReadOnlyCollection<ImportEntry> Entries => _entries.Values;

    public IReadOnlyDictionary<string, ImportEntry> BySource => _entries;

    public ImportEntry? Find(string source) => _entries.GetValueOrDefault(source);

    /// <summary>The root of the project a file belongs to, where its <c>imported/</c> folder is: <c>mod://id/</c> for a package's file, the scheme's root (<c>res://</c>, <c>shaders://</c>) for the others.</summary>
    public static bool TryRootOf(string path, out string root)
    {
        root = "";
        if (!VfsPath.TrySplit(path, out string scheme, out string rest))
        {
            return false;
        }

        int slash = rest.IndexOf('/', StringComparison.Ordinal);
        root = scheme == "mod" && slash > 0 ? $"mod://{rest[..slash]}/" : scheme + "://";
        return true;
    }

    /// <summary>
    /// Whether <paramref name="artifact"/> is where the importer puts the artifact of <paramref name="source"/>: <c>imported/&lt;source&gt;</c> and an extension, nothing else. The index is a cache that a merge, a
    /// mod or a person can have damaged, and what it names is deleted and moved: a path that is not in this shape (a folder, a source, another asset's file) is not an entry.
    /// </summary>
    private static bool IsArtifactOf(string source, string artifact)
    {
        string prefix = AssetImporter.CacheFolder + "/" + source;
        return VfsPath.TryParse("res://" + source, out string canonical, out _) && canonical == "res://" + source
            && artifact.StartsWith(prefix, StringComparison.Ordinal) && artifact.Length > prefix.Length + 1 && artifact[prefix.Length] == '.' && artifact.IndexOfAny(['/', '\\'], prefix.Length) < 0
            && !source.StartsWith(AssetImporter.CacheFolder + "/", StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="path"/> is a file in the folder the importer makes for <paramref name="source"/> (<c>imported/&lt;source&gt;/&lt;file&gt;</c>), a file of one name that is not hidden.</summary>
    private static bool IsSubAssetOf(string source, string path)
    {
        string folder = AssetImporter.CacheFolder + "/" + source + "/";
        return path.StartsWith(folder, StringComparison.Ordinal) && path.Length > folder.Length && path.IndexOfAny(['/', '\\'], folder.Length) < 0 && VfsPath.IsValidSegment(path[folder.Length..], out _) && !path[folder.Length..].StartsWith('.');
    }

    /// <summary>The index of the project at <paramref name="root"/> in <paramref name="files"/>; an empty one when there is none or it cannot be read (everything is then imported again).</summary>
    public static ImportIndex Load(VirtualFileSystem files, string root = "res://")
    {
        var index = new ImportIndex();
        string path = root + AssetImporter.CacheFolder + "/index.xml";
        if (!files.FileExists(path))
        {
            return index;
        }

        try
        {
            foreach (XmlNode node in XmlNode.Parse(files.ReadAllText(path), path).Children.Where(c => c.Name == "Import"))
            {
                if (node.Attribute("source") is { Length: > 0 } source && node.Attribute("artifact") is { Length: > 0 } artifact && IsArtifactOf(source, artifact))
                {
                    index._entries[source] = new ImportEntry(source, artifact, node.Attribute("key") ?? "", [.. node.Children.Where(c => c.Name == "Dependency").Select(c => c.Attribute("path") ?? "")],
                        [.. node.Children.Where(c => c.Name == "SubAsset" && c.Attribute("path") is { Length: > 0 } sub && IsSubAssetOf(source, sub)).Select(c => new ImportedSubAsset(c.Attribute("name") ?? "", c.Attribute("path")!))]);
                }
            }
        }
        catch (XmlParseException)
        {
            // A damaged index is as good as none.
        }

        return index;
    }

    public static void Save(VirtualFileSystem files, IEnumerable<ImportEntry> entries)
    {
        var root = new XmlNode("Imports");
        root.SetAttribute("version", AssetImporter.ImporterVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (ImportEntry entry in entries)
        {
            var node = new XmlNode("Import");
            node.SetAttribute("source", entry.Source);
            node.SetAttribute("artifact", entry.Artifact);
            node.SetAttribute("key", entry.Key);
            foreach (string dependency in entry.Dependencies)
            {
                var child = new XmlNode("Dependency");
                child.SetAttribute("path", dependency);
                node.Children.Add(child);
            }

            foreach (ImportedSubAsset sub in entry.SubAssets)
            {
                var child = new XmlNode("SubAsset");
                child.SetAttribute("name", sub.Name);
                child.SetAttribute("path", sub.Path);
                node.Children.Add(child);
            }

            root.Children.Add(node);
        }

        files.WriteAllText(Path, root.ToXml());
    }
}

/// <summary>
/// Loads models and textures the way a game wants them: the imported artifact when there is one (<see cref="AssetImporter"/>), the source file otherwise. A game that was never imported loads
/// from its sources, so the same call works everywhere. A package's files have artifacts when the package shipped them (it was imported as a folder of its own, its <c>imported/</c> is at
/// <c>mod://id/imported</c>), or when it is a folder of the game, which imports it with everything else (<c>mod://id/x</c> is <c>res://packages/id/x</c>, its artifact is in <c>res://imported/packages/id</c>). It does not check that the artifact is current: importing is the step that does.
/// </summary>
public sealed class ContentLoader(VirtualFileSystem files)
{
    private readonly Lock _indexLock = new(); // models are loaded on worker threads while the host asks for paths: the indexes are read and refreshed under it
    private readonly Dictionary<string, ImportIndex> _indexes = new(StringComparer.Ordinal);

    private readonly Lazy<AssetDatabase> _assets = new(() => new AssetDatabase(files));

    /// <summary>Which file has which UID, over the same files. The host sets its <see cref="AssetDatabase.Roots"/> (the mounted packages) once they are mounted.</summary>
    public AssetDatabase Assets => _assets.Value;

    /// <summary>What a script or a document names as a path: a <c>uid://</c> becomes the file that has it (<see cref="ContentException"/> when none does), anything else is returned as it is.</summary>
    public string ResolveAssetPath(string pathOrUid) => Assets.ResolvePath(pathOrUid);

    /// <summary>Reads the indexes (and the UIDs) again (after an import).</summary>
    public void Refresh()
    {
        lock (_indexLock)
        {
            _indexes.Clear();
        }

        if (_assets.IsValueCreated)
        {
            _assets.Value.Refresh();
        }
    }

    /// <summary>The virtual path of the artifact that replaces the asset at <paramref name="path"/>, or null when it was not imported.</summary>
    public string? ArtifactPathFor(string path) => ImportedFor(VfsPath.Normalize(path))?.Path;

    /// <summary>The virtual paths of the files the artifact of the asset at <paramref name="path"/> was made from (a shader's imported modules), or an empty list when it was not imported.</summary>
    public IReadOnlyList<string> ArtifactDependenciesFor(string path)
    {
        string canonical = VfsPath.Normalize(path);
        return ImportedFor(canonical) is { } imported ? [.. imported.Entry.Dependencies.Select(d => imported.Root + d)] : [];
    }

    // What a package shipped goes before what the game made of its files.
    private (ImportEntry Entry, string Root, string Path)? ImportedFor(string path) => ImportedAt(path) ?? (files.PathBehind(path) is { } behind ? ImportedAt(behind) : null);

    private (ImportEntry Entry, string Root, string Path)? ImportedAt(string path)
    {
        if (!ImportIndex.TryRootOf(path, out string root) || !path.StartsWith(root, StringComparison.Ordinal))
        {
            return null;
        }

        ImportIndex? index;
        lock (_indexLock)
        {
            if (!_indexes.TryGetValue(root, out index))
            {
                _indexes[root] = index = ImportIndex.Load(files, root);
            }
        }

        ImportEntry? entry = index.Find(path[root.Length..]);
        return entry is not null && files.FileExists(root + entry.Artifact) ? (entry, root, root + entry.Artifact) : null;
    }

    /// <summary>
    /// The imported sound that replaces the asset at <paramref name="path"/> (<c>res://sounds/door.ogg</c>, a <see cref="WsndFile"/>: its loop points and loudness, and the sound file or the samples), or null when it was not imported
    /// (the caller reads the source, which only a game in development has). A path that is a <c>.wsnd</c> file is read as it is.
    /// </summary>
    /// <exception cref="ContentException">The artifact is damaged.</exception>
    public WsndFile? LoadSound(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (AssetFormats.Sound.Matches(canonical))
        {
            return WsndFile.Read(files.ReadAllBytes(canonical), canonical);
        }

        return ImportedFor(canonical) is { } imported ? WsndFile.Read(files.ReadAllBytes(imported.Path), imported.Path) : null;
    }

    /// <summary>
    /// The environment map at <paramref name="path"/>: the imported cube map when there is one, a <c>.wtex</c> cube map as it is, and an <c>.hdr</c> picture that was not imported converted now (only a game in development has the source).
    /// </summary>
    /// <exception cref="ContentException">The file is damaged, is not an environment map, or is over a limit.</exception>
    public EnvironmentData LoadEnvironment(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (ImportedFor(canonical) is { } imported)
        {
            return EnvironmentData.FromWtex(imported.Path, files.ReadAllBytes(imported.Path));
        }

        byte[] bytes = files.ReadAllBytes(canonical);
        return AssetFormats.Texture.Matches(canonical) ? EnvironmentData.FromWtex(canonical, bytes) : EnvironmentData.FromEquirectangular(RadianceHdr.Read(canonical, bytes));
    }

    /// <summary>
    /// The model at <paramref name="path"/>. An imported one is its <c>.wmdl</c> and its textures, which are files of their own (<c>imported/&lt;path&gt;/&lt;n&gt;.wtex</c>): each is found where the model's folder has it and, when it is
    /// not there, by the UID the model lists for it (<see cref="AssetDatabase.Resolve"/>), and loaded by <see cref="TextureLoader"/>, transcoded for the GPU that <paramref name="options"/> describes (BC7, ASTC, or RGBA8).
    /// </summary>
    /// <exception cref="ContentException">The model or one of its textures is missing or damaged, or a glTF file is over a limit of <paramref name="options"/> (its vertices, its images). The files an imported model is made of are read through <see cref="ContentOptions.ReadFile"/> too.</exception>
    public ModelData LoadModel(string path, ContentOptions? options = null)
    {
        string canonical = VfsPath.Normalize(path);
        Func<string, byte[]> read = options?.ReadFile ?? files.ReadAllBytes;
        if (ImportedFor(canonical) is { } imported)
        {
            WmdlFile model = WmdlFile.Read(read(imported.Path), canonical);
            string folder = imported.Path[..^Path.GetExtension(imported.Path).Length]; // imported/models/car.gltf.wmdl: the textures are in imported/models/car.gltf/
            TextureCaps caps = options?.TextureCaps ?? TextureCaps.None;
            var textures = new List<TextureData>(model.Textures.Count);
            for (int i = 0; i < model.Textures.Count; i++)
            {
                WmdlTexture texture = model.Textures[i];
                if (options?.SkipTextures == true)
                {
                    textures.Add(new TextureData(texture.Name, Weft.Core.Graphics.PixelFormat.R8G8B8A8Unorm, 0, 0, [], false, SamplerData.Default));
                    continue;
                }

                var reference = new AssetRef($"{folder}/{i.ToString(CultureInfo.InvariantCulture)}{AssetFormats.Texture.Extension}", texture.Uid);
                string file = Assets.Resolve(reference)
                    ?? throw new ContentException($"'{canonical}' needs its texture '{texture.Name}' ({reference.Path}, {(texture.Uid.IsNone ? "no uid" : texture.Uid.ToString())}), which is not there. Import the model again.");
                byte[] bytes = read(file);
                if (model.ImportHash.Span.IndexOfAnyExcept((byte)0) >= 0 && !WtexFile.Read(bytes, file).ImportHash.Span.SequenceEqual(model.ImportHash.Span))
                {
                    // The files of one import all have the key of that import: a texture of another is from a different version of the model (an import that was interrupted, or a file that was copied over).
                    throw new ContentException($"'{canonical}' and its texture '{texture.Name}' ({file}) are not from the same import. Import the model again.");
                }

                textures.Add(TextureLoader.Load(texture.Name, bytes, TextureLoader.IsSrgb(file, bytes), caps));
            }

            return model.ToModelData(textures);
        }

        options ??= new ContentOptions();
        return GltfLoader.Load(canonical, new ContentOptions
        {
            TextureCaps = options.TextureCaps,
            GenerateMips = options.GenerateMips,
            DeferTextures = options.DeferTextures || options.SkipTextures, // a deferred image is not decoded; with SkipTextures nobody reads it either
            OptimizeMeshes = options.OptimizeMeshes,
            ReadFile = read,
            MaxVertices = options.MaxVertices,
            MaxImagePixels = options.MaxImagePixels,
        });
    }

    /// <summary>
    /// The animation clips of the model at <paramref name="path"/>, in the order of the file, and its skeleton: all there is to read of a file that others take their clips from (<c>res://anims/walk.glb</c>). Of an imported model only
    /// the <c>.wmdl</c> is read, not its textures; one that was not imported is read from its source.
    /// </summary>
    /// <exception cref="ContentException">The model is missing or damaged.</exception>
    public Animation.ModelAnimations LoadAnimations(string path)
    {
        string canonical = VfsPath.Normalize(path);
        if (ImportedFor(canonical) is { } imported)
        {
            var file = WmdlFile.Read(files.ReadAllBytes(imported.Path), canonical);
            return file.ReadAnimations() with { Sockets = file.Sockets };
        }

        ModelData model = LoadModel(canonical, new ContentOptions { SkipTextures = true });
        return new Animation.ModelAnimations(model.Skins, model.Animations, model.Skins.Count > 0 && model.Meshes.Any(static mesh => mesh.SkinVertices is { Length: > 0 }));
    }

    /// <summary>
    /// The collision shape of the imported model at <paramref name="path"/> (its <c>&lt;Collision/&gt;</c> setting, baked when it was imported): <see cref="ModelCollision.None"/> when the model was imported without one. Only the
    /// <c>.wmdl</c> is read, not its textures. A model that was never imported (a glTF read as it is) has no baked shape, so this is an error for it: <c>ModelCollision.Bake</c> makes one from a loaded model.
    /// </summary>
    /// <exception cref="ContentException">The model is missing, damaged or not imported.</exception>
    public ModelCollision LoadModelCollision(string path)
    {
        string canonical = VfsPath.Normalize(path);
        return ImportedFor(canonical) is { } imported
            ? WmdlFile.Read(files.ReadAllBytes(imported.Path), canonical).ReadCollision()
            : throw new ContentException($"'{canonical}' is not an imported model, so it has no collision shape baked in. Import the game's assets (the editor does it, or Weft.Runtime --import).");
    }

    /// <summary>
    /// The ragdoll of the imported model at <paramref name="path"/> (its <c>&lt;Ragdoll/&gt;</c> setting, made when it was imported): <see cref="ModelRagdoll.None"/> when the model was imported without one. Only the
    /// <c>.wmdl</c> is read, not its textures.
    /// </summary>
    /// <exception cref="ContentException">The model is missing, damaged or not imported.</exception>
    public ModelRagdoll LoadModelRagdoll(string path)
    {
        string canonical = VfsPath.Normalize(path);
        return ImportedFor(canonical) is { } imported
            ? WmdlFile.Read(files.ReadAllBytes(imported.Path), canonical).ReadRagdoll()
            : throw new ContentException($"'{canonical}' is not an imported model, so it has no ragdoll made for it. Import the game's assets (the editor does it, or Weft.Runtime --import).");
    }

    /// <summary>
    /// The image at <paramref name="path"/> as a texture. An imported one (<c>imported/&lt;path&gt;.wtex</c>) has the color space and mips it was imported with (<paramref name="srgb"/> and <paramref name="mipmaps"/> are
    /// for the source), transcoded for <paramref name="caps"/> (<see cref="TextureLoader"/>). A <c>.wtex</c> or a KTX 2 file that was not imported is loaded as it is.
    /// </summary>
    public TextureData LoadTexture(string path, bool srgb, TextureCaps caps, SamplerData? sampler = null, bool mipmaps = true)
    {
        string canonical = VfsPath.Normalize(path);
        if (ImportedFor(canonical) is { } imported)
        {
            byte[] file = files.ReadAllBytes(imported.Path);
            return TextureLoader.Load(canonical, file, TextureLoader.IsSrgb(canonical, file), caps, sampler); // the artifact knows which it is
        }

        byte[] bytes = files.ReadAllBytes(canonical);
        return TextureLoader.IsTexture(bytes) ? TextureLoader.Load(canonical, bytes, srgb, caps, sampler ?? SamplerData.Default) : ImageDecoder.Decode(canonical, bytes, srgb, sampler ?? SamplerData.Default, mipmaps);
    }
}
