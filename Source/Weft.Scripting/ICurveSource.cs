using Weft.Core.Numerics;

namespace Weft.Scripting;

/// <summary>
/// What gives a script a curve asset: the object <c>assets</c> implements it, and <c>assets:load_curve(reference)</c> asks it. It is here, and not in the host, so that the library of
/// tweens can name the call without knowing where files come from.
/// </summary>
public interface ICurveSource
{
    /// <summary>The curve in the <c>.wcur</c> file that <paramref name="reference"/> (a path, a <c>uid://</c> or <c>path|uid://…</c>) names.</summary>
    /// <param name="reference">The asset reference.</param>
    /// <exception cref="Weft.Reflection.ValueException">The reference is not valid, names no file, a file that is not a curve, or a document that breaks a rule of the format: the message names the file and line, and reaches the script as an error.</exception>
    Curve LoadCurve(string reference);
}
