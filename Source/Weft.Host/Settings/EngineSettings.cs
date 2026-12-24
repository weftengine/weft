using System;
using Weft.Audio;
using Weft.Platform;
using Weft.Rendering;

namespace Weft.Host;

/// <summary>What a game's <c>game.wgam</c> says about its window, as the defaults of the engine's window settings.</summary>
/// <param name="Width">The window's width, in points.</param>
/// <param name="Height">The window's height, in points.</param>
/// <param name="Fullscreen">Whether the window starts fullscreen.</param>
/// <param name="VSync">Whether frames wait for the display.</param>
public sealed record EngineSettingDefaults(int Width = 1280, int Height = 720, bool Fullscreen = false, bool VSync = true);

/// <summary>The engine's own settings (<c>window.*</c>, <c>graphics.*</c>, <c>audio.*</c>) and what makes them do something.</summary>
public static class EngineSettings
{
    /// <summary>The window's width in points.</summary>
    public const string WindowWidth = "window.width";

    /// <summary>The window's height in points.</summary>
    public const string WindowHeight = "window.height";

    /// <summary>Whether the window is fullscreen.</summary>
    public const string WindowFullscreen = "window.fullscreen";

    /// <summary>Whether frames wait for the display (read when the game starts).</summary>
    public const string GraphicsVSync = "graphics.vsync";

    /// <summary>World texture quality: <c>low</c>, <c>medium</c> or <c>high</c> (read when the renderer starts).</summary>
    public const string GraphicsTextureQuality = "graphics.texture_quality";

    /// <summary>How much GPU memory the streamed world textures may take, in megabytes; 0 is half of what the GPU has.</summary>
    public const string GraphicsTextureBudget = "graphics.texture_budget_mb";

    /// <summary>The GPU memory models may take besides their textures, in megabytes; 0 is a quarter of the GPU's memory.</summary>
    public const string GraphicsModelBudget = "graphics.model_budget_mb";

    /// <summary>Whether real-time directional and local shadow maps render.</summary>
    public const string GraphicsShadows = "graphics.shadows";

    /// <summary>Whether shadows are traced with rays instead of rendered as shadow maps (only on a GPU that can trace rays).</summary>
    public const string GraphicsRayTracedShadows = "graphics.ray_traced_shadows";

    /// <summary>Whether the reflections of smooth surfaces are traced with rays instead of read from the environment (only on a GPU that can trace rays).</summary>
    public const string GraphicsRayTracedReflections = "graphics.ray_traced_reflections";

    /// <summary>Whether the ambient occlusion is traced with rays instead of marched in the depth buffer (only on a GPU that can trace rays).</summary>
    public const string GraphicsRayTracedAo = "graphics.ray_traced_ao";

    /// <summary>Whether the scene's light probe volumes (<c>GiVolume</c>) give the diffuse ambient light (only on a GPU that can trace rays).</summary>
    public const string GraphicsGi = "graphics.gi";

    /// <summary>Whether particle effects (<c>ParticleEmitter</c>) are drawn.</summary>
    public const string GraphicsParticles = "graphics.particles";

    /// <summary>Whether Ground-Truth Ambient Occlusion (GTAO) is enabled.</summary>
    public const string GraphicsGtao = "graphics.gtao";

    /// <summary>Whether Temporal Anti-Aliasing (TAA) is enabled.</summary>
    public const string GraphicsTaa = "graphics.taa";

    /// <summary>Whether physically based mip-chain bloom is enabled.</summary>
    public const string GraphicsBloom = "graphics.bloom";

    /// <summary>The master volume, 0 to 1.</summary>
    public const string AudioVolume = "audio.volume";

    /// <summary>Whether to render for headphones with head-related transfer functions: <c>auto</c>, <c>on</c> or <c>off</c>.</summary>
    public const string AudioHrtfKey = "audio.hrtf";

    /// <summary>The start of the keys of the audio buses: <c>audio.bus.music</c> is the volume of the bus <c>music</c>.</summary>
    public const string AudioBusPrefix = "audio.bus.";

