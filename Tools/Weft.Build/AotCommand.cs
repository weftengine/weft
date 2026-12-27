using System;
using System.IO;

namespace Weft.Build;

/// <summary>
/// <c>./build.sh aot</c> and <c>./build.sh aot-viewer</c>: publishes <c>Weft.Runtime</c> (or the Viewer sample) with NativeAOT into <c>Bin/publish</c>, compiles its shaders ahead of time (<c>Shaders/imported</c>: a shipped
/// program loads compiled shaders and never needs the Slang compiler), and puts the license texts that go with every copy beside it (<c>licenses/</c>). Here, and not in the wrappers, so that <c>build.sh</c> and <c>build.ps1</c> publish the same.
/// </summary>
public static class AotCommand
{
    /// <summary>Publishes the runtime, or the Viewer when <paramref name="viewer"/> is true.</summary>
    /// <returns>0 when it is published, 1 when it could not be.</returns>
    public static int Run(string root, bool viewer, string[] args)
    {
        if (args.Length != 0)
        {
            Console.Error.WriteLine($"Usage: ./build.sh aot{(viewer ? "-viewer" : "")}");
            return 1;
        }

        string runtime = Path.Combine(root, "Bin", "publish", "runtime");
        string output = viewer ? Path.Combine(root, "Bin", "publish", "viewer") : runtime;
        string program = Path.Combine(runtime, "Weft.Runtime" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        try
        {
            Tool.Run(root, "dotnet", "publish", viewer ? "Samples/Viewer" : "Source/Weft.Runtime", "-c", "Release", "-p:PublishAot=true", "-o", output);
            if (!File.Exists(program))
            {
                throw new IOException("the shaders are compiled by the published runtime: run ./build.sh aot first.");
            }

            Tool.Run(root, program, "--import", Path.Combine(output, "Shaders"));
            string version = Tool.Read(root, "dotnet", "msbuild", "Source/Weft.Runtime", "-getProperty:BundledNETCoreAppPackageVersion");
            LicenseFiles.Write(root, Path.Combine(output, "licenses"), LicenseFiles.DotnetPackage("microsoft.netcore.app.runtime.nativeaot", version));
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("aot: " + e.Message);
            return 1;
        }
    }
}
