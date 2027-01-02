using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Fonts;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

/// <summary>A navigation action sent to the open modal menu.</summary>
public enum UiNavigation
{
    /// <summary>Move focus or adjust a control upward.</summary>
    Up,

    /// <summary>Move focus or adjust a control downward.</summary>
    Down,

    /// <summary>Move focus or adjust a control to the left.</summary>
    Left,

    /// <summary>Move focus or adjust a control to the right.</summary>
    Right,

    /// <summary>Activate the focused control.</summary>
    Accept,

    /// <summary>Close an open select list, or send a <c>cancel</c> event to the modal document.</summary>
    Cancel,

    /// <summary>Send a <c>page</c> event with <c>direction</c> -1 to the modal document.</summary>
    PreviousPage,

    /// <summary>Send a <c>page</c> event with <c>direction</c> 1 to the modal document.</summary>
    NextPage,
}

/// <summary>
/// The game's user interface: RmlUi with one context (the screen), its documents, fonts and input, behind the script global <c>ui</c>. Documents are HTML pages, styled with the CSS that
/// RmlUi knows, with scripts of their own in Luau, or built from Luau; both go through <see cref="UiElement"/>s. RmlUi is process-wide, so there is one system at a time.
/// </summary>
/// <remarks>
/// Call <see cref="SetSize"/> when the window changes size, <see cref="Update"/> once a frame (it lays out and runs animations and delivers nothing by itself: events are delivered when input is
/// given), and let the <see cref="UiRenderer"/> draw (it is the render overlay: it asks for the picture when the frame's graph is built). Input comes from <see cref="UiInput"/> or from the
/// <c>Mouse</c>, <c>Key</c> and <c>Text</c> calls; each says whether the UI used it, so the game can leave it alone. Without a renderer (headless runs, tests) everything but drawing works.
/// What a document asks to read (its stylesheets, images and fonts) is read through the virtual file system, as <c>res://</c>, <c>mod://</c> and <c>user://</c> paths.
/// RmlUi has no stylesheet of its own: <c>ui_base.css</c> is put under every document (the document's own rules win), with the default font, Inter.
/// </remarks>
[WeftClass]
public sealed unsafe partial class UiSystem : EngineObject, IDisposable
{
    internal static UiSystem? s_active;

    internal readonly VirtualFileSystem _files;
    internal readonly ContentLoader _content;
    private readonly Dictionary<ulong, Listener> _listeners = [];
    internal readonly UiEffectRegistry _effects = new();
    private readonly UiFontRegistry _fonts;
    private readonly UiPanelRegistry _panelRegistry;
    private readonly UiScriptHost _scripts;
    private readonly UiDataModelStore _dataModels;
    private readonly UiElementTable _elements = new();
    private ArContext* _context;
    internal UiRenderer? _renderer;
    internal double _time;
    private bool _updating;
    private int _width;
    private int _height;
    private float _density = 1f;
    internal string _clipboard = "";
    internal ulong _fakeHandles = 1;
    private int _framesSincePrune;
    private bool _debugger;
    private bool _hadModal;
    private bool _lastInputWasMouse;
    private int _lastMouseX = int.MinValue;
    private int _lastMouseY = int.MinValue;
    private bool _disposed;

    private readonly List<(long Id, ScriptFunction Handler)> _updates = [];
    private readonly List<(long Id, ScriptFunction Handler)> _updateScratch = [];

    private readonly List<LoadedDocument> _documents = [];
    private readonly Dictionary<ulong, ulong> _tokenRedirects = [];
    internal HashSet<string>? _loadingDependencies;
    private long _nextUpdate;

    private sealed class LoadedDocument(string path, UiElement element, object? writer, HashSet<string> dependencies)
    {
        public string Path { get; } = path;

        public UiElement Element { get; } = element;

        public object? Writer { get; } = writer;

        public HashSet<string> Dependencies { get; set; } = dependencies;
    }

    private sealed class Listener(ScriptFunction handler, string type, string? post = null)
    {
        /// <summary>The name of the values from a page's JavaScript that the handler takes; null for a handler of events.</summary>
        public string? Post { get; } = post;

        public ScriptFunction Handler { get; } = handler;

        public string Type { get; } = type;

        public LoadedDocument? Document { get; init; }

        public bool IsDocumentRoot { get; init; }

        public bool Capture { get; init; }

        public ulong OriginalToken { get; init; }
    }

