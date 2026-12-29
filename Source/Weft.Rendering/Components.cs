using System;
using System.Numerics;
using Weft.Reflection;

namespace Weft.Rendering;

#pragma warning disable CA1051 // The fields of a component are its memory layout.

/// <summary>
/// Draws a model at the entity's <see cref="Ecs.WorldTransform"/>: its position, rotation and scale place every mesh of the model. <see cref="Model"/> is an id from the
/// <see cref="ModelLibrary"/> (<c>models.load</c> in scripts); 0, or an id the library no longer knows, draws nothing. Many entities may share a model.
/// </summary>
[Component]
public struct ModelRenderer
{
    /// <summary>The model's id in the <see cref="ModelLibrary"/>; an inspector shows its path instead.</summary>
    [Property(Category = "Model", Asset = "model")]
    public uint Model;

    /// <summary>Optional <c>.wmat</c> material id from <see cref="MaterialLibrary"/> that overrides the model's materials; 0 uses the model's own materials.</summary>
    [Property(Category = "Model", Asset = "material")]
    public uint Material;
}

/// <summary>
/// Replaces single materials of the model that the entity's <see cref="ModelRenderer"/> draws, one <c>.wmat</c> for each of the model's material slots (<see cref="GpuModel.MaterialNames"/>: slot
/// <c>i</c> is the <c>i</c>th material of the model, and every mesh that uses it). A slot that is 0 is not overridden: it is drawn with <see cref="ModelRenderer.Material"/> when that is set (the one
/// that replaces every slot), and with the model's own material otherwise. A slot a model does not have is ignored. A component is a fixed block of numbers, so there are <see cref="Capacity"/> slots:
/// a model with more keeps the rest of its own materials. A scene saves it as <c>&lt;MaterialSlots Slot2="res://materials/glass.wmat"/&gt;</c>, and scripts set a slot by name with
/// <c>models:set_material_slot</c>.
/// </summary>
[Component]
public struct MaterialSlots
{
    /// <summary>How many slots there are: <c>Slot0</c> to <c>Slot15</c>.</summary>
    public const int Capacity = 16;

    /// <summary>The <c>.wmat</c> material id for slot 0; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot0;

    /// <summary>The <c>.wmat</c> material id for slot 1; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot1;

    /// <summary>The <c>.wmat</c> material id for slot 2; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot2;

    /// <summary>The <c>.wmat</c> material id for slot 3; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot3;

    /// <summary>The <c>.wmat</c> material id for slot 4; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot4;

    /// <summary>The <c>.wmat</c> material id for slot 5; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot5;

    /// <summary>The <c>.wmat</c> material id for slot 6; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot6;

    /// <summary>The <c>.wmat</c> material id for slot 7; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot7;

    /// <summary>The <c>.wmat</c> material id for slot 8; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot8;

    /// <summary>The <c>.wmat</c> material id for slot 9; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot9;

    /// <summary>The <c>.wmat</c> material id for slot 10; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot10;

    /// <summary>The <c>.wmat</c> material id for slot 11; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot11;

    /// <summary>The <c>.wmat</c> material id for slot 12; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot12;

    /// <summary>The <c>.wmat</c> material id for slot 13; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot13;

    /// <summary>The <c>.wmat</c> material id for slot 14; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot14;

    /// <summary>The <c>.wmat</c> material id for slot 15; 0 leaves the slot to <see cref="ModelRenderer.Material"/>, or to the model's own material.</summary>
    [Property(Asset = "material")]
    public uint Slot15;

    /// <summary>The material id of slot <paramref name="slot"/>, or 0 when the slot is not overridden or out of range.</summary>
    public readonly uint Get(int slot) => (uint)slot < Capacity ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.CompilerServices.Unsafe.AsRef(in Slot0), slot) : 0;

    /// <summary>Sets the material id of slot <paramref name="slot"/> (0 clears it). False, and nothing changed, when the slot is out of range.</summary>
    public bool Set(int slot, uint material)
    {
        if ((uint)slot >= Capacity)
        {
            return false;
        }

        System.Runtime.CompilerServices.Unsafe.Add(ref Slot0, slot) = material;
        return true;
    }
}

