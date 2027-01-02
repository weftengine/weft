using System;
using System.Collections.Generic;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

// Luau in documents: <script>, <script src>, onclick="..." and the other on* attributes, plus writer ownership tracking.
internal sealed unsafe class UiScriptHost(UiSystem ui, VirtualFileSystem files)
{
    private const uint BaseOwnerSentinel = 0x8000_0000u;

    internal static readonly object s_nobody = new();

    private readonly UiSystem _ui = ui;
    private readonly VirtualFileSystem _files = files;
    private readonly Dictionary<ulong, ScriptEnvironment> _documentScripts = [];
    private readonly List<object?> _writers = [null]; // 0 is the game/host; >=1 are mod owners
    private object? _lastWriter;
    private uint _lastWriterId;
    private bool _warnedNoScripts;

    public IScriptEnvironments? ScriptEnvironments { get; set; }

    public int ScriptedDocuments => _documentScripts.Count;

    public bool ScriptsSuspended { get; set; }

    private ScriptEnvironment? EnvironmentOf(ulong documentId, ulong documentHandle, uint writer, out ScriptEnvironment? own)
    {
        own = null;
        if (ScriptsSuspended)
        {
            return null; // a panel shown by an editor: no game is running
        }

        if (ScriptEnvironments is not { } environments)
        {
            if (!_warnedNoScripts)
            {
                _warnedNoScripts = true;
                Log.Warn("UI", "a document has scripts, but there is no scripting layer here: they are ignored");
            }

            return null;
        }

        if (WriterOf(writer) is not { } author)
        {
            Log.Error("UI", "code in a document that two mods wrote together is not run: neither may run as the other");
            return null;
        }

        if (_documentScripts.TryGetValue(documentId, out ScriptEnvironment? known) && ReferenceEquals(known.Owner, author))
        {
            return known;
        }

        bool isLoader = known is null && Rml.ElementWriter(documentHandle) == writer;
        ScriptEnvironment environment;
        using (ScriptCaller.Enter(author))
        {
            environment = environments.Create();
        }

        if (_ui.WrapElement(Rml.ElementDocument(documentHandle)) is { } docElement)
        {
            environment.SetGlobal("document", Value.Object(docElement));
        }

        if (_ui.PanelEntityOf(documentHandle) is { IsNull: false } panelEntity)
        {
            environment.SetGlobal("entity", Value.Entity(panelEntity));
        }

        if (isLoader)
        {
            _documentScripts[documentId] = environment;
        }
        else
        {
            own = environment;
        }

        return environment;
    }

    public uint CurrentWriter()
    {
        object? caller = ScriptCaller.Current;
        if (caller is null || ReferenceEquals(caller, ScriptEnvironments?.BaseOwner))
        {
            return 0;
        }

        if (ReferenceEquals(caller, s_nobody))
        {
            return uint.MaxValue;
        }

        if (!ReferenceEquals(caller, _lastWriter))
        {
            int known = _writers.IndexOf(caller);
            if (known < 0)
            {
                known = _writers.Count;
                _writers.Add(caller);
            }

            _lastWriter = caller;
            _lastWriterId = (uint)known;
        }

        return _lastWriterId;
    }

    public uint SetWriter(uint writer)
    {
        object? current = ScriptCaller.Current;
        uint previous = current is null
            ? 0
            : ReferenceEquals(current, ScriptEnvironments?.BaseOwner)
                ? BaseOwnerSentinel
                : CurrentWriter();

        object? next = writer switch
        {
            0 => null,
            BaseOwnerSentinel => ScriptEnvironments?.BaseOwner,
            _ => WriterOf(writer) ?? s_nobody,
        };
        _ = ScriptCaller.Enter(next);
        return previous;
    }

    public object? WriterOf(uint writer) =>
        writer == 0 ? ScriptEnvironments?.BaseOwner : writer < _writers.Count ? _writers[(int)writer] : null;

    public bool CanCallerRead(string path)
    {
        if (ScriptEnvironments is not { } environments || ScriptCaller.Current is not { } caller || ReferenceEquals(caller, environments.BaseOwner))
        {
            return true;
        }

        // RmlUi writes the colon of a scheme as '|' in the paths it resolves.
        if (VfsPath.TryParse(path.Replace('|', ':'), out string normalized, out _) && !ReferenceEquals(caller, s_nobody) && environments.CanRead(caller, normalized))
        {
            return true;
        }

        Log.Error("UI", $"{path} is not a file that the script which asks for it may read");
        return false;
    }

    public void EnsureCallerCanRead(string path)
    {
        if (!CanCallerRead(path))
        {
            throw new ValueException($"{path}: access denied");
        }
    }

    public void RunInlineScript(ulong documentId, ulong documentHandle, string source, string content, int line)
    {
        ScriptEnvironment? own = null;
        try
        {
            if (EnvironmentOf(documentId, documentHandle, CurrentWriter(), out own) is not { } environment)
            {
                return;
            }

            // The lines before the script are blank, so that an error says the line of the document.
            environment.Run("=" + source, new string('\n', Math.Max(line - 1, 0)) + content);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"a script in {source} failed: {failure.Message}");
        }
        finally
        {
            own?.Dispose();
        }
    }

    public void RunExternalScript(ulong documentId, ulong documentHandle, string path)
    {
        // RmlUi writes the colon of a scheme as '|' in the paths it resolves.
        path = path.Replace('|', ':');
        ScriptEnvironment? own = null;
        try
        {
            if (EnvironmentOf(documentId, documentHandle, CurrentWriter(), out own) is not { } environment)
            {
                return;
            }

            if (!VfsPath.TryParse(path, out string normalized, out string? problem))
            {
                Log.Error("UI", $"the script {path} is not a valid path ({problem})");
            }
            else if (!environment.CanRead(normalized))
            {
                Log.Error("UI", $"the script {normalized} is not one this document's package may read");
            }
            else
            {
                environment.Run("@" + normalized, _files.ReadAllText(normalized));
            }
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"the script {path} failed: {failure.Message}");
        }
        finally
        {
            own?.Dispose();
        }
    }

    public bool CompileInlineHandler(ulong documentId, ulong documentHandle, ulong token, string code, uint writer)
    {
        ScriptEnvironment? own = null;
        try
        {
            if (EnvironmentOf(documentId, documentHandle, writer, out own) is not { } environment)
            {
                return false;
            }

            // `event` is the parameter, `element` the element the handler is on, `document` a global of the document.
            ScriptFunction function = environment.Compile("=handler", "event", "local element = event.current; " + code);
            _ui.RegisterInlineListener(token, function);
            return true;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"an event attribute does not compile: {failure.Message}");
            return false;
        }
        finally
        {
            own?.Dispose(); // the function keeps the environment's table alive
        }
    }

    public void CloseDocument(ulong documentId)
    {
        if (_documentScripts.Remove(documentId, out ScriptEnvironment? environment))
        {
            environment.Dispose();
        }
    }

    public void ResetWriters()
    {
        _writers.Clear();
        _writers.Add(null);
        _lastWriter = null;
        _lastWriterId = 0;
    }

    public void Dispose()
    {
        foreach (ScriptEnvironment environment in _documentScripts.Values)
        {
            environment.Dispose();
        }

        _documentScripts.Clear();
        ResetWriters();
    }
}
