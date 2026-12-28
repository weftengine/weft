using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Weft.Core.Logging;

namespace Weft.Scripting.Debugging.Dap;

/// <summary>What a <see cref="DapServer"/> listens on and does.</summary>
public sealed class DapServerOptions
{
    /// <summary>The TCP port on 127.0.0.1 (4711 by default; 0 takes a free one, see <see cref="DapServer.Port"/>).</summary>
    public int Port { get; init; } = 4711;

    /// <summary>Called (on the VM's thread) when the client disconnects and asks to end the game as well (<c>terminateDebuggee</c>).</summary>
    public Action? Terminate { get; init; }

    /// <summary>True (the default): what scripts print and the errors they log also go to the client's debug console.</summary>
    public bool ForwardScriptLog { get; init; } = true;
}

/// <summary>
/// A Debug Adapter Protocol server inside the game: it listens on the loopback interface only (the debugger runs code on request), serves one client at a time and turns its requests into calls on a
/// <see cref="LuauDebugger"/>. A background thread reads the socket; what needs the VM is posted to the VM's thread. <c>attach</c> and <c>launch</c> both mean "attach": the game is already running.
/// </summary>
public sealed class DapServer : IDisposable, ILogSink
{
    private const int ThreadId = 1;
    // The game writes to the client from its own thread: it waits this long at most for one that does not read.
    private const int SendTimeoutMilliseconds = 2000;

    private const int MaximumMessageBytes = 16 * 1024 * 1024;

    private readonly LuauDebugger _debugger;
    private readonly DapServerOptions _options;
    private readonly TcpListener _listener;
    private readonly Thread _acceptThread;
    private volatile Thread? _readerThread;
    private readonly object _clientLock = new();
    private readonly object _writeLock = new();
    private Client? _client;
    private volatile bool _disposed;
    private int _seq;
    private bool _linesStartAt1 = true;
    private bool _columnsStartAt1 = true;

    private sealed class Client(TcpClient socket)
    {
        public TcpClient Socket { get; } = socket;

        public NetworkStream Stream { get; } = socket.GetStream();
    }

    /// <summary>Starts listening. Throws a <see cref="SocketException"/> when the port is taken.</summary>
    public DapServer(LuauDebugger debugger, DapServerOptions? options = null)
    {
        _debugger = debugger;
        _options = options ?? new DapServerOptions();
        _listener = new TcpListener(IPAddress.Loopback, _options.Port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        debugger.Stopped += OnStopped;
        debugger.Resumed += OnResumed;
        debugger.Output += OnOutput;
        debugger.BreakpointChanged += OnBreakpointChanged;
        if (_options.ForwardScriptLog)
        {
            Log.AddSink(this);
        }

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Weft DAP listener" };
        _acceptThread.Start();
    }

    /// <summary>The port the server listens on.</summary>
    public int Port { get; }

    /// <summary>True while a client is connected.</summary>
    public bool HasClient
    {
        get
        {
            lock (_clientLock)
            {
                return _client is not null;
            }
        }
    }

    /// <summary>Tells the client the game ended (<c>terminated</c>) and closes the connection.</summary>
    public void Terminate()
    {
        SendEvent("terminated", new EmptyBody(), DapJson.Default.EmptyBody);
        CloseClient();
    }

    /// <summary>Stops listening and disconnects the client.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Log.RemoveSink(this);
        _debugger.Stopped -= OnStopped;
        _debugger.Resumed -= OnResumed;
        _debugger.Output -= OnOutput;
        _debugger.BreakpointChanged -= OnBreakpointChanged;
        _listener.Stop();
        CloseClient();
        _ = _acceptThread.Join(1000);
        _ = _readerThread?.Join(1000); // it may be handing a request to the debugger, whose VM may close right after this
    }

    // ---- Connections ------------------------------------------------------------------------------------------------------------------------

