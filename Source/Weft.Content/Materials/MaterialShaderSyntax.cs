using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Weft.Content.Materials;

/// <summary>
/// What makes a <c>.slang</c> file a <em>material shader</em> (<c>Docs/manual/graphics/custom-material-shaders.md</c>): it <em>defines</em> <c>MaterialGraphOutput evaluateMaterialGraph(...)</c> and has no entry point
/// (<c>[shader("...")]</c>), because the engine adds the entry points by putting the source in front of one of its passes. This is the one rule: the shader importer (what it imports), the resolver
/// (<see cref="MaterialShader.Resolve"/>: what a material may use) and the export check all ask it. It looks at the code, not at the text: comments and the contents of strings do not count, so a library module that
/// only mentions the function in a comment is not a material shader.
/// </summary>
public static partial class MaterialShaderSyntax
{
    private const int RegexTimeoutMilliseconds = 1000;

    // The definition: the return type and the name, the parameter list (which has no parenthesis of its own), and the body's brace. A declaration without a body (a prototype) does not define it.
    [GeneratedRegex(@"\bMaterialGraphOutput\s+evaluateMaterialGraph\s*\([^()]*\)\s*\{", RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex Definition();

    [GeneratedRegex(@"\[\s*shader\s*\(", RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex EntryPointAttribute();

    /// <summary>Whether <paramref name="slang"/> defines <c>evaluateMaterialGraph</c> and has no entry point: the engine can put it together with its passes.</summary>
    public static bool IsMaterialShader(string slang) => IsMaterialShaderCode(Code(slang));

    /// <summary>Whether <paramref name="slang"/> has an entry point (<c>[shader("vertex")]</c> and the like): an ordinary shader module, which is compiled as it is and is never a material's shader.</summary>
    public static bool HasEntryPoint(string slang) => HasEntryPointInCode(Code(slang));

    /// <summary>Whether the file is a shader the engine imports: a module with an entry point, or a material shader.</summary>
    public static bool IsImportable(string slang)
    {
        string code = Code(slang);
        return HasEntryPointInCode(code) || IsMaterialShaderCode(code);
    }

    private static bool IsMaterialShaderCode(string code) => !HasEntryPointInCode(code) && Test(Definition(), code);

    private static bool HasEntryPointInCode(string code) => Test(EntryPointAttribute(), code);

    private static bool Test(Regex pattern, string code)
    {
        try
        {
            return pattern.IsMatch(code);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The text without comments (<c>//</c> and <c>/* */</c>, each replaced by a space so that two tokens do not run together) and without what is inside string literals.</summary>
    internal static string Code(string text)
    {
        var code = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                code.Append('\n');
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 1;
                code.Append(' ');
            }
            else if (c == '"')
            {
                code.Append('"');
                for (i++; i < text.Length && text[i] != '"' && text[i] != '\n'; i++)
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }
                }

                code.Append('"');
            }
            else
            {
                code.Append(c);
            }
        }

        return code.ToString();
    }
}
