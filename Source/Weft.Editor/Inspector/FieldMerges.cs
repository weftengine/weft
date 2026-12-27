using System;
using System.Runtime.InteropServices;
using Weft.Editor.Editing;
using Weft.Reflection;

namespace Weft.Editor.Inspector;

/// <summary>
/// Does to the value of another selected entity (<paramref name="theirs"/>) what the person did to the active one's, which was <paramref name="before"/> and is <paramref name="after"/>. All three are the bytes of one field.
/// </summary>
public delegate void FieldMerge(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> theirs);

/// <summary>What an edit of one entity's field does to the same field of the others that are selected: what was not edited stays as each has it.</summary>
public static class FieldMerges
{
    /// <summary>The rule for <paramref name="field"/> by its kind: the axis or angle that was edited, the flags that were switched, and for everything else (a number, a colour, a reference) the whole value.</summary>
    public static FieldMerge For(FieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (FieldCodec.CountOf(field.Kind) > 1 && field.Meta?.Color != true)
        {
            FieldKind kind = field.Kind;
            return (before, after, theirs) => Numbers(kind, before, after, theirs);
        }

        return field.Enum is { } name && TypeRegistry.FindEnum(name) is { IsFlags: true } ? Flags : Whole;
    }

    /// <summary>The whole value goes to every entity.</summary>
    public static void Whole(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> theirs) => after.CopyTo(theirs);

    /// <summary>The bits that were switched on or off are switched so.</summary>
    public static void Flags(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> theirs)
    {
        if (before.SequenceEqual(after))
        {
            after.CopyTo(theirs);
            return;
        }

        for (int i = 0; i < theirs.Length; i++)
        {
            int switched = before[i] ^ after[i];
            theirs[i] = (byte)((theirs[i] & ~switched) | (after[i] & switched));
        }
    }

    private static unsafe void Numbers(FieldKind kind, ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> theirs)
    {
        if (theirs.SequenceEqual(before) || before.SequenceEqual(after))
        {
            after.CopyTo(theirs);
            return;
        }

        fixed (byte* old = before, edited = after, at = theirs)
        {
            double[] from = FieldCodec.Read(old, kind);
            double[] to = FieldCodec.Read(edited, kind);
            double[] values = FieldCodec.Read(at, kind);
            for (int i = 0; i < values.Length; i++)
            {
                if (!to[i].Equals(from[i]))
                {
                    values[i] = to[i];
                }
            }

            FieldCodec.Write(at, kind, values);
        }
    }
}
