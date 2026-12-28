using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Weft.Core.Logging;
using Weft.Scripting.Debugging.Dap;
using Xunit;

namespace Weft.Scripting.Tests;

/// <summary>A client of the Debug Adapter Protocol over TCP: what an editor does, with the messages as text.</summary>
public sealed class DapClient : IDisposable
{
    private readonly TcpClient _socket;
    private readonly NetworkStream _stream;
    private readonly List<JsonElement> _events = [];
    private int _seq;

    private DapClient(TcpClient socket)
    {
        _socket = socket;
        _stream = socket.GetStream();
    }

    public static async Task<DapClient> ConnectAsync(int port, CancellationToken cancellation)
    {
        var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, port, cancellation);
        return new DapClient(socket);
    }

    public IReadOnlyList<JsonElement> Events => _events;

    /// <summary>Sends a request and returns its response (the events that arrive meanwhile are kept).</summary>
    public async Task<JsonElement> RequestAsync(string command, string arguments, CancellationToken cancellation)
    {
        int seq = ++_seq;
        await SendAsync($$"""{"seq":{{seq}},"type":"request","command":"{{command}}","arguments":{{arguments}}}""", cancellation);
        while (true)
        {
            JsonElement message = await ReadAsync(cancellation) ?? throw new IOExceptionForTests("The connection ended before the response.");
            if (message.GetProperty("type").GetString() == "response" && message.TryGetProperty("request_seq", out JsonElement requestSeq) && requestSeq.GetInt32() == seq)
            {
                return message;
            }
        }
    }

    /// <summary>The next event of that name (one that arrived already, or the next ones).</summary>
    public async Task<JsonElement> WaitEventAsync(string name, CancellationToken cancellation)
    {
        while (true)
        {
            int index = _events.FindIndex(e => e.GetProperty("event").GetString() == name);
            if (index >= 0)
            {
                JsonElement found = _events[index];
                _events.RemoveAt(index);
                return found;
            }

            _ = await ReadAsync(cancellation) ?? throw new IOExceptionForTests($"The connection ended before the event '{name}'.");
        }
    }

    public Task SendAsync(string json, CancellationToken cancellation) => SendRawAsync($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n{json}", cancellation);

    public async Task SendRawAsync(string text, CancellationToken cancellation) => await _stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellation);

    /// <summary>The next message (events are also added to <see cref="Events"/>), or null when the server closed the connection.</summary>
    public async Task<JsonElement?> ReadAsync(CancellationToken cancellation)
    {
        int length = -1;
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            try
            {
                if (await _stream.ReadAsync(one, cancellation) == 0)
                {
                    return null;
                }
            }
            catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                return null; // how Windows says that the other side closed with something unread
            }

            if (one[0] == '\n')
            {
                string header = line.ToString().TrimEnd('\r');
                line.Clear();
                if (header.Length == 0)
                {
                    break;
                }

                if (header.StartsWith("Content-Length:", StringComparison.Ordinal))
                {
                    length = int.Parse(header["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            else
            {
                _ = line.Append((char)one[0]);
            }
        }

        byte[] body = new byte[length];
        int read = 0;
        while (read < length)
        {
            int n = await _stream.ReadAsync(body.AsMemory(read), cancellation);
            if (n == 0)
            {
                return null;
            }

            read += n;
        }

        using JsonDocument document = JsonDocument.Parse(body);
        JsonElement message = document.RootElement.Clone();
        if (message.GetProperty("type").GetString() == "event")
        {
            _events.Add(message);
        }

        return message;
    }

    public void Dispose() => _socket.Dispose();

    private sealed class IOExceptionForTests(string message) : System.IO.IOException(message);
}

public class DapServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static CancellationToken WithTimeout(out CancellationTokenSource source)
    {
        source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        source.CancelAfter(TimeSpan.FromSeconds(30));
        return source.Token;
    }

    [Fact]
    public async Task AClientSetsABreakpointInspectsTheStopAndContinues()
    {
        CancellationToken cancel = WithTimeout(out CancellationTokenSource timeout);
        using CancellationTokenSource limit = timeout;
        using var run = new DebugRun { AutoContinue = false };
        run.Write("main.luau", "local x = tonumber('1')\nlocal y = x + 1\nprint(y)\n");
        using var server = new DapServer(run.Debugger, new DapServerOptions { Port = 0, ForwardScriptLog = false });
        using DapClient client = await DapClient.ConnectAsync(server.Port, cancel);

        JsonElement initialize = await client.RequestAsync("initialize", """{"adapterID":"weft","linesStartAt1":true,"columnsStartAt1":true}""", cancel);
        Assert.True(initialize.GetProperty("success").GetBoolean());
        JsonElement capabilities = initialize.GetProperty("body");
        Assert.True(capabilities.GetProperty("supportsConfigurationDoneRequest").GetBoolean());
        Assert.True(capabilities.GetProperty("supportsConditionalBreakpoints").GetBoolean());
        Assert.True(capabilities.GetProperty("supportsLogPoints").GetBoolean());
        _ = await client.WaitEventAsync("initialized", cancel);
        Assert.True((await client.RequestAsync("attach", "{}", cancel)).GetProperty("success").GetBoolean());

        // The game's thread: it waits for the client to be ready (serving what the client asks), then runs the script.
        Task script = Task.Run(() =>
        {
            Assert.True(run.Debugger.WaitForConfiguration(TimeSpan.FromSeconds(20)));
            _ = run.Run();
        }, cancel);

        string path = run.Path("main.luau");
        JsonElement set = await client.RequestAsync("setBreakpoints", $$"""{"source":{"path":"{{path}}"},"breakpoints":[{"line":2}]}""", cancel);
        Assert.True(set.GetProperty("success").GetBoolean());
        JsonElement breakpoint = set.GetProperty("body").GetProperty("breakpoints")[0];
        Assert.Equal(2, breakpoint.GetProperty("line").GetInt32());
        Assert.True((await client.RequestAsync("setExceptionBreakpoints", """{"filters":["uncaught"]}""", cancel)).GetProperty("success").GetBoolean());
        Assert.True((await client.RequestAsync("configurationDone", "{}", cancel)).GetProperty("success").GetBoolean());

        JsonElement stopped = (await client.WaitEventAsync("stopped", cancel)).GetProperty("body");
        Assert.Equal("breakpoint", stopped.GetProperty("reason").GetString());
        Assert.Equal(1, stopped.GetProperty("threadId").GetInt32());

        JsonElement threads = (await client.RequestAsync("threads", "{}", cancel)).GetProperty("body").GetProperty("threads");
        Assert.Equal("Luau", threads[0].GetProperty("name").GetString());

        JsonElement frames = (await client.RequestAsync("stackTrace", """{"threadId":1}""", cancel)).GetProperty("body").GetProperty("stackFrames");
        JsonElement top = frames[0];
        Assert.Equal(2, top.GetProperty("line").GetInt32());
        Assert.Equal(path, top.GetProperty("source").GetProperty("path").GetString());
        int frameId = top.GetProperty("id").GetInt32();

        JsonElement scopes = (await client.RequestAsync("scopes", $$"""{"frameId":{{frameId}}}""", cancel)).GetProperty("body").GetProperty("scopes");
        Assert.Equal("Locals", scopes[0].GetProperty("name").GetString());
        int locals = scopes[0].GetProperty("variablesReference").GetInt32();
        JsonElement variables = (await client.RequestAsync("variables", $$"""{"variablesReference":{{locals}}}""", cancel)).GetProperty("body").GetProperty("variables");
        Assert.Equal("x", variables[0].GetProperty("name").GetString());
        Assert.Equal("1", variables[0].GetProperty("value").GetString());

        JsonElement evaluated = await client.RequestAsync("evaluate", $$"""{"expression":"x + 10","frameId":{{frameId}},"context":"watch"}""", cancel);
        Assert.Equal("11", evaluated.GetProperty("body").GetProperty("result").GetString());
        JsonElement failed = await client.RequestAsync("evaluate", $$"""{"expression":"x +","frameId":{{frameId}},"context":"repl"}""", cancel);
        Assert.False(failed.GetProperty("success").GetBoolean());

        JsonElement set2 = await client.RequestAsync("setVariable", $$"""{"variablesReference":{{locals}},"name":"x","value":"40"}""", cancel);
        Assert.True(set2.GetProperty("success").GetBoolean());

        // The game is stopped: a breakpoint set now is in a loaded script, so it is verified at once.
        JsonElement later = await client.RequestAsync("setBreakpoints", $$"""{"source":{"path":"{{path}}"},"breakpoints":[{"line":3}]}""", cancel);
        Assert.True(later.GetProperty("body").GetProperty("breakpoints")[0].GetProperty("verified").GetBoolean());

        Assert.True((await client.RequestAsync("continue", """{"threadId":1}""", cancel)).GetProperty("success").GetBoolean());
        JsonElement second = (await client.WaitEventAsync("stopped", cancel)).GetProperty("body");
        Assert.Equal("breakpoint", second.GetProperty("reason").GetString());
        Assert.Equal(3, (await client.RequestAsync("stackTrace", """{"threadId":1}""", cancel)).GetProperty("body").GetProperty("stackFrames")[0].GetProperty("line").GetInt32());

        _ = await client.RequestAsync("next", """{"threadId":1}""", cancel);
        JsonElement step = (await client.WaitEventAsync("stopped", cancel)).GetProperty("body");
        Assert.Equal("step", step.GetProperty("reason").GetString());

        _ = await client.RequestAsync("continue", """{"threadId":1}""", cancel);
        await script;
        Assert.Equal(["41"], run.Fixture.Output.ConvertAll(o => o.Text));

        Assert.True((await client.RequestAsync("disconnect", """{"terminateDebuggee":false}""", cancel)).GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task MalformedMessagesAreAnsweredWithAnErrorAndTheServerGoesOn()
    {
        CancellationToken cancel = WithTimeout(out CancellationTokenSource timeout);
        using CancellationTokenSource limit = timeout;
        using var run = new DebugRun();
        using var server = new DapServer(run.Debugger, new DapServerOptions { Port = 0, ForwardScriptLog = false });
        using DapClient client = await DapClient.ConnectAsync(server.Port, cancel);

        // A message without a Content-Length header, one that is not valid, one that is not a request, one nobody knows.
        await client.SendRawAsync("X-Other: 1\r\n\r\n", cancel);
        await ExpectErrorAsync(client, cancel);
        await client.SendAsync("{this is not json", cancel);
        await ExpectErrorAsync(client, cancel);
        await client.SendAsync("""{"seq":1,"type":"event","event":"x"}""", cancel);
        await ExpectErrorAsync(client, cancel);
        JsonElement unknown = await client.RequestAsync("bogus", "{}", cancel);
        Assert.False(unknown.GetProperty("success").GetBoolean());
        JsonElement badArguments = await client.RequestAsync("stackTrace", "[1,2]", cancel);
        Assert.False(badArguments.GetProperty("success").GetBoolean());

        JsonElement initialize = await client.RequestAsync("initialize", "{}", cancel);
        Assert.True(initialize.GetProperty("success").GetBoolean());
        Assert.True(server.HasClient);
    }

    [Fact]
    public async Task ARequestOfAWebPageIsNotReadAsAMessage()
    {
        CancellationToken cancel = WithTimeout(out CancellationTokenSource timeout);
        using CancellationTokenSource limit = timeout;
        using var run = new DebugRun();
        bool ended = false;
        using var server = new DapServer(run.Debugger, new DapServerOptions { Port = 0, ForwardScriptLog = false, Terminate = () => ended = true });
        using DapClient client = await DapClient.ConnectAsync(server.Port, cancel);
        const string Body = """{"seq":1,"type":"request","command":"disconnect","arguments":{"terminateDebuggee":true}}""";

        await client.SendRawAsync($"POST / HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: text/plain\r\nContent-Length: {Body.Length}\r\n\r\n{Body}", cancel);

        Assert.Null(await client.ReadAsync(cancel)); // closed without an answer
        run.Debugger.Poll();
        Assert.False(ended);
        using DapClient next = await DapClient.ConnectAsync(server.Port, cancel);
        Assert.True((await next.RequestAsync("threads", "{}", cancel)).GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task AClientThatStopsReadingIsDroppedAndTheGameGoesOn()
    {
        CancellationToken cancel = WithTimeout(out CancellationTokenSource timeout);
        using CancellationTokenSource limit = timeout;
        using var run = new DebugRun();
        using var server = new DapServer(run.Debugger, new DapServerOptions { Port = 0 });
        using DapClient client = await DapClient.ConnectAsync(server.Port, cancel);
        Assert.True((await client.RequestAsync("threads", "{}", cancel)).GetProperty("success").GetBoolean());

        // Far more than the buffers of the connection take, and nobody reads it.
        string text = new('x', 1024 * 1024);
        Task game = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                Log.Info("Script:base", text);
            }
        }, cancel);

        Assert.Same(game, await Task.WhenAny(game, Task.Delay(TimeSpan.FromSeconds(15), cancel)));
        await game;
        while (server.HasClient)
        {
            await Task.Delay(10, cancel);
        }
    }

    [Fact]
    public void AServerCanBeDisposedBeforeItsThreadListens()
    {
        using var run = new DebugRun();
        for (int i = 0; i < 5000; i++)
        {
            new DapServer(run.Debugger, new DapServerOptions { Port = 0, ForwardScriptLog = false }).Dispose(); // an exception in the thread would end the process
        }
    }

    [Fact]
    public async Task ASecondClientIsToldWhyAndDisconnectedWhileTheFirstGoesOn()
    {
        CancellationToken cancel = WithTimeout(out CancellationTokenSource timeout);
        using CancellationTokenSource limit = timeout;
        using var run = new DebugRun();
        using var server = new DapServer(run.Debugger, new DapServerOptions { Port = 0, ForwardScriptLog = false });
        using DapClient first = await DapClient.ConnectAsync(server.Port, cancel);
        Assert.True((await first.RequestAsync("threads", "{}", cancel)).GetProperty("success").GetBoolean());

        using DapClient second = await DapClient.ConnectAsync(server.Port, cancel);
        JsonElement told = await second.ReadAsync(cancel) ?? throw new InvalidOperationException("The second client got nothing.");
        Assert.Equal("output", told.GetProperty("event").GetString());
        Assert.Contains("attached", told.GetProperty("body").GetProperty("output").GetString(), StringComparison.Ordinal);
        Assert.Null(await second.ReadAsync(cancel)); // then the connection is closed

        Assert.True((await first.RequestAsync("threads", "{}", cancel)).GetProperty("success").GetBoolean());
    }

    private static async Task ExpectErrorAsync(DapClient client, CancellationToken cancel)
    {
        JsonElement message = await client.ReadAsync(cancel) ?? throw new InvalidOperationException("The connection ended.");
        Assert.Equal("response", message.GetProperty("type").GetString());
        Assert.False(message.GetProperty("success").GetBoolean());
        Assert.False(string.IsNullOrEmpty(message.GetProperty("message").GetString()));
    }
}
