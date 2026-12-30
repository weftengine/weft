using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

// Luau in documents: <script>, <script src>, onclick="..." and the other on* attributes. A document gets a ScriptEnvironment when its first script or handler appears: a table of globals that falls
// back to the globals of the script that loaded the document, so the owner's limits and file rules apply and what a <script> defines is there for the document's handlers.
public sealed unsafe partial class UiSystem
{
    private readonly Dictionary<ulong, ScriptEnvironment> _documentScripts = [];
    private bool _warnedNoScripts;
    private bool _scriptsOff;

    /// <summary>The scripting layer that runs the code in documents. Without it a <c>&lt;script&gt;</c> or an <c>onclick</c> is ignored, with a warning.</summary>
    public IScriptEnvironments? ScriptEnvironments { get; set; }

    /// <summary>The number of documents that have scripts running (they have an environment of their own).</summary>
    public int ScriptedDocuments => _documentScripts.Count;

    /// <summary>
    /// The environment for code that <paramref name="writer"/> wrote in a document: the document's own, made when it is first needed, for the script that loaded it, and one of its own for any other (something another
    /// script put in the document's elements), which does not get the document's globals, and with them the rights of the first. That one goes in <paramref name="own"/>, for the caller to dispose of: the functions made
    /// in it keep it alive. The caller keeps <paramref name="documentHandle"/> (an environment takes a handle of its own for <c>document</c>) and releases it. Null when there is no scripting, or nobody to run it as.
    /// </summary>
    private ScriptEnvironment? EnvironmentOf(ulong documentId, ulong documentHandle, uint writer, out ScriptEnvironment? own)
    {
        own = null;
        if (_scriptsOff)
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

        if (WrapElement(Rml.ElementDocument(documentHandle)) is { } docElement)
        {
            environment.SetGlobal("document", Value.Object(docElement));
        }
        if (PanelEntityOf(documentHandle) is { IsNull: false } panelEntity)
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

    // ---- Who writes: RmlUi remembers for each element which script made it, by a number ----

    private readonly List<object?> _writers = [null]; // 0 is the game: its scripts, and the host when no script calls
    private object? _lastWriter;
    private uint _lastWriterId;

    /// <summary>The number of the script that is calling.</summary>
    private uint CurrentWriter()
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

    private static readonly object s_nobody = new();

    /// <summary>Who a number stands for; null for nobody.</summary>
    private object? WriterOf(uint writer) => writer == 0 ? ScriptEnvironments?.BaseOwner : writer < _writers.Count ? _writers[(int)writer] : null;

    /// <summary>Whether the script that is calling, or the one RmlUi is making something for, may read a file. Says so in the log when not.</summary>
    private bool CanCallerRead(string path)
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

    private void EnsureCallerCanRead(string path)
    {
        if (!CanCallerRead(path))
        {
            throw new ValueException($"{path}: access denied");
        }
    }

    private void RunInlineScript(ulong documentId, ulong documentHandle, string source, string content, int line)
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

    private void RunExternalScript(ulong documentId, ulong documentHandle, string path)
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

    private bool CompileInlineHandler(ulong documentId, ulong documentHandle, ulong token, string code, uint writer)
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
            _listeners[token] = new Listener(function, "inline");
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

    private void CloseDocumentScripts(ulong documentId)
    {
        _elementsDirty = true;
        if (_documentScripts.Remove(documentId, out ScriptEnvironment? environment))
        {
            environment.Dispose();
        }
    }

    private void DisposeScripts()
    {
        foreach (ScriptEnvironment environment in _documentScripts.Values)
        {
            environment.Dispose();
        }

        _documentScripts.Clear();
    }

    // RmlUi gives each call a new handle for the document, which is the host's to release.

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostLoadInlineScript(void* user, ulong documentId, ulong document, byte* source, byte* content, int line)
    {
        try
        {
            s_active?.RunInlineScript(documentId, document, Utf8.FromPointer(source) ?? "", Utf8.FromPointer(content) ?? "", line);
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostLoadExternalScript(void* user, ulong documentId, ulong document, byte* path)
    {
        try
        {
            s_active?.RunExternalScript(documentId, document, Utf8.FromPointer(path) ?? "");
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostCompileInlineHandler(void* user, ulong documentId, ulong document, ulong token, byte* code, uint writer)
    {
        try
        {
            return s_active is { } ui && ui.CompileInlineHandler(documentId, document, token, Utf8.FromPointer(code) ?? "", writer) ? 1 : 0;
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HostCurrentWriter(void* user) => s_active?.CurrentWriter() ?? 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint HostSetWriter(void* user, uint writer)
    {
        if (s_active is not { } ui)
        {
            return 0;
        }

        uint previous = ui.CurrentWriter();
        _ = ScriptCaller.Enter(writer == 0 ? null : ui.WriterOf(writer) ?? s_nobody);
        return previous;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int HostCanRead(void* user, byte* path) => s_active is not { } ui || ui.CanCallerRead(Utf8.FromPointer(path) ?? "") ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostDocumentClosed(void* user, ulong documentId) => s_active?.CloseDocumentScripts(documentId);
}
