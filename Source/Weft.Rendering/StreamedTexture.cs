using System;
using System.Collections.Generic;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>Where the bytes of a texture's mip levels come from. A level is read on a worker thread: an implementation must be safe to call from several threads at once.</summary>
internal interface ITextureSource
{
    /// <summary>The texels of mip level <paramref name="level"/> (0 is the largest) in the GPU format of the texture, tightly packed.</summary>
    ReadOnlyMemory<byte> ReadLevel(int level);
}

/// <summary>The levels of a <see cref="TextureData"/> that is in memory already: a slice of its buffer when it is packed, else the array of the level. Nothing is copied.</summary>
internal sealed class TextureDataSource(TextureData texture) : ITextureSource
{
    public ReadOnlyMemory<byte> ReadLevel(int level)
    {
        if (!texture.IsPacked)
        {
            return texture.Mips[level];
        }

        int size = checked((int)FormatInfo.LevelSize(texture.Format, (uint)Math.Max(1, texture.Width >> level), (uint)Math.Max(1, texture.Height >> level)));
        return texture.Texels.Slice((int)texture.LevelOffsets[level], size);
    }
}

/// <summary>
/// A world texture whose resident mip levels change while the game runs (see <see cref="TextureStreamer"/>). It always has an image holding its levels from <see cref="ResidentTop"/> to the last and the bindless slot of that
/// image: both are replaced when levels come or go, so a material never keeps the slot: it is written to the material's buffer again (<see cref="AddReference"/>).
/// </summary>
internal sealed class StreamedTexture
{
    internal enum LevelState : byte
    {
        None,
        Queued,
        Ready,
    }

    private readonly List<(GpuBuffer Buffer, uint Offset)> _references = [];

    internal StreamedTexture(TextureStreamer owner, string name, PixelFormat format, int width, int height, int levelCount, int cap, int tail, ITextureSource source)
    {
        Owner = owner;
        Name = name;
        Format = format;
        Width = width;
        Height = height;
        LevelCount = levelCount;
        Cap = cap;
        Tail = tail;
        Source = source;
        LevelBytes = new ulong[levelCount];
        for (int level = 0; level < levelCount; level++)
        {
            LevelBytes[level] = FormatInfo.LevelSize(format, (uint)Math.Max(1, width >> level), (uint)Math.Max(1, height >> level));
        }

        Suffix = TextureStreamPolicy.SuffixSums(LevelBytes);
        States = new LevelState[levelCount];
        Loaded = new ReadOnlyMemory<byte>[levelCount];
        Target = tail;
        ResidentTop = tail;
        Planned = tail;
        RequestedTop = int.MaxValue;
    }

    internal TextureStreamer Owner { get; }

    public string Name { get; }

    public PixelFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    public int LevelCount { get; }

    /// <summary>The finest level the texture may reach (the texture quality skips the levels above it).</summary>
    public int Cap { get; }

    /// <summary>The finest level of the always-resident tail.</summary>
    public int Tail { get; }

    /// <summary>The finest level that is resident: the image holds levels <see cref="ResidentTop"/> to <c>LevelCount - 1</c>.</summary>
    public int ResidentTop { get; internal set; }

    /// <summary>The image that is bound now.</summary>
    internal GpuImage Image { get; set; } = null!;

    /// <summary>Where the bound image is in the bindless heap: it changes with the image.</summary>
    public uint Slot { get; internal set; }

    internal ITextureSource Source { get; }

    internal ulong[] LevelBytes { get; }

    internal ulong[] Suffix { get; }

    internal LevelState[] States { get; }

    internal ReadOnlyMemory<byte>[] Loaded { get; }

    internal int Index { get; set; } = -1;

    /// <summary>Whether the forward pass records the levels this texture is sampled at (the GPU's feedback decides what it asks for, see <see cref="TextureStreamer.ApplyFeedback"/>): false for a texture only a custom material shader samples.</summary>
    public bool Instrumented { get; internal set; }

    /// <summary>The texture's number in the feedback buffer (1 or more, reused after the texture is released); 0 when it is not instrumented.</summary>
    public uint StreamId { get; internal set; }

    internal TextureStreamPolicy.FeedbackState Feedback = TextureStreamPolicy.FeedbackState.New;

    /// <summary>The finest level the feedback wants this tick (merged over the renderers) and the estimate does (<see cref="TextureStreamPolicy.None"/> for none).</summary>
    internal int FeedbackTop = TextureStreamPolicy.None;

    internal int EstimateTop = TextureStreamPolicy.None;

    /// <summary>Whether the texture is in the streamer's list of textures to ask the demand policy about every tick.</summary>
    internal bool InActive { get; set; }

    /// <summary>Whether the demand policy asked for nothing: the texture wants only its tail (instrumented textures only; the others are unneeded by the time since they were requested).</summary>
    internal bool FeedbackIdle { get; set; } = true;

    internal int Target { get; set; }

    internal long LastNeeded { get; set; }

    internal long LastRequested { get; set; }

    internal int RequestedTop { get; set; }

    internal bool InRequestList { get; set; }

    internal int Planned { get; set; }

    internal bool Released { get; set; }

    internal bool Failed { get; set; }

    /// <summary>The finest level asked for lately (what the demand settled on), for tests and the overlay.</summary>
    public int TargetTop => Target;

    /// <summary>The bytes the levels from <see cref="ResidentTop"/> take.</summary>
    public ulong ResidentBytes => Suffix[ResidentTop];

    internal IReadOnlyList<(GpuBuffer Buffer, uint Offset)> References => _references;

    /// <summary>Says that the four bytes at <paramref name="offset"/> of <paramref name="buffer"/> hold this texture's slot: they are written again whenever the slot changes.</summary>
    public void AddReference(GpuBuffer buffer, uint offset) => _references.Add((buffer, offset));

    /// <summary>The buffer goes, and the texture may stay (another material has it): nothing is written there any more.</summary>
    public void RemoveReferences(GpuBuffer buffer) => _references.RemoveAll(r => ReferenceEquals(r.Buffer, buffer));

    /// <summary>Asks for levels down to <paramref name="top"/> (see <see cref="TextureStreamer.Request"/>).</summary>
    public void Request(int top) => Owner.Request(this, top);
}
