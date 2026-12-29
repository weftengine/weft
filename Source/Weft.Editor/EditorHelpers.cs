using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Editor.Editing;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor;

/// <summary>What the editor draws into the viewport besides the scene, as debug lines: a ground grid (<see cref="DrawGrid"/>), the selection's bounds, and a mark for lights and cameras (which have no model to see).</summary>
public static class EditorHelpers
{
    /// <summary>The colours of the axes in the viewport, of the gizmo as of the grid. They are the same in every theme: what is behind them is the scene.</summary>
    public static readonly uint AxisX = DebugColor.Rgba(229, 72, 77);
    /// <inheritdoc cref="AxisX"/>
    public static readonly uint AxisY = DebugColor.Rgba(104, 190, 70);
    /// <inheritdoc cref="AxisX"/>
    public static readonly uint AxisZ = DebugColor.Rgba(62, 130, 246);

    // How far the grid goes from its middle, in cells, and the length of the pieces its lines are drawn in, each with its own share of the fading.
    private const int GridHalf = 40;
    private const int GridPiece = 5;
    private static readonly uint SelectionColor = DebugColor.Rgba(200, 120, 30);
    /// <summary>The colour of the outline of the mesh under a dragged material.</summary>
    public static readonly uint DropColor = DebugColor.Rgba(90, 200, 255);
    private static readonly uint ActiveColor = DebugColor.Rgba(255, 200, 70);

    /// <summary>Draws the helpers: every selected entity gets its bounds, the active one in a brighter colour, and the spawn shapes of its particle emitters when <paramref name="effects"/> is given and the box of its terrain when <paramref name="terrains"/> is. When <paramref name="include"/> is given, entities it returns false for are skipped.</summary>
    public static void Draw(World world, ModelLibrary models, DebugDraw debug, Selection selection, EffectLibrary? effects = null, TerrainLibrary? terrains = null, Func<Entity, bool>? include = null)
    {
        // Every frame: the marks are drawn from queries of what has one and the outlines from the selection, not by going through every entity of the scene.
        using (Query<WorldTransform, Light> lights = world.Query<WorldTransform, Light>())
        {
            lights.Each((Entity entity, ref WorldTransform placed, ref Light light) =>
            {
                if (!world.IsUserEntity(entity) || (include is not null && !include(entity)))
                {
                    return;
                }

                uint color = DebugColor.FromVector(new Vector4(light.Color, 1f));
                if (light.Kind == (byte)Weft.Content.LightKind.Point)
                {
                    debug.Sphere(placed.Position, 0.2f, color, 12);
                }
                else
                {
                    Vector3 forward = Vector3.Transform(-Vector3.UnitZ, placed.ToTrs().Rotation);
                    debug.Arrow(placed.Position, placed.Position + (Double3)(forward * 1.5f), color, 0.25f);
                }
            });
        }

        using (Query<WorldTransform, CameraComponent> cameras = world.Query<WorldTransform, CameraComponent>())
        {
            cameras.Each((Entity entity, ref WorldTransform placed, ref CameraComponent _) =>
            {
                if (world.IsUserEntity(entity) && (include is null || include(entity)))
                {
                    DrawCameraMark(debug, placed.ToTrs(), world.Has<MainCamera>(entity) ? DebugColor.Cyan : DebugColor.Gray);
                }
            });
        }

        foreach (Entity entity in selection.Items)
        {
            if (!world.IsUserEntity(entity) || (include is not null && !include(entity)) || !world.TryGet(entity, out WorldTransform placed))
            {
                continue;
            }

            Trs placement = placed.ToTrs();
            uint selectionColor = selection.Active == entity ? ActiveColor : SelectionColor;
            DrawSelection(world, models, debug, entity, placement, selectionColor);
            if (world.TryGet(entity, out GiVolume volume))
            {
                DrawGiVolume(debug, placement.Position, volume, selectionColor);
            }

            if (world.TryGet(entity, out Light light))
            {
                LightGizmos.Draw(debug, light, placement, selectionColor);
            }

            _ = NavigationGizmos.DrawShapes(debug, world, entity, placement, selectionColor);
            _ = JointGizmos.Draw(debug, world, entity, placement, selectionColor);
            _ = ForceZoneGizmos.Draw(debug, world, entity, placement, selectionColor);
            if (effects is not null)
            {
                _ = EffectGizmos.DrawShapes(debug, world, effects, entity, placement, selectionColor);
            }

            if (terrains is not null)
            {
                _ = TerrainGizmos.DrawBounds(debug, world, terrains, entity, placement, selectionColor);
            }
        }
    }

    /// <summary>
    /// Outlines the box of a global-illumination volume: <see cref="GiVolume.BoxSize"/> metres along the world's axes (the volume ignores the entity's rotation and scale), centred on
    /// <paramref name="center"/>.
    /// </summary>
    public static void DrawGiVolume(DebugDraw debug, Double3 center, in GiVolume volume, uint color)
    {
        Vector3 size = volume.BoxSize();
        debug.Box(center, size * 0.5f, Quaternion.Identity, color);
    }