    /// <summary>Starts RmlUi with <paramref name="width"/> x <paramref name="height"/> pixels of screen. Throws when there is a system already (RmlUi has one state per process) or the library is missing.</summary>
    public UiSystem(VirtualFileSystem files, ContentLoader? content = null, int width = 1280, int height = 720)
    {
        if (s_active is not null)
        {
            throw new InvalidOperationException("There is a UI system already: RmlUi has one state per process.");
        }

        _files = files;
        _content = content ?? new ContentLoader(files);
        _fonts = new UiFontRegistry(this, _files, _content);
        _panelRegistry = new UiPanelRegistry(this, _files, _content);
        _scripts = new UiScriptHost(this, _files);
        _dataModels = new UiDataModelStore(this);
        _width = Math.Max(width, 1);
        _height = Math.Max(height, 1);

        ArHost host = UiNativeHost.BuildHost();

        s_active = this;
        if (!Rml.Initialize(&host))
        {
            s_active = null;
            throw new InvalidOperationException("RmlUi did not start.");
        }

        fixed (byte* name = Utf8.ToZeroTerminated("main"))
        {
            _context = Rml.ContextCreate(name, _width, _height);
        }

        _fonts.LoadDefaults();

        // RmlUi has no stylesheet of its own: ours goes under the rules of every document (the document's own win).
        fixed (byte* css = Utf8.ToZeroTerminated(BaseStyle))
        {
            Rml.SetBaseStyle(css);
        }
    }

    /// <summary>The width of the screen in pixels.</summary>
    [Property]
    public int Width => _width;

    /// <summary>The height of the screen in pixels.</summary>
    [Property]
    public int Height => _height;

    /// <summary>How many pixels a density-independent pixel (<c>dp</c> in CSS) is: 1 on an ordinary screen, 2 on a high-density one, or what the player's UI scale says.</summary>
    [Property]
    public float Density
    {
        get => _density;
        set
        {
            _density = Math.Max(value, 0.25f);
            Rml.ContextSetDensity(Context, _density);
        }
    }

    /// <summary>RmlUi's inspector (the element tree and styles of every document, and a log) as a window over the UI.</summary>
    [Property]
    public bool Debugger
    {
        get => _debugger;
        set
        {
            if (value && !_debugger && !Rml.DebuggerInitialize(Context))
            {
                return;
            }

            _debugger = value;
            Rml.DebuggerSetVisible(value);
        }
    }

    /// <summary>True while the pointer is over an element of a document: the game should not also react to the mouse.</summary>
    [Property]
    public bool WantsMouse => !_disposed && Rml.ContextIsMouseOverUi(Context);

    /// <summary>True while a text field has the focus: typed text and keys are the UI's, not the game's.</summary>
    [Property]
    public bool WantsKeyboard
    {
        get
        {
            if (_disposed)
            {
                return false;
            }

            ulong focused = Rml.ContextFocusedElement(Context);
            try
            {
                if (focused == 0)
                {
                    return false;
                }

                byte* tag = stackalloc byte[32];
                int length = Rml.ElementTag(focused, tag, 32);
                if (length <= 0 || length >= 32)
                {
                    return false;
                }

                var span = new ReadOnlySpan<byte>(tag, length);
                return span.SequenceEqual("input"u8) || span.SequenceEqual("textarea"u8) || span.SequenceEqual("select"u8);
            }
            finally
            {
                Rml.ElementRelease(focused);
            }
        }
    }

    /// <summary>True while a modal document is shown, and until the end of the frame in which the last one closed so the press that closed it does not also reach the game.</summary>
    [Property]
    public bool WantsNavigation => !_disposed && (HasModalDocument || _hadModal);

    internal bool HasModalDocument
    {
        get
        {
            if (_disposed)
            {
                return false;
            }

            ulong modal = Rml.ContextModalDocument(Context);
            if (modal == 0)
            {
                return false;
            }

            Rml.ElementRelease(modal);
            return true;
        }
    }

    /// <summary>The mouse cursor the UI wants (<c>pointer</c>, <c>text</c>, <c>default</c>...), as RmlUi last said.</summary>
    public string Cursor { get; internal set; } = "default";

    /// <summary>How many documents have been loaded since the system started: a host makes the renderer only when this is more than zero.</summary>
    public int DocumentsLoaded { get; private set; }

    /// <summary>The renderer that draws the UI, once there is one.</summary>
    public UiRenderer? Renderer => _renderer;

    internal ArContext* Context => !_disposed ? _context : throw new ObjectDisposedException(nameof(UiSystem));