/// <summary>
/// Hangs an entity from a joint or a socket of its parent's model, as a sword from a hand: its <see cref="Ecs.Transform"/> is then relative to that joint, and it follows the animation in the same frame, with everything below it. The
/// parent has the <see cref="ModelRenderer"/>. With no joint, or one that the model does not have (which is logged), the entity hangs from the parent as any other child.
/// </summary>
[Component]
public struct Attachment
{
    /// <summary>
    /// The joint or the socket, by the id of its name in <see cref="ModelLibrary.Joints"/> (scripts get one from <c>animation:joint</c>); a scene has the name after a <c>#</c>: <c>&lt;Attachment Joint="#RightHand"/&gt;</c>. A socket goes
    /// before a joint of the same name.
    /// </summary>
    [Property(Asset = "joint")]
    public uint Joint;
}

/// <summary>
/// The animation of the entity moves it: what its clips, its graph and its actions move the joint that carries the body by goes to the entity, in the same frame, and the pose stays over it. What a clip keeps in the pose is said in
/// the import settings of its model. It is only for the machine that animates the entity: it is not sent to the clients of a network game, who see the entity move.
/// </summary>
[Component(Local = true)]
public struct RootMotion
{
    /// <summary>
    /// The joint that carries the body, by the id of its name in <see cref="ModelLibrary.Joints"/> (scripts get one from <c>animation:joint</c>); a scene has the name after a <c>#</c>: <c>&lt;RootMotion Joint="#Hips"/&gt;</c>. 0 for the
    /// first joint of the skeleton.
    /// </summary>
    [Property(Asset = "joint")]
    public uint Joint;

    /// <summary>The ups and downs stay in the pose, for a character that something else keeps on the ground.</summary>
    [Property]
    public bool HeightInPose;

    /// <summary>The turns stay in the pose, for a character that a script turns.</summary>
    [Property]
    public bool TurnsInPose;
}

/// <summary>
/// A joint of a character reaches for this entity: a hand for a door handle, a foot for a pedal. The entity is below the character in the scene, or below something that the character holds: the left hand then goes with the rifle that is
/// in the right one. The joints above turn as an arm or a leg does, after the animation has made its pose.
/// </summary>
[Component(Local = true)]
public struct IkGoal
{
    /// <summary>
    /// The joint that reaches, or a socket on it, by the id of its name in <see cref="ModelLibrary.Joints"/> (scripts get one from <c>animation:joint</c>); a scene has the name after a <c>#</c>: <c>&lt;IkGoal Joint="#LeftHand"/&gt;</c>.
    /// </summary>
    [Property(Asset = "joint")]
    public uint Joint;

    /// <summary>What the joint reaches for, anywhere in the world. None for the entity itself.</summary>
    [Property]
    public Entity Target;

    /// <summary>Which way the elbow or the knee points: at this entity. None for the way that the animation has it.</summary>
    [Property]
    public Entity Pole;

    /// <summary>How many joints above it turn. 0 is a limb: from the hand to the shoulder, from the foot to the hip, or two of them for another joint. More for a tail, a trunk or a spine.</summary>
    [Property(Min = 0, Max = 64)]
    public int Bones;

    /// <summary>The joint is turned as the goal is too. Without it, it keeps its angle to the bone that it is on.</summary>
    [Property]
    public bool TurnJoint;

    /// <summary>How far the goal is let go: 0 reaches it, 1 leaves the joint to the animation. A script moves it from one to the other for a smooth beginning and end.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01)]
    public float Release;
}

/// <summary>
/// A character looks at something: the head turns to it with the neck and the chest, on top of what the animation does. It turns no further than a person can, and lets go of what is behind its back. For anything else, such as a turret
/// or a searchlight, <see cref="Joint"/> says what turns. The front of a model is its +Z.
/// </summary>
[Component(Local = true)]
public struct LookAt
{
    /// <summary>How far to the side a character looks when <see cref="SideDegrees"/> is 0.</summary>
    public const float DefaultSideDegrees = 75f;

    /// <summary>How far up and down it looks when <see cref="UpDegrees"/> is 0.</summary>
    public const float DefaultUpDegrees = 45f;

    /// <summary>How long it takes to turn when <see cref="Seconds"/> is 0.</summary>
    public const float DefaultSeconds = 0.3f;

    /// <summary>What it looks at: of a person, the head. None leaves the head to the animation.</summary>
    [Property]
    public Entity Target;

    /// <summary>
    /// The joint that looks, or a socket on it, whose +Z then points at the target, by the id of its name in <see cref="ModelLibrary.Joints"/> (scripts get one from <c>animation:joint</c>); a scene has the name after a <c>#</c>:
    /// <c>&lt;LookAt Joint="#Head"/&gt;</c>. 0 for the head of a person.
    /// </summary>
    [Property(Asset = "joint")]
    public uint Joint;

