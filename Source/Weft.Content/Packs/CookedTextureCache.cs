using System;
using System.IO;
using Weft.Content.Textures;
using Weft.Core.Logging;

namespace Weft.Content.Packs;

/// <summary>
/// The cooked forms of the portable textures of a game (<see cref="TextureCooker"/>), kept in a folder (<c>imported/.cooked/</c> of the game, which a pack never holds: it starts with a dot) under the name that
/// <see cref="TextureCooker.CacheName"/> gives the portable file, so that a texture that has not changed, cooked for the same profile by the same transcoder, is read from the folder and not transcoded again.
/// A file that is not there, is damaged, or does not describe the same texture is made again and replaces it; a folder that cannot be written is not an error (it is a cache).
/// </summary>
internal sealed class CookedTextureCache(string folder, TextureProfile profile)
{
    /// <summary>How many textures were transcoded.</summary>
    public int Transcoded { get; private set; }

    /// <summary>How many were not (the cache had the form).</summary>
    public int Cached { get; private set; }

    /// <summary>The bytes to pack for the file at <paramref name="path"/>: its cooked form when it is a portable texture, otherwise the file as it is.</summary>
    /// <exception cref="ContentException">It is a texture that cannot be cooked.</exception>
    public byte[] Cook(string path, byte[] file)
    {
        if (!TextureCooker.NeedsCooking(file, path))
        {
            return file;
        }

        if (!TextureCooker.CanCook(WtexFile.Read(file, path).Info))
        {
            Log.Warn("Content", $"{path} is an array, a cube map or a 3D texture: it is packed as it is (the engine loads 2D textures only).");
            return file;
        }

        string name = TextureCooker.CacheName(file, profile);
        string cachePath = Path.Combine(folder, name);
        byte[]? cooked = TryRead(cachePath, path, file);
        if (cooked is null)
        {
            cooked = TextureCooker.Cook(path, file, profile);
            Transcoded++;
            TryWrite(cachePath, cooked);
        }
        else
        {
            Cached++;
        }

        return cooked;
    }

    /// <summary>The cached file when it is there and is the cooked form of this texture, otherwise null.</summary>
    private byte[]? TryRead(string cachePath, string path, byte[] portable)
    {
        try
        {
            if (!File.Exists(cachePath))
            {
                return null;
            }

            byte[] bytes = File.ReadAllBytes(cachePath);
            WtexFile original = WtexFile.Read(portable, path);
            WtexInfo source = original.Info;
            WtexFile cached = WtexFile.Read(bytes, cachePath);
            // The whole description: what the cooker would write (the payload the profile gives it, every flag, the group, channels, LOD bias, sampler and the rest), not only the shape.
            bool same = cached.Info == TextureCooker.CookedInfo(source, profile)
                && cached.Uid == original.Uid && cached.ImportHash.Span.SequenceEqual(original.ImportHash.Span);
            if (!same)
            {
                return null;
            }

            _ = cached.ReadLevels(); // every checksum
            return bytes;
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWrite(string cachePath, byte[] cooked)
    {
        string temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string directory = Path.GetDirectoryName(cachePath)!;
            Directory.CreateDirectory(directory);
            string ignore = Path.Combine(directory, ".gitignore"); // the cache ignores itself, wherever the game keeps its files in version control
            if (!File.Exists(ignore))
            {
                File.WriteAllText(ignore, "*\n");
            }

            File.WriteAllBytes(temporary, cooked);
            File.Move(temporary, cachePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Content", $"the cooked texture cache {cachePath} cannot be written: {e.Message}");
            try
            {
                File.Delete(temporary);
            }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException)
            {
                // A temporary file that cannot be deleted is left; it is in a cache.
            }
        }
    }
}
