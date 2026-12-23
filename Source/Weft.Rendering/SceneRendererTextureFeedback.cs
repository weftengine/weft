using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Graphics;
using Weft.Rendering.Graph;

namespace Weft.Rendering;

/// <summary>
/// The texture streaming's share of <see cref="SceneRenderer"/> (Docs/engine/graphics/texture-streaming.md): what the frame's placements ask of the streamer, and the feedback the forward pass records of the levels it sampled,
/// read back without waiting and given to the streamer when the frame slot comes round again.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private readonly GpuBuffer?[] _feedbackReadback;
    private readonly int[] _feedbackPending;
    private int _lastFeedbackSlot = -1;
    private int _lastFeedbackCount;
    private uint _feedbackFrame;

    /// <summary>
    /// Which pixels record the texture feedback (see <c>forward.slang</c>): a pixel does when its hash (of its position and the frame's number) has none of these bits set, so 15 is one pixel in 16, and 0 is every pixel
    /// (what the tests use to compare with a reference).
    /// </summary>
    internal uint FeedbackPixelMask { get; set; } = 15;

    /// <summary>
    /// What the feedback buffer of the frame rendered last held (a level for each stream id, <see cref="TextureStreamPolicy.NoFeedback"/> for a texture nothing sampled); waits for the GPU to finish it, like
    /// <see cref="ReadExactStats"/>. Null when that frame gathered no feedback. For tests.
    /// </summary>
    internal uint[]? ReadExactFeedback()
    {
        if (_lastFeedbackSlot < 0 || _lastFeedbackCount == 0)
        {
            return null;
        }

        _device.WaitIdle();
        byte[] bytes = _feedbackReadback[_lastFeedbackSlot]!.Read(0, _lastFeedbackCount * sizeof(uint));
        var values = new uint[_lastFeedbackCount];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    /// <summary>The frame that used this slot before has finished: what its forward pass saw of the streamed textures is in the slot's feedback readback buffer, and goes to the streamer before it pumps.</summary>
    private void ApplyTextureFeedback(int slot)
    {
        int count = _feedbackPending[slot];
        _feedbackPending[slot] = 0;
        if (count > 0 && TextureStreaming)
        {
            byte[] bytes = _feedbackReadback[slot]!.Read(0, count * sizeof(uint));
            _textures.Value.ApplyFeedback(MemoryMarshal.Cast<byte, uint>(bytes));
        }
    }

    /// <summary>What the placements can show of the streamed textures, and the levels that were read for them: recorded once the frame is gathered, before any pass uses the textures.</summary>
    private void StreamTextures(Frame frame, List<Placement> placements, Camera camera, uint width, uint height)
    {
        if (TextureStreaming)
        {
            TextureDemand.Request(_textures.Value, placements, _gather.SlotOverrides, camera, width, height);
            TextureDemand.RequestTerrains(_textures.Value, _gather.Terrains, _gather.TerrainLayers, camera, height);
            _textures.Value.Pump(frame);
        }
    }

    /// <summary>How many stream ids the forward pass records the finest sampled level of: one uint for each id of the streamer, none when no texture is watched (or the frame is path traced: the placements' demand is then all the streamer has).</summary>
    private int FeedbackIds(bool pathTracing) => TextureStreaming && !pathTracing && _textures.Value.IdCapacity > 1 ? _textures.Value.IdCapacity : 0;

    /// <summary>The frame's feedback buffer, cleared to <see cref="TextureStreamPolicy.NoFeedback"/> before the forward pass writes it (default when the frame records none).</summary>
    private static BufferHandle AddFeedbackClear(RenderGraph graph, int ids)
    {
        if (ids == 0)
        {
            return default;
        }

        BufferHandle feedback = graph.CreateBuffer("Texture feedback", (ulong)ids * sizeof(uint), BufferUsage.Storage);
        graph.AddPass("Clear texture feedback", PassType.Transfer, pass =>
        {
            pass.CopyTo(feedback);
            pass.Execute(context => context.Recorder.FillBuffer(context.Buffer(feedback), TextureStreamPolicy.NoFeedback));
        });

        return feedback;
    }

    /// <summary>The copy of the frame's feedback into this slot's readback buffer, which the next frame of the slot gives the streamer (<see cref="ApplyTextureFeedback"/>).</summary>
    private void AddFeedbackReadback(RenderGraph graph, Frame frame, int slot, BufferHandle feedback, int ids)
    {
        if (ids == 0)
        {
            return;
        }

        GpuBuffer readback = FeedbackReadback(frame, slot, ids);
        BufferHandle copy = graph.ImportBuffer("Texture feedback readback", readback, BufferState.TransferDestination, BufferState.TransferDestination, output: true);
        graph.AddPass("Read texture feedback", PassType.Transfer, pass =>
        {
            pass.CopyFrom(feedback);
            pass.CopyTo(copy);
            pass.Execute(context => context.Recorder.CopyBuffer(context.Buffer(feedback), readback, (ulong)ids * sizeof(uint)));
        });

        _feedbackPending[slot] = ids;
        _lastFeedbackSlot = slot;
        _lastFeedbackCount = ids;
    }

    /// <summary>This slot's host-visible buffer the texture feedback is copied to, big enough for <paramref name="ids"/> entries (the streamer's ids only grow). A frame that used the one it replaces has finished and been read.</summary>
    private GpuBuffer FeedbackReadback(Frame frame, int slot, int ids)
    {
        ulong needed = Math.Max(16UL, BitOperations.RoundUpToPowerOf2((uint)ids)) * sizeof(uint);
        GpuBuffer? buffer = _feedbackReadback[slot];
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            buffer = _feedbackReadback[slot] = _device.CreateBuffer(needed, BufferUsage.TransferDestination, MemoryKind.Readback, $"Texture feedback {slot}");
        }

        return buffer;
    }
}