    /// <summary>How many joints share the turn, from the one that looks down. 0 is the head, the neck and the chest of a person, and one joint for anything else.</summary>
    [Property(Min = 0, Max = 64)]
    public int Bones;

    /// <summary>How far it turns to each side, in degrees; 0 for <see cref="DefaultSideDegrees"/>.</summary>
    [Property(Min = 0, Max = 180)]
    public float SideDegrees;

    /// <summary>How far it turns up and down, in degrees; 0 for <see cref="DefaultUpDegrees"/>.</summary>
    [Property(Min = 0, Max = 89)]
    public float UpDegrees;

    /// <summary>About how long it takes to turn to another target, in seconds; 0 for <see cref="DefaultSeconds"/>.</summary>
    [Property(Min = 0, Max = 10, Step = 0.01)]
    public float Seconds;

    /// <summary>How far it is let go: 0 looks at the target, 1 leaves the joints to the animation.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01)]
    public float Release;
}

/// <summary>
/// The feet of a person stand on the ground: on stairs each on its step, on a slope turned as it is, and the hips go down as far as the lower one needs. A foot stays where it is while the clip has it stand. It goes on top of what the
/// animation does, which is made for flat ground at the height of the entity. The ground is what the physics has; in the air, the feet are left to the animation.
/// </summary>
[Component(Local = true)]
public struct FootIk
{
    /// <summary>How steep the ground may be for the feet to turn with it when <see cref="SlopeDegrees"/> is 0.</summary>
    public const float DefaultSlopeDegrees = 45f;

    /// <summary>The physics layers that are ground, a bit for each: 0 for all of them.</summary>
    [Property]
    public uint Layers;

    /// <summary>How far above and below the entity a foot finds the ground, in metres; 0 for half the length of a leg.</summary>
    [Property(Min = 0, Max = 10, Step = 0.01)]
    public float Reach;

    /// <summary>How far a foot turns with the ground, in degrees; 0 for <see cref="DefaultSlopeDegrees"/>.</summary>
    [Property(Min = 0, Max = 89)]
    public float SlopeDegrees;

    /// <summary>Feet are not held in place while they stand: they slide when the character turns, or moves at another speed than its clip.</summary>
    [Property]
    public bool FreeFeet;

    /// <summary>How far the feet are let go: 0 puts them on the ground, 1 leaves them to the animation.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01)]
    public float Release;
}

/// <summary>
/// Plays skeletal animations on an entity that also has a <see cref="ModelRenderer"/>.
/// <see cref="AnimationSystem"/> advances <see cref="Time"/> each frame, evaluates the active clip, and uploads skinning matrices to the GPU.
/// </summary>
[Component]
public struct Animator
{
    /// <summary>
    /// The clip of another file that is played (<c>res://anims/walk.glb#Walk</c>), by its id in the <see cref="Animation.AnimationLibrary"/> (scripts get one from <c>animation:load</c>); 0 for none, which plays <see cref="Clip"/>.
    /// Its joints are found by name in the model's skeleton.
    /// </summary>
    [Property(Category = "Animation", Asset = "animation")]
    public uint Animation;

    /// <summary>
    /// The animation graph (<c>.wagh</c>) that plays the clips, by its id in the <see cref="Animation.AnimationGraphLibrary"/> (scripts get one from <c>animation:load_graph</c>, or name the file to <c>animation:set_graph</c>); 0 for
    /// none. While there is one, the other fields are not used.
    /// </summary>
    [Property(Category = "Animation", Asset = "animationgraph")]
    public uint Graph;

    /// <summary>Zero-based index of the active clip in the model's <see cref="GpuModel.Animations"/>, or <c>-1</c> for none. Not used while <see cref="Animation"/> names one.</summary>
    [Property(Min = -1, Category = "Animation")]
    public int Clip;

    /// <summary>Current playback time in seconds.</summary>
    [Property(Min = 0, Step = 0.01, Category = "Animation")]
    public float Time;

    /// <summary>Playback speed multiplier (1 is normal speed, negative plays backward).</summary>
    [Property(Step = 0.1, Category = "Animation")]
    public float Speed;

    /// <summary>Whether playback wraps back to the start when reaching the end of the clip.</summary>
    [Property(Category = "Animation")]
    public bool Loop;

    /// <summary>Whether <see cref="AnimationSystem"/> advances <see cref="Time"/> each frame.</summary>
    [Property(Category = "Animation")]
    public bool Playing;