    /// <summary>Defines the engine's settings; scripts cannot define these keys again. The defaults of the window come from the game's <c>game.wgam</c>.</summary>
    /// <param name="store">The store to define them in.</param>
    /// <param name="defaults">The game's defaults.</param>
    public static void Register(SettingsStore store, EngineSettingDefaults defaults)
    {
        store.Define(SettingDef.OfInt(WindowWidth, defaults.Width, min: 320, help: "The width of the window."));
        store.Define(SettingDef.OfInt(WindowHeight, defaults.Height, min: 240, help: "The height of the window."));
        store.Define(SettingDef.OfBool(WindowFullscreen, defaults.Fullscreen, help: "Fullscreen."));
        store.Define(SettingDef.OfBool(GraphicsVSync, defaults.VSync, restart: true, help: "Wait for the display before showing a frame. Applies at the next start."));
        store.Define(SettingDef.OfChoice(GraphicsTextureQuality, "high", ["low", "medium", "high"], restart: true, help: "World texture resolution: high (full), medium (half), low (quarter). Applies at the next start."));
        store.Define(SettingDef.OfInt(GraphicsTextureBudget, 0, min: 0, help: "How much GPU memory the world textures may take, in megabytes (0: half of the GPU's memory). Textures stream in as the camera needs them and lose detail when the budget is full."));
        store.Define(SettingDef.OfInt(GraphicsModelBudget, 0, min: 0, help: "How much GPU memory the models' meshes may take, in megabytes (0: a quarter of the GPU's memory). Models are read in the background when they are first drawn, and a model nobody has drawn for a while is given back when the budget is full."));
        store.Define(SettingDef.OfBool(GraphicsShadows, true, help: "Render directional and local light shadow maps."));
        store.Define(SettingDef.OfBool(GraphicsRayTracedShadows, false, help: "Trace shadows with rays (soft penumbras, no shadow map limits) instead of rendering shadow maps. Needs a GPU with ray tracing (ray queries): it does nothing on one without. Costs frame time."));
        store.Define(SettingDef.OfBool(GraphicsRayTracedReflections, false, help: "Trace the reflections of smooth surfaces with rays (they show what is off screen) instead of reading the environment. Needs a GPU with ray tracing (ray queries): it does nothing on one without. Costs frame time."));
        store.Define(SettingDef.OfBool(GraphicsRayTracedAo, false, help: "Trace the ambient occlusion with rays instead of marching the depth buffer. Needs a GPU with ray tracing (ray queries): it does nothing on one without (GTAO is used). Costs frame time."));
        store.Define(SettingDef.OfBool(GraphicsGi, true, help: "Global illumination: the diffuse ambient light of the surfaces inside a GiVolume comes from light probes that trace rays, so light bounces. Needs a GPU with ray tracing (ray queries): it does nothing on one without. Costs frame time, only where the scene has a volume."));
        store.Define(SettingDef.OfBool(GraphicsParticles, true, help: "Draw particle effects (fire, smoke, sparks). Off, the effects still play but are not drawn."));
        store.Define(SettingDef.OfBool(GraphicsGtao, true, help: "Ground-Truth Ambient Occlusion from the depth buffer."));
        store.Define(SettingDef.OfBool(GraphicsTaa, true, help: "Temporal Anti-Aliasing."));
        store.Define(SettingDef.OfBool(GraphicsBloom, true, help: "Physically based HDR bloom."));
        store.Define(SettingDef.OfNumber(AudioVolume, 1, min: 0, max: 1, help: "The master volume."));
        store.Define(SettingDef.OfChoice(AudioHrtfKey, "auto", ["auto", "on", "off"], help: "Binaural (HRTF) rendering for headphones: auto lets OpenAL Soft decide."));
    }