    /// <summary>Outlines the box of one mesh of a model placed at <paramref name="placement"/>: the mesh a dropped material would go on.</summary>
    public static void DrawPart(DebugDraw debug, in Trs placement, in ModelPart part, uint color)
    {
        Span<Double3> corners = stackalloc Double3[8];
        for (int i = 0; i < 8; i++)
        {
            var local = new Vector3((i & 1) == 0 ? part.Min.X : part.Max.X, (i & 2) == 0 ? part.Min.Y : part.Max.Y, (i & 4) == 0 ? part.Min.Z : part.Max.Z);
            corners[i] = placement.TransformPoint(Vector3.Transform(local, part.World));
        }

        for (int i = 0; i < 8; i++)
        {
            for (int bit = 1; bit < 8; bit <<= 1)
            {
                if ((i & bit) == 0)
                {
                    debug.Line(corners[i], corners[i | bit], color);
                }
            }
        }
    }

    /// <summary>
    /// Draws the grid on the ground around <paramref name="around"/>: a stronger line every ten cells, the X axis of the world in red and its Z axis in blue where the grid reaches them, all fading out towards the edge. A cell is a
    /// metre; seen from farther away (<paramref name="distance"/>) the lines between the strong ones fade, and a cell is ten metres, then a hundred.
    /// </summary>
    public static void DrawGrid(DebugDraw debug, Double3 around, double distance)
    {
        double level = Math.Clamp(Math.Log10(Math.Max(distance, 2.5) / 2.5), 0, 6);
        double cell = Math.Pow(10, Math.Floor(level));
        double toNext = level - Math.Floor(level);
        double fine = 130 * (1 - (toNext * toNext * toNext));
        double strong = 235 + ((130 - 235) * toNext);
        long middleX = (long)Math.Round(around.X / cell);
        long middleZ = (long)Math.Round(around.Z / cell);
        for (int i = -GridHalf; i <= GridHalf; i++)
        {
            long x = middleX + i;
            long z = middleZ + i;
            for (int from = -GridHalf; from < GridHalf; from += GridPiece)
            {
                double middle = from + (GridPiece * 0.5);
                double away = ((i * i) + (middle * middle)) / (GridHalf * GridHalf);
                if (away >= 1)
                {
                    continue;
                }

                double shown = (1 - away) * (1 - away);
                double z0 = (middleZ + from) * cell;
                double x0 = (middleX + from) * cell;
                debug.Line(new Double3(x * cell, 0, z0), new Double3(x * cell, 0, z0 + (GridPiece * cell)), LineColor(x, AxisZ, fine, strong, shown));
                debug.Line(new Double3(x0, 0, z * cell), new Double3(x0 + (GridPiece * cell), 0, z * cell), LineColor(z, AxisX, fine, strong, shown));
            }
        }
    }

    private static uint LineColor(long index, uint axis, double fine, double strong, double shown) =>
        index == 0 ? (axis & 0x00FFFFFF) | ((uint)(255 * Math.Sqrt(shown)) << 24) : DebugColor.Rgba(45, 45, 52, (byte)((index % 10 == 0 ? strong : fine) * shown));

    private static void DrawCameraMark(DebugDraw debug, Trs placement, uint color)
    {
        // A pyramid along -Z: the camera's apex and the rectangle it sees two meters ahead.
        Double3 apex = placement.Position;
        Double3 Corner(float x, float y) => placement.TransformPoint(new Vector3(x, y, -2f));
        Double3 a = Corner(-1.2f, 0.7f);
        Double3 b = Corner(1.2f, 0.7f);
        Double3 c = Corner(1.2f, -0.7f);
        Double3 d = Corner(-1.2f, -0.7f);
        debug.Line(apex, a, color);
        debug.Line(apex, b, color);
        debug.Line(apex, c, color);
        debug.Line(apex, d, color);
        debug.Line(a, b, color);
        debug.Line(b, c, color);
        debug.Line(c, d, color);
        debug.Line(d, a, color);
    }

    private static void DrawSelection(World world, ModelLibrary models, DebugDraw debug, Entity entity, Trs placement, uint color)
    {
        if (world.TryGet(entity, out ModelRenderer renderer) && models.BoundsOf(renderer.Model) is { } bounds)
        {
            Vector3 center = (bounds.Min + bounds.Max) * 0.5f;
            Vector3 half = (bounds.Max - bounds.Min) * 0.5f * placement.Scale;
            debug.Box(placement.TransformPoint(center), half, placement.Rotation, color);
        }
        else
        {
            debug.Sphere(placement.Position, Weft.Editor.Editing.Picking.MarkerRadius, color, 16);
        }
    }
}