    /// <summary>Creates an <see cref="Animator"/> playing <paramref name="clip"/>.</summary>
    public static Animator Play(int clip = 0, bool loop = true, float speed = 1f) =>
        new() { Clip = clip, Loop = loop, Speed = speed, Playing = true };
}

/// <summary>
/// A light at the entity's <see cref="Ecs.WorldTransform"/>, shining along its -Z (as glTF lights do). A directional light is the world's sun: its color and direction set the sun (the
/// first one wins), and its position does not matter.
/// </summary>
[Component]
public struct Light
{
    /// <summary>A <see cref="Weft.Content.LightKind"/>: 0 directional, 1 point, 2 spot.</summary>
    [Property(Min = 0, Max = 2, Category = "Light", Enum = typeof(Weft.Content.LightKind))]
    public byte Kind;

    /// <summary>The color, in linear 0 to 1.</summary>
    [Property(Category = "Light", Color = true)]
    public Vector3 Color;

    /// <summary>Candela for point and spot lights, lux for the sun.</summary>
    [Property(Min = 0, Step = 10, Category = "Light")]
    public float Intensity;

    /// <summary>How far a point or spot light reaches; 0 lets the renderer find where it falls below a faint threshold.</summary>
    [Property(Min = 0, Step = 0.5, Category = "Light")]
    public float Range;

    /// <summary>The angle from the middle of a spot light to where it begins to fade, in radians (the editor shows degrees).</summary>
    [Property(Min = 0, Max = 1.5707964, Step = 0.01, Category = "Spot cone")]
    public float InnerCone;

    /// <summary>The angle from the middle of a spot light to where nothing is lit any more, in radians (the editor shows degrees). 0 is a quarter of pi, 45 degrees.</summary>
    [Property(Min = 0, Max = 1.5707964, Step = 0.01, Category = "Spot cone")]
    public float OuterCone;

    /// <summary>Whether this light casts shadows.</summary>
    [Property(Category = "Shadows")]
    public bool CastsShadows;

    /// <summary>
    /// The radius of the light's body, in metres, for ray-traced shadows (<c>RenderSettings.RayTracedShadows</c>): the shadow of a point or spot light is cast toward a point of a disc of this radius, so that it is hard where the
    /// shadow touches the object and softer farther from it. 0, a point of light, gives hard shadows. Shadow maps and the light's reach do not use it. Ignored by the sun (its size is <c>RenderSettings.SunAngularDiameter</c>).
    /// </summary>
    [Property(Min = 0, Step = 0.01, Category = "Shadows")]
    public float SourceRadius;

    /// <summary>How far the light reaches, in metres: <see cref="Range"/>, or where it falls below the faint threshold. The sun has no end.</summary>
    public readonly float Reach() => Kind == (byte)Weft.Content.LightKind.Directional ? float.PositiveInfinity : SceneRenderer.EffectiveRadius(Color, Intensity, Range);

    /// <summary><see cref="OuterCone"/> as the renderer takes it: 0 is 45 degrees.</summary>
    public readonly float OuterAngle() => OuterCone > 0f ? OuterCone : MathF.PI / 4f;

    public static Light Point(Vector3 color, float intensity, float range = 0f, bool castsShadows = false) =>
        new() { Color = color, Intensity = intensity, Range = range, Kind = (byte)Weft.Content.LightKind.Point, CastsShadows = castsShadows };

    public static Light Spot(Vector3 color, float intensity, float innerCone, float outerCone, float range = 0f, bool castsShadows = false) =>
        new() { Color = color, Intensity = intensity, Range = range, InnerCone = innerCone, OuterCone = outerCone, Kind = (byte)Weft.Content.LightKind.Spot, CastsShadows = castsShadows };

    public static Light Sun(Vector3 color, float illuminance, bool castsShadows = true) =>
        new() { Color = color, Intensity = illuminance, Kind = (byte)Weft.Content.LightKind.Directional, CastsShadows = castsShadows };
}

