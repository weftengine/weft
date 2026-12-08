using System;
using System.IO;
using Weft.Core;
using Weft.Core.Logging;
using Weft.Samples.Viewer;

// The engine's viewer. See Options.Usage, or run it with --help.
if (Options.TryParse(args, out Options options) is { } problem)
{
    Console.Error.WriteLine($"{problem}\n\n{Options.Usage}");
    return 1;
}

if (options.Help)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

Log.AddSink(new ConsoleSink());
string shaderCache = Path.Combine(UserFolders.LocalApplicationData, "Weft", "ShaderCache");
if (options.Gpu is not null)
{
    Environment.SetEnvironmentVariable("WEFT_GPU", options.Gpu);
}

try
{
    return options.Headless ? Headless.Run(options, shaderCache) : Viewer.Run(options, shaderCache);
}
catch (Exception e) when (e is Weft.Graphics.GraphicsException or Weft.Graphics.Shaders.ShaderCompileException or Weft.Content.ContentException or Weft.Platform.PlatformException or IOException)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}
