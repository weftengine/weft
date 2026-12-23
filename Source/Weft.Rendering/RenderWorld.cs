using System;
using System.Numerics;
using Weft.Content;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering.Animation;

namespace Weft.Rendering;

/// <summary>
/// An ECS <see cref="World"/> as something to draw: every entity with a <see cref="ModelRenderer"/> and a <see cref="WorldTransform"/> shows its model there, every <see cref="Light"/> lights
/// it, a <see cref="SkyEnvironment"/> is its sky, and the entity with <see cref="MainCamera"/> is the eye (<see cref="TryGetMainCamera"/>). Nothing is copied: the world is read when a frame is rendered, so what the
/// systems moved this frame is what is drawn.
/// </summary>
public sealed class RenderWorld : IRenderSource, IDisposable
{
    private readonly World _world;
    private readonly ModelLibrary _models;
    private readonly MaterialLibrary? _materials;
    private readonly AnimationSystem? _animations;
    private readonly ParticleSystem? _particles;
    private readonly Query<ModelRenderer, WorldTransform> _renderers;
    private readonly Query<Light, WorldTransform> _lights;
    private readonly Query<CameraComponent, WorldTransform> _cameras;
    private readonly Query<SkyEnvironment> _skies;
    private readonly Query<GiVolume, WorldTransform> _giVolumes;
    private readonly Query<PostProcess> _postProcesses;
    private readonly EnvironmentLibrary? _environments;
    private readonly EachAction<SkyEnvironment> _gatherSky;
    private readonly EachAction<ModelRenderer, WorldTransform> _gatherModel;
    private readonly EachAction<Light, WorldTransform> _gatherLight;
    private readonly EachAction<GiVolume, WorldTransform> _gatherGiVolume;
    private SceneGather? _into;
    private Double3 _camera;
    private bool _sunFound;

    /// <param name="world">The world to draw.</param>
    /// <param name="models">The models its <see cref="ModelRenderer"/>s name.</param>
    /// <param name="environments">The maps its <see cref="SkyEnvironment"/> names; without it a sky that shows a map is not drawn.</param>
    /// <param name="materials">Optional <c>.wmat</c> material library for <see cref="ModelRenderer.Material"/> overrides.</param>
    /// <param name="animations">Optional <see cref="AnimationSystem"/> supplying per-entity skinning matrices.</param>
    /// <param name="particles">Optional <see cref="ParticleSystem"/> of the same world: every gather takes what its effects did (<see cref="SceneGather.Particles"/>). Only one view should take from a system: a step is handed over once.</param>
    public RenderWorld(World world, ModelLibrary models, EnvironmentLibrary? environments = null, MaterialLibrary? materials = null, AnimationSystem? animations = null, ParticleSystem? particles = null)
    {
        _world = world;
        _environments = environments;
        _materials = materials;
        _animations = animations;
        _particles = particles;
        _skies = world.Query<SkyEnvironment>();
        _postProcesses = world.Query<PostProcess>();
        _gatherSky = GatherSky;
        _models = models;
        _renderers = world.Query<ModelRenderer, WorldTransform>();
        _lights = world.Query<Light, WorldTransform>();
        _cameras = world.Query<CameraComponent, WorldTransform>();
        _gatherModel = GatherModel;
        _gatherLight = GatherLight;
        _giVolumes = world.Query<GiVolume, WorldTransform>();
        _gatherGiVolume = GatherGiVolume;
        _ = world.Component<MaterialSlots>(); // registered now: the first lookup while a frame gathers would register it in the middle of a query
    }

    public World World => _world;

    /// <summary>
    /// Whether a model that is not on the GPU yet is waited for (<see cref="ModelLibrary.FindBlocking"/>) instead of left out of the frame until a worker has read it (<see cref="ModelLibrary.Find"/>, the default: the frame never
    /// stalls, and an entity whose model is still loading is not drawn). For a view that draws one image to keep, or a test that compares images.
    /// </summary>
    public bool WaitForModels { get; set; }

