using System;
using System.Numerics;
using Weft.Native.Tests;
using Weft.Platform;
using Xunit;
using EventType = Weft.Native.Sdl.EventType;
using SDL = Weft.Native.Sdl.SDL;

namespace Weft.Graphics.Tests;

/// <summary>Opens a real window, so it only runs with <c>WEFT_WINDOW_TESTS=1</c> on a machine with a display.</summary>
public sealed unsafe class SwapchainTests
{
    private static void Send(EventType type, uint windowId)
    {
        Weft.Native.Sdl.Event sdlEvent = default;
        sdlEvent.Type = (uint)type;
        sdlEvent.Window.WindowID = windowId;
        Assert.True(SDL.PushEvent(&sdlEvent));
    }

    [Fact]
    public void FramesAreRenderedToAWindowThroughResizes()
    {
        if (Environment.GetEnvironmentVariable("WEFT_WINDOW_TESTS") != "1")
        {
            Assert.Skip("Set WEFT_WINDOW_TESTS=1 to run the tests that open a window.");
        }

        NativeRequirements.Require(typeof(SDL).Assembly, "SDL3");
        PlatformHost.Initialize();
        try
        {
            using var window = new Window("Weft swapchain test", 320, 200, WindowOptions.Resizable | GraphicsDevice.RequiredWindowOptions());
            Assert.True(GraphicsDevice.TryCreate(new GraphicsDeviceOptions { Window = window }, out GraphicsDevice? created, out string? error), error);
            using GraphicsDevice device = created!;
            using (Swapchain swapchain = device.CreateSwapchain())
            using (FrameLoop loop = device.CreateFrameLoop(swapchain))
            {
                int rendered = 0;
                void Run(int frames)
                {
                    for (int i = 0; i < frames; i++)
                    {
                        PlatformHost.PumpEvents();
                        Frame? frame = loop.BeginFrame();
                        if (frame is null)
                        {
                            continue;
                        }

                        Backbuffer back = frame.Backbuffer!.Value;
                        var barrier = new ImageBarrier(back.Image, ImageState.Undefined, ImageState.ColorAttachment);
                        frame.Recorder.Barrier(barrier);
                        frame.Recorder.BeginRendering(back.Width, back.Height, [new ColorTarget(back.View, Clear: true, ClearColor: new Vector4(0.1f, 0.2f, 0.4f, 1f))]);
                        frame.Recorder.EndRendering();
                        frame.Recorder.Barrier(barrier with { Before = ImageState.ColorAttachment, After = ImageState.Present });
                        loop.EndFrame(frame);
                        rendered++;
                    }
                }

                Run(20);
                Assert.True(rendered > 0);
                Assert.Equal(window.PixelSize, new PixelSize((int)swapchain.Width, (int)swapchain.Height));

                SDL.SetWindowSize(window.NativeHandle, 400, 300);
                Run(30);
                Assert.Equal(window.PixelSize, new PixelSize((int)swapchain.Width, (int)swapchain.Height));
                Assert.True(rendered > 20);

                // Minimized: there is nothing to draw to until the window is back.
                Send(EventType.WindowMinimized, window.Id);
                PlatformHost.PumpEvents();
                int before = rendered;
                Run(5);
                Assert.Equal(before, rendered);
                Send(EventType.WindowRestored, window.Id);
                Run(5);
                Assert.True(rendered > before);

                loop.WaitIdle();
            }

            Assert.Empty(device.TakeValidationErrors());
        }
        finally
        {
            PlatformHost.Shutdown();
        }
    }
}