/// <summary>
/// A volume of light probes that gives the scene's diffuse ambient light (dynamic diffuse global illumination, see <c>Docs/manual/graphics/global-illumination.md</c>): a regular grid of probes in an axis-aligned
/// box centred on the entity's position, which trace rays through the scene every frame and keep what light reaches them. A surface inside the box takes its ambient light from the probes around it instead of
/// from the sky alone, so a room lit through a window is lit by the light that bounces in it. It needs a GPU that can trace rays (<c>GraphicsDevice.SupportsRayQuery</c>) and does nothing without one. The entity's
/// <b>rotation and scale are ignored</b>: the box is always axis-aligned and <see cref="Size"/> is in metres. Every field is made so that 0 is the usual value, which is what a scene file that leaves it out
/// gets: a size of 0 on an axis is 10 metres (5 for the height), and so on. At most four volumes are active, the ones nearest the camera.
/// </summary>
[Component]
public struct GiVolume
{
    /// <summary>The size of the box in metres, along the world's axes. A side of 0 is the default (10, 5, 10).</summary>
    [Property(Min = 0, Step = 0.5, Category = "Volume")]
    public Vector3 Size;

    /// <summary>The distance between two probes, in metres. 0 is 1.5. A volume that would need more than 64 probes along an axis or 32768 in all gets a larger spacing (and a warning).</summary>
    [Property(Min = 0, Max = 20, Step = 0.1, Category = "Probes")]
    public float ProbeSpacing;

    /// <summary>How many rays each probe traces when it updates, 32 to 256. 0 is 128.</summary>
    [Property(Min = 0, Max = 256, Step = 8, Category = "Probes")]
    public int RaysPerProbe;

    /// <summary>
    /// How much of a probe's old value is kept when it updates, 0 to 1: the nearer 1, the smoother the light and the slower it follows a change. 0 is 0.97. A change that is large at once (a light switched on)
    /// replaces the old value outright.
    /// </summary>
    [Property(Min = 0, Max = 0.999, Step = 0.01, Category = "Probes")]
    public float Hysteresis;

    /// <summary>How far a probe is looked up from along the surface's normal, as a fraction of the spacing, to keep a surface from reading the probes behind it. 0 is 0.25.</summary>
    [Property(Min = 0, Max = 2, Step = 0.05, Category = "Bias")]
    public float NormalBias;

    /// <summary>How far a probe is looked up from toward the viewer, as a fraction of the spacing. 0 is 0.25.</summary>
    [Property(Min = 0, Max = 2, Step = 0.05, Category = "Bias")]
    public float ViewBias;

    /// <summary>Where volumes overlap, the one with the higher priority wins; ties go to the one that was found first.</summary>
    [Property(Category = "Volume")]
    public int Priority;

    /// <summary>True switches the volume off (so a scene file that leaves it out has the volume on).</summary>
    [Property(Category = "Volume")]
    public bool Disabled;

    /// <summary>The size of the box in metres as the renderer takes it: a side of 0 (or one that is not a number) is the default's, and a side is at most 100 km.</summary>
    public readonly Vector3 BoxSize() => GiMath.Size(this);

    /// <summary>The usual volume: 10 by 5 by 10 metres, a probe every 1.5 metres.</summary>
    public static GiVolume Default => new() { Size = GiMath.DefaultSize, ProbeSpacing = GiMath.DefaultSpacing, RaysPerProbe = GiMath.DefaultRays, Hysteresis = GiMath.DefaultHysteresis, NormalBias = GiMath.DefaultBias, ViewBias = GiMath.DefaultBias };
}

/// <summary>What a <see cref="SkyEnvironment"/> shows behind the scene and lights it with.</summary>
public enum SkySource : byte
{
    /// <summary>The Earth's atmosphere around the sun: its colour follows the sun's direction and illuminance (Hillaire 2020).</summary>
    Atmosphere = 0,

    /// <summary>An environment map (an <c>.hdr</c> or <c>.exr</c> picture of everything around).</summary>
    EnvironmentMap = 1,
}

/// <summary>
/// The sky of the world, and the light it sends from every direction (image-based lighting). It replaces <see cref="RenderSettings.SkyColor"/> behind the scene and the two-colour ambient light. The first
/// one found in the world wins; its entity needs nothing else. Without one the world is drawn as before. See <c>Docs/manual/graphics/sky-and-ibl.md</c>.
/// </summary>
[Component]
public struct SkyEnvironment
{
    /// <summary>A <see cref="SkySource"/>: 0 the atmosphere, 1 an environment map.</summary>
    [Property(Min = 0, Max = 1, Category = "Sky", Enum = typeof(SkySource))]
    public byte Source;

    /// <summary>The environment map, an id from <see cref="EnvironmentLibrary"/>; used when <see cref="Source"/> says so. With none (or one that does not load) there is no sky.</summary>
    [Property(Category = "Sky", Asset = "environment")]
    public uint Map;