    /// <summary>The direction toward the sun and its color times illuminance when no directional <see cref="Light"/> is in the world. Zero color: no sun.</summary>
    public Vector3 DefaultSunDirection { get; set; } = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));

    public Vector3 DefaultSunColor { get; set; }

    /// <summary>Whether <see cref="DefaultSunColor"/> casts directional shadows when no directional <see cref="Light"/> entity is present.</summary>
    public bool DefaultSunCastsShadows { get; set; }

    public Vector3 AmbientSky { get; set; } = new(0.12f, 0.15f, 0.2f);

    public Vector3 AmbientGround { get; set; } = new(0.05f, 0.045f, 0.04f);

    /// <summary>Copies the main camera's placement and lens into <paramref name="camera"/>. False, and the camera untouched, when no entity is a <see cref="MainCamera"/>.</summary>
    public bool TryGetMainCamera(Camera camera)
    {
        bool found = false;
        _cameras.Each((Entity entity, ref CameraComponent lens, ref WorldTransform placement) =>
        {
            if (found || !_world.Has<MainCamera>(entity))
            {
                return;
            }

            found = true;
            Vector3 forward = Vector3.Transform(-Vector3.UnitZ, placement.Rotation);
            camera.Position = placement.Position;
            camera.Pitch = MathF.Asin(Math.Clamp(forward.Y, -1f, 1f));
            camera.Yaw = MathF.Atan2(-forward.X, -forward.Z);
            camera.VerticalFov = lens.FovDegrees * MathF.PI / 180f;
            camera.Near = lens.Near;
            camera.ClusterFar = lens.ClusterFar;
        });
        return found;
    }

    /// <summary>Copies the first <see cref="PostProcess"/> component found in the world into <paramref name="post"/>.</summary>
    public bool TryGetPostProcess(out PostProcess post)
    {
        bool found = false;
        PostProcess value = default;
        _postProcesses.Each((Entity _, ref PostProcess component) =>
        {
            if (found)
            {
                return;
            }

            found = true;
            value = component;
        });
        post = value;
        return found;
    }

    /// <summary>Copies the world's first <see cref="PostProcess"/> component onto <paramref name="settings"/> when one exists.</summary>
    public bool ApplyPostProcess(RenderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryGetPostProcess(out PostProcess post))
        {
            return false;
        }

        settings.Gtao = post.Gtao;
        settings.GtaoRadius = post.GtaoRadius;
        settings.GtaoStrength = post.GtaoStrength;
        settings.Taa = post.Taa;
        settings.TaaBlendFactor = post.TaaBlendFactor;
        settings.Bloom = post.Bloom;
        settings.BloomIntensity = post.BloomIntensity;
        settings.BloomThreshold = post.BloomThreshold;
        settings.BloomSoftKnee = post.BloomSoftKnee;

        // The exposure: a field that is 0 where 0 would be nonsense (the camera, the range and the speeds) is the engine's default. The mode and the tone mapper are numbers a scene file may hold anything in.
        var defaults = new RenderSettings();
        settings.ExposureMode = Enum.IsDefined((ExposureMode)post.ExposureMode) ? (ExposureMode)post.ExposureMode : defaults.ExposureMode;
        settings.Tonemapper = Enum.IsDefined((Tonemapper)post.Tonemapper) ? (Tonemapper)post.Tonemapper : defaults.Tonemapper;
        settings.Exposure = float.IsFinite(post.ExposureCompensation) ? MathF.Pow(2f, Math.Clamp(post.ExposureCompensation, -16f, 16f)) : 1f;
        settings.Ev100 = settings.ExposureMode == ExposureMode.Fixed && float.IsFinite(post.Ev100) ? Math.Clamp(post.Ev100, -MaxEvMagnitude, MaxEvMagnitude) : defaults.Ev100;
        settings.Aperture = PositiveOr(post.Aperture, defaults.Aperture);
        settings.ShutterSeconds = PositiveOr(post.ShutterSeconds, defaults.ShutterSeconds);
        settings.Iso = PositiveOr(post.Iso, defaults.Iso);
        settings.MinEv100 = post.MinEv100 != 0f && float.IsFinite(post.MinEv100) ? Math.Clamp(post.MinEv100, -MaxEvMagnitude, MaxEvMagnitude) : defaults.MinEv100;
        settings.MaxEv100 = post.MaxEv100 != 0f && float.IsFinite(post.MaxEv100) ? Math.Clamp(post.MaxEv100, -MaxEvMagnitude, MaxEvMagnitude) : defaults.MaxEv100;
        settings.AdaptationSpeedBright = PositiveOr(post.AdaptationSpeedBright, defaults.AdaptationSpeedBright);
        settings.AdaptationSpeedDark = PositiveOr(post.AdaptationSpeedDark, defaults.AdaptationSpeedDark);
        return true;
    }

    /// <summary>A scene's exposure values are held to this many stops either side of 0 (EV100 -6 is moonlight and 16 is bright sun): a number far beyond it only overflows the exposure.</summary>
    private const float MaxEvMagnitude = 40f;

    private static float PositiveOr(float value, float fallback) => float.IsFinite(value) && value > 0f ? value : fallback;

    /// <summary>
    /// Puts back what <see cref="ApplyPostProcess"/> sets on <paramref name="settings"/> once the world has no <see cref="PostProcess"/> any more (a scene change): the effects' numbers, the exposure and the tone mapper
    /// are the renderer's defaults again. The effects' switches are the player's settings, not the scene's, and are left to <c>EngineSettings.ApplyGraphics</c>.
    /// </summary>
    public static void ResetPostProcess(RenderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var defaults = new RenderSettings();
        settings.GtaoRadius = defaults.GtaoRadius;
        settings.GtaoStrength = defaults.GtaoStrength;
        settings.TaaBlendFactor = defaults.TaaBlendFactor;
        settings.BloomIntensity = defaults.BloomIntensity;
        settings.BloomThreshold = defaults.BloomThreshold;
        settings.BloomSoftKnee = defaults.BloomSoftKnee;
        settings.ExposureMode = defaults.ExposureMode;
        settings.Tonemapper = defaults.Tonemapper;
        settings.Exposure = defaults.Exposure;
        settings.Ev100 = defaults.Ev100;
        settings.Aperture = defaults.Aperture;
        settings.ShutterSeconds = defaults.ShutterSeconds;
        settings.Iso = defaults.Iso;
        settings.MinEv100 = defaults.MinEv100;
        settings.MaxEv100 = defaults.MaxEv100;
        settings.AdaptationSpeedBright = defaults.AdaptationSpeedBright;
        settings.AdaptationSpeedDark = defaults.AdaptationSpeedDark;
    }

    void IRenderSource.Gather(SceneGather into, Double3 camera)
    {
        _into = into;
        _camera = camera;
        _sunFound = false;
        into.SunDirection = DefaultSunDirection;
        into.SunColor = DefaultSunColor;
        into.SunCastsShadows = DefaultSunCastsShadows;
        into.AmbientSky = AmbientSky;
        into.AmbientGround = AmbientGround;
        _models.BeginFrame(into.Retired);
        _renderers.Each(_gatherModel);
        _lights.Each(_gatherLight);
        _giVolumes.Each(_gatherGiVolume);
        _skies.Each(_gatherSky);
        // The renderer plays these steps on the GPU: every step is handed over once, so only one renderer takes them.
        if (_particles is not null)
        {
            _particles.TakeSteps(into.Particles, into.ParticleSpawns);
            into.ParticleTextures = _particles.Effects.LoadTexture;
        }

        into.Models = _models.Stats;
        _into = null;
    }

    // The box of a volume is axis-aligned and centred on the entity: its rotation and scale are not read (Docs/manual/graphics/global-illumination.md).
    private void GatherGiVolume(Entity entity, ref GiVolume volume, ref WorldTransform placement) =>
        _into!.GiVolumes.Add(new GiVolumeSource(entity.Id, placement.Position, volume));

    private void GatherSky(Entity entity, ref SkyEnvironment sky)
    {
        SceneGather into = _into!;
        if (into.Sky is null)
        {
            into.Sky = sky;
            into.SkyMap = sky.Source == (byte)SkySource.EnvironmentMap ? _environments?.Find(sky.Map) : null;
        }
    }

    private void GatherModel(Entity entity, ref ModelRenderer renderer, ref WorldTransform placement)
    {
        GpuModel? model = WaitForModels ? _models.FindBlocking(renderer.Model) : _models.Find(renderer.Model);
        if (model is null)
        {
            return;
        }

        SceneGather into = _into!;
        GpuMaterialResource? materialOverride = renderer.Material != 0 ? _materials?.Find(renderer.Material) : null;
        ReadOnlyMemory<Matrix4x4> jointMatrices = _animations?.GetSkinMatrices(entity) ?? ReadOnlyMemory<Matrix4x4>.Empty;

        // The slots of MaterialSlots that name a loaded material: one entry for each of the model's materials (up to the component's capacity), null for the ones that stay as they are.
        int slotStart = into.SlotOverrides.Count;
        int slotCount = 0;
        if (_materials is not null && _world.TryGet(entity, out MaterialSlots slots))
        {
            int count = Math.Min(model.MaterialNames.Count, MaterialSlots.Capacity);
            bool any = false;
            for (int i = 0; i < count; i++)
            {
                uint id = slots.Get(i);
                GpuMaterialResource? resource = id != 0 ? _materials.Find(id) : null;
                any |= resource is not null;
                into.SlotOverrides.Add(resource);
            }

            if (any)
            {
                slotCount = count;
            }
            else
            {
                into.SlotOverrides.RemoveRange(slotStart, count);
            }
        }

        into.Placements.Add(new Placement(model, placement.Position, placement.Rotation, placement.Scale, materialOverride, jointMatrices, slotStart, slotCount, entity.Id));

        // The lights the model came with move with it.
        if (model.Lights.Count > 0)
        {
            Vector3 fromCamera = (Vector3)(placement.Position - _camera);
            Matrix4x4 orientation = Matrix4x4.CreateScale(placement.Scale) * Matrix4x4.CreateFromQuaternion(placement.Rotation);
            foreach (LightData light in model.Lights)
            {
                into.Lights.Add(SceneRenderer.ToGpu(
                    light.Kind,
                    fromCamera + Vector3.TransformNormal(light.Position, orientation),
                    Vector3.Transform(light.Direction, placement.Rotation),
                    light.Color,
                    light.Intensity,
                    light.Range,
                    light.InnerConeAngle,
                    light.OuterConeAngle));
                into.LightCastsShadows.Add(false);
            }
        }
    }

    private void GatherLight(Entity entity, ref Light light, ref WorldTransform placement)
    {
        SceneGather into = _into!;
        Vector3 direction = Vector3.Transform(-Vector3.UnitZ, placement.Rotation);
        var kind = (LightKind)light.Kind;
        if (kind == LightKind.Directional)
        {
            if (!_sunFound)
            {
                _sunFound = true;
                into.SunDirection = -direction;
                into.SunColor = light.Color * light.Intensity;
                into.SunCastsShadows = light.CastsShadows;
            }

            return;
        }

        into.Lights.Add(SceneRenderer.ToGpu(kind, (Vector3)(placement.Position - _camera), direction, light.Color, light.Intensity, light.Range, light.InnerCone, light.OuterCone, light.SourceRadius));
        into.LightCastsShadows.Add(light.CastsShadows);
    }

    /// <summary>Releases the queries. The world and the models are not owned.</summary>
    public void Dispose()
    {
        _renderers.Dispose();
        _lights.Dispose();
        _giVolumes.Dispose();
        _cameras.Dispose();
        _skies.Dispose();
        _postProcesses.Dispose();
    }
}
