using System;
using System.Collections.Generic;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.Sdl;
using SdlWindow = Weft.Native.Sdl.Window;

namespace Weft.Platform;

[Flags]
public enum WindowOptions
{
    None = 0,
    Resizable = 1,
    /// <summary>Uses the display's real pixel density (Retina, 150% scaling) so the swapchain is sharp; <see cref="Window.PixelSize"/> is then larger than the window's size in points.</summary>
    HighPixelDensity = 2,
    /// <summary>Loads the Vulkan loader and makes the window usable for a Vulkan surface (the graphics device creates it). A window is made for one graphics API: <c>GraphicsDevice.RequiredWindowOptions</c> says which.</summary>
    Vulkan = 4,
    Fullscreen = 8,
    Hidden = 16,
    /// <summary>Makes the window usable for a Metal layer (macOS).</summary>
    Metal = 32,
}

/// <summary>One size of a window icon: <paramref name="Width"/> x <paramref name="Height"/> pixels of RGBA8 (four bytes a pixel, rows one after the other).</summary>
public readonly record struct WindowIconImage(int Width, int Height, byte[] Rgba);

/// <summary>An SDL window. Create it after <see cref="PlatformHost.Initialize"/>, on the main thread, and dispose it before <see cref="PlatformHost.Shutdown"/>.</summary>
public sealed unsafe class Window : IDisposable
{
    private SdlWindow* _handle;
    private PixelSize _lastReportedSize;

    public Window(string title, int width, int height, WindowOptions options = WindowOptions.Resizable | WindowOptions.HighPixelDensity)
    {
        PlatformHost.EnsureInitialized();

        WindowFlags flags = 0;
        flags |= options.HasFlag(WindowOptions.Resizable) ? WindowFlags.Resizable : 0;
        flags |= options.HasFlag(WindowOptions.HighPixelDensity) ? WindowFlags.HighPixelDensity : 0;
        flags |= options.HasFlag(WindowOptions.Vulkan) ? WindowFlags.Vulkan : 0;
        flags |= options.HasFlag(WindowOptions.Metal) ? WindowFlags.Metal : 0;
        flags |= options.HasFlag(WindowOptions.Fullscreen) ? WindowFlags.Fullscreen : 0;
        flags |= options.HasFlag(WindowOptions.Hidden) ? WindowFlags.Hidden : 0;

        fixed (byte* text = Utf8.ToZeroTerminated(title))
        {
            _handle = SDL.CreateWindow(text, width, height, flags);
        }

        if (_handle is null)
        {
            throw new PlatformException($"SDL_CreateWindow failed: {PlatformHost.LastError()}");
        }

        Id = SDL.GetWindowID(_handle);
        _lastReportedSize = PixelSize;
        PlatformHost.Register(this);
        Log.Debug("Platform", $"Window {Id} '{title}' created, {PixelSize} pixels");
    }

    public uint Id { get; }

    /// <summary>The SDL window, for code that talks to SDL directly (the dev tools' input backend).</summary>
    public SdlWindow* NativeHandle => _handle is null ? throw new ObjectDisposedException(nameof(Window)) : _handle;

    /// <summary>The user clicked the close button (or the platform asked the window to close). The application decides what happens.</summary>
    public bool CloseRequested { get; private set; }

    public bool IsMinimized { get; private set; }

    /// <summary>
    /// Nothing of the window can be seen, says the system: it is on another desktop, or something covers all of it (not every system tells). There is no need to draw to it, and on some systems (Wayland) presenting to it with
    /// vertical sync would wait until it is seen again.
    /// </summary>
    public bool IsOccluded { get; private set; }

    /// <summary>The window takes the whole usable area of its display.</summary>
    public bool IsMaximized => SDL.GetWindowFlags(NativeHandle).HasFlag(WindowFlags.Maximized);

    /// <summary>The window has keyboard focus.</summary>
    public bool HasFocus { get; private set; } = true;

    /// <summary>
    /// The pointer is over the window. While a mouse button is held it stays with the window the button went down in, wherever it is moved: what is under it is known once the button is let go.
    /// </summary>
    public bool HasPointer => SDL.GetMouseFocus() == _handle;

