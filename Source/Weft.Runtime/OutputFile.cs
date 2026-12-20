using System.IO;

namespace Weft.Runtime;

/// <summary>Writes the files a command line option names (<c>--screenshot</c>, <c>--ktx2</c>).</summary>
internal static class OutputFile
{
    /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/>, after creating the folder the path is in when it does not exist yet.</summary>
    public static void Write(string path, byte[] bytes)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        File.WriteAllBytes(path, bytes);
    }
}
