using System;
using Weft.Interop;
using Sdl = Weft.Native.Sdl;

namespace Weft.Platform;

/// <summary>
/// Thin SDL3 helpers for UI clipboard, text input, system cursors, and key modifiers so <c>Weft.UI</c>
/// does not depend directly on <c>Weft.Native.Sdl</c>.
/// </summary>
public static unsafe class PlatformUiSupport
{
    public static void SetClipboardText(string text)
    {
        if (!PlatformHost.IsInitialized)
        {
            return;
        }

        fixed (byte* p = Utf8.ToZeroTerminated(text))
        {
            Sdl.SDL.SetClipboardText(p);
        }
    }

    public static string? GetClipboardText()
    {
        if (!PlatformHost.IsInitialized)
        {
            return null;
        }

        byte* native = Sdl.SDL.GetClipboardText();
        if (native == null)
        {
            return null;
        }

        try
        {
            return Utf8.FromPointer(native) ?? "";
        }
        finally
        {
            Sdl.SDL.Free(native);
        }
    }

    public static uint GetKeyModifiers() => (uint)Sdl.SDL.GetModState();
}
