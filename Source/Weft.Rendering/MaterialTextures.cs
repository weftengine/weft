using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>What makes the textures of two materials the same one: the file, how its colors are read, and whether the engine's own shaders sample it (a custom shader does not report the levels it samples, so the streamer has to be told another way).</summary>
internal readonly record struct MaterialTextureKey(string Path, bool Srgb, bool Instrumented);

/// <summary>A texture that every material naming its file shares (<see cref="MaterialTextures"/>): read once, on whichever thread needs it first, and put on the GPU once, by the render thread.</summary>
internal sealed class MaterialTexture(MaterialTextures owner, MaterialTextureKey key, Func<TextureData> read)
{
    private Lazy<TextureData>? _data = new(read);

    public MaterialTextureKey Key { get; } = key;

    /// <summary>How many materials (and materials being read) hold it: under the lock of <see cref="MaterialTextures"/>.</summary>
    internal int Holders { get; set; }

    /// <summary>The texture on the GPU, as a set of one; null until <see cref="Upload"/>.</summary>
    public GpuTextureSet? Gpu { get; private set; }

    /// <summary>Reads the file, or waits for the thread that is reading it. Throws what reading it threw.</summary>
    public void Read() => _ = _data?.Value;

    /// <summary>Puts the texture on the GPU if it is not there yet; what was read is then the streamer's to keep, or nobody's.</summary>
    public void Upload(GraphicsDevice device, TextureQuality quality, TextureStreamer? streamer)
    {
        if (Gpu is null)
        {
            Gpu = new GpuTextureSet(device, [_data!.Value], quality, streamer, Key.Instrumented);
            _data = null;
        }
    }

    /// <summary>One holder less. With the last one the texture goes: on the render thread, when the GPU is done with it.</summary>
    public void Release() => owner.Release(this);

    internal void Free()
    {
        Gpu?.ReleaseStreamed(null);
        Gpu?.Free();
        Gpu = null;
    }
}

/// <summary>
/// The textures of the materials of a <see cref="MaterialLibrary"/>, one for each file however many materials name it: the variants of a parent do not each have a copy of what they inherit. A texture is counted by the
/// materials that hold it and freed with the last one.
/// </summary>
internal sealed class MaterialTextures(Func<MaterialTextureKey, TextureData> read)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<MaterialTextureKey, MaterialTexture> _textures = [];

    /// <summary>How many textures there are, for tests.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _textures.Count;
            }
        }
    }

    /// <summary>The texture of <paramref name="key"/>, with one holder more: <see cref="MaterialTexture.Release"/> it. It may not be read yet.</summary>
    public MaterialTexture Acquire(MaterialTextureKey key)
    {
        lock (_lock)
        {
            if (!_textures.TryGetValue(key, out MaterialTexture? texture))
            {
                _textures[key] = texture = new MaterialTexture(this, key, () => read(key));
            }

            texture.Holders++;
            return texture;
        }
    }

    /// <summary>The file changed: whoever asks for it from now on has it read again. The materials that hold the old texture keep it until they are made again.</summary>
    public void Forget(string path)
    {
        lock (_lock)
        {
            foreach (MaterialTextureKey key in _textures.Keys.Where(k => k.Path == path).ToArray())
            {
                _textures.Remove(key);
            }
        }
    }

    internal void Release(MaterialTexture texture)
    {
        lock (_lock)
        {
            if (--texture.Holders > 0)
            {
                return;
            }

            if (_textures.TryGetValue(texture.Key, out MaterialTexture? current) && ReferenceEquals(current, texture))
            {
                _textures.Remove(texture.Key);
            }
        }

        texture.Free();
    }
}
