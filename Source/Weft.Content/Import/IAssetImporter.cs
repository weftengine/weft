using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Environments;
using Weft.Content.FileSystem;
using Weft.Content.Models;
using Weft.Content.Textures;
using Weft.Core.Assets;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using UfbxApi = Weft.Native.Ufbx.Ufbx;

namespace Weft.Content.Import;

/// <summary>
/// A file an import makes beside its artifact (a model's texture): <c>imported/&lt;source&gt;/&lt;file name&gt;</c>, a sub-asset of the source with a UID of its own (<see cref="ImportContext.SubAsset"/>).
/// </summary>
/// <param name="Name">The sub-asset's name in the sidecar (<c>texture/albedo</c>).</param>
/// <param name="FileName">The name of the file in the sub-asset folder of the artifact (<c>0.wtex</c>).</param>
/// <param name="Bytes">The file.</param>
/// <param name="Uid">The sub-asset's UID: the one the sidecar lists for <paramref name="Name"/>.</param>
public sealed record ImportSubFile(string Name, string FileName, byte[] Bytes, AssetUid Uid);

/// <summary>What an importer made: the artifact's bytes and the extension that is added to the source's name (<c>.wmdl</c>), and the files that belong to it.</summary>
public sealed record ImportResult(byte[] Bytes, string ArtifactExtension)
{
    /// <summary>
    /// The files that are part of the artifact and are not in it (a model's textures): each is written to <c>imported/&lt;source&gt;/&lt;file name&gt;</c>, is in the index with the artifact, is moved, replaced and deleted with it,
    /// and has its UID in <c>imported/assets.xml</c>. They are written before the artifact, and all of them or none.
    /// </summary>
    public IReadOnlyList<ImportSubFile> SubAssets { get; init; } = [];

    /// <summary>
    /// Whether the artifact and its sub-asset files are on the common container (<see cref="Formats.BinaryAsset"/>) and want the header filled in: the importer writes them before it knows the sidecar's UID and
    /// the import key, so it does not set them; the artifact gets the asset's UID, each sub-asset file the UID it was given, and all of them the first 16 bytes of the import key.
    /// </summary>
    public bool StampHeaders { get; init; }
}

/// <summary>
/// One kind of asset <see cref="AssetImporter"/> can turn into an artifact: a name, the extensions it takes, a fingerprint (part of the key, so changing what it writes imports again) and a function
/// from source to artifact. Importers do not touch the index, the keys or the files: they read through <see cref="ImportContext"/>, which records what they read.
/// </summary>
public interface IAssetImporter
{
    /// <summary>Names the importer in the key.</summary>
    string Name { get; }

    /// <summary>The extensions it takes, with the dot, in lower case.</summary>
    IReadOnlyList<string> Extensions { get; }

    /// <summary>Everything that changes what it writes and is not in the asset or its <c>.wimp</c>: its own version, the version and the options of the tools it calls.</summary>
    string Fingerprint { get; }

    /// <summary>The fingerprint for <paramref name="source"/> (defaults to <see cref="Fingerprint"/>): an importer that converts some extensions through another tool adds that tool's version only for those files, so the rest keep their keys.</summary>
    string FingerprintFor(string source) => Fingerprint;

    /// <summary>
    /// Whether the importer takes this file of one of its extensions. An importer for an extension that holds other things too (a node graph that is a material's shader, among the animation graphs) says no to
    /// the others, which are then not importable at all: no status, no entry in the index. The default takes every file.
    /// </summary>
    /// <param name="source">The path of the file relative to <c>res://</c>.</param>
    /// <param name="bytes">The file.</param>
    bool Takes(string source, byte[] bytes) => true;

    /// <summary>
    /// Whether the importer reads <see cref="ImportSettings.MaxSize"/> for this file, and so the game's default for it (<see cref="Packages.GameManifest.ImportMaxSize"/>): the images and models that are decoded here. It is
    /// part of the key only for those, so changing the default imports nothing else again. No by default.
    /// </summary>
    /// <param name="source">The path of the file relative to <c>res://</c>.</param>
    bool UsesMaxSize(string source) => false;

    /// <summary>
    /// Whether the importer reads <see cref="ImportSettings.Rdo"/> for this file, and so the game's default for it (<see cref="Packages.GameManifest.ImportRdo"/>): the images and models whose textures are encoded here. The same files
    /// as <see cref="UsesMaxSize"/> by default.
    /// </summary>
    /// <param name="source">The path of the file relative to <c>res://</c>.</param>
    bool UsesRdo(string source) => UsesMaxSize(source);