    /// <summary>
    /// Applies the player's graphics toggles (<c>graphics.shadows</c>, <c>graphics.ray_traced_shadows</c>, <c>graphics.ray_traced_reflections</c>, <c>graphics.ray_traced_ao</c>, <c>graphics.gi</c>, <c>graphics.particles</c>, <c>graphics.gtao</c>, <c>graphics.taa</c>, <c>graphics.bloom</c>) to <paramref name="settings"/>.
    /// When <paramref name="hasScenePostProcess"/> is true, post-processing switches act as upper-bound gates so a disabled scene effect stays off while a disabled player setting turns it off.
    /// </summary>
    public static void ApplyGraphics(SettingsStore store, RenderSettings settings, bool hasScenePostProcess = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Shadows = store.GetBool(GraphicsShadows);
        settings.RayTracedShadows = store.GetBool(GraphicsRayTracedShadows);
        settings.RayTracedReflections = store.GetBool(GraphicsRayTracedReflections);
        settings.RayTracedAo = store.GetBool(GraphicsRayTracedAo);
        settings.Gi = store.GetBool(GraphicsGi) ? GiMode.Ddgi : GiMode.Off;
        settings.Particles = store.GetBool(GraphicsParticles);
        bool gtao = store.GetBool(GraphicsGtao);
        bool taa = store.GetBool(GraphicsTaa);
        bool bloom = store.GetBool(GraphicsBloom);
        if (hasScenePostProcess)
        {
            settings.Gtao &= gtao;
            settings.Taa &= taa;
            settings.Bloom &= bloom;
        }
        else
        {
            settings.Gtao = gtao;
            settings.Taa = taa;
            settings.Bloom = bloom;
        }
    }

    /// <summary>
    /// Applies the GPU memory budgets (<c>graphics.texture_budget_mb</c>, <c>graphics.model_budget_mb</c>) to the renderer's texture streamer and to the model library: when they are made and whenever a
    /// <c>graphics.</c> setting changes (they apply live). <paramref name="renderer"/> is null before the first frame has made it.
    /// </summary>
    public static void ApplyBudgets(SettingsStore store, SceneRenderer? renderer, ModelLibrary models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models.GeometryBudgetBytes = GetModelBudgetBytes(store);
        if (renderer is not null)
        {
            renderer.TextureBudgetBytes = GetTextureBudgetBytes(store);
        }
    }

    /// <summary>Reads <see cref="GraphicsTextureBudget"/> from <paramref name="store"/> in bytes (0 for the renderer's default).</summary>
    public static ulong GetTextureBudgetBytes(SettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return (ulong)Math.Max(0, store.GetInt(GraphicsTextureBudget)) * 1024UL * 1024UL;
    }

    /// <summary>Reads <see cref="GraphicsModelBudget"/> from <paramref name="store"/> in bytes (0 for the model library's default).</summary>
    public static ulong GetModelBudgetBytes(SettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return (ulong)Math.Max(0, store.GetInt(GraphicsModelBudget)) * 1024UL * 1024UL;
    }

    /// <summary>Reads <see cref="GraphicsTextureQuality"/> from <paramref name="store"/> as a <see cref="TextureQuality"/>.</summary>
    public static TextureQuality GetTextureQuality(SettingsStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.GetString(GraphicsTextureQuality) switch
        {
            "low" => TextureQuality.Low,
            "medium" => TextureQuality.Medium,
            _ => TextureQuality.High,
        };
    }

    /// <summary>
    /// Makes the volumes and the HRTF choice (<c>audio.hrtf</c>) of the audio system follow the settings, now and when they change: <c>audio.volume</c> is the master volume and <c>audio.bus.&lt;name&gt;</c> (a number setting that a script defines) the volume of
    /// the bus of that name. A bus whose key is defined later is set when it is defined.
    /// </summary>
    /// <param name="store">The settings.</param>
    /// <param name="audio">The audio system.</param>
    public static void ConnectAudio(SettingsStore store, AudioSystem audio)
    {
        void Apply(string key)
        {
            if (key == AudioVolume)
            {
                audio.Volume = (float)store.GetNumber(key);
            }
            else if (key == AudioHrtfKey)
            {
                audio.Hrtf = store.GetString(key) switch
                {
                    "on" => AudioHrtf.On,
                    "off" => AudioHrtf.Off,
                    _ => AudioHrtf.Auto,
                };
            }
            else if (key.StartsWith(AudioBusPrefix, StringComparison.Ordinal) && store.TryGet(key, out Weft.Reflection.Value value))
            {
                audio.GetBus(key[AudioBusPrefix.Length..]).Volume = (float)value.ToDouble();
            }
        }

        foreach (string key in store.Keys("audio."))
        {
            Apply(key);
        }

        store.KeyDefined += Apply;
        _ = store.Changed.Connect(Apply);
    }

