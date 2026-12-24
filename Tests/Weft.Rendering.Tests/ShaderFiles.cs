using System;
using System.IO;
using Weft.Graphics;
using Weft.Graphics.Shaders;

namespace Weft.Rendering.Tests;

/// <summary>Where the engine's shader sources are, for tests that compile one directly.</summary>
internal static class ShaderFiles
{
    public static string Directory()
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "Weft.slnx")))
            {
                return Path.Combine(directory, "Source", "Weft.Rendering", "Shaders");
            }
        }

        throw new InvalidOperationException("Weft.slnx not found above the test output.");
    }

    public static CompiledShader Compile(GraphicsDevice device, string file) =>
        new ShaderCompiler(new ShaderCompilerOptions { Backend = device.ShaderBackend, SearchPaths = [Directory()] }).CompileFile(Path.Combine(Directory(), file));
}
