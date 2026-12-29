using System;
using Weft.Native.CImGui;
using Weft.Native.ImNodes;
using Weft.Native.ImPlot;
using Weft.Platform;

namespace Weft.DevTools;

/// <summary>
/// A Dear ImGui context wired to the engine: SDL input, display size and the dark style. Draw widgets between <see cref="BeginFrame(float)"/> and
/// <see cref="EndFrame"/>; <see cref="ImGuiRenderer"/> then puts the result on the screen.
/// </summary>
public sealed unsafe class ImGuiHost : IDisposable
{
    private ImGuiContext* _context;
    private AplotContext* _plot;
    private AnodesContext* _nodes;
    private ImGuiSdlInput? _input;
    private Window? _window;

    public ImGuiHost()
        : this(null)
    {
    }

    /// <summary>
    /// A context for another window of the same program: its own widgets, input, layout and style, with the fonts of <paramref name="fonts"/>, whose glyphs and textures both then use. That one has to outlive this one, and to have
    /// begun a frame before this one begins its first. One <see cref="ImGuiRenderer"/> draws both, with an <see cref="ImGuiGeometry"/> for each.
    /// </summary>
    /// <param name="fonts">The host whose fonts are shared, or null for a host with fonts of its own.</param>
    public ImGuiHost(ImGuiHost? fonts)
    {
        _context = ImGui.CreateContext(fonts is null ? null : fonts.IO->Fonts);
        ImGui.SetCurrentContext(_context);
        if (fonts is not null)
        {
            IO->FontDefault = fonts.IO->FontDefault;
            ImGui.SetCurrentContext(fonts.Context);
            float size = ImGui.GetStyle()->FontSizeBase;
            ImGui.SetCurrentContext(_context);
            ImGui.GetStyle()->FontSizeBase = size;
        }

        ImGuiIO* io = IO;
        io->IniFilename = null;                       // no imgui.ini next to the program
        io->ConfigErrorRecovery = true;               // a script that forgets an end call (or fails between a begin and its end) is put right at the end of the frame
        io->ConfigErrorRecoveryEnableAssert = false;
        io->ConfigErrorRecoveryEnableTooltip = false;
        io->ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io->BackendFlags |= ImGuiBackendFlags.HasMouseCursors | ImGuiBackendFlags.RendererHasVtxOffset | ImGuiBackendFlags.RendererHasTextures;
        ImGui.StyleColorsDark(null);

        // ImPlot and imnodes keep a context of their own over ImGui's: the dev tools' graphs and the editor's node views use them.
        _plot = Plot.CreateContext();
        _nodes = Nodes.CreateContext();

        // The ImGui built-in fonts and the font atlas stay valid for the life of the context; the renderer uploads the atlas as ImGui asks.
    }

    public ImGuiContext* Context => _context != null ? _context : throw new ObjectDisposedException(nameof(ImGuiHost));

    public ImGuiIO* IO => ImGui.GetIOContextPtr(Context);

    /// <summary>True while ImGui wants the mouse (the pointer is over a widget): the game should not also react to clicks.</summary>
    public bool WantsMouse => IO->WantCaptureMouse;

    /// <summary>True while ImGui wants the keyboard (a text field is active).</summary>
    public bool WantsKeyboard => IO->WantCaptureKeyboard;

    /// <summary>Whether the arrow keys, Tab, Enter and Escape move through the widgets of the focused window (on unless set). A game's menu turns it off while it is open: one press must not move in both.</summary>
    public bool KeyboardNavigation
    {
        get => (IO->ConfigFlags & ImGuiConfigFlags.NavEnableKeyboard) != 0;
        set => IO->ConfigFlags = value ? IO->ConfigFlags | ImGuiConfigFlags.NavEnableKeyboard : IO->ConfigFlags & ~ImGuiConfigFlags.NavEnableKeyboard;
    }

    /// <summary>
    /// Lets windows dock into each other and into a dockspace (<see cref="ImGui.DockSpaceOverViewport"/>). It is off by default: the dev overlay's windows float.
    /// Windows stay inside the one OS window: ImGui's multi-viewport is not enabled, as it places OS windows itself and follows the pointer between them, which Wayland allows no program. What goes to another OS window has a host
    /// of its own there (<see cref="ImGuiHost(ImGuiHost?)"/>).
    /// </summary>
    public void EnableDocking() => IO->ConfigFlags |= ImGuiConfigFlags.DockingEnable;

