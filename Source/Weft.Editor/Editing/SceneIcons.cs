using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Audio;
using Weft.Content;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Icons;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>A picture the viewport puts over an entity that has nothing of its own to see.</summary>
/// <param name="Entity">The entity.</param>
/// <param name="Icon">Which picture.</param>
/// <param name="Position">The entity's origin in the viewport, from its top left corner, in the units of the size that was given.</param>
/// <param name="Depth">How far in front of the camera, along its line of sight.</param>
/// <param name="Tint">The light's colour for a light, otherwise null.</param>
public readonly record struct SceneIcon(Entity Entity, IconId Icon, Vector2 Position, double Depth, Vector3? Tint);

/// <summary>Where the viewport's icons are and which one is under the pointer: plain maths over the camera that drew the picture.</summary>
public static class SceneIcons
{
    /// <summary>Which picture an entity gets, or null for none: a camera first, then a light (a directional light is the sun), then what hears or shapes sound.</summary>
    public static IconId? IconOf(World world, Entity entity)
    {
        if (world.Has<CameraComponent>(entity))
        {
            return world.Has<MainCamera>(entity) ? IconId.MainCamera : IconId.Camera;
        }

        if (world.TryGet(entity, out Light light))
        {
            return (LightKind)light.Kind switch { LightKind.Directional => IconId.Sun, LightKind.Spot => IconId.SpotLight, _ => IconId.Light };
        }

        if (world.Has<AudioListener>(entity))
        {
            return IconId.Listener;
        }

        return world.Has<ReverbZone>(entity) ? IconId.Reverb : null;
    }

    /// <summary>
    /// Where a point of the world is in a viewport of <paramref name="size"/> seen by the camera, from its top left corner, and how far in front of the camera it is; null for a point nearer than the near plane or
    /// behind it.
    /// </summary>
    public static (Vector2 Position, double Depth)? Project(Camera camera, Double3 point, Vector2 size)
    {
        Double3 relative = point - camera.Position;
        Vector3 forward = camera.Forward;
        Vector3 right = camera.Right;
        Vector3 up = Vector3.Cross(right, forward);
        double depth = Double3.Dot(relative, forward);
        if (!(depth >= camera.Near) || depth <= 0)
        {
            return null;
        }

        double tan = Math.Tan(camera.VerticalFov * 0.5);
        double aspect = size.X / Math.Max(size.Y, 1f);
        double x = Double3.Dot(relative, right) / (depth * tan * aspect);
        double y = Double3.Dot(relative, up) / (depth * tan);
        return (new Vector2((float)((x * 0.5) + 0.5) * size.X, (float)(0.5 - (y * 0.5)) * size.Y), depth);
    }

    /// <summary>
    /// The icons to draw, the furthest first (so the nearest lies on top): every entity with a picture (<see cref="IconOf"/>) whose origin is in front of the camera and within <paramref name="margin"/> of the
    /// viewport.
    /// </summary>
    public static List<SceneIcon> Layout(World world, Camera camera, Vector2 size, float margin, Func<Entity, bool>? include = null)
    {
        var icons = new List<SceneIcon>();
        var seen = new HashSet<Entity>(); // an entity with two of the components has one picture

        // Every frame: only what has a picture is looked at, not every entity of the scene.
        void AddThoseWith<T>()
            where T : unmanaged
        {
            using Query<WorldTransform, T> query = world.Query<WorldTransform, T>();
            query.Each((Entity entity, ref WorldTransform placed, ref T _) =>
            {
                if (!seen.Add(entity) || (include is not null && !include(entity)) || Project(camera, placed.Position, size) is not { } at)
                {
                    return;
                }

                if (at.Position.X < -margin || at.Position.Y < -margin || at.Position.X > size.X + margin || at.Position.Y > size.Y + margin)
                {
                    return;
                }

                if (IconOf(world, entity) is { } icon && world.IsUserEntity(entity))
                {
                    Vector3? tint = icon is IconId.Sun or IconId.Light or IconId.SpotLight && world.TryGet(entity, out Light light) ? light.Color : null;
                    icons.Add(new SceneIcon(entity, icon, at.Position, at.Depth, tint));
                }
            });
        }

        AddThoseWith<CameraComponent>();
        AddThoseWith<Light>();
        AddThoseWith<AudioListener>();
        AddThoseWith<ReverbZone>();
        icons.Sort(static (a, b) => b.Depth.CompareTo(a.Depth));
        return icons;
    }

    /// <summary>The entity of the icon on top at <paramref name="point"/> (within <paramref name="radius"/> of its middle), or null. <paramref name="icons"/> are in the order <see cref="Layout"/> gives.</summary>
    public static Entity? HitTest(IReadOnlyList<SceneIcon> icons, Vector2 point, float radius, Func<Entity, bool>? include = null)
    {
        for (int i = icons.Count - 1; i >= 0; i--)
        {
            if ((include is null || include(icons[i].Entity)) && Vector2.DistanceSquared(icons[i].Position, point) <= radius * radius)
            {
                return icons[i].Entity;
            }
        }

        return null;
    }
}
