using System;
using System.Text;
using Weft.Native.Tracy;

namespace Weft.Core.Diagnostics;

/// <summary>
/// A zone of the profiler, as long as it is alive: <c>using var zone = Profiler.Zone("Culling");</c>. Disposing it ends the zone, on the thread that began it. When profiling is off, or no viewer is
/// connected, the value is empty and disposing it does nothing, so a zone costs a branch. A zone is not copied or kept: it is a local.
/// </summary>
public readonly struct ProfilerZone : IDisposable
{
    private readonly TrZone _zone;

    internal ProfilerZone(TrZone zone) => _zone = zone;

    /// <summary>Whether the zone is being recorded (a viewer is connected): a caller that builds a text for <see cref="Text"/> checks it first.</summary>
    public bool IsActive => _zone.Active != 0;

    /// <summary>Ends the zone.</summary>
    public void Dispose()
    {
        if (_zone.Active != 0)
        {
            Tracy.ZoneEnd(_zone);
        }
    }

    /// <summary>Adds a text to the zone (what it processed: a file name, a pass). Nothing happens, and the text should not be built, unless <see cref="IsActive"/>.</summary>
    public unsafe void Text(string text)
    {
        if (_zone.Active == 0 || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.Length > 20000)
        {
            text = text[..20000]; // 3 bytes at most each in UTF-8: under the 65535 bytes a zone's text holds
        }

        int length = Encoding.UTF8.GetByteCount(text);

        Span<byte> bytes = length <= 512 ? stackalloc byte[512] : new byte[length];
        Encoding.UTF8.GetBytes(text, bytes);
        fixed (byte* p = bytes)
        {
            Tracy.ZoneText(_zone, p, (uint)length);
        }
    }

    /// <summary>Adds a number to the zone (a count of what it processed).</summary>
    public void Value(ulong value)
    {
        if (_zone.Active != 0)
        {
            Tracy.ZoneValue(_zone, value);
        }
    }
}