    private void AcceptLoop()
    {
        while (!_disposed)
        {
            TcpClient socket;
            try
            {
                socket = _listener.AcceptTcpClient();
            }
            catch (SocketException)
            {
                return; // the listener was stopped
            }
            catch (InvalidOperationException)
            {
                return; // it was stopped before this thread asked it for a client, or while it did (ObjectDisposedException)
            }

            socket.NoDelay = true;
            socket.SendTimeout = SendTimeoutMilliseconds;
            Client client = new(socket);
            bool taken;
            lock (_clientLock)
            {
                taken = _client is not null;
                if (!taken)
                {
                    _client = client;
                }
            }

            if (taken)
            {
                Refuse(client);
                continue;
            }

            Thread reader = new(() => ReadLoop(client)) { IsBackground = true, Name = "Weft DAP client" };
            _readerThread = reader;
            reader.Start();
        }
    }

    // A second client: one message that says why, then the connection is closed.
    private void Refuse(Client client)
    {
        try
        {
            var body = new OutputEventBody { Category = "stderr", Output = "Another debugger is attached to this game already: one client at a time.\n" };
            WriteMessage(client, new DapMessage { Type = "event", Event = "output", Body = JsonSerializer.SerializeToElement(body, DapJson.Default.OutputEventBody) });
        }
        catch (IOException)
        {
            // gone already
        }
        finally
        {
            client.Socket.Dispose();
        }
    }

    private void CloseClient()
    {
        Client? client;
        lock (_clientLock)
        {
            client = _client;
            _client = null;
        }

        client?.Socket.Dispose();
    }

    private void ReadLoop(Client client)
    {
        try
        {
            while (!_disposed)
            {
                string? text = ReadMessage(client.Stream, out string? problem);
                if (text is null && problem is null)
                {
                    break; // the client closed the connection
                }

                if (problem is not null)
                {
                    SendError(client, 0, "", problem);
                    if (text is null)
                    {
                        continue;
                    }
                }

                Handle(client, text!);
            }
        }
        catch (IOException)
        {
            // the connection broke
        }
        catch (ObjectDisposedException)
        {
            // closed by us
        }
        finally
        {
            bool current;
            lock (_clientLock)
            {
                current = ReferenceEquals(_client, client);
                if (current)
                {
                    _client = null;
                }
            }

            client.Socket.Dispose();
            if (current && !_disposed)
            {
                // The client is gone: its breakpoints go with it and a game it stopped goes on.
                _debugger.Post(_debugger.Detach);
            }
        }
    }

    /// <summary>Reads one message: its text, or null with a problem (the headers were wrong; the stream is at the next message), or null without one when the stream ended.</summary>
    private static string? ReadMessage(Stream stream, out string? problem)
    {
        problem = null;
        int length = -1;
        bool first = true;
        var line = new StringBuilder();
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                return null;
            }

            if (b == '\n')
            {
                string header = line.ToString().TrimEnd('\r');
                line.Clear();
                if (header.Length == 0)
                {
                    break;
                }

                // A web page can make the browser send an HTTP request here, whose body would then be read as a message.
                if (first && header.Contains(" HTTP/", StringComparison.Ordinal))
                {
                    throw new IOException("The connection does not speak the Debug Adapter Protocol.");
                }

                first = false;

                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(header["Content-Length:".Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                {
                    length = parsed;
                }
            }
            else
            {
                if (line.Length > 1024)
                {
                    throw new IOException("A header of a message is far too long.");
                }

                _ = line.Append((char)b);
            }
        }

        if (length < 0)
        {
            problem = "The message has no valid Content-Length header.";
            return null;
        }

        if (length > MaximumMessageBytes)
        {
            throw new IOException("A message is far too long.");
        }

        byte[] body = new byte[length];
        int read = 0;
        while (read < length)
        {
            int n = stream.Read(body, read, length - read);
            if (n <= 0)
            {
                return null;
            }

            read += n;
        }

        return Encoding.UTF8.GetString(body);
    }

    // ---- Requests ------------------------------------------------------------------------------------------------------------------------------

