using System;
using System.Numerics;
using Weft.Content;
using Weft.Core.Graphics;
using Weft.Editor.Editing;
using Weft.Graphics;
using Weft.Host;
using Weft.Input;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Shaders;
using Weft.UI;

namespace Weft.Editor;

/// <summary>
/// Draws one session's world into an image that the viewport panel shows as a texture: the scene seen through the editor's camera (or, while playing, the game's main camera), its debug lines, and while
/// playing the game's UI. There is one image per frame in flight, so the frame being recorded never overwrites one the GPU is still sampling. It belongs to a session and is made again when the session is replaced.
/// </summary>
public sealed class ViewportRenderer : IDisposable
{
    private sealed class Slot
    {
        public GpuImage? Image;
        public uint Index;
        public uint Width;
        public uint Height;
        public bool Rendered;
    }

    /// <summary>Frees an image and its bindless index once the frame that last sampled it is done.</summary>
    private sealed class Retired(GraphicsDevice device, GpuImage image, uint index) : IDisposable
    {
        public void Dispose()
        {
            device.Bindless.RemoveSampledImage(index);
            image.Dispose();
        }
    }

    private readonly GraphicsDevice _device;
    private readonly ScriptSession _session;
    private readonly ShaderLibrary _shaders;
    private RenderWorld _renderWorld;
    private readonly Camera _camera = new();
    private readonly Slot[] _slots;
    private readonly InputDevices? _devices;
    private readonly UiInput? _uiInput;
    private readonly Func<bool>? _viewportHasKeyboard;
    private readonly Weft.Reflection.Connection _settingsChanged;
    private readonly IDisposable _shaderWatch;
    private UiRenderer? _ui;
    private UiPanels? _stagePanels; // those of a prefab stage's world
    private uint _renderedWidth;
    private uint _renderedHeight;
    private bool _hadScenePostProcess;

