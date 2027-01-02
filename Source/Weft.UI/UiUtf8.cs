using System;
using System.Buffers;
using System.Text;

namespace Weft.UI;

internal static unsafe class UiUtf8
{
    internal static string? ReadUtf8Text<TState>(TState state, delegate*<TState, byte*, int, int> getter)
    {
        byte* stack = stackalloc byte[256];
        int length = getter(state, stack, 256);
        if (length < 0)
        {
            return null;
        }

        if (length < 256)
        {
            return length == 0 ? "" : Encoding.UTF8.GetString(stack, length);
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(length + 1);
        try
        {
            fixed (byte* buffer = rented)
            {
                int actual = getter(state, buffer, rented.Length);
                return actual < 0 ? null : actual == 0 ? "" : Encoding.UTF8.GetString(buffer, actual);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
