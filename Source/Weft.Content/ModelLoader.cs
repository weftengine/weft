using System;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;

namespace Weft.Content;

/// <summary>
/// Loads a 3D model source (<c>.glb</c>, <c>.gltf</c>, <c>.fbx</c>, <c>.obj</c>, <c>.dae</c>) into a <see cref="ModelData"/>.
/// FBX, OBJ and COLLADA files are converted to an in-memory <c>.glb</c> and passed to <see cref="GltfLoader"/>, so skins, materials, deferred textures, mesh optimization and limits behave the same for every format.
/// </summary>
public static class ModelLoader
{
    /// <summary>Reads the model at <paramref name="path"/> (a file on disk or a virtual path read through <see cref="ContentOptions.ReadFile"/>).</summary>
    /// <exception cref="ContentException">The file cannot be read, is not a valid model, or exceeds a limit in <paramref name="options"/>.</exception>
    public static ModelData Load(string path, ContentOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        bool collada = AssetFormats.Dae.Matches(path);
        if (!collada && !AssetFormats.Fbx.Matches(path) && !AssetFormats.Obj.Matches(path))
        {
            return GltfLoader.Load(path, options);
        }

        options ??= new ContentOptions();
        byte[] bytes;
        try
        {
            bytes = (options.ReadFile ?? File.ReadAllBytes)(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ContentException($"Cannot read '{path}': {e.Message}", e);
        }

        string directory = VfsPath.IsVirtual(path)
            ? VfsPath.DirectoryOf(VfsPath.Normalize(path))
            : Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        string fileName = VfsPath.IsVirtual(path)
            ? VfsPath.FileName(VfsPath.Normalize(path))
            : Path.GetFileName(path);
        byte[] glb = collada ? ColladaConverter.ToGlb(bytes, directory, fileName, options) : FbxConverter.ToGlb(bytes, directory, fileName, options);
        return GltfLoader.Load(glb, directory, options, Path.GetFileNameWithoutExtension(path));
    }
}
