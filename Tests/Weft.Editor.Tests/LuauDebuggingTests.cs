using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Weft.Reflection;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A client of the Debug Adapter Protocol over TCP, as small as these tests need.</summary>
internal sealed class DapTestClient : IDisposable
{
    private readonly TcpClient _socket = new();
    private NetworkStream _stream = null!;
    private int _seq;

    public static async Task<DapTestClient> ConnectAsync(int port, CancellationToken cancellation)
    {
        var client = new DapTestClient();
        await client._socket.ConnectAsync(IPAddress.Loopback, port, cancellation);
        client._stream = client._socket.GetStream();
        return client;
    }

    public async Task SendAsync(string command, string arguments, CancellationToken cancellation)
    {
        string json = $$"""{"seq":{{++_seq}},"type":"request","command":"{{command}}","arguments":{{arguments}}}""";
        await _stream.WriteAsync(Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}"), cancellation);
    }

    /// <summary>The next message, or null when the server closed the connection.</summary>
    public async Task<JsonElement?> ReadAsync(CancellationToken cancellation)
    {
        int length = -1;
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await _stream.ReadAsync(one, cancellation) == 0)
            {
                return null;
            }

            if (one[0] != '\n')
            {
                _ = line.Append((char)one[0]);
                continue;
            }

            string header = line.ToString().TrimEnd('\r');
            _ = line.Clear();
            if (header.Length == 0)
            {
                break;
            }

