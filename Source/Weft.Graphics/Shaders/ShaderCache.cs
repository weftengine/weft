using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Weft.Graphics.Shaders;

/// <summary>
/// SPIR-V on disk, so a shader that did not change is not compiled again. An entry is named by a hash of what is compiled (source, options,
/// compiler version, and where the module is: its imports are found next to it) and remembers the hash of every file the compile read; it is used only while all of them are unchanged, so editing an
/// imported module invalidates it too. Two copies of the same module in different folders (two checkouts of the engine, two games) have entries of their own: the files their imports read differ even when
/// the module's own text is the same, and one's entry would otherwise be checked against the other's imports.
/// </summary>
internal sealed class ShaderCache(string directory)
{
    private const string Magic = "WSHC2";

    public string Directory { get; } = directory;

    /// <param name="location">Where the module's file is (its folder is searched for its imports; <see cref="ShaderCompiler.CompileFile"/> gives the full path), or "" for a module compiled from text alone.</param>
    public static string Key(string compilerVersion, string options, string moduleName, string location, string source)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"{compilerVersion}\nabi{ShaderAbi.Version}\n{options}\n{moduleName}\n{location}\n{source}");
        return Convert.ToHexString(SHA256.HashData(bytes))[..32].ToLowerInvariant();
    }

    public CompiledShader? TryLoad(string key, string moduleName)
    {
        string path = PathFor(key);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
            if (reader.ReadString() != Magic)
            {
                return null;
            }

            int dependencyCount = reader.ReadInt32();
            var dependencies = new List<string>();
            for (int i = 0; i < dependencyCount; i++)
            {
                string dependency = reader.ReadString();
                byte[] expected = reader.ReadBytes(32);
                if (!File.Exists(dependency) || !SHA256.HashData(File.ReadAllBytes(dependency)).AsSpan().SequenceEqual(expected))
                {
                    return null;
                }

                dependencies.Add(dependency);
            }

            int length = reader.ReadInt32();
            if (length > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                return null;
            }

            byte[] bundle = reader.ReadBytes(length);
            CompiledShader shader = ShaderBundle.Read(bundle, "", dependencies, fromCache: true);
            return shader.ModuleName == moduleName ? shader : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Damaged in one way or another, or not ours to read: the shader is compiled again.
            return null;
        }
    }

    /// <summary>
    /// Keeps a compiled shader, unless a file it was compiled from was saved after <paramref name="started"/> (UTC, from before the compile): what was read is then not known to be what is there now, and
    /// the old code would pass for that of the new file.
    /// </summary>
    public void Store(string key, CompiledShader shader, DateTime started)
    {
        string path = PathFor(key);
        string temporary = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            // Only files that exist on disk are dependencies; a module compiled from a string has just a name.
            List<string> files = [.. shader.Dependencies.Where(File.Exists)];
            var hashes = files.ConvertAll(file => SHA256.HashData(File.ReadAllBytes(file)));
            if (files.Exists(file => File.GetLastWriteTimeUtc(file) >= started))
            {
                return;
            }

            System.IO.Directory.CreateDirectory(Directory);
            using (var writer = new BinaryWriter(File.Create(temporary), Encoding.UTF8))
            {
                writer.Write(Magic);

                writer.Write(files.Count);
                for (int i = 0; i < files.Count; i++)
                {
                    writer.Write(files[i]);
                    writer.Write(hashes[i]);
                }

                byte[] bundle = ShaderBundle.Write(shader.ModuleName, [("", shader)]);
                writer.Write(bundle.Length);
                writer.Write(bundle);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A cache that cannot be written (read-only folder, a race with another process) only costs a recompile.
        }
        finally
        {
            Discard(temporary);
        }
    }

    private static void Discard(string temporary)
    {
        try
        {
            File.Delete(temporary);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left where it is; the next process that compiles the shader writes its own.
        }
    }

    private string PathFor(string key) => Path.Combine(Directory, key + ".shader");
}