    public ViewportRenderer(GraphicsDevice device, ShaderLibrary shaders, ScriptSession session, int framesInFlight, bool playing, Func<bool> viewportHasKeyboard, Func<bool> viewportHasMouse)
    {
        _device = device;
        _shaders = shaders;
        _session = session;
        Settings = new RenderSettings { DebugOptions = session.DebugView };
        Renderer = new SceneRenderer(device, shaders)
        {
            TextureQuality = EngineSettings.GetTextureQuality(session.Settings),
        };
        EngineSettings.ApplyBudgets(session.Settings, Renderer, session.Models);
        var caps = new TextureCaps(device.SupportsBc, device.SupportsAstc);
        _shaderWatch = session.WatchShaders(shaders);   // a shader file edited on disk: the hot reloader tells this library, as it does the runtime's, and the materials made from it follow
        session.Models.Attach(Renderer, caps);
        session.Materials.Attach(Renderer, caps);
        _renderWorld = new RenderWorld(session.World, session.Models, session.Environments, session.Materials, session.Animation, session.Particles, session.Terrain, session.Textures) { Panels = session.Ui.Panels };
        EngineSettings.ApplyGraphics(_session.Settings, Settings);
        _settingsChanged = _session.Settings.Changed.Connect(OnSettingChanged);
        _slots = new Slot[Math.Max(framesInFlight, 1)];
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i] = new Slot();
        }

        if (playing)
        {
            // Created before InputDevices so the UI handles each event first (closing a menu keeps WantsNavigation true for the same event, and calling Listen takes effect on the next one).
            // The game's UI gets the keys and the typed text while the viewport has the keyboard; the pointer is fed by the panel, in the panel's coordinates.
            _viewportHasKeyboard = viewportHasKeyboard;
            _uiInput = new UiInput(session.Ui, 0) { PointerEnabled = false, KeyboardEnabled = viewportHasKeyboard, Suspended = () => session.Input.IsListening };

            // The game's input actions work while the viewport has the keyboard and the pointer and the game's UI does not hold them; the editor's own widgets keep them otherwise.
            _devices = new InputDevices(session.Input)
            {
                KeyboardCaptured = () => !viewportHasKeyboard() || session.Ui.WantsKeyboard || session.Ui.WantsNavigation,
                MouseCaptured = () => !viewportHasMouse() || session.Ui.WantsMouse,
                MouseButtonsCaptured = () => session.Ui.WantsPanelPointer,
                GamepadCaptured = () => session.Ui.WantsNavigation,
            };
        }
    }

    public SceneRenderer Renderer { get; }

    /// <summary>
    /// The game is stopped in the debugger: the viewport shows the last image it drew and does not draw another (the world is in the middle of a step, which is not to be read as a frame). <see cref="Acquire"/> then
    /// hands back an image that was drawn, whatever size the panel has meanwhile.
    /// </summary>
    public bool Frozen { get; set; }

    /// <summary>True once the renderer has drawn an image: what a frozen viewport can show.</summary>
    public bool HasDrawnFrame => Array.Exists(_slots, static s => s.Rendered);

    /// <summary>The renderer settings applied each frame in the viewport.</summary>
    public RenderSettings Settings { get; }

    private void OnSettingChanged(string key)
    {
        if (key.StartsWith("graphics.", StringComparison.Ordinal))
        {
            EngineSettings.ApplyBudgets(_session.Settings, Renderer, _session.Models);
            EngineSettings.ApplyGraphics(_session.Settings, Settings, hasScenePostProcess: _hadScenePostProcess);
        }
    }

    /// <summary>Once a frame while playing, after the events were pumped: starts SDL's text input when a text field of the game's UI has the focus and the viewport has the keyboard, and stops it otherwise.</summary>
    public void UpdateInput(Weft.Platform.Window window)
    {
        if (_uiInput is not null && _viewportHasKeyboard!())
        {
            _uiInput.Update(window, applyCursor: false);
        }
    }

    /// <summary>The camera of the last frame (the game's or the editor's), for the gizmo's matrices and picking.</summary>
    public Camera Camera => _camera;

    /// <summary>Whether the last frame was seen through a camera of the scene.</summary>
    public bool UsedGameCamera { get; private set; }

    public RenderWorld RenderWorld => _renderWorld;

    /// <summary>The size of the image the last frame drew, in pixels.</summary>
    public (uint Width, uint Height) Size => (_renderedWidth, _renderedHeight);

    /// <summary>
    /// The bindless index of this frame's image at the size asked for (made, or made again when the size changed). The image is not drawn until <see cref="Render"/>; call both in the same frame.
    /// </summary>
    public uint Acquire(Frame frame, uint width, uint height)
    {
        if (Frozen && HasDrawnFrame)
        {
            Slot own = _slots[frame.SlotIndex % _slots.Length];
            Slot drawn = own.Rendered ? own : Array.Find(_slots, static s => s.Rendered)!;
            _renderedWidth = drawn.Width;
            _renderedHeight = drawn.Height;
            return drawn.Index;
        }

        width = Math.Max(width, 16);
        height = Math.Max(height, 16);
        Slot slot = _slots[frame.SlotIndex % _slots.Length];
        if (slot.Image is null || slot.Width != width || slot.Height != height)
        {
            if (slot.Image is not null)
            {
                frame.Defer(new Retired(_device, slot.Image, slot.Index));
            }

            slot.Image = _device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, width, height, ImageUsage.ColorAttachment | ImageUsage.Sampled), "Editor viewport");
            slot.Index = _device.Bindless.AddSampledImage(slot.Image);
            slot.Width = width;
            slot.Height = height;
            slot.Rendered = false;
        }

        _renderedWidth = width;
        _renderedHeight = height;
        return slot.Index;
    }

    /// <summary>The light of the sun a prefab stage has when the prefab has none, in lux: a clear day, like a scene's own sun (<see cref="ScenePresets.SunIlluminance"/>), so the exposure hardly moves on the way in and out.</summary>
    private const float StageIlluminance = ScenePresets.SunIlluminance;

    /// <summary>
    /// Records the scene into this frame's image (after <see cref="Acquire"/>). While playing, the world's main camera is used when it has one and <paramref name="preferGameCamera"/> is set.
    /// </summary>
    public void Render(Frame frame, EditorCamera editorCamera, bool playing, bool preferGameCamera, float density) =>
        Render(frame, _session.World, editorCamera, playing, preferGameCamera, density);

    /// <summary>
    /// Records <paramref name="world"/> (the session's scene world or an open prefab stage's world) into this frame's image (after <see cref="Acquire"/>).
    /// </summary>
    public void Render(Frame frame, Weft.Ecs.World world, EditorCamera editorCamera, bool playing, bool preferGameCamera, float density, Func<Entity, bool>? filter = null)
    {
        if (!ReferenceEquals(_renderWorld.World, world))
        {
            _renderWorld.Dispose();
            _stagePanels?.Dispose();
            _stagePanels = ReferenceEquals(world, _session.World) ? null : new UiPanels(world, _session.Ui, isGame: false);
            _renderWorld = new RenderWorld(world, _session.Models, _session.Environments, _session.Materials, _session.Animation, ReferenceEquals(world, _session.World) ? _session.Particles : null, _session.Terrain, _session.Textures) { Panels = _stagePanels ?? _session.Ui.Panels };
            if (!ReferenceEquals(world, _session.World))
            {
                // A prefab edited on its own rarely carries a sun: it is seen in daylight, as bright as a scene's own sun. (A few lux would be a night to the auto-exposure, which leaves a night dark.)
                _renderWorld.DefaultSunColor = new Vector3(1f, 0.98f, 0.95f) * StageIlluminance;
                _renderWorld.DefaultSunCastsShadows = true;
                _renderWorld.AmbientSky = new Vector3(0.15f, 0.17f, 0.2f) * StageIlluminance;
                _renderWorld.AmbientGround = new Vector3(0.06f, 0.055f, 0.05f) * StageIlluminance;
            }
        }

        _renderWorld.Filter = playing ? null : filter;

        Slot slot = _slots[frame.SlotIndex % _slots.Length];
        UsedGameCamera = playing && preferGameCamera && _renderWorld.TryGetMainCamera(_camera);
        if (!UsedGameCamera)
        {
            editorCamera.ApplyTo(_camera);
        }

        IRenderOverlay? overlay = null;
        if (playing)
        {
            _session.Ui.SetSize((int)slot.Width, (int)slot.Height, density);
        }

        // Made while editing too: the panels in the world are drawn with it. The game's screen is laid over the picture only while playing.
        if (_ui is null && _session.Ui.DocumentsLoaded > 0)
        {
            _ui = new UiRenderer(_device, _session.Ui, _shaders);
        }

        if (playing)
        {
            overlay = _ui;
        }

        Settings.DebugDraw = _session.DebugDraw;
        if (_renderWorld.ApplyPostProcess(Settings))
        {
            EngineSettings.ApplyGraphics(_session.Settings, Settings, hasScenePostProcess: true);
            _hadScenePostProcess = true;
        }
        else if (_hadScenePostProcess)
        {
            _hadScenePostProcess = false;
            RenderWorld.ResetPostProcess(Settings);
            EngineSettings.ApplyGraphics(_session.Settings, Settings);
        }

        Renderer.Render(frame, _renderWorld, _camera, RenderTarget.Texture(slot.Image!, slot.Index), Settings, overlay);
        slot.Rendered = true;
    }

    /// <summary>The image the frame's picture was drawn into, for tests.</summary>
    internal GpuImage ImageOf(Frame frame) => _slots[frame.SlotIndex % _slots.Length].Image!;

    public void Dispose()
    {
        _settingsChanged.Disconnect();
        _shaderWatch.Dispose();
        _device.WaitIdle();
        _devices?.Dispose();
        _uiInput?.Dispose();
        _stagePanels?.Dispose();
        _ui?.Dispose();
        _session.Models.Detach();
        _session.Materials.Detach();
        _renderWorld.Dispose();
        Renderer.Dispose();
        foreach (Slot slot in _slots)
        {
            if (slot.Image is not null)
            {
                _device.Bindless.RemoveSampledImage(slot.Index);
                slot.Image.Dispose();
            }
        }
    }
}
