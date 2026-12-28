using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Weft.Content.Models;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Host.Editing;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws <see cref="Rigidbody"/> and <see cref="Collider"/>, past the generic rows: a collider shows the fields of its shape only (a box its size, a sphere its radius, a capsule or cylinder its radius
/// and height, a model its model with a line on what it was imported with) and a <i>Fit to model bounds</i> button; the layer is a list of the 14 layers and the mask a set of checkboxes (0, all layers, shows all checked); the
/// material says <i>default</i> when it has none. A rigidbody shows the fields that matter for its motion (a static or kinematic one only its motion), the locked axes as checkboxes, a gravity scale that does not fight
/// the no-gravity box, and a warning on a body that has no collider or a collider it cannot use. Each row is a field drawer or a visibility rule of <see cref="DrawerTable"/>, so prefab overrides, <i>Reset to
/// default</i>, tooltips and undo are the generic ones.
/// </summary>
internal static class PhysicsRows
{
    private const string ColliderName = nameof(Collider);
    private const string RigidbodyName = nameof(Rigidbody);

    // What a body that is not dynamic has no use for: only its motion is shown.
    private static readonly string[] DynamicOnly =
    [
        nameof(Rigidbody.Mass), nameof(Rigidbody.LinearDamping), nameof(Rigidbody.AngularDamping), nameof(Rigidbody.GravityScale), nameof(Rigidbody.NoGravity), nameof(Rigidbody.LockPosition),
        nameof(Rigidbody.LockRotation), nameof(Rigidbody.NeverSleep), nameof(Rigidbody.StartAsleep), nameof(Rigidbody.Bullet), nameof(Rigidbody.CenterOfMassOffset), nameof(Rigidbody.InitialLinearVelocity),
        nameof(Rigidbody.InitialAngularVelocity),
    ];

    /// <summary>The name of layer <paramref name="layer"/> (0 to 13): the default layer, then <i>Layer 1</i> and so on.</summary>
    internal static string LayerName(int layer) => layer == 0 ? "Default" : "Layer " + layer.ToString(CultureInfo.InvariantCulture);

    /// <summary>The names of the layers a collider can be in, in order.</summary>
    internal static readonly IReadOnlyList<string> LayerNames = [.. Enumerable.Range(0, PhysicsLayers.Count).Select(LayerName)];

    /// <summary>Registers the visibility rules and the drawers of both components in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table)
    {
        table.RegisterVisibility(ColliderName, nameof(Collider.Size), (project, entity) => ShapeOf(project, entity) == ColliderShape.Box);
        table.RegisterVisibility(ColliderName, nameof(Collider.Radius), (project, entity) => ShapeOf(project, entity) is ColliderShape.Sphere or ColliderShape.Capsule or ColliderShape.Cylinder);
        table.RegisterVisibility(ColliderName, nameof(Collider.Height), (project, entity) => ShapeOf(project, entity) is ColliderShape.Capsule or ColliderShape.Cylinder);
        table.RegisterVisibility(ColliderName, nameof(Collider.Model), (project, entity) => ShapeOf(project, entity) == ColliderShape.Model || (project.World.TryGet(entity, out Collider c) && c.Model != 0));
        table.RegisterField(ColliderName, nameof(Collider.Shape), DrawShape);
        table.RegisterField(ColliderName, nameof(Collider.Size), DrawSize);
        table.RegisterField(ColliderName, nameof(Collider.Rotation), DrawTurn);
        table.RegisterField(ColliderName, nameof(Collider.Model), DrawModel);
        table.RegisterField(ColliderName, nameof(Collider.Layer), DrawLayer);
        table.RegisterField(ColliderName, nameof(Collider.Mask), DrawMask);
        table.RegisterMerge(ColliderName, nameof(Collider.Mask), MergeMask);
        table.RegisterField(nameof(FootIk), nameof(FootIk.Layers), DrawMask);
        table.RegisterMerge(nameof(FootIk), nameof(FootIk.Layers), MergeMask);
        table.RegisterField(ColliderName, nameof(Collider.Material), DrawMaterial);

        foreach (string field in DynamicOnly)
        {
            table.RegisterVisibility(RigidbodyName, field, (project, entity) => MotionOf(project, entity) == RigidbodyMotion.Dynamic);
        }

        table.RegisterVisibility(RigidbodyName, nameof(Rigidbody.GravityScale), (project, entity) => MotionOf(project, entity) == RigidbodyMotion.Dynamic && !(project.World.TryGet(entity, out Rigidbody body) && body.NoGravity));
        table.RegisterField(RigidbodyName, nameof(Rigidbody.Motion), DrawMotion);
        table.RegisterField(RigidbodyName, nameof(Rigidbody.Mass), DrawMass);
        table.RegisterField(RigidbodyName, nameof(Rigidbody.GravityScale), DrawGravityScale);
        table.RegisterField(RigidbodyName, nameof(Rigidbody.LockPosition), (in FieldEdit edit) => DrawAxes(in edit, "Lock position"));
        table.RegisterField(RigidbodyName, nameof(Rigidbody.LockRotation), (in FieldEdit edit) => DrawAxes(in edit, "Lock rotation"));
    }

    private static bool Alive(EditorProject project, Entity entity) => entity.Id != 0 && project.World.IsAlive(entity);

    private static ColliderShape ShapeOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out Collider collider) ? collider.Shape : ColliderShape.Box;

    private static RigidbodyMotion MotionOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out Rigidbody body) ? body.Motion : RigidbodyMotion.Dynamic;

    // ---- Collider -------------------------------------------------------------------------------------------------------------------

    private static bool DrawShape(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Enum(in edit);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity))
        {
            return changed;
        }

        // What is drawn below follows the shape as it is now (the combo may have just changed it).
        var shape = (ColliderShape)edit.Bytes[0];
        if (shape != ColliderShape.Model)
        {
            bool can = ColliderFit.CanFit(edit.Project, edit.Entity);
            edit.Ui.BeginDisabled(!can);
            if (edit.Ui.Button("Fit to model bounds") && can)
            {
                _ = ColliderFit.Fit(edit.Project, edit.Project.Selected.Items);
            }

            edit.Ui.EndDisabled();
            edit.Ui.Tooltip(can
                ? "Writes the size (or radius and height) and the center that match the bounds of the model on this entity, so that they can be tuned. One step to undo."
                : "Needs a Model renderer with a model (or a model named below): its bounds are what the collider is fitted to.");
        }

        return changed;
    }

    /// <summary>The shape's Euler angles: three numbers, written in degrees like the entity's own rotation.</summary>
    private static unsafe bool DrawTurn(in FieldEdit edit)
    {
        if (edit.Bytes.Length < 3 * sizeof(float))
        {
            return false;
        }

        double[] angles;
        fixed (byte* at = edit.Bytes)
        {
            angles = FieldCodec.Read(at, edit.Field.Kind);
        }

        bool changed = edit.Ui.Drag(edit.Label, angles, 1, double.NaN, double.NaN, "%.1f deg", edit.Mixed);
        if (changed)
        {
            fixed (byte* at = edit.Bytes)
            {
                FieldCodec.Write(at, edit.Field.Kind, angles);
            }
        }

        return changed;
    }

    private static bool DrawSize(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Numbers(in edit);
        if (!edit.Mixed && edit.Bytes.Length >= 3 * sizeof(float) && (MemoryMarshal.Read<float>(edit.Bytes) == 0 || MemoryMarshal.Read<float>(edit.Bytes[4..]) == 0 || MemoryMarshal.Read<float>(edit.Bytes[8..]) == 0))
        {
            edit.Ui.Text("A side of 0 fits the model's bounds (1 without a model).");
        }

        return changed;
    }

    private static bool DrawModel(in FieldEdit edit)
    {
        var row = new FieldEdit(edit.Component, edit.Field, edit.Bytes, edit.Mixed, edit.Project, edit.Ui, edit.Label, edit.Entity, "the entity's model");
        bool changed = BuiltInDrawers.AssetReference(in row);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity) || ShapeOf(edit.Project, edit.Entity) != ColliderShape.Model)
        {
            return changed;
        }

        World world = edit.Project.World;
        uint model = MemoryMarshal.Read<uint>(edit.Bytes);
        if (model == 0 && world.TryGet(edit.Entity, out ModelRenderer renderer))
        {
            model = renderer.Model;
        }

        if (model == 0)
        {
            edit.Ui.Text("Needs a model here, or a Model renderer on the entity.");
            return changed;
        }

        ModelCollisionSummary summary = edit.Project.ModelCollisions.SummaryOf(model);
        edit.Ui.Text("Model collision: " + summary.Describe());
        if (summary.Problem is null && summary.Kind == CollisionKind.None)
        {
            edit.Ui.Text("Set Collision in the model's import settings (Assets panel: select the model).");
        }
        else if (summary.Kind == CollisionKind.Mesh && BodyIsDynamic(world, edit.Entity))
        {
            edit.Ui.ErrorText("A triangle mesh cannot be on a dynamic body: import the model as decomposed or convex_hull, or make the rigidbody kinematic or static.");
        }

        return changed;
    }

    // The entity's body is a rigidbody that moves: its own, or the nearest above it.
    private static bool BodyIsDynamic(World world, Entity entity)
    {
        for (Entity up = entity; !up.IsNull; up = world.GetParent(up))
        {
            if (world.TryGet(up, out Rigidbody body))
            {
                return body.Motion == RigidbodyMotion.Dynamic;
            }
        }

        return false;
    }

    private static bool DrawLayer(in FieldEdit edit)
    {
        int layer = edit.Bytes[0];
        string preview = edit.Mixed ? "---" : layer < PhysicsLayers.Count ? LayerName(layer) : $"{layer} (past the last layer, {PhysicsLayers.Count - 1})";
        int picked = edit.Ui.Combo(edit.Label, preview, LayerNames, edit.Mixed || layer >= PhysicsLayers.Count ? -1 : layer);
        if (picked < 0 || picked >= PhysicsLayers.Count || (picked == layer && !edit.Mixed))
        {
            return false;
        }

        edit.Bytes[0] = (byte)picked;
        return true;
    }

    /// <summary>The layers a mask holds: all of them for 0, else the bits that are layers.</summary>
    internal static uint EffectiveMask(uint mask) => mask == 0 ? PhysicsLayers.All : mask & PhysicsLayers.All;

    /// <summary>
    /// The mask after layer <paramref name="layer"/> was checked or unchecked: all layers is written as 0, and unchecking the last layer is refused (<paramref name="refused"/>), since a mask of none is 0 as well, which
    /// means all.
    /// </summary>
    internal static uint ToggledMask(uint mask, int layer, bool on, out bool refused)
    {
        uint bits = EffectiveMask(mask);
        uint next = on ? bits | (1u << layer) : bits & ~(1u << layer);
        refused = next == 0;
        return refused ? mask : next == PhysicsLayers.All ? 0 : next;
    }

    // The layers that were checked or unchecked, on another collider: by the layers the masks hold and not by their bits, as 0 is all of them. One that would be left with no layer keeps the ones it has.
    private static void MergeMask(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, Span<byte> theirs)
    {
        uint to = EffectiveMask(MemoryMarshal.Read<uint>(after));
        uint switched = EffectiveMask(MemoryMarshal.Read<uint>(before)) ^ to;
        uint own = EffectiveMask(MemoryMarshal.Read<uint>(theirs));
        uint next = (own & ~switched) | (to & switched);
        if (next != own && next != 0)
        {
            MemoryMarshal.Write(theirs, next == PhysicsLayers.All ? 0u : next);
        }
    }

    private static bool DrawMask(in FieldEdit edit)
    {
        uint mask = MemoryMarshal.Read<uint>(edit.Bytes);
        uint bits = EffectiveMask(mask);
        int count = System.Numerics.BitOperations.PopCount(bits);
        string caption = edit.Mixed ? "---" : count == PhysicsLayers.Count ? "all layers" : $"{count} of {PhysicsLayers.Count} layers";
        if (!edit.Ui.BeginNode(edit.Field.Name, $"{edit.Label}: {caption}"))
        {
            return false;
        }

        bool changed = false;
        for (int layer = 0; layer < PhysicsLayers.Count; layer++)
        {
            bool on = (bits & (1u << layer)) != 0;
            if (edit.Ui.Toggle(LayerName(layer), ref on, edit.Mixed))
            {
                uint next = ToggledMask(mask, layer, on, out bool refused);
                if (refused)
                {
                    edit.Ui.Tooltip(edit.Component.Name == ColliderName ? "A collider has to collide with at least one layer." : "At least one layer has to be ground.");
                    continue;
                }

                mask = next;
                bits = EffectiveMask(mask);
                changed = true;
            }
        }

        edit.Ui.EndNode();
        if (changed)
        {
            MemoryMarshal.Write(edit.Bytes, in mask);
        }

        return changed;
    }

    private static bool DrawMaterial(in FieldEdit edit)
    {
        var row = new FieldEdit(edit.Component, edit.Field, edit.Bytes, edit.Mixed, edit.Project, edit.Ui, edit.Label, edit.Entity, "default");
        return BuiltInDrawers.AssetReference(in row);
    }

    // ---- Rigidbody ------------------------------------------------------------------------------------------------------------------

    private static bool DrawMotion(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Enum(in edit);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity))
        {
            return changed;
        }

        var motion = (RigidbodyMotion)edit.Bytes[0];
        if (motion == RigidbodyMotion.Static)
        {
            edit.Ui.Text("A static body never moves: it only blocks. Its shape is the colliders on this entity and its children.");
        }
        else if (motion == RigidbodyMotion.Kinematic)
        {
            edit.Ui.Text("A kinematic body goes where its entity is put (a script, an animation) and pushes dynamic bodies.");
        }

        World world = edit.Project.World;
        List<Entity> colliders = ColliderFit.CollidersOf(world, edit.Entity);
        if (colliders.Count == 0)
        {
            edit.Ui.ErrorText("No collider: a rigidbody has a shape only from the colliders on this entity and its children. Add a Collider.");
            return changed;
        }

        foreach (Entity collider in colliders)
        {
            if (!world.TryGet(collider, out Collider value) || value.Shape != ColliderShape.Model)
            {
                continue;
            }

            uint model = ColliderFit.ModelOf(world, collider, in value);
            if (model == 0)
            {
                continue;
            }

            ModelCollisionSummary summary = edit.Project.ModelCollisions.SummaryOf(model);
            string name = world.GetName(collider) ?? "a collider";
            if (summary.Problem is null && summary.Kind == CollisionKind.None)
            {
                edit.Ui.ErrorText($"The model collider of {name} has no collision shape, so it adds nothing to the body: set Collision in the model's import settings.");
            }
            else if (summary.Kind == CollisionKind.Mesh && motion == RigidbodyMotion.Dynamic)
            {
                edit.Ui.ErrorText($"The model collider of {name} is a triangle mesh, which a dynamic body cannot have: import the model as decomposed or convex_hull, or make this rigidbody kinematic or static.");
            }
        }

        return changed;
    }

    private static bool DrawMass(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Numbers(in edit);
        if (!edit.Mixed && MemoryMarshal.Read<float>(edit.Bytes) == 0)
        {
            edit.Ui.Text("0 takes the mass from the colliders' volume and their material's density.");
        }

        return changed;
    }

    // The gravity scale as it works: 0 means the whole of gravity, so a body that says nothing shows 1; a value dragged through 0 is kept just off it (no gravity at all is the No gravity box).
    private static bool DrawGravityScale(in FieldEdit edit)
    {
        float stored = MemoryMarshal.Read<float>(edit.Bytes);
        Span<double> shown = [stored == 0 ? 1 : stored];
        if (!edit.Ui.Drag(edit.Label, shown, 0.1, double.NaN, double.NaN, "%.2f", edit.Mixed))
        {
            return false;
        }

        float next = (float)shown[0];
        next = next == 1 ? 0 : next == 0 ? 1e-6f : next;
        MemoryMarshal.Write(edit.Bytes, in next);
        return true;
    }

    private static bool DrawAxes(in FieldEdit edit, string name)
    {
        byte flags = edit.Bytes[0];
        string caption = edit.Mixed ? "---" : flags == 0 ? "none" : string.Join(", ", AxisNames(flags));
        if (!edit.Ui.BeginNode(edit.Field.Name, $"{name}: {caption}", defaultOpen: true))
        {
            return false;
        }

        bool changed = false;
        foreach ((string axis, AxisLock bit) in new[] { ("X", AxisLock.X), ("Y", AxisLock.Y), ("Z", AxisLock.Z) })
        {
            bool on = (flags & (byte)bit) != 0;
            if (edit.Ui.Toggle($"{axis}##{edit.Field.Name}", ref on, edit.Mixed))
            {
                flags = (byte)(on ? flags | (byte)bit : flags & ~(byte)bit);
                changed = true;
            }
        }

        edit.Ui.EndNode();
        if (changed)
        {
            edit.Bytes[0] = flags;
        }

        return changed;
    }

    private static IEnumerable<string> AxisNames(byte flags)
    {
        if ((flags & (byte)AxisLock.X) != 0)
        {
            yield return "X";
        }

        if ((flags & (byte)AxisLock.Y) != 0)
        {
            yield return "Y";
        }

        if ((flags & (byte)AxisLock.Z) != 0)
        {
            yield return "Z";
        }
    }
}