    /// <summary>
    /// Makes the sky and its light brighter or darker, in stops: 0 leaves them as they are, 1 doubles them. An environment map's values are read as cd/m2, so a picture whose 1 stands for 8000 cd/m2
    /// needs 13 stops next to a sun in lux. The sun's light is not changed.
    /// </summary>
    [Property(Min = -32, Max = 32, Step = 0.1, Category = "Sky")]
    public float BrightnessStops;

    /// <summary>Turns the environment map about +Y, in radians (the editor shows degrees), counterclockwise seen from above. The atmosphere is turned by the sun.</summary>
    [Property(Step = 0.01, Category = "Environment map")]
    public float Rotation;

    /// <summary>The share of light the ground under the horizon of the atmosphere reflects, 0 to 1 a channel (the Earth's is about 0.3).</summary>
    [Property(Category = "Atmosphere", Color = true)]
    public Vector3 GroundAlbedo;

    /// <summary>The atmosphere, over a ground of the Earth's average albedo.</summary>
    public static SkyEnvironment Atmosphere() => new() { GroundAlbedo = new Vector3(0.3f) };

    /// <summary>An environment map from <see cref="EnvironmentLibrary"/>.</summary>
    public static SkyEnvironment FromMap(uint map) => new() { Source = (byte)SkySource.EnvironmentMap, Map = map };
}

/// <summary>
/// The fog of the world, and the haze that the air itself puts over what is far away. The first one found in the world wins; its entity needs nothing else. The fog is lit by the sun and by the sky, so it follows the time of
/// day. It is over everything outdoors and indoors: walls do not keep it out, and nothing casts a shadow in it. See <c>Docs/manual/graphics/fog.md</c>.
/// </summary>
[Component]
public struct Fog
{
    /// <summary>How far one sees in the fog, in metres: a dark thing is all but gone at this distance. Smaller is thicker; 0 is no fog.</summary>
    [Property(Min = 0, Max = 100000, Step = 5, Category = "Fog")]
    public float Visibility;

    /// <summary>The height in the world, in metres, up to which the fog is at its thickest: it thins out above it.</summary>
    [Property(Step = 0.5, Category = "Fog")]
    public float Height;

    /// <summary>How fast the fog thins out above <see cref="Height"/>: every so many metres higher it is about a third as dense. 0 is a fog that is the same at every height, which hides the sky too.</summary>
    [Property(Min = 0, Max = 10000, Step = 1, Category = "Fog")]
    public float Thickness;

    /// <summary>The colour of the fog: the share of the light it sends on, 0 to 1 a channel. Black (0, 0, 0) is the default, the near white of water; a dark grey is smoke.</summary>
    [Property(Category = "Fog", Color = true)]
    public Vector3 Color;

    /// <summary>How far from the camera the fog begins, in metres.</summary>
    [Property(Min = 0, Max = 10000, Step = 1, Category = "Fog")]
    public float StartDistance;

    /// <summary>How much of what is far away always shows through the fog, 0 to 1: 0 lets the fog hide it all.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Fog")]
    public float AlwaysVisible;

    /// <summary>How much brighter the fog is around the sun, 0 to 0.95: 0 sends its light the same way in every direction, 0.6 to 0.8 is what droplets do.</summary>
    [Property(Min = 0, Max = 0.95, Step = 0.01, Category = "Fog")]
    public float SunGlow;

    /// <summary>
    /// The haze of the air over what is far away (blue over distant hills, warm around a low sun), as how many times the air of the Earth: 0 is none, 1 the real one, which shows from a few kilometres on; 5 to 20 makes a small
    /// world look large.
    /// </summary>
    [Property(Min = 0, Max = 100, Step = 0.1, Category = "Air")]
    public float Haze;

    /// <summary>A morning mist: one sees 300 metres, it thins out over 40 metres and glows around the sun, in the air of the Earth.</summary>
    public static Fog Default => new() { Visibility = 300f, Thickness = 40f, Color = FogMath.DefaultColor, SunGlow = 0.6f, Haze = 1f };
}

/// <summary>
/// A perspective camera at the entity's <see cref="Ecs.WorldTransform"/>, looking along its -Z. The entity that also has <see cref="MainCamera"/> is the one the world is drawn through.
/// Roll is ignored: the camera turns about +Y (yaw) and then up or down (pitch).
/// </summary>
[Component(Local = true)]
public struct CameraComponent
{
    [Property(Min = 10, Max = 140, Step = 0.5, Category = "Lens")]
    public float FovDegrees;

    [Property(Min = 0.001, Max = 10, Step = 0.01, Category = "Lens")]
    public float Near;

