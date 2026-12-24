using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Weft.Native.Tests;
using Weft.Network;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Play as server with clients: the editor's session hosts, each client is a runtime of its own, and stopping ends them all.</summary>
[Collection("editor")]
public sealed class NetworkPlayTests
{
    private const string Game = """
        local role = if game.join_address() then "client" elseif game.host_port() then "server" else "alone"
        print("role: " .. role)
        """;

    private sealed class FakeClient(List<NetworkClientStart> ended, NetworkClientStart start) : IDisposable
    {
        public void Dispose() => ended.Add(start);
    }

    private static void RequireNetwork() => NativeRequirements.Require(typeof(Weft.Native.Net.Net).Assembly, "weft_net");

    [Fact]
    public void TheEditorHostsAndStartsTheClientsAskedForWithItsSceneAndStopEndsThem()
    {
        RequireNetwork();
        using var rig = new ProjectRig(Game);
        EditorProject project = rig.Project;
        project.CreateEmpty();
        var started = new List<NetworkClientStart>();
        var ended = new List<NetworkClientStart>();
        project.ClientLauncher = start =>
        {
            started.Add(start);
            return new FakeClient(ended, start);
        };

        Assert.True(project.PlayAsServer(new NetworkPlayOptions(Clients: 7, LagMilliseconds: 50, Loss: 0.25f)), project.PlayError);
        Assert.Null(project.PlayError);
        Assert.True(project.Session.Replication.IsServer);
        Assert.Equal(NetworkPlayOptions.MaxClients, project.ClientCount);
        Assert.Equal([1, 2, 3], started.Select(s => s.Number));
        Assert.Equal(3, started.Select(s => s.UserFolder).Distinct().Count());
        Assert.All(started, s => Assert.Equal("127.0.0.1:" + project.Session.Replication.Port, s.Address));
        Assert.Contains("<Scene", File.ReadAllText(started[0].SceneFile), StringComparison.Ordinal);
        Assert.Contains("--connect", started[0].Arguments);
        Assert.Contains("0.25", started[0].Arguments);

        project.Stop();
        Assert.Equal(started, ended);
        Assert.Equal(0, project.ClientCount);
        Assert.False(project.Session.Replication.IsServer);

        // An ordinary play asks for no session.
        Assert.True(project.Play(), project.PlayError);
        Assert.False(project.Session.Replication.IsServer);
        project.Stop();
    }

    [Fact]
    public void AClientIsARuntimeThatJoinsAndStopEndsItAndFreesThePort()
    {
        RequireNetwork();
        using var rig = new ProjectRig(Game);
        EditorProject project = rig.Project;
        NetworkClientProcess? client = null;
        project.ClientLauncher = start => client = new NetworkClientProcess(start, "--headless");

        Assert.True(project.PlayAsServer(new NetworkPlayOptions(Clients: 1)), project.PlayError);
        int port = project.Session.Replication.Port;
        var clock = Stopwatch.StartNew();
        while (project.Session.Replication.Connections.Count == 0)
        {
            Assert.False(client!.HasExited, "the client ended before it joined");
            Assert.True(clock.Elapsed.TotalSeconds < 60, "no client joined");
            project.Update(1f / 60);
            System.Threading.Thread.Sleep(5);
        }

        using Process process = Process.GetProcessById(client!.Id);
        project.Stop();
        Assert.True(process.WaitForExit(5000), "the client is still running");

        using var net = new NetSystem();
        Assert.Equal(port, net.Listen(port));
    }
}
