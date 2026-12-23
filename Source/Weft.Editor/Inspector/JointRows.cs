using System;
using System.Runtime.InteropServices;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws a <see cref="Joint"/>, past the generic rows: only the fields of the chosen kind (a hinge its angle limits, a slider its range in metres, a distance its lengths, a cone and a swing-twist their
/// half angles, a six-DOF its axes), each with its unit; the motor's target only when there is a motor and its spring only for a position motor; the connected anchor only when it is set by hand; and a warning where a
/// joint cannot be made (no body on the entity or above it, a connected entity without one). The <i>Connected</i> picker is the generic entity reference. Each row is a field drawer or a visibility rule of
/// <see cref="DrawerTable"/>, so prefab overrides, <i>Reset to default</i>, tooltips and undo are the generic ones.
/// </summary>
internal static class JointRows
{
    private const string Name = nameof(Joint);

    private static readonly JointKind[] Limited = [JointKind.Hinge, JointKind.Slider, JointKind.Distance, JointKind.SwingTwist];
    private static readonly JointKind[] Axis = [JointKind.Hinge, JointKind.Slider, JointKind.Cone, JointKind.SwingTwist, JointKind.SixDof];
    private static readonly JointKind[] Motor = [JointKind.Hinge, JointKind.Slider, JointKind.SwingTwist];
    private static readonly JointKind[] Spring = [JointKind.Hinge, JointKind.Slider, JointKind.Distance, JointKind.SixDof];

    private static readonly string[] SixDofFields =
    [
        nameof(Joint.MoveX), nameof(Joint.MoveY), nameof(Joint.MoveZ), nameof(Joint.TurnX), nameof(Joint.TurnY), nameof(Joint.TurnZ), nameof(Joint.LinearLower), nameof(Joint.LinearUpper),
        nameof(Joint.AngularLower), nameof(Joint.AngularUpper),
    ];

    /// <summary>Registers the visibility rules and the drawers of <see cref="Joint"/> in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table)
    {
        Show(table, nameof(Joint.Axis), Axis);
        Show(table, nameof(Joint.LowerLimit), Limited);
        Show(table, nameof(Joint.UpperLimit), Limited);
        Show(table, nameof(Joint.SwingLimit), JointKind.Cone, JointKind.SwingTwist);
        Show(table, nameof(Joint.SwingLimit2), JointKind.SwingTwist);
        Show(table, nameof(Joint.LimitSpring), Spring);
        Show(table, nameof(Joint.LimitDamping), Spring);
        Show(table, nameof(Joint.MotorMode), Motor);
        foreach (string field in SixDofFields)
        {
            Show(table, field, JointKind.SixDof);
        }

        table.RegisterVisibility(Name, nameof(Joint.ConnectedAnchor), (project, entity) => Value(project, entity, static j => j.ManualConnectedAnchor));
        table.RegisterVisibility(Name, nameof(Joint.MotorTarget), (project, entity) => MotorShown(project, entity, static m => m != JointMotorMode.Off));
        table.RegisterVisibility(Name, nameof(Joint.MotorMaxForce), (project, entity) => MotorShown(project, entity, static m => m != JointMotorMode.Off));
        table.RegisterVisibility(Name, nameof(Joint.MotorFrequency), (project, entity) => MotorShown(project, entity, static m => m == JointMotorMode.Position));
        table.RegisterVisibility(Name, nameof(Joint.MotorDamping), (project, entity) => MotorShown(project, entity, static m => m == JointMotorMode.Position));

        table.RegisterField(Name, nameof(Joint.Kind), DrawKind);
        table.RegisterField(Name, nameof(Joint.LowerLimit), static (in FieldEdit edit) => DrawLimit(in edit, upper: false));
        table.RegisterField(Name, nameof(Joint.UpperLimit), static (in FieldEdit edit) => DrawLimit(in edit, upper: true));
        table.RegisterField(Name, nameof(Joint.SwingLimit), static (in FieldEdit edit) => DrawUnit(in edit, KindOf(edit) == JointKind.Cone ? "Half angle" : "Swing about Y", "%.1f deg"));
        table.RegisterField(Name, nameof(Joint.SwingLimit2), static (in FieldEdit edit) => DrawUnit(in edit, "Swing about Z", "%.1f deg"));
        table.RegisterField(Name, nameof(Joint.LimitSpring), static (in FieldEdit edit) => DrawUnit(in edit, "Limit spring", "%.2f Hz"));
        table.RegisterField(Name, nameof(Joint.MotorTarget), DrawTarget);
        table.RegisterField(Name, nameof(Joint.MotorMaxForce), static (in FieldEdit edit) => DrawUnit(in edit, KindOf(edit) == JointKind.Slider ? "Max force" : "Max torque", KindOf(edit) == JointKind.Slider ? "%.1f N" : "%.1f N m"));
        table.RegisterField(Name, nameof(Joint.MotorFrequency), static (in FieldEdit edit) => DrawUnit(in edit, "Motor spring", "%.2f Hz"));
        table.RegisterField(Name, nameof(Joint.BreakForce), static (in FieldEdit edit) => DrawUnit(in edit, "Break force", "%.1f N"));
        table.RegisterField(Name, nameof(Joint.BreakTorque), static (in FieldEdit edit) => DrawUnit(in edit, "Break torque", "%.1f N m"));
    }

    private static void Show(DrawerTable table, string field, params JointKind[] kinds) =>
        table.RegisterVisibility(Name, field, (project, entity) => Array.IndexOf(kinds, KindOf(project, entity)) >= 0);

    private static bool Alive(EditorProject project, Entity entity) => entity.Id != 0 && project.World.IsAlive(entity);

    private static JointKind KindOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out Joint joint) ? joint.Kind : JointKind.Fixed;

    private static JointKind KindOf(in FieldEdit edit) => KindOf(edit.Project, edit.Entity);

    private static bool Value(EditorProject project, Entity entity, Func<Joint, bool> read) =>
        Alive(project, entity) && project.World.TryGet(entity, out Joint joint) && read(joint);

    private static bool MotorShown(EditorProject project, Entity entity, Func<JointMotorMode, bool> wanted) =>
        Alive(project, entity) && project.World.TryGet(entity, out Joint joint) && Array.IndexOf(Motor, joint.Kind) >= 0 && wanted(joint.MotorMode);

    // A single number with a unit written after it, and a label that says what it is for this kind of joint.
    private static bool DrawUnit(in FieldEdit edit, string label, string format)
    {
        if (edit.Bytes.Length < sizeof(float))
        {
            return false;
        }

        Span<double> shown = [MemoryMarshal.Read<float>(edit.Bytes)];
        if (!edit.Ui.Drag(label, shown, edit.Field.Name.StartsWith("Break", StringComparison.Ordinal) ? 10 : 0.5, 0, double.NaN, format, edit.Mixed))
        {
            return false;
        }

        float next = (float)shown[0];
        MemoryMarshal.Write(edit.Bytes, in next);
        return true;
    }

    private static bool DrawNumber(in FieldEdit edit, string label, string format, double speed)
    {
        Span<double> shown = [MemoryMarshal.Read<float>(edit.Bytes)];
        if (!edit.Ui.Drag(label, shown, speed, double.NaN, double.NaN, format, edit.Mixed))
        {
            return false;
        }

        float next = (float)shown[0];
        MemoryMarshal.Write(edit.Bytes, in next);
        return true;
    }

    private static bool DrawLimit(in FieldEdit edit, bool upper)
    {
        JointKind kind = KindOf(edit);
        (string label, string format) = kind switch
        {
            JointKind.Hinge => (upper ? "Highest angle" : "Lowest angle", "%.1f deg"),
            JointKind.SwingTwist => (upper ? "Highest twist" : "Lowest twist", "%.1f deg"),
            JointKind.Slider => (upper ? "Highest position" : "Lowest position", "%.2f m"),
            _ => (upper ? "Longest" : "Shortest", "%.2f m"),
        };
        bool changed = DrawNumber(in edit, label, format, kind is JointKind.Hinge or JointKind.SwingTwist ? 1 : 0.05);
        if (upper && !edit.Mixed && Alive(edit.Project, edit.Entity) && edit.Project.World.TryGet(edit.Entity, out Joint joint) && joint.LowerLimit == 0 && joint.UpperLimit == 0)
        {
            edit.Ui.Text(kind == JointKind.Distance
                ? "Both 0: a rope, no longer than the distance when the joint is made."
                : "Both 0: no limit. The pose the joint is made in is 0, so the lowest is 0 or less and the highest 0 or more.");
        }

        return changed;
    }

    private static bool DrawTarget(in FieldEdit edit)
    {
        bool slider = KindOf(edit) == JointKind.Slider;
        bool speed = Alive(edit.Project, edit.Entity) && edit.Project.World.TryGet(edit.Entity, out Joint joint) && joint.MotorMode == JointMotorMode.Velocity;
        string label = speed ? "Target speed" : slider ? "Target position" : "Target angle";
        string format = speed ? (slider ? "%.2f m/s" : "%.1f deg/s") : (slider ? "%.2f m" : "%.1f deg");
        return DrawNumber(in edit, label, format, slider ? 0.05 : 1);
    }

    private static bool DrawKind(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Enum(in edit);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity) || !edit.Project.World.TryGet(edit.Entity, out Joint joint))
        {
            return changed;
        }

        World world = edit.Project.World;
        if (!HasBodyAbove(world, edit.Entity))
        {
            edit.Ui.ErrorText("No body: a joint moves with the Rigidbody (or Collider) on this entity or above it. Add one.");
        }

        if (!joint.Connected.IsNull && (!world.IsAlive(joint.Connected) || !HasBodyAbove(world, joint.Connected)))
        {
            edit.Ui.ErrorText("The connected entity has no Rigidbody or Collider, so the joint is made when it has one.");
        }

        if (joint.Kind == JointKind.Fixed)
        {
            edit.Ui.Text("A fixed joint holds the two bodies as one.");
        }

        return changed;
    }

    private static bool HasBodyAbove(World world, Entity entity)
    {
        for (Entity up = entity; !up.IsNull; up = world.GetParent(up))
        {
            if (world.Has<Rigidbody>(up) || world.Has<Collider>(up))
            {
                return true;
            }
        }

        return false;
    }
}