    /// <summary>How far the light-culling clusters reach; nothing is clipped at this distance.</summary>
    [Property(Min = 1, Max = 5000, Step = 1, Category = "Lens")]
    public float ClusterFar;

    public static CameraComponent Default => new() { FovDegrees = 60f, Near = 0.1f, ClusterFar = 200f };
}

/// <summary>Marks the <see cref="CameraComponent"/> the world is drawn through (the first one found, when several have it).</summary>
[Component(Local = true)]
public struct MainCamera;

/// <summary>
/// Scene post-processing and camera settings: exposure, tone mapping, colour grading, GTAO, TAA and Bloom. When present in a world, the first entity found supplies the frame's
/// settings; player settings (<c>graphics.gtao</c>, <c>graphics.taa</c>, <c>graphics.bloom</c>) still gate each effect off when disabled. Exposure, tone mapping and colour grading are the scene's own and no player
/// setting gates them. A field a scene file leaves out is 0, so for every exposure and colour-grading field 0 is neutral or the engine's default. See <c>Docs/manual/graphics/post-processing.md</c> and <c>Docs/manual/graphics/tone-mapping.md</c>.
/// </summary>
[Component(Local = true)]
public struct PostProcess
{
    /// <summary>Whether Ground-Truth Ambient Occlusion (GTAO) darkens crevices and contact areas from the depth buffer.</summary>
    [Property(Category = "GTAO")]
    public bool Gtao;

    /// <summary>World-space sampling radius in metres for GTAO.</summary>
    [Property(Min = 0.05, Max = 10, Step = 0.05, Category = "GTAO")]
    public float GtaoRadius;

    /// <summary>Exponent controlling GTAO contrast (1 is physically linear).</summary>
    [Property(Min = 0, Max = 4, Step = 0.05, Category = "GTAO")]
    public float GtaoStrength;

    /// <summary>Whether Temporal Anti-Aliasing is enabled.</summary>
    [Property(Category = "TAA")]
    public bool Taa;

    /// <summary>History responsiveness in (0, 1]; higher values converge faster with less temporal smoothing.</summary>
    [Property(Min = 0.01, Max = 1, Step = 0.01, Category = "TAA")]
    public float TaaBlendFactor;

    /// <summary>Whether physically based mip-chain bloom is added to bright HDR pixels before tone mapping.</summary>
    [Property(Category = "Bloom")]
    public bool Bloom;

    /// <summary>Linear multiplier for the upsampled bloom contribution added before tone mapping.</summary>
    [Property(Min = 0, Max = 2, Step = 0.01, Category = "Bloom")]
    public float BloomIntensity;

    /// <summary>Luminance threshold above which pixels contribute to bloom (0 disables thresholding).</summary>
    [Property(Min = 0, Max = 20, Step = 0.1, Category = "Bloom")]
    public float BloomThreshold;

    /// <summary>Width of the soft transition knee around <see cref="BloomThreshold"/> in [0, 1].</summary>
    [Property(Min = 0, Max = 1, Step = 0.05, Category = "Bloom")]
    public float BloomSoftKnee;

    /// <summary>
    /// How the exposure is chosen, an <see cref="Weft.Rendering.ExposureMode"/>: 0 <c>auto</c> (measured from the scene and adapted over time, the default), 1 <c>fixed</c> (<see cref="Ev100"/>) or 2 <c>camera</c>
    /// (<see cref="Aperture"/>, <see cref="ShutterSeconds"/> and <see cref="Iso"/>).
    /// </summary>
    [Property(Min = 0, Max = 2, Category = "Exposure", Enum = typeof(Weft.Rendering.ExposureMode))]
    public byte ExposureMode;

    /// <summary>The exposure compensation in stops, on top of every mode: 1 is one stop brighter, -1 one stop darker, 0 leaves the exposure as it was chosen.</summary>
    [Property(Min = -8, Max = 8, Step = 0.1, Category = "Exposure")]
    public float ExposureCompensation;

    /// <summary>The exposure value at ISO 100 of the <c>fixed</c> mode (15 is a sunny day, 12 overcast, 5 to 8 indoors). The other modes ignore it.</summary>
    [Property(Min = -6, Max = 20, Step = 0.1, Category = "Exposure")]
    public float Ev100;

    /// <summary>The f-number of the <c>camera</c> mode. 0 is the default, 8.</summary>
    [Property(Min = 0, Max = 32, Step = 0.1, Category = "Exposure")]
    public float Aperture;