    private void Handle(Client client, string text)
    {
        DapMessage? message;
        try
        {
            message = JsonSerializer.Deserialize(text, DapJson.Default.DapMessage);
        }
        catch (JsonException e)
        {
            SendError(client, 0, "", "The message is not valid JSON: " + e.Message);
            return;
        }

        if (message is null || message.Type != "request" || string.IsNullOrEmpty(message.Command))
        {
            SendError(client, message?.Seq ?? 0, message?.Command ?? "", "The message is not a request.");
            return;
        }

        int seq = message.Seq;
        string command = message.Command;
        try
        {
            switch (command)
            {
                case "initialize":
                    Initialize(client, message);
                    return;
                case "launch":
                case "attach":
                    SendResponse(client, seq, command, new EmptyBody(), DapJson.Default.EmptyBody);
                    return;
                case "threads":
                    SendResponse(client, seq, command, new ThreadsBody { Threads = [new DapThread { Id = ThreadId, Name = "Luau" }] }, DapJson.Default.ThreadsBody);
                    return;
                case "pause":
                    _debugger.RequestPause();
                    SendResponse(client, seq, command, new EmptyBody(), DapJson.Default.EmptyBody);
                    return;
                case "setBreakpoints":
                    Parse(message, DapJson.Default.SetBreakpointsArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => SetBreakpoints(client, seq, args))));
                    return;
                case "setExceptionBreakpoints":
                    Parse(message, DapJson.Default.SetExceptionBreakpointsArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => SetExceptionBreakpoints(client, seq, args))));
                    return;
                case "configurationDone":
                    _debugger.Post(() => Guarded(client, seq, command, () =>
                    {
                        _debugger.ConfigurationDone();
                        SendResponse(client, seq, command, new EmptyBody(), DapJson.Default.EmptyBody);
                    }));
                    return;
                case "disconnect":
                case "terminate":
                    Parse(message, DapJson.Default.DisconnectArguments, args => Disconnect(client, seq, command, args));
                    return;
                case "continue":
                    Control(client, seq, command, _debugger.Continue, withBody: true);
                    return;
                case "next":
                    Control(client, seq, command, _debugger.StepOver, withBody: false);
                    return;
                case "stepIn":
                    Control(client, seq, command, _debugger.StepIn, withBody: false);
                    return;
                case "stepOut":
                    Control(client, seq, command, _debugger.StepOut, withBody: false);
                    return;
                case "stackTrace":
                    Parse(message, DapJson.Default.StackTraceArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => StackTrace(client, seq, args))));
                    return;
                case "scopes":
                    Parse(message, DapJson.Default.ScopesArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => Scopes(client, seq, args))));
                    return;
                case "variables":
                    Parse(message, DapJson.Default.VariablesArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => Variables(client, seq, args))));
                    return;
                case "evaluate":
                    Parse(message, DapJson.Default.EvaluateArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => Evaluate(client, seq, args))));
                    return;
                case "setVariable":
                    Parse(message, DapJson.Default.SetVariableArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => SetVariable(client, seq, args))));
                    return;
                case "source":
                    Parse(message, DapJson.Default.SourceArguments, args => _debugger.Post(() => Guarded(client, seq, command, () => Source(client, seq, args))));
                    return;
                case "exceptionInfo":
                    _debugger.Post(() => Guarded(client, seq, command, () => ExceptionInfo(client, seq)));
                    return;
                default:
                    SendError(client, seq, command, $"The request '{command}' is not supported.");
                    return;
            }
        }
        catch (JsonException e)
        {
            SendError(client, seq, command, "The arguments are not valid: " + e.Message);
        }
    }

    private static void Parse<T>(DapMessage message, JsonTypeInfo<T> type, Action<T> then)
        where T : class, new()
    {
        T arguments = message.Arguments is { } element ? JsonSerializer.Deserialize(element, type) ?? new T() : new T();
        then(arguments);
    }

    // The work of a request on the VM's thread: an exception becomes the error response.
    private void Guarded(Client client, int seq, string command, Action work)
    {
        try
        {
            work();
        }
        catch (InvalidOperationException e)
        {
            SendError(client, seq, command, e.Message);
        }
#pragma warning disable CA1031 // A request that fails must be answered, not take the game down.
        catch (Exception e)
#pragma warning restore CA1031
        {
            Log.Error("Debugger", $"The request '{command}' failed: {e}");
            SendError(client, seq, command, e.Message);
        }
    }

    private void Initialize(Client client, DapMessage message)
    {
        InitializeArguments arguments = message.Arguments is { } element ? JsonSerializer.Deserialize(element, DapJson.Default.InitializeArguments) ?? new() : new();
        _linesStartAt1 = arguments.LinesStartAt1 ?? true;
        _columnsStartAt1 = arguments.ColumnsStartAt1 ?? true;
        var capabilities = new Capabilities
        {
            SupportsConfigurationDoneRequest = true,
            SupportsConditionalBreakpoints = true,
            SupportsHitConditionalBreakpoints = true,
            SupportsLogPoints = true,
            SupportsSetVariable = true,
            SupportsEvaluateForHovers = true,
            SupportsExceptionInfoRequest = true,
            SupportTerminateDebuggee = true,
            ExceptionBreakpointFilters =
            [
                new ExceptionBreakpointsFilter { Filter = "uncaught", Label = "Uncaught errors", Description = "Stop on a script error that nothing in the script catches (the ones the engine logs).", Default = true },
                new ExceptionBreakpointsFilter { Filter = "all", Label = "All errors", Description = "Stop on every script error, also in code that a pcall catches.", Default = false },
            ],
        };
        SendResponse(client, message.Seq, "initialize", capabilities, DapJson.Default.Capabilities);
        SendEvent("initialized", new EmptyBody(), DapJson.Default.EmptyBody);
    }

    private int ToLine(int clientLine) => _linesStartAt1 ? clientLine : clientLine + 1;

    private int FromLine(int line) => _linesStartAt1 ? line : line - 1;

    private int FromColumn(int column) => _columnsStartAt1 ? column : column - 1;

    private void SetBreakpoints(Client client, int seq, SetBreakpointsArguments args)
    {
        DapSource source = args.Source ?? new DapSource();
        string key = source.Path is { Length: > 0 } path ? LuauDebugger.KeyOf(path) : throw new InvalidOperationException("A source needs a path.");
        var requested = new List<SourceBreakpoint>();
        if (args.Breakpoints is { } breakpoints)
        {
            foreach (DapSourceBreakpoint breakpoint in breakpoints)
            {
                requested.Add(new SourceBreakpoint(ToLine(breakpoint.Line), breakpoint.Condition, breakpoint.HitCondition, breakpoint.LogMessage));
            }
        }
        else if (args.Lines is { } lines)
        {
            foreach (int line in lines)
            {
                requested.Add(new SourceBreakpoint(ToLine(line)));
            }
        }

        IReadOnlyList<BreakpointInfo> infos = _debugger.SetBreakpoints(key, requested);
        var body = new SetBreakpointsBody();
        foreach (BreakpointInfo info in infos)
        {
            body.Breakpoints.Add(new DapBreakpoint { Id = info.Id, Verified = info.Verified, Line = FromLine(info.Line), Message = info.Message, Source = source });
        }

        SendResponse(client, seq, "setBreakpoints", body, DapJson.Default.SetBreakpointsBody);
    }

    private void SetExceptionBreakpoints(Client client, int seq, SetExceptionBreakpointsArguments args)
    {
        ExceptionStops stops = ExceptionStops.None;
        foreach (string filter in args.Filters ?? [])
        {
            stops |= filter switch
            {
                "uncaught" => ExceptionStops.Uncaught,
                "all" => ExceptionStops.All,
                _ => ExceptionStops.None,
            };
        }

        _debugger.SetExceptionBreakpoints(stops);
        SendResponse(client, seq, "setExceptionBreakpoints", new EmptyBody(), DapJson.Default.EmptyBody);
    }

    private void Disconnect(Client client, int seq, string command, DisconnectArguments args)
    {
        SendResponse(client, seq, command, new EmptyBody(), DapJson.Default.EmptyBody);
        bool terminate = args.TerminateDebuggee == true;
        _debugger.Post(() =>
        {
            _debugger.Detach();
            if (terminate)
            {
                _options.Terminate?.Invoke();
            }
        });
        lock (_clientLock)
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
            }
        }

        client.Socket.Dispose();
    }

    private void Control(Client client, int seq, string command, Action action, bool withBody)
    {
        _debugger.Post(() => Guarded(client, seq, command, () =>
        {
            if (!_debugger.IsPaused)
            {
                throw new InvalidOperationException("The game is not stopped.");
            }

            action();
            if (withBody)
            {
                SendResponse(client, seq, command, new ContinueBody(), DapJson.Default.ContinueBody);
            }
            else
            {
                SendResponse(client, seq, command, new EmptyBody(), DapJson.Default.EmptyBody);
            }
        }));
    }

    private void StackTrace(Client client, int seq, StackTraceArguments args)
    {
        IReadOnlyList<DebugFrame> frames = _debugger.GetStack();
        int start = Math.Max(args.StartFrame ?? 0, 0);
        int end = args.Levels is > 0 ? Math.Min(frames.Count, start + args.Levels.Value) : frames.Count;
        var body = new StackTraceBody { TotalFrames = frames.Count };
        for (int i = start; i < end; i++)
        {
            DebugFrame frame = frames[i];
            body.StackFrames.Add(new DapStackFrame
            {
                Id = frame.Id,
                Name = frame.Name,
                Source = frame.Source is null ? null : ToSource(frame.Source),
                Line = frame.IsNative ? 0 : FromLine(frame.Line),
                Column = FromColumn(1),
                PresentationHint = frame.IsNative ? "subtle" : null,
            });
        }

        SendResponse(client, seq, "stackTrace", body, DapJson.Default.StackTraceBody);
    }

    private static DapSource ToSource(DebugSource source) =>
        new() { Name = source.Name, Path = source.Path, SourceReference = source.Reference > 0 ? source.Reference : null };

    private void Scopes(Client client, int seq, ScopesArguments args)
    {
        var body = new ScopesBody();
        foreach (DebugScope scope in _debugger.GetScopes(args.FrameId))
        {
            body.Scopes.Add(new DapScope { Name = scope.Name, VariablesReference = scope.Reference, Expensive = scope.Name == "Globals" });
        }

        SendResponse(client, seq, "scopes", body, DapJson.Default.ScopesBody);
    }

    private void Variables(Client client, int seq, VariablesArguments args)
    {
        var body = new VariablesBody();
        foreach (DebugVariable variable in _debugger.GetVariables(args.VariablesReference, args.Start ?? 0, args.Count ?? 0, args.Filter))
        {
            body.Variables.Add(ToVariable(variable));
        }

        SendResponse(client, seq, "variables", body, DapJson.Default.VariablesBody);
    }

    private static DapVariable ToVariable(DebugVariable variable) => new()
    {
        Name = variable.Name,
        Value = variable.Value,
        Type = variable.Type,
        VariablesReference = variable.Reference,
        NamedVariables = variable.Reference != 0 && variable.Count > 0 ? variable.Count - variable.IndexedCount : null,
        IndexedVariables = variable.Reference != 0 && variable.IndexedCount > 0 ? variable.IndexedCount : null,
    };

    private void Evaluate(Client client, int seq, EvaluateArguments args)
    {
        if (!_debugger.IsPaused)
        {
            throw new InvalidOperationException("The game is not stopped: there is nothing to evaluate in.");
        }

        DebugEvaluation result = _debugger.Evaluate(args.FrameId ?? 0, args.Expression);
        if (!result.Success)
        {
            SendError(client, seq, "evaluate", result.Result);
            return;
        }

        SendResponse(client, seq, "evaluate", new EvaluateBody { Result = result.Result, Type = result.Type, VariablesReference = result.Reference }, DapJson.Default.EvaluateBody);
    }

    private void SetVariable(Client client, int seq, SetVariableArguments args)
    {
        DebugEvaluation result = _debugger.SetVariable(args.VariablesReference, args.Name, args.Value);
        if (!result.Success)
        {
            SendError(client, seq, "setVariable", result.Result);
            return;
        }

        SendResponse(client, seq, "setVariable", new SetVariableBody { Value = result.Result, Type = result.Type, VariablesReference = result.Reference }, DapJson.Default.SetVariableBody);
    }

    private void Source(Client client, int seq, SourceArguments args)
    {
        int reference = args.Source?.SourceReference ?? args.SourceReference;
        string? text = _debugger.GetSourceText(reference);
        if (text is null)
        {
            throw new InvalidOperationException("The text of this script is not known.");
        }

        SendResponse(client, seq, "source", new SourceBody { Content = text, MimeType = "text/x-luau" }, DapJson.Default.SourceBody);
    }

    private void ExceptionInfo(Client client, int seq)
    {
        string? text = _debugger.ExceptionText ?? throw new InvalidOperationException("The game did not stop on an error.");
        SendResponse(client, seq, "exceptionInfo", new ExceptionInfoBody
        {
            ExceptionId = "ScriptError",
            Description = text,
            BreakMode = "always",
            Details = new ExceptionDetails { Message = text, TypeName = "error" },
        }, DapJson.Default.ExceptionInfoBody);
    }

    // ---- Events from the debugger ------------------------------------------------------------------------------------------------------------

    private void OnStopped(StopInfo stop)
    {
        string reason = stop.Reason switch
        {
            StopReason.Breakpoint => "breakpoint",
            StopReason.Step => "step",
            StopReason.Pause => "pause",
            _ => "exception",
        };
        var body = new StoppedEventBody
        {
            Reason = reason,
            ThreadId = ThreadId,
            Text = stop.Text,
            Description = stop.Reason switch
            {
                StopReason.Breakpoint => "Paused on a breakpoint",
                StopReason.Step => "Paused after a step",
                StopReason.Pause => "Paused by the debugger",
                _ => "Paused on an error",
            },
            HitBreakpointIds = stop.BreakpointIds.Count > 0 ? [.. stop.BreakpointIds] : null,
        };
        SendEvent("stopped", body, DapJson.Default.StoppedEventBody);
    }

    private void OnResumed() => SendEvent("continued", new ContinuedEventBody { ThreadId = ThreadId }, DapJson.Default.ContinuedEventBody);

    private void OnOutput(string category, string text) =>
        SendEvent("output", new OutputEventBody { Category = category, Output = text }, DapJson.Default.OutputEventBody);

    private void OnBreakpointChanged(BreakpointInfo info, DebugSource source) =>
        SendEvent("breakpoint", new BreakpointEventBody
        {
            Reason = "changed",
            Breakpoint = new DapBreakpoint { Id = info.Id, Verified = info.Verified, Line = FromLine(info.Line), Message = info.Message, Source = ToSource(source) },
        }, DapJson.Default.BreakpointEventBody);

    /// <summary>What scripts print and the errors they log go to the client's debug console.</summary>
    void ILogSink.Write(in LogEntry entry)
    {
        if (!entry.Category.StartsWith("Script:", StringComparison.Ordinal))
        {
            return;
        }

        string category = entry.Level >= LogLevel.Warning ? "stderr" : "stdout";
        SendEvent("output", new OutputEventBody { Category = category, Output = entry.Message + "\n" }, DapJson.Default.OutputEventBody);
    }

    // ---- Sending --------------------------------------------------------------------------------------------------------------------------------

    private void SendResponse<T>(Client client, int requestSeq, string command, T body, JsonTypeInfo<T> type)
    {
        WriteSafely(client, new DapMessage { Type = "response", RequestSeq = requestSeq, Command = command, Success = true, Body = JsonSerializer.SerializeToElement(body, type) });
    }

    private void SendError(Client client, int requestSeq, string command, string message)
    {
        WriteSafely(client, new DapMessage { Type = "response", RequestSeq = requestSeq, Command = command, Success = false, Message = message });
    }

    private void SendEvent<T>(string name, T body, JsonTypeInfo<T> type)
    {
        Client? client;
        lock (_clientLock)
        {
            client = _client;
        }

        if (client is not null)
        {
            WriteSafely(client, new DapMessage { Type = "event", Event = name, Body = JsonSerializer.SerializeToElement(body, type) });
        }
    }

    private void WriteSafely(Client client, DapMessage message)
    {
        try
        {
            WriteMessage(client, message);
        }
        catch (IOException)
        {
            // The client went away, or stopped reading: the game must not wait for it. The reader notices that the connection is closed.
            client.Socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // closed meanwhile
        }
    }

    private void WriteMessage(Client client, DapMessage message)
    {
        lock (_writeLock)
        {
            message.Seq = ++_seq;
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, DapJson.Default.DapMessage);
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            client.Stream.Write(header, 0, header.Length);
            client.Stream.Write(body, 0, body.Length);
            client.Stream.Flush();
        }
    }
}
