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

    private static readonly Sdl.Cursor*[] s_cursors = new Sdl.Cursor*[(int)Sdl.SystemCursor.Count];

    public static uint GetKeyModifiers() => (uint)Sdl.SDL.GetModState();

    public static int GetUiKeyModifiers()
    {
        ushort state = Sdl.SDL.GetModState();
        int result = 0;
        result |= (state & 0x00C0) != 0 ? 1 : 0;  // Ctrl
        result |= (state & 0x0003) != 0 ? 2 : 0;  // Shift
        result |= (state & 0x0300) != 0 ? 4 : 0;  // Alt
        result |= (state & 0x0C00) != 0 ? 8 : 0;  // Meta
        result |= (state & 0x2000) != 0 ? 16 : 0; // Capslock
        result |= (state & 0x1000) != 0 ? 32 : 0; // Numlock
        return result;
    }

    public static void StartTextInput(Window window) => Sdl.SDL.StartTextInput(window.NativeHandle);

    public static void StopTextInput(Window window) => Sdl.SDL.StopTextInput(window.NativeHandle);

    public static void SetSystemCursor(string name)
    {
        Sdl.SystemCursor wanted = name switch
        {
            "pointer" => Sdl.SystemCursor.Pointer,
            "text" => Sdl.SystemCursor.Text,
            "move" => Sdl.SystemCursor.Move,
            "wait" => Sdl.SystemCursor.Wait,
            "progress" => Sdl.SystemCursor.Progress,
            "ew-resize" or "col-resize" => Sdl.SystemCursor.EwResize,
            "ns-resize" or "row-resize" => Sdl.SystemCursor.NsResize,
            "nesw-resize" => Sdl.SystemCursor.NeswResize,
            "nwse-resize" => Sdl.SystemCursor.NwseResize,
            "unavailable" or "not-allowed" => Sdl.SystemCursor.NotAllowed,
            "crosshair" => Sdl.SystemCursor.Crosshair,
            _ => Sdl.SystemCursor.Default,
        };
        int index = (int)wanted;
        s_cursors[index] = s_cursors[index] != null ? s_cursors[index] : Sdl.SDL.CreateSystemCursor(wanted);
        Sdl.SDL.SetCursor(s_cursors[index]);
    }

    public static void ReleaseCursors()
    {
        for (int i = 0; i < s_cursors.Length; i++)
        {
            if (s_cursors[i] != null)
            {
                Sdl.SDL.DestroyCursor(s_cursors[i]);
                s_cursors[i] = null;
            }
        }
    }
}
