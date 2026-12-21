using System;
using System.Runtime.InteropServices;

namespace Weft.Content.Import;

/// <summary>
/// Makes the C library's allocator give big blocks back to the system when they are freed. glibc's malloc raises the size it serves from its heaps (instead of mapping a block of its own) each time a mapped block is freed,
/// up to 32 MB, and a heap is only shrunk from its top: the pictures and encoder buffers of a model import (4 to 64 MB each, allocated and freed by a dozen threads) then pile up as free holes that count in the process's size,
/// a gigabyte and more on top of what is in use. With a threshold that is set, big blocks are always mapped and unmapped. It does nothing where there is no glibc.
/// </summary>
internal static partial class NativeHeap
{
    private const int MmapThreshold = -3; // M_MMAP_THRESHOLD
    private const int Threshold = 1 << 20;
    private static int s_done;

    /// <summary>Sets the threshold, once for the process.</summary>
    public static void ReturnBigBlocks()
    {
        if (!OperatingSystem.IsLinux() || System.Threading.Interlocked.Exchange(ref s_done, 1) != 0)
        {
            return;
        }

        try
        {
            _ = Mallopt(MmapThreshold, Threshold);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Not glibc (musl, say): its allocator does not need it.
        }
    }

    [LibraryImport("libc.so.6", EntryPoint = "mallopt")]
    private static partial int Mallopt(int parameter, int value);
}