    /// <summary>The size of the window's drawable area in pixels: the swapchain's size. Empty while the window is minimized.</summary>
    public PixelSize PixelSize
    {
        get
        {
            // SDL goes on giving the last size of a minimized window on Windows, where there is nothing to draw to then.
            int width;
            int height;
            return !IsMinimized && SDL.GetWindowSizeInPixels(NativeHandle, &width, &height) ? new PixelSize(width, height) : default;
        }
    }

    /// <summary>The size in points, which is what the window manager and mouse coordinates use.</summary>
    public (int Width, int Height) LogicalSize
    {
        get
        {
            int width;
            int height;
            return SDL.GetWindowSize(NativeHandle, &width, &height) ? (width, height) : default;
        }
    }

    /// <summary>Pixels per point: 1 on a standard display, 2 on Retina, 1.5 at 150% scaling.</summary>
    public float PixelDensity => SDL.GetWindowPixelDensity(NativeHandle);

    public string Title
    {
        get => Utf8.FromPointer(SDL.GetWindowTitle(NativeHandle)) ?? "";
        set
        {
            fixed (byte* text = Utf8.ToZeroTerminated(value))
            {
                SDL.SetWindowTitle(NativeHandle, text);
            }
        }
    }

    /// <summary>True once when the pixel size differs from the last time this returned true or the window was created: the swapchain has to be recreated.</summary>
    public bool ConsumeResize()
    {
        PixelSize current = PixelSize;
        if (current == _lastReportedSize)
        {
            return false;
        }

        _lastReportedSize = current;
        return true;
    }

    /// <summary>Where the window is on the desktop, in points from its top left corner, or null where the system does not say (Wayland, which also decides on its own where a window opens).</summary>
    public (int X, int Y)? Position
    {
        get
        {
            int x;
            int y;
            return PlatformHost.VideoDriver != "wayland" && SDL.GetWindowPosition(NativeHandle, &x, &y) ? (x, y) : null;
        }
    }

    /// <summary>Moves the window to a place on the desktop, where the system allows it (<see cref="Position"/>).</summary>
    public void MoveTo(int x, int y) => SDL.SetWindowPosition(NativeHandle, x, y);

    /// <summary>Makes the window take the whole usable area of its display.</summary>
    public void Maximize() => SDL.MaximizeWindow(NativeHandle);

    /// <summary>Brings the window in front of the others and asks for the keyboard; some systems only point it out in the task bar instead.</summary>
    public void Raise() => SDL.RaiseWindow(NativeHandle);

    public void SetFullscreen(bool fullscreen)
    {
        if (!SDL.SetWindowFullscreen(NativeHandle, fullscreen))
        {
            Log.Warn("Platform", $"Could not change fullscreen: {PlatformHost.LastError()}");
        }
    }

    /// <summary>
    /// Gives the window an icon, from <paramref name="width"/> x <paramref name="height"/> pixels of RGBA8 (four bytes a pixel, rows one after the other). What shows it (the title bar, the task bar,
    /// the window switcher) is up to the platform: Windows and macOS take theirs from the executable and the bundle, and a driver without icons returns false.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="rgba"/> is smaller than the image.</exception>
    public bool SetIcon(int width, int height, ReadOnlySpan<byte> rgba)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (rgba.Length < (long)width * height * 4)
        {
            throw new ArgumentException($"A {width}x{height} icon needs {(long)width * height * 4} bytes, not {rgba.Length}.", nameof(rgba));
        }

