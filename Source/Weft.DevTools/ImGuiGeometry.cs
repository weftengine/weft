using System;
using Weft.Graphics;

namespace Weft.DevTools;

/// <summary>
/// The buffers that the vertices and indices of one window's ImGui frames go through, a pair for each frame in flight. <see cref="ImGuiRenderer"/> has one of its own; a second window, which has a frame loop of its own, needs one
/// too. Dispose it when the GPU is done with the window's frames.
/// </summary>
/// <param name="framesInFlight">The frames in flight of the window's frame loop.</param>
public sealed class ImGuiGeometry(int framesInFlight = 2) : IDisposable
{
    internal GpuBuffer?[] Vertices { get; } = new GpuBuffer?[framesInFlight];

    internal GpuBuffer?[] Indices { get; } = new GpuBuffer?[framesInFlight];

    /// <summary>The buffer, made again (the old one freed after the frame) when it is too small.</summary>
    internal static GpuBuffer Ensure(GraphicsDevice device, ref GpuBuffer? buffer, ulong needed, BufferUsage usage, Frame frame)
    {
        if (buffer is null || buffer.Size < needed)
        {
            if (buffer is not null)
            {
                frame.Defer(buffer);
            }

            buffer = device.CreateBuffer(Math.Max(needed + needed / 2, 64 * 1024), usage, MemoryKind.Upload, "ImGui geometry");
        }

        return buffer;
    }

    public void Dispose()
    {
        foreach (GpuBuffer?[] buffers in new[] { Vertices, Indices })
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                buffers[i]?.Dispose();
                buffers[i] = null;
            }
        }
    }
}