    /// <summary>
    /// Draws the text of this context with a TrueType or OpenType font instead of ImGui's built-in one. The atlas is filled as glyphs are drawn, at the size they have on the screen (the window's pixel density and the
    /// style's scale included), so the text stays sharp. Call it between frames; without a call (the dev overlay) the built-in font is used.
    /// </summary>
    /// <param name="font">The bytes of the font file; they are copied.</param>
    /// <param name="size">The height of a line of text in points.</param>
    /// <exception cref="ArgumentException">The bytes are not a font ImGui can load.</exception>
    public void UseFont(ReadOnlySpan<byte> font, float size)
    {
        ImFont* added = AddFont(font, size);
        IO->FontDefault = added;
        ImGui.GetStyle()->FontSizeBase = size;
    }

    /// <summary>
    /// Loads an additional TrueType or OpenType font into the atlas (for example a bold or heading weight) without changing the default font. Returns the handle to pass to <c>ImGui.PushFont</c>.
    /// </summary>
    /// <param name="font">The bytes of the font file; they are copied.</param>
    /// <param name="size">The height of a line of text in points.</param>
    /// <exception cref="ArgumentException">The bytes are not a font ImGui can load.</exception>
    public ImFont* AddFont(ReadOnlySpan<byte> font, float size)
    {
        if (font.Length < 12)
        {
            throw new ArgumentException("These bytes are not a font.", nameof(font));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        ImGui.SetCurrentContext(Context);
        void* data = ImGui.MemAlloc((nuint)font.Length); // ImGui keeps the file for as long as the font and frees it itself
        font.CopyTo(new Span<byte>(data, font.Length));
        ImFont* added = ImGui.ImFontAtlasAddFontFromMemoryTTF(IO->Fonts, data, font.Length, size, null, null);
        if (added is null)
        {
            throw new ArgumentException("These bytes are not a font ImGui can load.", nameof(font));
        }

        return added;
    }

    /// <summary>Sends this window's input to ImGui and sizes the display from it.</summary>
    public void Attach(Window window)
    {
        _input?.Dispose();
        _window = window;
        _input = new ImGuiSdlInput(IO, ImGui.GetPlatformIOContextPtr(Context), window.Id);
    }

    /// <summary>Takes input from every window instead of one: for tools and tests that have no window of their own.</summary>
    public void AttachToAllWindows()
    {
        _input?.Dispose();
        _window = null;
        _input = new ImGuiSdlInput(IO, ImGui.GetPlatformIOContextPtr(Context), 0);
    }

    /// <summary>Makes this the context that ImGui and its helpers draw with and are asked about. <see cref="BeginFrame(float)"/> does it too; call it to come back to one after the frame of another.</summary>
    public void MakeCurrent()
    {
        ImGui.SetCurrentContext(Context);
        Plot.SetCurrentContext(_plot);
        Nodes.SetCurrentContext(_nodes);
    }

    /// <summary>Starts a frame sized to the attached window.</summary>
    public void BeginFrame(float deltaSeconds)
    {
        Window window = _window ?? throw new InvalidOperationException("Attach a window first, or give BeginFrame the display size.");
        (int width, int height) = window.LogicalSize;
        BeginFrame(width, height, window.PixelDensity, deltaSeconds);
        _input!.UpdateWindowState(window);
    }

    /// <summary>Starts a frame with an explicit display size in points and the pixels-per-point scale (headless use, tests).</summary>
    public void BeginFrame(float width, float height, float scale, float deltaSeconds)
    {
        MakeCurrent();
        ImGuiIO* io = IO;
        io->DisplaySize = new ImVec2 { X = width, Y = height };
        io->DisplayFramebufferScale = new ImVec2 { X = scale, Y = scale };
        io->DeltaTime = MathF.Max(deltaSeconds, 1e-5f);
        ImGui.NewFrame();
        ImGuiState.FrameOpen = true;
    }

    /// <summary>Finishes the frame's widgets and produces the draw data the renderer draws.</summary>
    public void EndFrame()
    {
        ImGuiState.FrameOpen = false;
        ImGui.SetCurrentContext(Context);
        ImGui.Render();
    }

    public void Dispose()
    {
        _input?.Dispose();
        _input = null;
        if (_context != null)
        {
            ImGui.SetCurrentContext(_context);
            Nodes.DestroyContext(_nodes);
            Plot.DestroyContext(_plot);
            _nodes = null;
            _plot = null;
            ImGui.DestroyContext(_context);
            _context = null;
        }
    }
}