        fixed (byte* pixels = rgba)
        {
            // SDL copies the pixels into the icon, so the surface only has to live for the call.
            Surface* surface = SDL.CreateSurfaceFrom(width, height, Weft.Native.Sdl.PixelFormat.Rgba32, pixels, width * 4);
            if (surface is null)
            {
                Log.Warn("Platform", $"Could not make the icon: {PlatformHost.LastError()}");
                return false;
            }

            try
            {
                if (SDL.SetWindowIcon(NativeHandle, surface))
                {
                    return true;
                }

                Log.Debug("Platform", $"The window icon was not set: {PlatformHost.LastError()}");
                return false;
            }
            finally
            {
                SDL.DestroySurface(surface);
            }
        }
    }

    /// <summary>
    /// Gives the window an icon in several sizes: the platform shows the one that fits best where it draws the icon (the title bar, the task bar, the window switcher). The largest image is the base and
    /// the others are its alternates. Like <see cref="SetIcon(int, int, ReadOnlySpan{byte})"/>, it returns false when the driver cannot show an icon.
    /// </summary>
    /// <exception cref="ArgumentException">There is no image, or an image's buffer is smaller than its size says.</exception>
    public bool SetIcon(IReadOnlyList<WindowIconImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
        {
            throw new ArgumentException("An icon needs at least one image.", nameof(images));
        }

        var surfaces = new List<nint>(images.Count);
        try
        {
            int largest = 0;
            for (int i = 0; i < images.Count; i++)
            {
                WindowIconImage image = images[i];
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(image.Width);
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(image.Height);
                if (image.Rgba is null || image.Rgba.Length < (long)image.Width * image.Height * 4)
                {
                    throw new ArgumentException($"A {image.Width}x{image.Height} icon image needs {(long)image.Width * image.Height * 4} bytes.", nameof(images));
                }

                Surface* surface = SDL.CreateSurface(image.Width, image.Height, Weft.Native.Sdl.PixelFormat.Rgba32);
                if (surface is null)
                {
                    Log.Warn("Platform", $"Could not make the icon: {PlatformHost.LastError()}");
                    return false;
                }

                surfaces.Add((nint)surface);
                for (int y = 0; y < image.Height; y++)
                {
                    image.Rgba.AsSpan(y * image.Width * 4, image.Width * 4).CopyTo(new Span<byte>((byte*)surface->Pixels + (long)y * surface->Pitch, image.Width * 4));
                }

                if (image.Width * image.Height > images[largest].Width * images[largest].Height)
                {
                    largest = i;
                }
            }

            var baseSurface = (Surface*)surfaces[largest];
            for (int i = 0; i < surfaces.Count; i++)
            {
                if (i != largest && !SDL.AddSurfaceAlternateImage(baseSurface, (Surface*)surfaces[i]))
                {
                    Log.Debug("Platform", $"An alternate icon image was not added: {PlatformHost.LastError()}");
                }
            }

            if (SDL.SetWindowIcon(NativeHandle, baseSurface))
            {
                return true;
            }

            Log.Debug("Platform", $"The window icon was not set: {PlatformHost.LastError()}");
            return false;
        }
        finally
        {
            foreach (nint surface in surfaces)
            {
                SDL.DestroySurface((Surface*)surface); // an alternate image is reference counted, so the base keeps it for as long as it needs it
            }
        }
    }

    public void ClearCloseRequest() => CloseRequested = false;

    /// <summary>Hides the pointer and reports only its movement (for a camera that turns with the mouse); false gives the pointer back.</summary>
    public void SetMouseLook(bool enabled)
    {
        if (SDL.GetWindowFlags(NativeHandle).HasFlag(WindowFlags.MouseRelativeMode) != enabled)
        {
            SDL.SetWindowRelativeMouseMode(NativeHandle, enabled);
        }
    }

    internal void Handle(EventType type)
    {
        switch (type)
        {
            case EventType.WindowCloseRequested:
                CloseRequested = true;
                break;
            case EventType.WindowOccluded:
                IsOccluded = true;
                break;
            case EventType.WindowExposed:
                IsOccluded = false;
                break;
            case EventType.WindowMinimized:
                IsMinimized = true;
                break;
            case EventType.WindowRestored:
            case EventType.WindowMaximized:
                IsMinimized = false;
                IsOccluded = false;
                break;
            case EventType.WindowFocusGained:
                HasFocus = true;
                break;
            case EventType.WindowFocusLost:
                HasFocus = false;
                break;
        }
    }

    public void Dispose()
    {
        if (_handle is null)
        {
            return;
        }

        PlatformHost.Unregister(this);
        SDL.DestroyWindow(_handle);
        _handle = null;
    }
}
