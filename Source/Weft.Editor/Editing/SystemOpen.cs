using System;
using Weft.Interop;
using Weft.Native.Sdl;

namespace Weft.Editor.Editing;

/// <summary>Hands a file or a folder to the operating system, which opens it in the application the user chose for it (a text editor for a script, the file manager for a folder).</summary>
public static unsafe class SystemOpen
{
    /// <summary>Opens the file or folder at <paramref name="physicalPath"/>, a real path on disk (not a virtual one), the way a double click in the system's file manager does. Returns false when the system refuses.</summary>
    public static bool Open(string physicalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(physicalPath);
        string uri = new Uri(System.IO.Path.GetFullPath(physicalPath)).AbsoluteUri;
        fixed (byte* url = Utf8.ToZeroTerminated(uri))
        {
            return SDL.OpenURL(url);
        }
    }
}