    /// <summary>
    /// Makes a window follow <c>window.fullscreen</c> and remember its size. The window must have been made from the settings (the size and whether it starts fullscreen); this keeps it in step afterwards.
    /// Dispose the result when the window goes.
    /// </summary>
    /// <param name="store">The settings.</param>
    /// <param name="window">The game's window.</param>
    /// <param name="trackSize">Whether a size the player gives the window is stored (not when the size came from the command line).</param>
    public static WindowSettings ConnectWindow(SettingsStore store, Window window, bool trackSize = true) => new(store, window, trackSize);
}

/// <summary>Keeps a window and the <c>window.*</c> settings together: fullscreen follows the setting, and the size the player gives the window while it is not fullscreen is stored.</summary>
public sealed class WindowSettings : IDisposable
{
    /// <summary>How many frames a size has to stay the same before it is stored: the player is still dragging, or the window manager is still settling after a mode change.</summary>
    public const int SettledFrames = 20;

    private readonly SettingsStore _store;
    private readonly Window? _window;
    private readonly bool _trackSize;
    private readonly Weft.Reflection.Connection _connection;
    private (int Width, int Height) _seen;
    private int _stable;

    internal WindowSettings(SettingsStore store, Window window, bool trackSize)
        : this(store, trackSize)
    {
        _window = window;
        _seen = window.LogicalSize;
    }

    /// <summary>Follows a window that is not there: for tests, which feed <see cref="Observe"/> sizes.</summary>
    public WindowSettings(SettingsStore store, bool trackSize = true)
    {
        _store = store;
        _trackSize = trackSize;
        _connection = _store.Changed.Connect(OnChanged);
    }

    private void OnChanged(string key)
    {
        if (key != EngineSettings.WindowFullscreen)
        {
            return;
        }

        _stable = 0; // the size is in flux until the mode has changed
        _window?.SetFullscreen(_store.GetBool(EngineSettings.WindowFullscreen));
    }

    /// <summary>Call once a frame: stores the window's size once the player has left it alone for a moment.</summary>
    public void Update()
    {
        if (_window is not null)
        {
            Observe(_window.LogicalSize.Width, _window.LogicalSize.Height);
        }
    }

    /// <summary>Takes the window's size of this frame. It is stored (as <c>window.width</c> and <c>window.height</c>) when it differs from the stored one, has not changed for <see cref="SettledFrames"/> frames and the window is not fullscreen.</summary>
    /// <param name="width">The width in points.</param>
    /// <param name="height">The height in points.</param>
    public void Observe(int width, int height)
    {
        if (!_trackSize || width <= 0 || height <= 0)
        {
            return;
        }

        if ((width, height) != _seen)
        {
            _seen = (width, height);
            _stable = 0;
            return;
        }

        if (_stable < SettledFrames)
        {
            _stable++;
            return;
        }

        if (_store.GetBool(EngineSettings.WindowFullscreen) || (_store.GetInt(EngineSettings.WindowWidth) == width && _store.GetInt(EngineSettings.WindowHeight) == height))
        {
            return;
        }

        _store.Set(EngineSettings.WindowWidth, Weft.Reflection.Value.Int(width));
        _store.Set(EngineSettings.WindowHeight, Weft.Reflection.Value.Int(height));
    }

    /// <summary>Stops following the settings.</summary>
    public void Dispose() => _connection.Disconnect();
}
