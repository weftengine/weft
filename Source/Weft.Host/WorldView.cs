using System;
using Weft.Content;
using Weft.DevTools;
using Weft.Graphics;
using Weft.Rendering;
using Weft.Rendering.Shaders;

namespace Weft.Host;

/// <summary>
/// The session's world drawn through its main camera (the entity with <see cref="MainCamera"/>), with the ImGui frame over it. Nothing is made until a world has such a camera: a script
/// that only has panels never compiles the scene shaders, and keeps drawing its panels over the plain background.
/// </summary>
public sealed class WorldView : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly ShaderLibrary _shaders;
    private readonly ScriptSession _session;
    private readonly IRenderOverlay _overlay;
    private readonly RenderWorld _world;
    private readonly Camera _camera = new();
    private readonly Weft.Reflection.Connection _settingsChanged;
    private SceneRenderer? _renderer;
    private bool _hadScenePostProcess;

    public WorldView(GraphicsDevice device, ShaderLibrary shaders, ScriptSession session, IRenderOverlay overlay)
    {
        _device = device;
        _shaders = shaders;
        _session = session;
        _overlay = overlay;
        Settings = new RenderSettings { DebugOptions = session.DebugView };
        _world = new RenderWorld(session.World, session.Models, session.Environments, session.Materials, session.Animation, session.Particles, session.Terrain, session.Textures) { Panels = session.Ui.Panels };
        EngineSettings.ApplyBudgets(session.Settings, null, session.Models);
        EngineSettings.ApplyGraphics(_session.Settings, Settings);
        _settingsChanged = _session.Settings.Changed.Connect(OnSettingChanged);
    }

    /// <summary>The renderer settings applied each frame (driven by <see cref="EngineSettings"/> and any <see cref="PostProcess"/> component in the world).</summary>
    public RenderSettings Settings { get; }

    /// <summary>
    /// Whether the renderer streams the world textures (see <see cref="SceneRenderer.TextureStreaming"/>); read when the renderer is made, at the first frame that needs it. A view that draws one image to keep (a screenshot)
    /// turns it off so that the image has every texture at full detail.
    /// </summary>
    public bool TextureStreaming { get; set; } = true;

    /// <summary>
    /// Whether a frame waits for the models its entities show instead of leaving out the ones a worker has not read yet (see <see cref="RenderWorld.WaitForModels"/>). A view that draws one image to keep (a screenshot) sets it
    /// so that the image has every model.
    /// </summary>
    public bool WaitForModels
    {
        get => _world.WaitForModels;
        set => _world.WaitForModels = value;
    }

    /// <summary>The renderer of the scene, once there has been a frame that needed it.</summary>
    public SceneRenderer? Renderer => _renderer;

    private void OnSettingChanged(string key)
    {
        if (key.StartsWith("graphics.", StringComparison.Ordinal))
        {
            EngineSettings.ApplyBudgets(_session.Settings, _renderer, _session.Models);
            EngineSettings.ApplyGraphics(_session.Settings, Settings, hasScenePostProcess: _hadScenePostProcess);
        }
    }

    /// <summary>
    /// Records the frame into <paramref name="frame"/>, ending with the image in <paramref name="target"/>, and returns true; or returns false, recording nothing, when the world has no main camera.
    /// </summary>
    public bool TryDraw(Frame frame, in RenderTarget target)
    {
        if (!_world.TryGetMainCamera(_camera))
        {
            return false;
        }

        if (_renderer is null)
        {
            _renderer = new SceneRenderer(_device, _shaders)
            {
                TextureQuality = EngineSettings.GetTextureQuality(_session.Settings),
                TextureStreaming = TextureStreaming,
            };
            EngineSettings.ApplyBudgets(_session.Settings, _renderer, _session.Models);
            var caps = new TextureCaps(_device.SupportsBc, _device.SupportsAstc);
            _session.Models.Attach(_renderer, caps);
            _session.Materials.Attach(_renderer, caps);
        }

        if (_session.Physics.DebugDraw)
        {
            _session.Physics.DrawDebug(_session.DebugDraw, camera: _camera.Position);
        }

        if (_session.Physics.DebugQueries)
        {
            _session.Physics.DrawQueryDebug(_session.DebugDraw);
        }

        if (_session.Navigation.DebugDraw)
        {
            _session.Navigation.DrawDebug(_session.DebugDraw);
        }

        Settings.DebugDraw = _session.DebugDraw;
        if (_world.ApplyPostProcess(Settings))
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

        _renderer.Render(frame, _world, _camera, target, Settings, _overlay);
        return true;
    }

    public void Dispose()
    {
        _settingsChanged.Disconnect();
        _device.WaitIdle();
        _session.Models.Detach(); // the models go before the device does
        _session.Materials.Detach();
        _world.Dispose();
        _renderer?.Dispose();
    }
}
