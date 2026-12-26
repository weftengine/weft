using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using Xunit;

namespace Weft.Native.Tests;

/// <summary>What the libraries for Windows need to load. A runner of CI has Visual Studio's runtimes and a player's computer may not, so a library that needs one loads in every test and in no game: its import table is what tells.</summary>
public class WindowsLibraryTests
{
    // Windows has none of these: the compiler's and C++'s runtimes (their installer brings them), the debug C runtime, and what a MinGW build leaves.
    private static readonly string[] s_notInWindows = ["vcruntime", "msvcp", "concrt", "vcomp", "ucrtbased", "libgcc", "libstdc++", "libwinpthread"];

    // Built with the shared runtimes before ThirdParty/build.sh refused them. The next build leaves this list: the test fails while a library is on it and need not be.
    private static readonly string[] s_waiting = ["GameNetworkingSockets.dll"];

    [Fact]
    public void ALibraryForWindowsNeedsNothingThatWindowsDoesNotHave()
    {
        string root = Root();
        string[] folders = [Path.Combine(root, "Bin", "native", "win-x64"), .. Directory.EnumerateDirectories(Path.Combine(root, "ThirdParty")).Select(library => Path.Combine(library, "lib", "win-x64"))];
        string[] files = [.. folders.Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.dll")).Where(IsLibrary)];
        if (files.Length == 0)
        {
            Assert.Skip("No library for Windows is here (their Git LFS objects are pulled on Windows only).");
        }

        var wrong = new List<string>();
        foreach (string file in files)
        {
            string[] missing = [.. Imports(file).Where(import => s_notInWindows.Any(name => import.StartsWith(name, StringComparison.OrdinalIgnoreCase)))];
            if (missing.Length > 0 != s_waiting.Contains(Path.GetFileName(file)))
            {
                wrong.Add(missing.Length > 0 ? $"{file} needs {string.Join(", ", missing)}" : $"{file} needs none of them any more: take it off the list");
            }
        }

        Assert.Empty(wrong);
    }

    private static string Root()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }

    // A file that Git LFS has not brought is a few lines of text.
    private static bool IsLibrary(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
    }

    /// <summary>The names in the import table and in the table of the libraries that are loaded when they are first called.</summary>
    private static List<string> Imports(string file)
    {
        using var reader = new PEReader(File.OpenRead(file));
        PEHeader header = reader.PEHeaders.PEHeader!;
        var names = new List<string>();
        Read(header.ImportTableDirectory, 20, 12);
        Read(header.DelayImportTableDirectory, 32, 4);
        return names;

        void Read(DirectoryEntry table, int entrySize, int nameOffset)
        {
            if (table.RelativeVirtualAddress == 0)
            {
                return;
            }

            for (int at = table.RelativeVirtualAddress; ; at += entrySize)
            {
                int name = reader.GetSectionData(at + nameOffset).GetReader().ReadInt32();
                if (name == 0)
                {
                    return;
                }

                names.Add(TextAt(name));
            }
        }

        string TextAt(int address)
        {
            var bytes = new List<byte>();
            System.Reflection.Metadata.BlobReader text = reader.GetSectionData(address).GetReader();
            for (byte b = text.ReadByte(); b != 0; b = text.ReadByte())
            {
                bytes.Add(b);
            }

            return Encoding.ASCII.GetString([.. bytes]);
        }
    }
}