    /// <summary>How long the shutter of the <c>camera</c> mode is open, in seconds. 0 is the default, 1/125.</summary>
    [Property(Min = 0, Max = 30, Step = 0.001, Category = "Exposure")]
    public float ShutterSeconds;

    /// <summary>The sensitivity of the <c>camera</c> mode. 0 is the default, 100.</summary>
    [Property(Min = 0, Max = 25600, Step = 50, Category = "Exposure")]
    public float Iso;

    /// <summary>The lowest EV100 the <c>auto</c> mode goes to: a dark scene is not brightened beyond it. 0 is the default, -6.</summary>
    [Property(Min = -10, Max = 20, Step = 0.1, Category = "Exposure")]
    public float MinEv100;

    /// <summary>The highest EV100 the <c>auto</c> mode goes to. 0 is the default, 20.</summary>
    [Property(Min = -10, Max = 24, Step = 0.1, Category = "Exposure")]
    public float MaxEv100;

    /// <summary>How fast the <c>auto</c> mode follows a scene that got brighter, per second. 0 is the default, 3.</summary>
    [Property(Min = 0, Max = 20, Step = 0.1, Category = "Exposure")]
    public float AdaptationSpeedBright;

    /// <summary>How fast the <c>auto</c> mode follows a scene that got darker, per second. 0 is the default, 1.</summary>
    [Property(Min = 0, Max = 20, Step = 0.1, Category = "Exposure")]
    public float AdaptationSpeedDark;

    /// <summary>The tone mapper, a <see cref="Weft.Rendering.Tonemapper"/>: 0 <c>gt7</c> (the default) or 1 <c>pbr_neutral</c>.</summary>
    [Property(Min = 0, Max = 1, Category = "Tone mapping", Enum = typeof(Weft.Rendering.Tonemapper))]
    public byte Tonemapper;

    /// <summary>White-balance colour temperature in [-1, 1]: positive warms the picture, negative cools it, 0 is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Temperature;

    /// <summary>White-balance tint in [-1, 1]: positive shifts towards magenta, negative towards green, 0 is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Tint;

    /// <summary>Contrast around mid grey (0.18) in [-1, 1]: exponent is <c>1 + Contrast</c> (at least 0.01); 0 is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Contrast;

    /// <summary>Per-channel shadow lift in [-1, 1] added in linear light (<c>0.18 * Lift</c>); zero is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public Vector3 Lift;

    /// <summary>Per-channel midtone gamma in [-1, 1]: applied as <c>pow(c, 1 / (1 + Gamma))</c> with <c>1 + Gamma</c> at least 0.1; zero is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public Vector3 Gamma;

    /// <summary>Per-channel highlight gain in [-1, 1]: multiplies linear light by <c>1 + Gain</c>; zero is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public Vector3 Gain;

    /// <summary>Colour saturation in [-1, 1]: blends from Rec.709 luminance by <c>1 + Saturation</c>; -1 is black and white, 0 is neutral.</summary>
    [Property(Min = -1, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Saturation;

    /// <summary>Corner darkening strength in [0, 1], following the shape of the picture: 0 is off, 1 makes the corners black.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Vignette;

    /// <summary>Width of the vignette falloff in [0, 1]: 0 uses the default (0.5), larger values give a wider, softer fade.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Color grading")]
    public float VignetteSoftness;

    /// <summary>Id from <c>textures:load(path)</c> of a colour lookup table strip (256 x 16 or 1024 x 32); 0 applies no LUT.</summary>
    [Property(Category = "Color grading", Asset = "texture")]
    public uint Lut;

    /// <summary>Blends out <see cref="Lut"/> in [0, 1]: 0 applies the LUT in full, 1 leaves the picture as it was.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Color grading")]
    public float LutFade;

    /// <summary>Per-frame film grain strength in [0, 1], applied after tone mapping and sRGB encoding and weaker in bright areas; 0 is off.</summary>
    [Property(Min = 0, Max = 1, Step = 0.01, Category = "Color grading")]
    public float Grain;

    /// <summary>Recommended default post-processing settings (GTAO, TAA, and Bloom all enabled, automatic exposure and the GT7 tone mapper).</summary>
    public static PostProcess Default => new()
    {
        Gtao = true,
        GtaoRadius = 0.75f,
        GtaoStrength = 1f,
        Taa = true,
        TaaBlendFactor = 0.1f,
        Bloom = true,
        BloomIntensity = 0.04f,
        BloomThreshold = 1f,
        BloomSoftKnee = 0.5f,
    };
}

#pragma warning restore CA1051