    /// <summary>The artifact of the asset, or null when the asset is not one (a shader module that only other shaders import): it then has no entry in the index.</summary>
    /// <exception cref="ContentException">The asset cannot be imported.</exception>
    ImportResult? Import(ImportContext context);
}

/// <summary>An asset being imported: its bytes, its settings, and the files it reads, which become the artifact's dependencies.</summary>
public sealed class ImportContext
{
    private readonly VirtualFileSystem _files;

    internal ImportContext(VirtualFileSystem files, string source, byte[] bytes, ImportSettings settings, IReadOnlyList<ImportSubAsset>? recovered = null)
    {
        _files = files;
        Source = source;
        Bytes = bytes;
        Settings = settings;
        foreach (ImportSubAsset sub in settings.SubAssets)
        {
            _subAssets[sub.Name] = sub.Uid;
        }

        // A sub-asset whose file the last import made but whose name the sidecar lost (the sidecar was deleted) keeps the UID the file has: it is written to the sidecar again like a new one.
        foreach (ImportSubAsset sub in recovered ?? [])
        {
            if (_subAssets.TryAdd(sub.Name, sub.Uid))
            {
                NewSubAssets.Add(sub);
            }
        }
    }

    /// <summary>The names this import asked for: the sidecar keeps the others until it has too many (<see cref="ImportSidecar.PruneAbove"/>).</summary>
    internal HashSet<string> RequestedSubAssets { get; } = new(StringComparer.Ordinal);

    private readonly Dictionary<string, AssetUid> _subAssets = new(StringComparer.Ordinal);

    /// <summary>The path of the asset relative to <c>res://</c>.</summary>
    public string Source { get; }

    /// <summary>The path of the asset: <c>res://</c> and <see cref="Source"/>.</summary>
    public string SourcePath => "res://" + Source;

    public byte[] Bytes { get; }

    public ImportSettings Settings { get; }

    internal List<string> Read { get; } = [];

    private readonly object _readLock = new();
    private readonly Dictionary<string, byte[]> _readHashes = new(StringComparer.Ordinal);

