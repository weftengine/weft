using System.Collections.Generic;
using System.IO;

namespace Weft.Build.Bindings;

/// <summary>
/// The C library headers that the vendored headers include, as far as parsing them for Windows needs: there is no Windows SDK to read, and the headers of the machine the generator runs on say <c>long</c> where
/// Windows says <c>long long</c>. <c>stdint.h</c>, <c>stddef.h</c> and the like come with clang and are right for every target.
/// </summary>
internal static class WindowsHeaders
{
    /// <summary>SDL's annotations for Microsoft's analyzer need the real <c>sal.h</c>.</summary>
    public static readonly string[] Defines = ["SDL_DISABLE_ANALYZE_MACROS"];

    private static readonly Dictionary<string, string> s_headers = new()
    {
        ["assert.h"] = "",
        ["inttypes.h"] = "#include <stdint.h>",
        ["intrin.h"] = "", // clang has one, which needs the rest of Microsoft's headers
        ["malloc.h"] = "",
        ["process.h"] = "",
        ["setjmp.h"] = "",
        ["stdio.h"] = "typedef struct _iobuf FILE;",
        ["stdlib.h"] = "",
        ["string.h"] = "",
        ["sys/types.h"] = "",
        ["wchar.h"] = "#include <stddef.h>",
    };

    /// <summary>Writes the headers under <paramref name="directory"/> and returns the folder to include from.</summary>
    public static string Write(string directory)
    {
        string root = Path.Combine(directory, "windows");
        foreach ((string name, string contents) in s_headers)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "#pragma once\n" + contents + "\n");
        }

        return root;
    }
}