    /// <summary>Where the pointer was last, in the screen's pixels.</summary>
    internal (int X, int Y) MousePosition => (_lastMouseX, _lastMouseY);

    /// <summary>The seconds the UI has run: the sum of the <see cref="Update"/> steps, what its animations and transitions go by.</summary>
    public double Time => _time;

    // ---- Frame ----

    /// <summary>Tells the UI how big the screen is, in pixels, and how many pixels a density-independent one is (see <see cref="Density"/>).</summary>
    public void SetSize(int width, int height, float density = 0)
    {
        _width = Math.Max(width, 1);
        _height = Math.Max(height, 1);
        Rml.ContextSetSize(Context, _width, _height);
        if (density > 0)
        {
            Density = density;
        }
    }

    /// <summary>
    /// Lays out what changed and runs animations, <paramref name="deltaSeconds"/> after the last call. Returns whether anything changed. The runtime calls it once a frame; from a handler of an event or of
    /// <see cref="OnUpdate"/> it does nothing and returns false, because the UI is at work then.
    /// </summary>
    [Method]
    public bool Update(float deltaSeconds)
    {
        if (_updating || Rml.IsScriptRunning())
        {
            Log.Error("UI", "update was called from a handler of the UI: it does nothing there");
            return false;
        }

        bool changed;
        _updating = true;
        try
        {
            _time += Math.Max(deltaSeconds, 0f);
            RunUpdateHandlers(deltaSeconds);
            changed = Rml.ContextUpdate(Context);
            _hadModal = HasModalDocument;
        }
        finally
        {
            _updating = false;
        }

        Panels?.Update(); // outside: it loads documents, which may not happen while the UI is at work

        _elements.SweepIfDirty(_disposed);

        if (++_framesSincePrune >= 120)
        {
            _framesSincePrune = 0;
            PruneListeners();
        }

        return changed;
    }

    /// <summary>
    /// Calls <paramref name="handler"/> with the frame's time step at the start of every <see cref="Update"/>, before layout: where a script puts what changed in the game (a speed, a health value) into the UI, so that it is
    /// in the picture of this frame. Returns a number for <see cref="RemoveUpdate"/>. A handler that fails is logged and removed.
    /// </summary>
    [Method]
    public long OnUpdate(ScriptFunction handler)
    {
        long id = ++_nextUpdate;
        _updates.Add((id, handler));
        ScriptScope.OnReload(() => RemoveUpdate(id)); // a module that is reloaded adds its handlers again
        return id;
    }

    [Method]
    public void RemoveUpdate(long id) => _updates.RemoveAll(u => u.Id == id);

    private void RunUpdateHandlers(float deltaSeconds)
    {
        if (_updates.Count == 0)
        {
            return;
        }

        _updateScratch.Clear();
        _updateScratch.AddRange(_updates);
        foreach ((long id, ScriptFunction handler) in _updateScratch)
        {
            try
            {
                handler.Call([Value.Float(deltaSeconds)], []);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                Log.Error("UI", $"an update handler failed and is removed: {failure.Message}");
                RemoveUpdate(id);
            }
        }
        _updateScratch.Clear();
    }

    /// <summary>Called by the renderer when the frame is built: RmlUi hands the host the geometry through the host functions.</summary>
    internal void RenderContext()
    {
        if (!_disposed)
        {
            Rml.ContextRender(_context);
        }
    }

    internal void Attach(UiRenderer renderer) => ChangeRenderer(renderer);

    internal void Detach(UiRenderer renderer)
    {
        if (ReferenceEquals(_renderer, renderer))
        {
            ChangeRenderer(null);
        }
    }

    // A handle means something only to the renderer that gave it (or, without one, to nobody): RmlUi lets go of all of them and asks the next one for what it draws.
    private void ChangeRenderer(UiRenderer? renderer)
    {
        if (ReferenceEquals(s_active, this))
        {
            Rml.ReleaseDrawn();
        }

        _renderer = renderer;
    }

    // ---- Documents ----

    /// <summary>Loads the document at <paramref name="path"/> (<c>res://ui/menu.html</c>), an HTML page. It is not shown until <see cref="UiElement.Show"/>. Null when it cannot be read or parsed (the log says why).</summary>
    [Method]
    public UiElement? LoadDocument(string path)
    {
        HashSet<string> dependencies = NewDependencies(path);
        HashSet<string>? previous = _loadingDependencies;
        _loadingDependencies = dependencies;
        ulong document;
        try
        {
            fixed (byte* p = Utf8.ToZeroTerminated(path))
            {
                document = Rml.ContextLoadDocument(Context, p);
            }
        }
        finally
        {
            _loadingDependencies = previous;
        }

        UiElement? element = Track(document);
        if (element is not null)
        {
            _documents.Add(new LoadedDocument(path, element, ScriptCaller.Current, dependencies));
        }

        return element;
    }

