using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>What the entities of the Create menu that light and show a scene are made of, for the menu and for the scene of a new project. Light is in the units of the renderer, whose exposure adapts as an eye does.</summary>
public static class ScenePresets
{
    /// <summary>The light of a clear day above the air, in lux.</summary>
    public const float SunIlluminance = 120_000f;

    /// <summary>A sun of a clear day, over the right shoulder of who looks along -Z: from the side that the camera of the editor starts on.</summary>
    public static void Sun(World world, Entity entity)
    {
        world.Set(entity, new Transform(new Double3(0, 10, 0), Quaternion.CreateFromYawPitchRoll(0.6f, -0.9f, 0f), Vector3.One));
        world.Set(entity, Light.Sun(Vector3.One, SunIlluminance));
    }

    /// <summary>The air of the Earth, lit by the sun of the scene: what is behind everything, and the light that comes from all sides.</summary>
    public static void Sky(World world, Entity entity) => world.Set(entity, SkyEnvironment.Atmosphere());

    /// <summary>A morning mist near the ground, in the air of the Earth.</summary>
    public static void Fog(World world, Entity entity) => world.Set(entity, Weft.Rendering.Fog.Default);

    /// <summary>The camera the game is seen through.</summary>
    public static void Camera(World world, Entity entity)
    {
        world.Set(entity, CameraComponent.Default);
        world.Add<MainCamera>(entity);
    }
}
