using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Weft.Core.Logging;

namespace Weft.Editor;

/// <summary>How <b>Play as server</b> runs: the editor's session hosts and this many clients join it.</summary>
/// <param name="Clients">How many clients to start (0 to <see cref="MaxClients"/>).</param>
/// <param name="LagMilliseconds">The delay added to what each program sends (one way; a round trip is twice this).</param>
/// <param name="Loss">The fraction of what each program sends that is dropped.</param>
public sealed record NetworkPlayOptions(int Clients = 1, int LagMilliseconds = 0, float Loss = 0)
{
    /// <summary>The most clients the editor starts.</summary>
    public const int MaxClients = 3;
}

/// <summary>What one client of a play is started with.</summary>
/// <param name="Number">1, 2 or 3.</param>
/// <param name="GameFolder">The game it runs.</param>
/// <param name="UserFolder">Its own folder of player files.</param>
/// <param name="Address">The editor's server.</param>
/// <param name="SceneFile">The scene the play started from, as the editor has it (it may not be saved).</param>
/// <param name="Options">The play's options.</param>
public sealed record NetworkClientStart(int Number, string GameFolder, string UserFolder, string Address, string SceneFile, NetworkPlayOptions Options)
{
    /// <summary>The arguments of the runtime for this client.</summary>
    public IReadOnlyList<string> Arguments =>
    [
        "--game", GameFolder, "--user", UserFolder, "--connect", Address, "--scene", SceneFile, "--exit-on-disconnect", "--size", "640x360",
        "--net-lag", Options.LagMilliseconds.ToString(CultureInfo.InvariantCulture), "--net-loss", Options.Loss.ToString(CultureInfo.InvariantCulture),
    ];
}

/// <summary>A client of a play: a runtime of its own, in its own window, ended when it is disposed. A client is a whole program because RmlUi (the game's interface) has one state per process.</summary>
public sealed class NetworkClientProcess : IDisposable
{
    private readonly Process _process;

    /// <summary>Starts <c>Weft.Runtime</c> (the one beside the editor) for the client. Its output goes to the console panel.</summary>
    /// <param name="start">What to start it with.</param>
    /// <param name="extra">More arguments for the runtime.</param>
    public NetworkClientProcess(NetworkClientStart start, params string[] extra)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(extra);
        string runtime = Path.Combine(AppContext.BaseDirectory, "Weft.Runtime.dll");
        if (!File.Exists(runtime))
        {
            throw new FileNotFoundException("The runtime is not beside the editor.", runtime);
        }

        // The editor of a release has .NET beside it, and so has its runtime: the program starts by itself, on a machine without .NET. Else the editor runs on the dotnet host (dotnet run, or its apphost) and the
        // client runs on the same one.
        bool standalone = File.Exists(Path.Combine(AppContext.BaseDirectory, "System.Private.CoreLib.dll"));
        string host = standalone ? Path.ChangeExtension(runtime, OperatingSystem.IsWindows() ? ".exe" : null)
            : Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self) == "dotnet" ? self : "dotnet";
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (!standalone)
        {
            info.ArgumentList.Add(runtime);
        }

        foreach (string argument in start.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (string argument in extra)
        {
            info.ArgumentList.Add(argument);
        }

        string source = "Client " + start.Number.ToString(CultureInfo.InvariantCulture);
        _process = new Process { StartInfo = info };
        _process.OutputDataReceived += (_, e) => Forward(source, e.Data);
        _process.ErrorDataReceived += (_, e) => Forward(source, e.Data);
        _ = _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    /// <summary>The process id.</summary>
    public int Id => _process.Id;

    /// <summary>True once the client has ended.</summary>
    public bool HasExited => _process.HasExited;

    private static void Forward(string source, string? line)
    {
        if (!string.IsNullOrWhiteSpace(line))
        {
            Log.Info(source, line);
        }
    }

    /// <summary>Ends the client.</summary>
    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _ = _process.WaitForExit(5000);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warn("Editor", $"A client could not be ended: {e.Message}");
        }

        _process.Dispose();
    }
}