    internal static HashSet<string> NewDependencies(string path)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (VfsPath.TryParse(path, out string normalized, out _))
        {
            _ = set.Add(normalized);
        }

        return set;
    }

    internal void IncrementDocumentsLoaded() => DocumentsLoaded++;

    /// <summary>Reloads open documents and in-world panels whose source or linked <c>.html</c>, <c>.css</c> or <c>.js</c> file is among <paramref name="paths"/>.</summary>
    public void ReloadPages(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (_disposed || paths.Count == 0)
        {
            return;
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            if (!VfsPath.TryParse(path, out string normalized, out _))
            {
                continue;
            }

            _ = changed.Add(normalized);
            foreach (string view in _files.ViewsOf(normalized))
            {
                _ = changed.Add(view);
            }
        }

        if (changed.Count == 0)
        {
            return;
        }

        _documents.RemoveAll(d => d.Element.IsDestroyed || !Rml.ElementIsAlive(d.Element.Native));
        foreach (LoadedDocument loaded in _documents.ToArray())
        {
            if (loaded.Dependencies.Overlaps(changed))
            {
                ReloadDocument(loaded);
            }
        }

        Panels?.ReloadMatching(changed);
    }

    private void ReloadDocument(LoadedDocument loaded)
    {
        ulong oldNative = loaded.Element.Native;
        ulong modal = Rml.ContextModalDocument(Context);
        bool wasModal = loaded.Element.Display == DocumentDisplay.Modal || modal == oldNative;
        if (modal != 0)
        {
            Rml.ElementRelease(modal);
        }

        bool wasShown = !wasModal && (loaded.Element.Display == DocumentDisplay.Shown || Rml.ElementIsVisible(oldNative));
        HashSet<string> dependencies = NewDependencies(loaded.Path);
        HashSet<string>? previous = _loadingDependencies;
        _loadingDependencies = dependencies;
        ulong replacement;
        try
        {
            using (ScriptCaller.Enter(loaded.Writer))
            fixed (byte* p = Utf8.ToZeroTerminated(loaded.Path))
            {
                replacement = Rml.ContextLoadDocument(Context, p);
            }
        }
        finally
        {
            _loadingDependencies = previous;
        }

        if (replacement == 0)
        {
            Log.Error("HotReload", $"UI page {loaded.Path} failed to reload; the previous page stays");
            return;
        }

        var attached = new List<(ulong NativeToken, Listener Listener)>();
        foreach ((ulong nativeToken, Listener listener) in _listeners)
        {
            if (ReferenceEquals(listener.Document, loaded))
            {
                attached.Add((nativeToken, listener));
            }
        }

        foreach ((ulong oldToken, Listener listener) in attached)
        {
            _listeners.Remove(oldToken);
            if (!listener.IsDocumentRoot && listener.Post is null)
            {
                _tokenRedirects.Remove(listener.OriginalToken);
                continue;
            }

            ulong freshToken;
            fixed (byte* t = Utf8.ToZeroTerminated(listener.Type))
            {
                freshToken = Rml.ElementAddListener(replacement, t, listener.Capture);
            }

            if (freshToken != 0)
            {
                _listeners[freshToken] = listener;
                _tokenRedirects[listener.OriginalToken] = freshToken;
            }
            else
            {
                _tokenRedirects.Remove(listener.OriginalToken);
            }
        }

        loaded.Element.ReplaceNative(replacement);
        loaded.Dependencies = dependencies;
        Rml.ContextUnloadDocument(_context, oldNative);
        Rml.ElementRelease(oldNative);

        if (wasModal)
        {
            loaded.Element.ShowModal();
        }
        else if (wasShown)
        {
            loaded.Element.Show();
        }

        Log.Info("HotReload", $"UI page {loaded.Path} reloaded");
    }

    /// <summary>Loads a document from HTML text; <paramref name="sourceUrl"/> is what its relative paths (stylesheets, images) are relative to.</summary>
    [Method]
    public UiElement? LoadDocumentText(string html, string sourceUrl = "")
    {
        ulong document;
        fixed (byte* text = Utf8.ToZeroTerminated(html))
        fixed (byte* url = Utf8.ToZeroTerminated(sourceUrl.Length > 0 ? sourceUrl : "[document from memory]"))
        {
            document = Rml.ContextLoadDocumentText(Context, text, url);
        }

        return Track(document);
    }

    /// <summary>An empty document, with a <c>body</c> to put elements in, for a UI built in code.</summary>
    [Method]
    public UiElement? CreateDocument() => LoadDocumentText("<!DOCTYPE html><title>document</title>");

    private UiElement? Track(ulong document)
    {
        if (document == 0)
        {
            return null;
        }

        DocumentsLoaded++;
        UiElement element = RegisterElement(new UiElement(this, document));
        ScriptScope.OnReload(() => CloseDocument(element)); // a module that is reloaded loads its documents again
        return element;
    }

    internal UiElement? WrapElement(ulong handle) => _elements.Wrap(this, handle, _disposed);

    internal UiElement RegisterElement(UiElement element) => _elements.Register(element);

    internal void ReindexElement(UiElement element, ulong oldIdentity) => _elements.Reindex(element, oldIdentity);

    internal void UntrackElement(UiElement element) => _elements.Untrack(element);

    internal void ShowModal(ulong document)
    {
        if (!_disposed)
        {
            Rml.DocumentShowModal(document, !_lastInputWasMouse);
        }
    }

    internal void CloseDocument(UiElement document)
    {
        _documents.RemoveAll(d => ReferenceEquals(d.Element, document));
        if (!_disposed && !document.IsDestroyed && Rml.ElementIsAlive(document.Native))
        {
            Rml.ContextUnloadDocument(_context, document.Native);
        }
    }

    /// <summary>Loads a font from the file at <paramref name="path"/> for the family <paramref name="family"/> (documents say <c>font-family: Family</c>). False when it is not a font.</summary>
    [Method]
    public bool LoadFont(string path, string family, bool bold = false, bool italic = false, bool fallback = false) => _fonts.LoadFont(path, family, bold, italic, fallback);

    /// <summary>Loads a font from memory (RmlUi keeps its own copy).</summary>
    public bool LoadFont(ReadOnlySpan<byte> data, string family, bool bold = false, bool italic = false, bool fallback = false) => _fonts.LoadFont(data, family, bold, italic, fallback);

    /// <summary>The bytes of the engine's default font, Inter Regular.</summary>
    public static byte[] DefaultFontData() => UiFontRegistry.DefaultFontData();

    /// <summary>The bytes of Inter Bold, embedded alongside <see cref="DefaultFontData"/> for headings and emphasis in tools.</summary>
    public static byte[] DefaultBoldFontData() => UiFontRegistry.DefaultBoldFontData();

    /// <summary>The engine's base stylesheet (<c>ui_base.css</c>), which every document is given under its own rules.</summary>
    public static string BaseStyle => UiFontRegistry.BaseStyle;

    // ---- Input ----

    /// <summary>The player uses keys or a gamepad now: the next menu that opens shows where the focus is.</summary>
    internal void UsesButtons() => _lastInputWasMouse = false;

    /// <summary>The pointer moved to (<paramref name="x"/>, <paramref name="y"/>) pixels. False when the UI used it.</summary>
    public bool MouseMove(int x, int y, int modifiers = 0)
    {
        if (x != _lastMouseX || y != _lastMouseY)
        {
            _lastMouseX = x;
            _lastMouseY = y;
            _lastInputWasMouse = true;
        }

        bool passed = Rml.ContextMouseMove(Context, x, y, modifiers);
        Panels?.PointerMoved(modifiers);
        return passed;
    }

    /// <summary>A button went down or up: 0 left, 1 right, 2 middle. False when the UI used it.</summary>
    public bool MouseButton(int button, bool down, int modifiers = 0)
    {
        _lastInputWasMouse = true;
        bool passed = Rml.ContextMouseButton(Context, button, down, modifiers);
        if (Panels is { } panels && !_disposed)
        {
            // The screen's interface is in front: a panel in the world gets what it did not take. A release always reaches the panel that had the press.
            passed &= panels.Button(button, down, modifiers, blocked: down && WantsMouse);
        }

        return passed;
    }

    public bool MouseWheel(float x, float y, int modifiers = 0)
    {
        _lastInputWasMouse = true;
        bool passed = Rml.ContextMouseWheel(Context, x, y, modifiers);
        if (Panels is { } panels && !_disposed && !WantsMouse)
        {
            passed &= panels.Wheel(x, y, modifiers);
        }

        return passed;
    }

    public bool MouseLeave() => Rml.ContextMouseLeave(Context);

    /// <summary>A key went down or up (<see cref="ArKey"/>).</summary>
    public bool Key(ArKey key, bool down, int modifiers = 0)
    {
        _lastInputWasMouse = false;
        return Rml.ContextKey(Context, (int)key, down, modifiers);
    }

    /// <summary>
    /// Sends a navigation action to the open modal document (does nothing without one, or while updating or running a script): the directions and <see cref="UiNavigation.Accept"/> send the matching
    /// key down and up through <see cref="Key"/>, <see cref="UiNavigation.Cancel"/> closes an open select list or sends <c>cancel</c>, and the pages send <c>page</c> with <c>direction</c> -1 or 1.
    /// </summary>
    public bool Navigate(UiNavigation what)
    {
        if (_disposed || _updating || Rml.IsScriptRunning() || !HasModalDocument)
        {
            return false;
        }

        _lastInputWasMouse = false;
        return what switch
        {
            UiNavigation.Up => PressNavigationKey(ArKey.Up),
            UiNavigation.Down => PressNavigationKey(ArKey.Down),
            UiNavigation.Left => PressNavigationKey(ArKey.Left),
            UiNavigation.Right => PressNavigationKey(ArKey.Right),
            UiNavigation.Accept => PressNavigationKey(ArKey.Return),
            UiNavigation.Cancel => Rml.ContextCancel(Context),
            UiNavigation.PreviousPage => Rml.ContextPage(Context, -1),
            UiNavigation.NextPage => Rml.ContextPage(Context, 1),
            _ => false,
        };
    }

    private bool PressNavigationKey(ArKey key)
    {
        _ = Key(key, down: true);
        if (!_disposed)
        {
            _ = Key(key, down: false);
        }

        return true;
    }

    /// <summary>Scrolls the nearest scrollable box around the focused element of the open modal document by (<paramref name="x"/>, <paramref name="y"/>) pixels. Returns true when it moved.</summary>
    public bool ScrollFocused(float x, float y)
    {
        if (_disposed || _updating || Rml.IsScriptRunning() || !HasModalDocument)
        {
            return false;
        }

        _lastInputWasMouse = false;
        return Rml.ContextScrollFocused(Context, x, y);
    }

    /// <summary>Typed text, as UTF-8 characters.</summary>
    public bool Text(string text)
    {
        fixed (byte* p = Utf8.ToZeroTerminated(text))
        {
            return Rml.ContextText(Context, p);
        }
    }

    // ---- Events ----

    private LoadedDocument? FindDocument(UiElement element)
    {
        if (element.IsDestroyed || !Rml.ElementIsAlive(element.Native))
        {
            return null;
        }

        foreach (LoadedDocument loaded in _documents)
        {
            if (ReferenceEquals(loaded.Element, element) || (Rml.ElementIsAlive(loaded.Element.Native) && Rml.ElementContains(loaded.Element.Native, element.Native)))
            {
                return loaded;
            }
        }

        return null;
    }

    internal ulong Listen(UiElement element, string type, bool capture, ScriptFunction handler)
    {
        ulong token;
        fixed (byte* t = Utf8.ToZeroTerminated(type))
        {
            token = Rml.ElementAddListener(element.Native, t, capture);
        }

        if (token != 0)
        {
            LoadedDocument? document = FindDocument(element);
            _listeners[token] = new Listener(handler, type)
            {
                Document = document,
                IsDocumentRoot = document is not null && document.Element.Identity == element.Identity,
                Capture = capture,
                OriginalToken = token,
            };
        }

        return token;
    }

    /// <summary>Takes back a listener (the number <see cref="UiElement.Listen"/> returned). False when it was gone already.</summary>
    [Method]
    public bool Unlisten(long token)
    {
        ulong id = (ulong)token;
        ulong current = _tokenRedirects.Remove(id, out ulong redirected) ? redirected : id;
        _listeners.Remove(current);
        return Rml.ElementRemoveListener(current);
    }

    /// <summary>Forgets the handlers of listeners that went with their elements.</summary>
    private void PruneListeners()
    {
        List<ulong>? gone = null;
        foreach (ulong token in _listeners.Keys)
        {
            if (!Rml.ListenerExists(token))
            {
                (gone ??= []).Add(token);
            }
        }

        if (gone is not null)
        {
            foreach (ulong token in gone)
            {
                if (_listeners.Remove(token, out Listener? removed))
                {
                    _tokenRedirects.Remove(removed.OriginalToken);
                }
            }
        }
    }

    /// <summary>The number of listeners scripts have on elements that still exist (after the dead ones are pruned).</summary>
    public int ListenerCount
    {
        get
        {
            PruneListeners();
            return _listeners.Count;
        }
    }

    internal void Dispatch(ulong token, ArEvent* native)
    {
        if (!_listeners.TryGetValue(token, out Listener? listener))
        {
            return;
        }

        if (listener.Post is not null)
        {
            DeliverPost(listener, native);
            return;
        }

        var wrapper = new UiEvent(this, native);
        try
        {
            listener.Handler.Call([Value.Object(wrapper)], []);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // Nothing may unwind through RmlUi's frames: a handler that fails is logged and the event goes on.
            Log.Error("UI", $"a handler of '{listener.Type}' events failed: {failure.Message}");
        }
        finally
        {
            wrapper.Invalidate();
            wrapper.Destroy();
        }
    }

    // ---- Text results ----

    internal delegate int Getter(ulong element, byte* buffer, int capacity);

    /// <summary>A text result of the C API: reads into stack memory first, falling back to a pooled buffer.</summary>
    internal static string? ElementTextOrNull(ulong element, Getter getter) =>
        UiUtf8.ReadUtf8Text((element, getter), &ReadElementText);

    private static int ReadElementText((ulong Element, Getter Getter) state, byte* buffer, int capacity) =>
        state.Getter(state.Element, buffer, capacity);

    internal static string ElementText(ulong element, Getter getter) => ElementTextOrNull(element, getter) ?? "";

    internal ulong AddFilter(UiFilter filter) => _effects.AddFilter(filter);

    internal UiFilter? FilterOf(ulong handle) => _effects.FilterOf(handle);

    internal UiShader? ShaderOf(ulong handle) => _effects.ShaderOf(handle);

    [Method]
    public string LoadFontFamily(string reference) => _fonts.LoadFontFamily(reference);

    public FontFamilyPlan LoadFontFamilyAt(string path) => _fonts.LoadFontFamilyAt(path);

    public static void SetJavaScriptLimits(long memoryBytes = 0, int stackBytes = 0, TimeSpan time = default, TimeSpan frameTime = default) =>
        Rml.SetJavascriptLimits((ulong)Math.Max(memoryBytes, 0), (uint)Math.Max(stackBytes, 0), Math.Max(time.TotalMilliseconds, 0), Math.Max(frameTime.TotalMilliseconds, 0));

    internal static bool PostToPage(UiElement document, string name, Value value) => UiPageMessenger.PostToPage(document, name, value);

    internal ulong ListenForPost(UiElement element, ulong document, string name, ScriptFunction handler)
    {
        if (document == 0)
        {
            return 0;
        }

        ulong token;
        fixed (byte* t = Utf8.ToZeroTerminated(UiPageMessenger.PostEvent))
        {
            token = Rml.ElementAddListener(document, t, false);
        }

        if (token != 0)
        {
            _listeners[token] = new Listener(handler, UiPageMessenger.PostEvent, name) { Document = FindDocument(element), OriginalToken = token };
        }

        return token;
    }

    private static void DeliverPost(Listener listener, ArEvent* native) => UiPageMessenger.DeliverPost(listener.Post, listener.Handler, native);

    public static string WritePageJavaScript() => UiPageMessenger.WritePageJavaScript();

    // ---- End ----

    public void Dispose() => Destroy();

    protected override void OnDestroyed()
    {
        if (_disposed)
        {
            return;
        }

        Panels?.Dispose();
        _dataModels.CloseAll();
        _disposed = true;
        _hadModal = false;
        _documents.Clear();
        _elements.Clear();
        _listeners.Clear();
        _tokenRedirects.Clear();
        _updates.Clear();
        Rml.Shutdown();
        _scripts.Dispose();
        _context = null;
        if (ReferenceEquals(s_active, this))
        {
            s_active = null;
        }
    }

    // ---- Scripts, Data Models & Panels forwarding ----

    public IScriptEnvironments? ScriptEnvironments { get => _scripts.ScriptEnvironments; set => _scripts.ScriptEnvironments = value; }
    public int ScriptedDocuments => _scripts.ScriptedDocuments;
    internal uint CurrentWriter() => _scripts.CurrentWriter();
    internal uint SetWriter(uint writer) => _scripts.SetWriter(writer);
    internal object? WriterOf(uint writer) => _scripts.WriterOf(writer);
    internal bool CanCallerRead(string path) => _scripts.CanCallerRead(path);
    internal void EnsureCallerCanRead(string path) => _scripts.EnsureCallerCanRead(path);
    internal void RunInlineScript(ulong documentId, ulong documentHandle, string source, string content, int line) => _scripts.RunInlineScript(documentId, documentHandle, source, content, line);
    internal void RunExternalScript(ulong documentId, ulong documentHandle, string path) => _scripts.RunExternalScript(documentId, documentHandle, path);
    internal bool CompileInlineHandler(ulong documentId, ulong documentHandle, ulong token, string code, uint writer) => _scripts.CompileInlineHandler(documentId, documentHandle, token, code, writer);
    internal void RegisterInlineListener(ulong token, ScriptFunction function) => _listeners[token] = new Listener(function, "inline");
    internal void CloseDocumentScripts(ulong documentId) { _elements.MarkDirty(); _scripts.CloseDocument(documentId); }

    [Method]
    public UiDataModel? OpenDataModel(string name, ScriptTable fields, Entity entity = default) => _dataModels.Open(name, fields, entity, _panelRegistry.LoadingContext != null ? _panelRegistry.LoadingContext : Context, Panels);
    internal void DirtyModel(UiDataModel model, string? name) { fixed (byte* m = Utf8.ToZeroTerminated(model.ModelName)) fixed (byte* n = name is null ? null : Utf8.ToZeroTerminated(name)) Rml.DataModelDirty((ArContext*)model.Context, m, n); }
    internal bool IsModelDirty(UiDataModel model, string name) { fixed (byte* m = Utf8.ToZeroTerminated(model.ModelName)) fixed (byte* n = Utf8.ToZeroTerminated(name)) return Rml.DataModelIsDirty((ArContext*)model.Context, m, n); }
    internal static bool SetModelField(UiDataModel model, string name, Value value) => model.Fields.SetAt([DataPathSegment.Field(name)], value);
    internal void RemoveModel(UiDataModel model) => _dataModels.Remove(model, _disposed);
    internal (int Nodes, int Functions) DataModelEntries => _dataModels.Entries;
    internal int GetData(ulong reference, ArVariant* result) => _dataModels.GetData(reference, result);
    internal int SetData(ulong reference, ArVariant* incoming) => _dataModels.SetData(reference, incoming);
    internal int SizeOfData(ulong reference) => _dataModels.SizeOfData(reference);
    internal ulong ChildOfData(ulong reference, byte* name, int index, int* kind) => _dataModels.ChildOfData(reference, name, index, kind);
    internal void DispatchDataEvent(ulong token, ArEvent* native, ArVariant* arguments, int count) => _dataModels.DispatchDataEvent(token, native, arguments, count);

    public UiPanels? Panels { get; internal set; }
    [Method] public uint LoadPanel(string path) => _panelRegistry.LoadPanel(path);
    public string? PanelPathOf(uint id) => _panelRegistry.PanelPathOf(id);
    [Method] public UiElement? PanelDocument(Entity entity) { if (Panels?.PathOf(entity) is { } path) EnsureCallerCanRead(path); return Panels?.DocumentOf(entity); }
    [Property] public Entity AimedPanel => Panels?.Aimed ?? default;
    [Property] public bool AimFromCenter { get; set; }
    [Property] public bool WantsPanelPointer => Panels?.WantsPointer ?? false;
    [Method] public bool PressPanel(bool down, int button = 0) => Panels is { } panels && !panels.Button(button, down, 0, blocked: false);
    internal ArContext* CreatePanelContext(int width, int height) { ObjectDisposedException.ThrowIf(_disposed, this); return _panelRegistry.CreateContext(width, height); }
    internal void DestroyPanelContext(ArContext* context) { if (_disposed) return; _dataModels.CloseForContext(context); Rml.ContextDestroy(context); _elements.SweepIfDirty(_disposed); }
    internal ulong LoadPanelDocument(ArContext* context, string path, Entity entity, bool runScripts, out HashSet<string> dependencies) => _panelRegistry.LoadDocument(context, path, entity, runScripts, _scripts, out dependencies);
    internal Entity PanelEntityOf(ulong documentHandle) => _panelRegistry.PanelEntityOf(documentHandle);
}