            if (header.StartsWith("Content-Length:", StringComparison.Ordinal))
            {
                length = int.Parse(header["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        byte[] body = new byte[length];
        for (int read = 0; read < length;)
        {
            int n = await _stream.ReadAsync(body.AsMemory(read), cancellation);
            if (n == 0)
            {
                return null;
            }

            read += n;
        }

        using JsonDocument document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>Reads until an event of that name arrives, and returns it. Null when the connection ended first.</summary>
    public async Task<JsonElement?> WaitEventAsync(string name, CancellationToken cancellation)
    {
        while (await ReadAsync(cancellation) is { } message)
        {
            if (message.TryGetProperty("event", out JsonElement e) && e.GetString() == name)
            {
                return message;
            }
        }

        return null;
    }

    /// <summary>Initializes, attaches, sets one breakpoint (when a line is given) and says the configuration is done.</summary>
    public async Task AttachAsync(string? script, int line, CancellationToken cancellation)
    {
        await SendAsync("initialize", """{"adapterID":"test"}""", cancellation);
        _ = await WaitEventAsync("initialized", cancellation);
        await SendAsync("attach", "{}", cancellation);
        if (script is not null)
        {
            await SendAsync("setBreakpoints", $$"""{"source":{"path":"{{script}}"},"breakpoints":[{"line":{{line}}}]}""", cancellation);
        }

        await SendAsync("configurationDone", "{}", cancellation);
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>
/// The Luau debugger in the editor: the menu's choices (listen, port, wait on play), the game that stops at a breakpoint while the editor's own frames go on, and Stop while it is stopped. The tests drive the real
/// server with a client on a thread of their own, and the editor's frame with a function that counts the frames it is asked to draw.
/// </summary>
[Collection("editor")]
public sealed class LuauDebuggingTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    // A task that counts frames, on a line the tests put a breakpoint on.
    private const string Ticker = """
        local n = 0
        task.spawn(function()
            while true do
                task.wait()
                n = n + 1
            end
        end)
        """;

    private const int TickerLine = 5;

    private static string ScriptPath(ProjectRig rig) => Path.Combine(rig.Root, "game/packages/scene/main.luau").Replace('\\', '/');

    private static async Task<int> WaitForPortAsync(EditorProject project, CancellationToken cancellation)
    {
        int? port;
        while ((port = project.Debugging.ListeningPort) is null)
        {
            await Task.Delay(10, cancellation);
        }

        return port.Value;
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        using var socket = new TcpClient();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.ConnectAsync(IPAddress.Loopback, port, limit.Token);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [Fact]
    public void TheDebuggerIsOffUntilTheMenuTurnsItOn()
    {
        using var rig = new ProjectRig();
        LuauDebugging debugging = rig.Project.Debugging;
        Assert.False(debugging.Listen);
        Assert.Equal(4711, debugging.Port);
        Assert.False(debugging.WaitOnPlay);
        Assert.Equal("Off", debugging.Status);

        Assert.True(rig.Project.Play(), rig.Project.PlayError);
        Assert.Null(debugging.ListeningPort);
        Assert.Null(rig.Project.Session.DebugServer);
        rig.Project.Stop();
    }

    [Fact]
    public async Task ListeningStartsTheServerForThePlaySessionAndTurningItOffClosesThePort()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0; // any free port: the status says which
        debugging.SetListening(true);
        Assert.Contains("when the game plays", debugging.Status, StringComparison.Ordinal);
        Assert.Null(debugging.ListeningPort);

        Assert.True(project.Play(), project.PlayError);
        int port = debugging.ListeningPort ?? throw new InvalidOperationException("The game did not open its port.");
        Assert.Equal("Listening on port " + port, debugging.Status);
        Assert.True(await CanConnectAsync(port));

        using var limit = new CancellationTokenSource(Patience);
        while (debugging.HasClient)
        {
            await Task.Delay(5, limit.Token); // the probe took the one client's place until the server saw it close
        }

        using DapTestClient client = await DapTestClient.ConnectAsync(port, limit.Token);
        await client.SendAsync("initialize", """{"adapterID":"test"}""", limit.Token);
        Assert.NotNull(await client.WaitEventAsync("initialized", limit.Token));

        debugging.SetListening(false);
        Assert.Null(debugging.ListeningPort);
        Assert.Null(project.Session.DebugServer);
        Assert.False(await CanConnectAsync(port), "the port is closed");
        Assert.NotNull(await client.WaitEventAsync("terminated", limit.Token)); // the client is told the game ended

        project.Stop();
        Assert.Equal("Off", debugging.Status);
    }

    [Fact]
    public async Task ThePortIsOnlyOpenWhileTheGamePlaysAndAgainWhenItPlaysAgain()
    {
        using var rig = new ProjectRig();
        EditorProject project = rig.Project;
        project.Debugging.Port = 0;
        project.Debugging.SetListening(true);
        Assert.True(project.Play(), project.PlayError);
        int port = project.Debugging.ListeningPort!.Value;
        project.Stop();
        Assert.Null(project.Debugging.ListeningPort);
        Assert.False(await CanConnectAsync(port));
        Assert.True(project.Debugging.Listen, "the choice stays for the next Play");

        Assert.True(project.Play(), project.PlayError);
        Assert.NotNull(project.Debugging.ListeningPort);
        project.Stop();
    }

    [Fact]
    public void APortThatIsTakenStopsPlayWithAReasonAndLeavesTheEditorEditing()
    {
        using var rig = new ProjectRig();
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        EditorProject project = rig.Project;
        project.Debugging.Port = ((IPEndPoint)taken.LocalEndpoint).Port;
        project.Debugging.SetListening(true);

        Assert.False(project.Play());
        Assert.Contains("could not listen on port", project.PlayError, StringComparison.Ordinal);
        Assert.False(project.IsPlaying);
        Assert.Null(project.Debugging.ListeningPort);

        project.Debugging.SetListening(false);
        Assert.True(project.Play(), project.PlayError); // without the debugger it plays
        project.Stop();
    }

    [Fact]
    public async Task WaitOnPlayHoldsTheFirstScriptUntilAClientHasAttached()
    {
        using var rig = new ProjectRig("fs.write_text(\"user://started.txt\", \"yes\")");
        string marker = Path.Combine(rig.Root, "user", "started.txt");
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.WaitOnPlay = true;
        debugging.SetListening(true);
        using var limit = new CancellationTokenSource(Patience);
        int frames = 0;
        debugging.HeldFrame = () =>
        {
            _ = Interlocked.Increment(ref frames); // what the editor draws while Play waits (a window that says so)
            return !limit.IsCancellationRequested; // a client that never attaches fails the test instead of holding Play for ever
        };

        bool startedBeforeAttach = true;
        bool waiting = false;
        Task client = Task.Run(async () =>
        {
            int port = await WaitForPortAsync(project, limit.Token);
            using DapTestClient dap = await DapTestClient.ConnectAsync(port, limit.Token);

            // The port opens a moment before Play starts to wait (a slow machine took longer than a fixed delay): attach once the editor has drawn while waiting, and the game has had time to run
            // its script if it were not held.
            while (Volatile.Read(ref frames) == 0)
            {
                await Task.Delay(10, limit.Token);
            }

            await Task.Delay(300, limit.Token);
            waiting = debugging.IsWaiting;
            startedBeforeAttach = File.Exists(marker);
            await dap.AttachAsync(null, 0, limit.Token);
        }, limit.Token);

        Assert.True(project.Play(), project.PlayError); // returns once the client was ready, and the script has run
        await client;

        Assert.True(waiting, "Play waited for the client");
        Assert.False(startedBeforeAttach, "the script had not run before the client attached");
        Assert.True(File.Exists(marker), "the script ran once the client was ready");
        Assert.True(Volatile.Read(ref frames) > 0, "the editor kept drawing while it waited");
        Assert.False(debugging.IsWaiting);
        project.Stop();
    }

    [Fact]
    public void StartWithoutWaitingLetsTheGameGoOnWithoutAClient()
    {
        using var rig = new ProjectRig("fs.write_text(\"user://started.txt\", \"yes\")");
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.WaitOnPlay = true;
        debugging.SetListening(true);
        debugging.HeldFrame = () =>
        {
            debugging.StopWaiting(); // the "Start without waiting" button of the editor's window
            return true;
        };

        Assert.True(project.Play(), project.PlayError);
        Assert.True(File.Exists(Path.Combine(rig.Root, "user", "started.txt")));
        Assert.NotNull(debugging.ListeningPort); // the port stays open: a client may still attach
        project.Stop();
    }

    [Fact]
    public async Task ABreakpointStopsTheGameWhileTheEditorKeepsDrawingAndContinueResumesIt()
    {
        using var rig = new ProjectRig(Ticker);
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.SetListening(true);
        using var limit = new CancellationTokenSource(Patience);
        int frames = 0;
        debugging.HeldFrame = () =>
        {
            _ = Interlocked.Increment(ref frames);
            return !limit.IsCancellationRequested; // a client that fails lets the game go on, so the test ends
        };
        Assert.True(project.Play(), project.PlayError);

        bool pausedSeen = false;
        string status = "";
        bool holdingSeen = false;
        Task client = Task.Run(async () =>
        {
            using DapTestClient dap = await DapTestClient.ConnectAsync(debugging.ListeningPort!.Value, limit.Token);
            await dap.AttachAsync(ScriptPath(rig), TickerLine, limit.Token);
            Assert.NotNull(await dap.WaitEventAsync("stopped", limit.Token));
            while (Volatile.Read(ref frames) < 3)
            {
                await Task.Delay(5, limit.Token); // the editor's frames go on while the game is stopped
            }

            pausedSeen = debugging.IsPaused;
            holdingSeen = debugging.Holding;
            status = debugging.Status;
            await dap.SendAsync("continue", """{"threadId":1}""", limit.Token);
            Assert.NotNull(await dap.WaitEventAsync("continued", limit.Token));
        }, limit.Token);

        while (!client.IsCompleted)
        {
            project.Update(1f / 60f); // the game's step, which stops inside this call at the breakpoint
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await client;
        Assert.True(pausedSeen);
        Assert.True(holdingSeen);
        Assert.Contains("Paused in the debugger (breakpoint)", status, StringComparison.Ordinal);
        Assert.True(frames >= 3);
        Assert.False(debugging.IsPaused);
        Assert.True(project.IsPlaying, "continue does not end the game");
        project.Stop();
    }

    [Fact]
    public async Task StoppingWhileTheGameIsStoppedInTheDebuggerEndsItCleanly()
    {
        using var rig = new ProjectRig(Ticker);
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.SetListening(true);
        Assert.True(project.Play(), project.PlayError);
        int port = debugging.ListeningPort!.Value;

        bool stillPlayingInside = false;
        int frames = 0;
        debugging.HeldFrame = () =>
        {
            if (++frames == 2)
            {
                project.Stop(); // the Stop button of the editor, drawn in a frame while the game is held
                stillPlayingInside = project.IsPlaying; // the session is not taken apart under the script that is stopped
            }

            return true;
        };

        using var limit = new CancellationTokenSource(Patience);
        using DapTestClient dap = await DapTestClient.ConnectAsync(port, limit.Token);
        await dap.AttachAsync(ScriptPath(rig), TickerLine, limit.Token);

        Task<bool> ended = Task.Run(async () =>
        {
            // The client never continues: it only sees the game stop, and then end.
            JsonElement? last = null;
            while (await dap.ReadAsync(limit.Token) is { } message)
            {
                last = message;
            }

            return last is not null;
        }, limit.Token);

        // The client's breakpoint reaches the game at one of its steps, whenever the socket thread gets to it.
        for (int i = 0; i < 4000 && project.IsPlaying; i++)
        {
            project.Update(1f / 60f);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.False(project.IsPlaying, "Stop ended the game");
        Assert.True(stillPlayingInside, "Stop inside the stop waited until the scripts had returned");
        Assert.False(project.Debugging.Holding);
        Assert.False(project.StopPending);
        Assert.Null(debugging.ListeningPort);
        Assert.False(await CanConnectAsync(port), "the server went with the session");
        Assert.True(await ended, "the client's connection was closed");
    }

    [Fact]
    public async Task WhileTheGameIsStoppedInTheDebuggerTheSceneIsNeitherSavedNorReplaced()
    {
        using var rig = new ProjectRig(Ticker);
        EditorProject project = rig.Project;
        Entity crate = rig.World.CreateEntity("Crate");
        project.SaveSceneAs("res://scenes/level");
        string file = Path.Combine(rig.Root, "game", "scenes", "level.wscn");
        string saved = File.ReadAllText(file);
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.SetListening(true);
        Assert.True(project.Play(), project.PlayError);
        _ = rig.World.CreateEntity("Made by the game");

        // The answers of a file dialog and of the question about unsaved changes, which arrive in a frame of the editor while the game is held.
        List<(bool Done, string? Error)> answers = [];
        bool entityKept = false;
        debugging.HeldFrame = () =>
        {
            if (answers.Count == 0)
            {
                answers.Add((project.TrySaveScene(out string? save), save));
                answers.Add((project.TrySaveSceneAs("res://scenes/other", out string? saveAs), saveAs));
                answers.Add((project.TryOpenScene("res://scenes/level.wscn", out string? open), open));
                answers.Add((project.TryNewScene(out string? fresh), fresh));
                entityKept = rig.World.Roots().Any(e => rig.World.GetName(e) == "Made by the game");
            }

            project.Stop();
            return true;
        };

        using var limit = new CancellationTokenSource(Patience);
        using DapTestClient dap = await DapTestClient.ConnectAsync(debugging.ListeningPort!.Value, limit.Token);
        await dap.AttachAsync(ScriptPath(rig), TickerLine, limit.Token);
        for (int i = 0; i < 4000 && project.IsPlaying; i++)
        {
            project.Update(1f / 60f);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        Assert.Equal(4, answers.Count);
        Assert.All(answers, a =>
        {
            Assert.False(a.Done);
            Assert.Contains("stopped in the debugger", a.Error, StringComparison.Ordinal);
        });
        Assert.True(entityKept, "the running world was not cleared under its script");
        Assert.Equal(saved, File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(rig.Root, "game", "scenes", "other.wscn")));

        // Once it has ended all of them work again.
        Assert.False(project.IsPlaying);
        Assert.Equal("Crate", rig.World.GetName(crate));
        Assert.True(project.TrySaveScene(out string? error), error);
        Assert.True(project.TryNewScene(out error), error);
    }

    [Fact]
    public async Task AClientThatAsksToEndTheGameStopsItWithoutAFrameOfTheEditor()
    {
        using var rig = new ProjectRig(Ticker);
        EditorProject project = rig.Project;
        LuauDebugging debugging = project.Debugging;
        debugging.Port = 0;
        debugging.SetListening(true);
        Assert.True(project.Play(), project.PlayError);

        using var limit = new CancellationTokenSource(Patience);
        using DapTestClient dap = await DapTestClient.ConnectAsync(debugging.ListeningPort!.Value, limit.Token);
        await dap.AttachAsync(ScriptPath(rig), TickerLine, limit.Token);
        Task client = Task.Run(async () =>
        {
            _ = await dap.WaitEventAsync("stopped", limit.Token);
            await dap.SendAsync("disconnect", """{"terminateDebuggee":true}""", limit.Token);
        }, limit.Token);

        for (int i = 0; i < 400 && project.IsPlaying; i++)
        {
            project.Update(1f / 60f);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }

        await client;
        Assert.False(project.IsPlaying, "the client's terminate request ended the game");
    }

    [Fact]
    public void TheChoicesAreKeptInThePreferences()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("weft-debug-prefs-");
        try
        {
            var first = EditorPreferences.Open(folder.FullName);
            Assert.Equal(4711, first.DebugPort);
            Assert.False(first.DebugWait);
            first.DebugPort = 5005;
            first.DebugWait = true;
            first.Flush();

            var second = EditorPreferences.Open(folder.FullName);
            Assert.Equal(5005, second.DebugPort);
            Assert.True(second.DebugWait);

            second.DebugPort = 99999; // a port is 1 to 65535
            Assert.Equal(65535, second.DebugPort);
            second.ResetValues();
            Assert.Equal(4711, second.DebugPort);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
