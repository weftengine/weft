using System.Runtime.InteropServices;

namespace Weft.Native.Steam;

/// <summary>
/// A <c>CSteamID</c> or a <c>CGameID</c> inside a struct: 64 bits that may start at any byte, because the C++ classes are packed to 1 (<c>steamclientpublic.h</c>). A <c>ulong</c> field would be moved to
/// a multiple of 8 on Windows. Functions take and return a plain <c>ulong</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PackedId
{
    public ulong Value;

    public static implicit operator ulong(PackedId id) => id.Value;

    public static implicit operator PackedId(ulong id) => new() { Value = id };
}
