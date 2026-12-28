using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.DevTools;
using Weft.Graphics;
using Weft.Native.CImGui;
using Weft.Platform;
using Weft.Rendering.Graph;

namespace Weft.Editor.Windows;

/// <summary>
/// A window of the editor on the desktop, with an ImGui context, a dock space and a frame loop of its own: the main window, or another one that panels were moved to. Every window's interface is drawn first, then each is presented,
/// after the frame that draws what is shown in them (the scene, the thumbnails).
/// </summary>
internal sealed unsafe class EditorWindow : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly Swapchain _swapchain;
    private readonly FrameLoop _loop;
    private readonly TransientPool _pool;
    private readonly ImGuiGeometry _geometry;
    private readonly bool _ownsWindow;
    private nint _ini;
    private string? _title;

    /// <param name="number">Its number (<see cref="PanelPlaces"/>); 0 is the main window.</param>
    /// <param name="window">The window.</param>
    /// <param name="device">What draws it.</param>
    /// <param name="host">Its ImGui context, which it disposes.</param>
    /// <param name="ownsWindow">It closes the window when it is disposed. The device was made for the main window, which therefore outlives this.</param>
    public EditorWindow(int number, Window window, GraphicsDevice device, ImGuiHost host, bool ownsWindow)
    {
        Number = number;
        Window = window;
        Host = host;
        _device = device;
        _ownsWindow = ownsWindow;

        // The main window alone waits for the display: each window that does makes the one thread wait once more in every frame.
        _swapchain = device.CreateSwapchain(window, vsync: number == PanelPlaces.Main);
        _loop = device.CreateFrameLoop(_swapchain, arenaBytes: 64 * 1024);
        _pool = new TransientPool(device, _loop.FramesInFlight);
        _geometry = new ImGuiGeometry(_loop.FramesInFlight);
        host.Attach(window);
    }

    public int Number { get; }

    public Window Window { get; }

    public ImGuiHost Host { get; }

    /// <summary>The palette the window's style has the colors of (<see cref="EditorTheme.Version"/>).</summary>
    public int Theme { get; set; } = -1;

    /// <summary>A dialog that has to be answered first was open in the window when it was drawn last.</summary>
    public bool HasDialog { get; set; }

    /// <summary>A popup of any kind was open in it then.</summary>
    public bool HasPopup { get; set; }

    /// <summary>The panel to bring in front of its tabs when the window is drawn next.</summary>
    public string? Show { get; set; }

    /// <summary>The panels to dock in the middle of the window when they are drawn next: they have just come, and have no place in it yet.</summary>
    public HashSet<string> ToDock { get; } = [];

    /// <summary>How the panels were arranged when the mouse button went down last: before a panel was dragged out of its place.</summary>
    public string? Arrangement { get; private set; }

    // What was dragged here from another window, for as many frames as it takes a target to find it under the pointer.
    private const int OfferFrames = 3;
    private string? _incomingType;
    private byte[] _incoming = [];
    private int _offers;

    /// <summary>Lets go here what was dragged from another window: whatever is under the pointer gets it in one of the next frames.</summary>
    public void Drop(string type, byte[] payload) => (_incomingType, _incoming, _offers) = (type, payload, OfferFrames);

    /// <summary>Right after the window's frame began: offers what was dropped. ImGui delivers it in the frame after the last one it is offered in.</summary>
    public void OfferIncoming()
    {
        if (Gui.MouseClicked(ImGuiMouseButton.Left))
        {
            Arrangement = Gui.Arrangement();
        }

        if (_offers > 0)
        {
            _offers--;
            Gui.OfferPayload(_incomingType!, _incoming);
        }
    }

    /// <summary>Puts the panels where they were when the mouse button went down. Between frames.</summary>
    public void RestoreArrangement()
    {
        if (Arrangement is { } arrangement)
        {
            Host.MakeCurrent();
            Gui.Arrange(arrangement);
        }
    }

    /// <summary>There is something to draw to: the window is neither minimized nor hidden behind others.</summary>
    public bool IsVisible => !Window.IsMinimized && !Window.IsOccluded;

    /// <summary>Gives the window a title, when it has another one.</summary>
    public void SetTitle(string title)
    {
        if (title != _title)
        {
            Window.Title = _title = title;
        }
    }

    /// <summary>The file that ImGui keeps the arrangement of the window's panels in.</summary>
    public void KeepLayoutIn(string path)
    {
        _ini = Marshal.StringToCoTaskMemUTF8(path);
        Host.IO->IniFilename = (byte*)_ini;
    }

    /// <summary>Draws the interface of the frame that <see cref="Host"/> ended last and shows it. False when the window has nothing to draw to now.</summary>
    public bool Present(ImGuiRenderer renderer)
    {
        if (!IsVisible || _loop.BeginFrame() is not { } frame)
        {
            return false;
        }

        Host.MakeCurrent();
        var graph = new RenderGraph(_device, _pool);
        ImageHandle output = graph.ImportBackbuffer(frame.Backbuffer!.Value);
        graph.AddPass("Clear", PassType.Graphics, pass => pass.WriteColor(output, EditorTheme.ClearColor));
        renderer.AddPasses(graph, output, frame, _geometry);
        graph.Execute(frame);
        _loop.EndFrame(frame);
        return true;
    }

    public void Dispose()
    {
        _device.WaitIdle();
        _geometry.Dispose();
        _pool.Dispose();
        _loop.Dispose();
        _swapchain.Dispose();
        Gui.Forget(Host.Context);
        Host.Dispose();   // writes the arrangement of the panels to its file
        Marshal.FreeCoTaskMem(_ini);
        _ini = 0;
        if (_ownsWindow)
        {
            Window.Dispose();
        }
    }
}