    /// <summary>The SHA-256 of each file <see cref="ReadFile"/> read, by path relative to <c>res://</c>: the key of the import uses them instead of reading the files again.</summary>
    internal IReadOnlyDictionary<string, byte[]> ReadHashes
    {
        get
        {
            lock (_readLock)
            {
                return new Dictionary<string, byte[]>(_readHashes, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>Where the importer says what it is doing (a model's texture jobs say which texture is done): the editor shows it with the asset's name. Null when nobody listens.</summary>
    internal Action<string>? ProgressSink { get; init; }

    /// <summary>Says how far the import is (<c>texture 12/72: floor.png</c>). May be called from any thread; it does nothing when nobody listens.</summary>
    /// <param name="message">A short line, without the asset's name.</param>
    public void Report(string message) => ProgressSink?.Invoke(message);

    /// <summary>The sub-assets this import asked for that its <c>.wimp</c> did not list yet: the importer writes them there after the import.</summary>
    internal List<ImportSubAsset> NewSubAssets { get; } = [];

    /// <summary>
    /// The UID of a file this import makes from the asset (<c>material/paint</c>, <c>texture/albedo</c>): the one the <c>.wimp</c> lists for the name, or a new one that is written to it after the import. The same
    /// name gets the same UID in every later import, so a reference to the file survives re-importing the asset.
    /// </summary>
    /// <exception cref="ContentException">The name is empty, longer than 256 characters, or has a control character or white space at its ends.</exception>
    public AssetUid SubAsset(string name)
    {
        if (name.Length is 0 or > 256 || name != name.Trim() || name.Any(char.IsControl))
        {
            throw new ContentException($"'{Source}': '{name}' is not a name a sub-asset can have (1 to 256 characters, no control characters, no white space at the ends).");
        }

        RequestedSubAssets.Add(name);
        if (!_subAssets.TryGetValue(name, out AssetUid uid))
        {
            uid = AssetUid.New();
            _subAssets[name] = uid;
            NewSubAssets.Add(new ImportSubAsset(name, uid));
        }

        return uid;
    }

    /// <summary>
    /// A reference to another asset as a sidecar writes it (a path relative to <c>res://</c>, a virtual path, or a <c>uid://</c>) as a reference with both parts: the path normalized and the UID the file at that path has
    /// now (none when there is no such file yet, or it has none). The file is not read as a dependency: it is not made into this asset's artifact, so a change to it imports nothing again.
    /// </summary>
    /// <exception cref="ContentException">The text is a <c>uid://</c> that is not valid, or a path with a <c>|</c> or a control character in it.</exception>
    public AssetRef ResolveReference(string reference)
    {
        if (reference.StartsWith(AssetUid.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return AssetUid.TryParse(reference, out AssetUid uid) ? AssetRef.FromUid(uid) : throw new ContentException($"'{Source}': '{reference}' is not a valid asset uid.");
        }

        string path = VfsPath.Normalize(VfsPath.IsVirtual(reference) ? reference : "res://" + reference);
        return path.Contains(AssetRef.Separator, StringComparison.Ordinal) || path.Any(char.IsControl)
            ? throw new ContentException($"'{Source}': '{reference}' is not a path an asset reference can hold.")
            : new AssetRef(path, new AssetDatabase(_files).UidOf(path));
    }

    /// <summary>As <see cref="ResolveReference(string)"/>, for a reference that may have both parts already: it is kept then, and an empty one stays empty.</summary>
    public AssetRef ResolveReference(AssetRef reference) => reference.IsEmpty || (reference.HasPath && !reference.Uid.IsNone && VfsPath.IsVirtual(reference.Path)) ? reference : ResolveReference(reference.HasPath ? reference.Path : reference.Uid.ToString());

    /// <summary>Reads a file of the project (or of a mounted package); one under <c>res://</c> other than the asset becomes a dependency. Any thread may call it.</summary>
    public byte[] ReadFile(string path)
    {
        string normalized = VfsPath.Normalize(path);
        byte[] bytes = _files.ReadAllBytes(normalized);
        Depend(normalized);
        if (normalized != SourcePath && normalized.StartsWith("res://", StringComparison.Ordinal))
        {
            // Hashed here, by the thread that read it (a model's texture jobs run at once), so that the key of the import does not read the file a second time: and it is the hash of what was read, not of what is there later.
            byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes);
            lock (_readLock)
            {
                _readHashes[normalized["res://".Length..]] = hash;
            }
        }

        return bytes;
    }

    /// <summary>Says that the import depends on a file without reading it through <see cref="ReadFile"/> (a tool read it).</summary>
    public void Depend(string path)
    {
        string normalized = VfsPath.Normalize(path);
        if (normalized != SourcePath && normalized.StartsWith("res://", StringComparison.Ordinal))
        {
            lock (_readLock)
            {
                Read.Add(normalized["res://".Length..]);
            }
        }
    }

    /// <summary>The file on disk behind a virtual path, for tools that read files themselves; null when it is not a plain file (a zip, a pack).</summary>
    public string? PhysicalPath(string path) => _files.TryGetPhysicalPath(path);

    /// <summary>The folder on disk that <c>res://</c> is; null when the project is not a plain folder.</summary>
    public string? PhysicalRoot
    {
        get
        {
            if (PhysicalPath(SourcePath) is not { } physical)
            {
                return null;
            }

            string full = Path.GetFullPath(physical);
            string tail = Path.DirectorySeparatorChar + Source.Replace('/', Path.DirectorySeparatorChar);
            return full.EndsWith(tail, StringComparison.Ordinal) ? full[..^tail.Length] : null;
        }
    }
}

/// <summary>
/// Model sources (glTF, FBX, OBJ, COLLADA) into <see cref="WmdlFile"/>s (<c>imported/&lt;source&gt;.wmdl</c>), each of their textures into a <see cref="WtexFile"/> sub-asset (<c>imported/&lt;source&gt;/&lt;n&gt;.wtex</c>, the portable form: GPU-compressed unless the
/// settings say otherwise), and each of their materials into a <see cref="Weft.Content.Materials.MaterialAsset"/> sub-asset (<c>imported/&lt;source&gt;/m&lt;n&gt;.wmat</c>). A texture is written once however many materials use it, with the UID the sidecar keeps for it. The sidecar's <c>&lt;MaterialRemap/&gt;</c>, <c>&lt;Socket/&gt;</c> and <c>&lt;Clip/&gt;</c> elements go into the model file, and so does the collision shape its <c>&lt;Collision/&gt;</c> asks for (<see cref="ModelCollision"/>) and the ragdoll its <c>&lt;Ragdoll/&gt;</c> asks for (<see cref="ModelRagdoll"/>).
/// </summary>
/// <param name="parallelism">How many textures are imported at once and how much memory they may hold together; null for <see cref="ImportParallelism.Default"/>. The files are the same bytes whatever it is.</param>
public sealed class ModelImporter(ImportParallelism? parallelism = null) : IAssetImporter
{
    private readonly ImportParallelism _parallelism = parallelism ?? ImportParallelism.Default;

    public string Name => "model";

    public IReadOnlyList<string> Extensions { get; } = AssetFormats.ExtensionsOfType("model");

    public bool UsesMaxSize(string source) => true;

    public string Fingerprint => "7; wmdl " + WmdlFile.FormatVersion.ToString(CultureInfo.InvariantCulture) + "; wtex " + WtexFile.FormatVersion.ToString(CultureInfo.InvariantCulture) + "; " + BasisEncoder.Settings;

    public string FingerprintFor(string source) =>
        AssetFormats.Fbx.Matches(source) || AssetFormats.Obj.Matches(source)
            ? Fingerprint + "; ufbx " + UfbxApi.SourceVersion.ToString(CultureInfo.InvariantCulture)
            : AssetFormats.Dae.Matches(source) ? Fingerprint + "; " + ColladaConverter.Reader
            : Fingerprint;

    /// <summary>
    /// The names a model's materials and textures have as sub-assets: <c>material/&lt;name&gt;</c> (<c>material/&lt;index&gt;</c> for one with no name) and <c>texture/&lt;name&gt;</c>. Names are what a UID is kept by, so they
    /// must not depend on the order of the glTF where that can be helped: textures that have the same name (one image used as colour and as data, or with two samplers) are told apart by what they are, the sRGB
    /// texture with the default sampler keeping the plain name and the others getting <c>@linear</c>, <c>@srgb,nearest-repeat-repeat</c>… A name that is still taken gets <c>#&lt;index&gt;</c> after it (materials with
    /// one name, for one), so every material and texture has a name of its own, and the same one every time the model is imported.
    /// </summary>
    internal static List<string> SubAssetNames(ModelData model)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        for (int i = 0; i < model.Materials.Count; i++)
        {
            names.Add(Unique(taken, "material/", model.Materials[i].Name, i, null));
        }

        var labelCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (TextureData texture in model.Textures)
        {
            labelCounts[texture.Name.Trim()] = labelCounts.GetValueOrDefault(texture.Name.Trim()) + 1;
        }

        for (int i = 0; i < model.Textures.Count; i++)
        {
            TextureData texture = model.Textures[i];
            names.Add(Unique(taken, "texture/", texture.Name, i, labelCounts[texture.Name.Trim()] > 1 ? RoleOf(texture) : null));
        }

        return names;
    }

    /// <summary>What a texture is used as, for telling apart textures of one name: null for the colour texture with the default sampler.</summary>
    private static string? RoleOf(TextureData texture)
    {
        if (texture.Srgb && texture.Sampler == SamplerData.Default)
        {
            return null;
        }

        string sampler = texture.Sampler == SamplerData.Default ? "" : $",{texture.Sampler.Filter}{(texture.Sampler.Mipmaps ? "" : "-nomips")}-{texture.Sampler.WrapU}-{texture.Sampler.WrapV}";
        return ((texture.Srgb ? "srgb" : "linear") + sampler).ToLowerInvariant();
    }

    private static string Unique(HashSet<string> taken, string prefix, string name, int index, string? role)
    {
        string label = name.Trim();
        string candidate = Cut(prefix + (label.Length == 0 || label.Any(char.IsControl) ? index.ToString(CultureInfo.InvariantCulture) : label), role is null ? 240 : 200);
        if (role is not null)
        {
            candidate += "@" + role;
        }

        string result = candidate;
        for (int attempt = 0; !taken.Add(result); attempt++)
        {
            result = candidate + "#" + index.ToString(CultureInfo.InvariantCulture) + (attempt == 0 ? "" : "." + attempt.ToString(CultureInfo.InvariantCulture));
        }

        return result;
    }

    /// <summary>The text cut to at most <paramref name="length"/> characters, not in the middle of a surrogate pair (half of one is not text, and a sidecar could not hold it).</summary>
    private static string Cut(string text, int length)
    {
        if (text.Length <= length)
        {
            return text;
        }

        string cut = text[..length];
        return (char.IsHighSurrogate(cut[^1]) ? cut[..^1] : cut).TrimEnd();
    }

    /// <summary>The name a material slot is remapped by: the glTF material's name, or its index when it has none.</summary>
    private static string SlotName(MaterialData material, int index) => material.Name.Trim().Length > 0 ? material.Name : index.ToString(CultureInfo.InvariantCulture);

    public ImportResult? Import(ImportContext context)
    {
        ModelData model = ModelLoader.Load(context.SourcePath, new ContentOptions
        {
            TextureCaps = TextureCaps.None,
            OptimizeMeshes = context.Settings.Optimize,
            BuildClusters = context.Settings.Optimize,
            MaxTextureSize = context.Settings.MaxTextureSize,
            ReadFile = context.ReadFile,
            DeferTextures = true,
        });

        // The UIDs of the model's materials and textures are minted now and kept in its .wimp, so that they are the same in every import.
        List<string> names = SubAssetNames(model);
        if (names.Count > WmdlFile.MaxMaterials)
        {
            throw new ContentException($"'{context.Source}' has {model.Materials.Count} materials and {model.Textures.Count} textures; a model has at most {WmdlFile.MaxMaterials} of both together (a sidecar lists at most that many sub-assets).");
        }

        if (model.Meshes.Count > WmdlFile.MaxMeshes)
        {
            throw new ContentException($"'{context.Source}' has {model.Meshes.Count} primitives; a model has at most {WmdlFile.MaxMeshes}. Merge its primitives (one for each material is enough) in the tool that made it.");
        }

        var uids = new List<AssetUid>(names.Count);
        foreach (string name in names)
        {
            uids.Add(context.SubAsset(name));
        }

        var normalMaps = new HashSet<int>();
        var twoChannelNormals = new HashSet<int>();
        var multiChannel = new HashSet<int>();
        foreach (MaterialData material in model.Materials)
        {
            foreach ((TextureRef reference, bool isNormalMap) in material.TextureReferences())
            {
                if (isNormalMap)
                {
                    normalMaps.Add(reference.Texture);
                }
            }

            if (material.NormalTexture is { } norm)
            {
                twoChannelNormals.Add(norm.Texture);
            }

            if (material.ClearcoatNormalTexture is { } coatNorm)
            {
                twoChannelNormals.Add(coatNorm.Texture);
            }

            // A texture shared with a 3- or 4-channel slot (e.g. anisotropy direction+strength in RGB) must keep all channels as BC7, not two-channel BC5.
            TextureRef?[] multiChannelSlots =
            [
                material.BaseColorTexture,
                material.MetallicRoughnessTexture,
                material.OcclusionTexture,
                material.EmissiveTexture,
                material.ClearcoatTexture,
                material.ClearcoatRoughnessTexture,
                material.SheenColorTexture,
                material.SheenRoughnessTexture,
                material.SpecularTexture,
                material.SpecularColorTexture,
                material.AnisotropyTexture,
            ];
            foreach (TextureRef? slot in multiChannelSlots)
            {
                if (slot is { } r)
                {
                    multiChannel.Add(r.Texture);
                }
            }
        }

        twoChannelNormals.ExceptWith(multiChannel);

        // A texture is a file of its own, written once: the model's textures are already one for each image, sampler and colour space that a material uses. They are decoded and encoded a few at a time (the encoder is
        // slow and a 4K image is 64 MB), each by a job that holds what it says it needs; the files are the same bytes whatever the number of jobs, and are put in the order of the model.
        var subAssets = new List<ImportSubFile>(model.Textures.Count + model.Materials.Count);
        var textureUids = new List<AssetUid>(model.Textures.Count);
        for (int i = 0; i < model.Textures.Count; i++)
        {
            textureUids.Add(uids[model.Materials.Count + i]);
        }

        byte[][] textureFiles = EncodeTextures(context, model, textureUids, normalMaps, twoChannelNormals);
        for (int i = 0; i < model.Textures.Count; i++)
        {
            subAssets.Add(new ImportSubFile(names[model.Materials.Count + i], i.ToString(CultureInfo.InvariantCulture) + AssetFormats.Texture.Extension, textureFiles[i], textureUids[i]));
        }

        // Each glTF material becomes a .wmat sub-asset referencing the imported textures and carrying the sidecar's material UID.
        for (int i = 0; i < model.Materials.Count; i++)
        {
            Materials.MaterialAsset matAsset = Materials.MaterialMapper.FromMaterialData(
                model.Materials[i],
                uids[i],
                texIndex => new AssetRef($"res://imported/{context.Source}/{texIndex}{AssetFormats.Texture.Extension}", textureUids[texIndex]));
            byte[] matBytes = System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + matAsset.ToXml());
            subAssets.Add(new ImportSubFile(names[i], "m" + i.ToString(CultureInfo.InvariantCulture) + AssetFormats.Material.Extension, matBytes, uids[i]));
        }

        // The slots: the UID of each material and the .wmat the sidecar says replaces it.
        var slots = new List<WmdlMaterialSlot>(model.Materials.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < model.Materials.Count; i++)
        {
            string slot = SlotName(model.Materials[i], i);
            MaterialRemap? remap = context.Settings.MaterialRemaps.FirstOrDefault(r => r.Slot == slot);
            if (remap is not null)
            {
                used.Add(slot);
            }

            slots.Add(new WmdlMaterialSlot(uids[i], remap is null ? default : context.ResolveReference(remap.Ref)));
        }

        foreach (MaterialRemap remap in context.Settings.MaterialRemaps.Where(r => !used.Contains(r.Slot)))
        {
            Log.Warn("Content", $"{context.SourcePath}: the sidecar remaps the material slot '{remap.Slot}', which the model does not have.");
        }

        foreach (ImportClip clip in context.Settings.Clips.Where(static c => c.RootMotion != RootMotionParts.All))
        {
            AnimationClipData? named = model.Animations.FirstOrDefault(a => a.Name == clip.Name);
            if (named is null)
            {
                Log.Warn("Content", $"{context.SourcePath}: the import settings say what the clip '{clip.Name}' moves, which the model does not have.");
                continue;
            }

            named.RootMotion = clip.RootMotion;
        }

        // The collision shape the sidecar asks for, made from the geometry now so that a game never has to.
        ModelCollision? collision = context.Settings.Collision is { Kind: not CollisionKind.None } collisionSettings ? ModelCollision.Bake(model, collisionSettings) : null;

        // The ragdoll, made from the skeleton and the weights of the skin.
        ModelRagdoll? ragdoll = context.Settings.Ragdoll is { } ragdollSettings ? ModelRagdoll.Generate(model, ragdollSettings) : null;

        byte[] bytes;
        try
        {
            bytes = WmdlFile.Write(model, new WmdlWriteOptions { TextureUids = textureUids, MaterialSlots = slots, Sockets = SocketsOn(model, context), Skeleton = context.ResolveReference(context.Settings.Skeleton), Collision = collision, Ragdoll = ragdoll });
        }
        catch (ArgumentException e)
        {
            throw new ContentException($"'{context.Source}' cannot be a model file: {e.Message}", e); // the glTF is not one this format can hold: that is this asset's failure, not the run's
        }

        return new ImportResult(bytes, AssetFormats.Model.Extension) { SubAssets = subAssets, StampHeaders = true };
    }

    /// <summary>
    /// The sockets of the sidecar as the game needs them: on a joint, or on the model itself. A node of the file that is no joint (a muzzle on a gun, an empty in a hand) is not kept in the model, so a socket on one is put on the
    /// joint that the node hangs from, where the node is.
    /// </summary>
    private static List<ImportSocket> SocketsOn(ModelData model, ImportContext context)
    {
        SkinData? skin = model.Skins.Count > 0 ? model.Skins[0] : null;
        var sockets = new List<ImportSocket>(context.Settings.Sockets.Count);
        foreach (ImportSocket socket in context.Settings.Sockets)
        {
            if (socket.Node.Length == 0 || skin?.FindJoint(socket.Node) >= 0)
            {
                sockets.Add(socket);
                continue;
            }

            int found = -1;
            for (int i = 0; i < model.Nodes.Count && found < 0; i++)
            {
                found = model.Nodes[i].Name == socket.Node ? i : -1;
            }

            if (found < 0)
            {
                Log.Warn("Content", $"{context.SourcePath}: the socket '{socket.Name}' is on the node '{socket.Node}', which the model does not have.");
                sockets.Add(socket);
                continue;
            }

            ModelNode node = model.Nodes[found];
            JointPlace on = JointPlace.Of(node.World);
            JointPlace from = node.Joint >= 0 ? JointPlace.Of(skin!.RestMatrices[node.Joint]) : new JointPlace(Vector3.Zero, Quaternion.Identity, Vector3.One);
            Quaternion back = Quaternion.Inverse(from.Rotation);
            sockets.Add(new ImportSocket(
                socket.Name,
                node.Joint >= 0 ? skin!.Joints[node.Joint].Name : "",
                Vector3.Transform(on.Position + Vector3.Transform(socket.Position, on.Rotation) - from.Position, back),
                Quaternion.Normalize(Quaternion.Concatenate(Quaternion.Concatenate(socket.Rotation, on.Rotation), back))));
        }

        return sockets;
    }

    private byte[][] EncodeTextures(ImportContext context, ModelData model, List<AssetUid> textureUids, HashSet<int> normalMaps, HashSet<int> twoChannelNormals)
    {
        int count = model.Textures.Count;
        var files = new byte[count][];
        int done = 0;
        int threads = Math.Max(BasisEncoder.MinimumThreadsFor(context.Settings.RdoEnabled), Environment.ProcessorCount / _parallelism.Parallelism); // the processors are shared by the textures in flight
        var jobs = new ImportJobs(_parallelism);
        jobs.Run(
            count,
            i =>
            {
                // What the job needs while it decodes: the file, the picture the decoder makes and the chain it is kept as. It says less once the picture is gone.
                TextureJob.Input input = TextureJob.Plan(model.DeferredTextures[i].Read(), context.Settings.MaxTextureSize);
                return (input, input.DecodeBytes);
            },
            (i, input, lease) =>
            {
                DeferredTexture texture = model.DeferredTextures[i];
                var wtex = new WtexSettings { Flags = twoChannelNormals.Contains(i) ? WtexTraits.NormalMapRG : WtexTraits.None };
                files[i] = TextureJob.Run(texture, input, lease, context.Settings, normalMaps.Contains(i), wtex, new WtexWriteOptions { Uid = textureUids[i] }, threads);
                context.Report($"texture {Interlocked.Increment(ref done)}/{count}: {texture.Name}");
            });
        return files;
    }
}

/// <summary>
/// PNG and JPEG images, and KTX 2 files, into <see cref="WtexFile"/> textures in their portable form (<c>imported/&lt;source&gt;.wtex</c>). An image is decoded, gets its mip chain, and is GPU-compressed
/// (<see cref="BasisEncoder"/>: UASTC, transcoded to what the GPU samples when it is loaded) unless the settings say otherwise (<c>compression="none"</c> keeps RGBA8, which is also what an image under 4
/// pixels a side gets). A KTX 2 file is a source whose payload is rewrapped as it is (<see cref="WtexFile.FromKtx2"/>): nothing is encoded again, and one that cannot be rewrapped is refused. The settings
/// <c>group</c>, <c>lodBias</c>, <c>channels</c>, <c>alphaCoverage</c> and <c>alphaCutoff</c> are kept in the texture file. An image bigger than <c>maxSize</c> is made smaller before its mips are built
/// (<see cref="ImageDecoder.Downscale"/>), and so is each texture of a model (the model's <c>maxSize</c>, or the game's).
/// </summary>
public sealed class ImageImporter : IAssetImporter
{
    public string Name => "image";

    public IReadOnlyList<string> Extensions { get; } = AssetFormats.ExtensionsOfType("texture");

    public bool UsesMaxSize(string source) => !AssetFormats.Ktx2.Matches(source); // a .ktx2 keeps its payload

    public string Fingerprint => "5; wtex " + WtexFile.FormatVersion.ToString(CultureInfo.InvariantCulture) + "; " + BasisEncoder.Settings;

    public ImportResult? Import(ImportContext context)
    {
        ImportSettings settings = context.Settings;
        bool mask = settings.Channels == WtexChannels.R;
        if (mask && settings.NormalMap)
        {
            throw new ContentException($"'{context.Source}': a texture cannot be a normal map (normalMap) and a mask of one channel (channels=\"r\") at once.");
        }

        var wtex = new WtexSettings
        {
            Flags = settings.AlphaCoverage ? WtexTraits.AlphaCoverage : WtexTraits.None,
            Group = settings.Group,
            LodBias = settings.LodBias,
            AlphaCutoff = settings.AlphaCutoff,
            Channels = settings.Channels,
        };

        if (AssetFormats.Ktx2.Matches(context.Source) || Ktx2Loader.IsKtx2(context.Bytes))
        {
            return new ImportResult(WtexFile.FromKtx2(context.Source, context.Bytes, wtex), AssetFormats.Texture.Extension);
        }

        bool srgb = settings.Srgb && !settings.NormalMap && !mask;
        WtexSettings encoded = settings.NormalMap ? wtex with { Flags = wtex.Flags | WtexTraits.NormalMapRG } : wtex;
        using PixelPyramid pyramid = ImageDecoder.DecodePyramid(context.Source, context.Bytes, srgb, settings.Mips, settings.MaxTextureSize, settings.AlphaCoverage ? settings.AlphaCutoff : null);
        return new ImportResult(TextureEncoder.Encode(context.Source, pyramid, srgb, SamplerData.Default, settings.NormalMap, settings.Compression, encoded, null, settings.RdoEnabled, Environment.ProcessorCount), AssetFormats.Texture.Extension);
    }
}

/// <summary>
/// Radiance <c>.hdr</c> and OpenEXR <c>.exr</c> pictures, which are equirectangular environment maps, into <see cref="WtexFile"/> cube maps of half floats with their mip chain (<c>imported/&lt;source&gt;.wtex</c>, <see cref="EnvironmentData"/>).
/// The sidecar has no settings for them. A cooked game keeps the file as it is.
/// </summary>
public sealed class EnvironmentImporter : IAssetImporter
{
    public string Name => "environment";

    public IReadOnlyList<string> Extensions { get; } = AssetFormats.ExtensionsOfType("environment");

    public string Fingerprint => "1; wtex " + WtexFile.FormatVersion.ToString(CultureInfo.InvariantCulture);

    public ImportResult? Import(ImportContext context)
    {
        HdrImage image = HdrImage.Read(context.Source, context.Bytes);
        if (image.Width != image.Height * 2)
        {
            Log.Warn("Content", $"{context.SourcePath}: an environment map is an equirectangular picture, twice as wide as it is tall; this one is {image.Width}x{image.Height} and is read as one anyway.");
        }

        return new ImportResult(EnvironmentData.FromEquirectangular(image).ToWtex(), AssetFormats.Texture.Extension);
    }
}

/// <summary>
/// A decoded texture as the bytes of a portable <see cref="WtexFile"/>: UASTC through <see cref="BasisEncoder"/> (rewrapped from the KTX 2 file it makes, no second encoding), or RGBA8 when the settings say so
/// and for a texture under 4 pixels a side. What an image and a model's texture share.
/// </summary>
internal static class TextureEncoder
{
    /// <param name="name">What the texture is called in messages.</param>
    /// <param name="pyramid">The texture, RGBA8 with its mip chain; a two-channel normal map's chain is changed (G is copied to A).</param>
    /// <param name="srgb">Whether the colors are sRGB.</param>
    /// <param name="sampler">How the texture is sampled.</param>
    /// <param name="normalMap">Whether it is a normal map (encoded with the settings that keep normals accurate).</param>
    /// <param name="compression">How it is stored.</param>
    /// <param name="wtex">The engine's own fields of the file (the sampler is the texture's).</param>
    /// <param name="options">The UID and the import hash of the file, or null.</param>
    /// <param name="rdo">Whether the blocks go through RDO (a normal map never does).</param>
    /// <param name="threads">How many threads the encoder may use; the bytes are the same whatever it is.</param>
    /// <exception cref="ContentException">The texture cannot be a file or cannot be encoded.</exception>
    public static byte[] Encode(string name, PixelPyramid pyramid, bool srgb, SamplerData sampler, bool normalMap, TextureCompression compression, WtexSettings wtex, WtexWriteOptions? options, bool rdo, int threads)
    {
        wtex = wtex with { Sampler = sampler };
        bool compress = compression == TextureCompression.Uastc && Math.Min(pyramid.Width, pyramid.Height) >= BasisEncoder.MinimumSize;
        if (compress)
        {
            return WtexFile.FromKtx2(name, BasisEncoder.Encode(name, pyramid, srgb ? PixelFormat.R8G8B8A8Srgb : PixelFormat.R8G8B8A8Unorm, normalMap, (wtex.Flags & WtexTraits.NormalMapRG) != 0, rdo, threads), wtex, options);
        }

        WtexInfo info = new()
        {
            Width = pyramid.Width,
            Height = pyramid.Height,
            MipCount = pyramid.LevelCount,
            Payload = WtexPayload.Rgba8,
            Flags = wtex.Flags | WtexTraits.Portable | (srgb ? WtexTraits.Srgb : WtexTraits.None),
            Group = wtex.Group,
            LodBias = wtex.LodBias,
            AlphaCutoff = wtex.AlphaCutoff,
            Sampler = sampler,
            Channels = wtex.Channels,
        };
        if (info.Check() is { } problem)
        {
            throw new ContentException($"'{name}' is a texture that " + problem + ".");
        }

        return WtexFile.Write(info, [.. pyramid.ToArrays().Select(m => (ReadOnlyMemory<byte>)m)], options);
    }
}
