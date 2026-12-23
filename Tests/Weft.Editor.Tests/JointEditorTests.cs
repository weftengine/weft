using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Inspector;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The editor's side of <see cref="Joint"/>: the inspector shows the fields of the chosen kind with their units, the connected entity is a picker, the warnings say why a joint cannot be made, Add Component has an entry, and the viewport draws the selected joint.</summary>
[Collection("editor")]
public sealed class JointEditorTests
{
    private sealed class Rig : IDisposable
    {
        private readonly InspectorRig _inspector = new();

        public Rig()
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Joint).Module.ModuleHandle);
            Info = TypeRegistry.GetComponent<Joint>();
            Id = World.Component<Joint>();
        }

        public EditorProject Project => _inspector.Project;

        public World World => _inspector.World;

        public FakeInspectorUi Ui => _inspector.Ui;

        public InspectorEditor Editor => _inspector.Editor;

        public ComponentInfo Info { get; }

        public Entity Id { get; }

        /// <summary>An entity with a rigidbody and a joint, selected.</summary>
        public Entity WithJoint(Joint joint, bool body = true)
        {
            Entity e = World.CreateEntity("Door");
            if (body)
            {
                World.Set(e, new Rigidbody());
            }

            World.Set(e, joint);
            _inspector.Select([e]);
            _inspector.ForgetHistory();
            return e;
        }

        /// <summary>Draws the joint of <paramref name="e"/>, after forgetting the last frame unless <paramref name="fresh"/> is false (to keep what the fake UI was told to do).</summary>
        public void Redraw(Entity e, bool fresh = true)
        {
            if (fresh)
            {
                Ui.NextFrame();
            }

            _inspector.DrawKeeping(e, info: Info, id: Id);
        }

        /// <summary>Changes the joint of <paramref name="e"/>.</summary>
        public void Change(Entity e, Func<Joint, Joint> change) => World.Set(e, change(World.Get<Joint>(e)));

        public void Dispose() => _inspector.Dispose();
    }

    private static string[] Labels(Rig rig) => [.. rig.Ui.Drawn.Select(w => w.Label)];

    [Fact]
    public void EachKindShowsItsOwnFieldsWithTheirUnitsAndNoOthers()
    {
        using var rig = new Rig();
        (JointKind Kind, string[] Has, string[] Lacks)[] cases =
        [
            (JointKind.Fixed, [], ["Axis", "Lowest angle", "Highest angle", "Half angle", "Limit spring", "Motor mode", "Move X"]),
            (JointKind.Point, [], ["Axis", "Lowest angle", "Highest position", "Half angle", "Motor mode"]),
            (JointKind.Hinge, ["Axis", "Lowest angle", "Highest angle", "Limit spring", "Motor mode"], ["Highest position", "Half angle", "Swing about Y", "Move X", "Shortest"]),
            (JointKind.Slider, ["Axis", "Lowest position", "Highest position", "Limit spring", "Motor mode"], ["Lowest angle", "Half angle", "Move X"]),
            (JointKind.Distance, ["Shortest", "Longest", "Limit spring"], ["Axis", "Lowest angle", "Motor mode", "Half angle"]),
            (JointKind.Cone, ["Axis", "Half angle"], ["Lowest angle", "Longest", "Motor mode", "Limit spring", "Swing about Z"]),
            (JointKind.SwingTwist, ["Axis", "Swing about Y", "Swing about Z", "Lowest twist", "Highest twist", "Motor mode"], ["Half angle", "Limit spring", "Longest", "Move X"]),
            (JointKind.SixDof, ["Axis", "Move X", "Turn Z", "Linear lower", "Angular upper", "Limit spring"], ["Motor mode", "Lowest angle", "Half angle", "Longest"]),
        ];

        foreach ((JointKind kind, string[] has, string[] lacks) in cases)
        {
            Entity e = rig.WithJoint(new Joint { Kind = kind });
            rig.Redraw(e);

            string[] labels = Labels(rig);
            Assert.True(has.All(labels.Contains), $"{kind}: expected {string.Join(", ", has)} in {string.Join(", ", labels)}");
            Assert.True(lacks.All(l => !labels.Contains(l)), $"{kind}: {string.Join(", ", lacks.Where(labels.Contains))} should be hidden in {string.Join(", ", labels)}");
            Assert.Contains("Connected", labels);
            Assert.Contains("Break force", labels);
            Assert.Contains("Break torque", labels);
            Assert.Contains("Collide connected", labels);
        }
    }

    [Fact]
    public void LimitsCarryTheUnitOfTheirKindAndOnlyTheKindsOwnFieldsAreWritten()
    {
        using var rig = new Rig();
        Entity hinge = rig.WithJoint(new Joint { Kind = JointKind.Hinge, UpperLimit = 90 });
        rig.Redraw(hinge);
        Assert.Equal("%.1f deg", rig.Ui.Single("drag", "Highest angle").Format);
        Assert.Equal(90, rig.Ui.Single("drag", "Highest angle").Numbers[0]);

        Entity slider = rig.WithJoint(new Joint { Kind = JointKind.Slider });
        rig.Redraw(slider);
        Assert.Equal("%.2f m", rig.Ui.Single("drag", "Highest position").Format);

        Entity distance = rig.WithJoint(new Joint { Kind = JointKind.Distance });
        rig.Redraw(distance);
        Assert.Equal("%.2f m", rig.Ui.Single("drag", "Longest").Format);

        rig.Ui.NextFrame();
        rig.Ui.DragTo["Longest"] = [4];
        rig.Redraw(distance, fresh: false);
        Assert.Equal(4f, rig.World.Get<Joint>(distance).UpperLimit);
        rig.Project.History.Undo();
        Assert.Equal(0f, rig.World.Get<Joint>(distance).UpperLimit);
    }

    [Fact]
    public void TheMotorsFieldsShowOnlyWhenThereIsAMotorAndItsSpringOnlyForAPositionMotor()
    {
        using var rig = new Rig();
        Entity e = rig.WithJoint(new Joint { Kind = JointKind.Hinge });
        rig.Redraw(e);
        Assert.Contains("Motor mode", Labels(rig));
        Assert.DoesNotContain("Target angle", Labels(rig));
        Assert.DoesNotContain("Max torque", Labels(rig));
        Assert.DoesNotContain("Motor spring", Labels(rig));

        rig.Change(e, j => { j.MotorMode = JointMotorMode.Velocity; return j; });
        rig.Redraw(e);
        Assert.Contains("Target speed", Labels(rig));
        Assert.Equal("%.1f deg/s", rig.Ui.Single("drag", "Target speed").Format);
        Assert.Equal("%.1f N m", rig.Ui.Single("drag", "Max torque").Format);
        Assert.DoesNotContain("Motor spring", Labels(rig));

        rig.Change(e, j => { j.MotorMode = JointMotorMode.Position; return j; });
        rig.Redraw(e);
        Assert.Contains("Target angle", Labels(rig));
        Assert.Contains("Motor spring", Labels(rig));

        rig.Change(e, j => { j.Kind = JointKind.Slider; return j; });
        rig.Redraw(e);
        Assert.Equal("%.2f m", rig.Ui.Single("drag", "Target position").Format);
        Assert.Equal("%.1f N", rig.Ui.Single("drag", "Max force").Format);
    }

    [Fact]
    public void TheConnectedAnchorShowsOnlyWhenItIsSetByHand()
    {
        using var rig = new Rig();
        Entity e = rig.WithJoint(new Joint { Kind = JointKind.Point });
        rig.Redraw(e);
        Assert.DoesNotContain("Connected anchor", Labels(rig));

        rig.Change(e, j => { j.ManualConnectedAnchor = true; return j; });
        rig.Redraw(e);
        Assert.Contains("Connected anchor", Labels(rig));
    }

    [Fact]
    public void TheConnectedEntityIsAPickerThatTakesAnEntityAndClears()
    {
        using var rig = new Rig();
        Entity frame = rig.World.CreateEntity("Frame");
        Entity e = rig.WithJoint(new Joint { Kind = JointKind.Hinge });
        rig.Redraw(e);
        Assert.Equal("None", rig.Ui.Single("entity", "Connected").Text);

        rig.Ui.NextFrame();
        rig.Ui.EntityTo["Connected"] = frame.Id;
        rig.Redraw(e, fresh: false);
        Assert.Equal(frame.Id, rig.World.Get<Joint>(e).Connected.Id);
        rig.Redraw(e);
        Assert.Equal("Frame", rig.Ui.Single("entity", "Connected").Text);

        rig.Project.History.Undo();
        Assert.True(rig.World.Get<Joint>(e).Connected.IsNull);
    }

    [Fact]
    public void AJointThatCannotBeMadeSaysWhy()
    {
        using var rig = new Rig();
        Entity frame = rig.World.CreateEntity("Frame");
        Entity loose = rig.WithJoint(new Joint { Kind = JointKind.Hinge, Connected = frame }, body: false);
        rig.Redraw(loose);
        Assert.Equal(2, rig.Ui.Errors.Count);
        Assert.Contains("No body", rig.Ui.Errors[0], StringComparison.Ordinal);
        Assert.Contains("connected entity", rig.Ui.Errors[1], StringComparison.Ordinal);

        // A body on the entity above counts for the entity, and a body on the connected one for the connection.
        Entity parent = rig.World.CreateEntity("Parent");
        rig.World.Set(parent, new Rigidbody());
        rig.World.SetParent(loose, parent);
        rig.World.Set(frame, new Collider());
        rig.Redraw(loose);
        Assert.Empty(rig.Ui.Errors);
    }

    [Fact]
    public void TheJointEntryOfThePhysicsMenuAddsAHingeAsOneStepAndIsDisabledWhenThereIsOne()
    {
        using var rig = new Rig();
        Entity e = rig.World.CreateEntity("Door");
        rig.Project.Selected.Set(e);
        rig.Project.History.Clear();
        IReadOnlyList<Entity> targets = rig.Project.Selected.Items;

        InspectorEditor.PhysicsEntry joint = rig.Editor.PhysicsMenu(targets).Single(m => m.Label == "Joint");
        Assert.True(joint.Enabled);
        Assert.True(joint.Add());
        Assert.Equal(JointKind.Hinge, rig.World.Get<Joint>(e).Kind);
        Assert.Single(rig.Project.History.Steps);
        Assert.False(rig.Editor.PhysicsMenu(targets).Single(m => m.Label == "Joint").Enabled);

        rig.Project.History.Undo();
        Assert.False(rig.World.Has<Joint>(e));
    }

    private sealed class GizmoRig : IDisposable
    {
        private readonly ProjectRig _project = new();

        public GizmoRig() => System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(Joint).Module.ModuleHandle);

        public World World => _project.World;

        public DebugDraw Debug { get; } = new();

        public Entity Make(Joint joint, Double3 at = default)
        {
            Entity e = _project.Project.CreateEmpty(default, at);
            World.Set(e, new Transform(at, Quaternion.Identity, Vector3.One));
            World.Set(e, joint);
            World.PropagateTransforms();
            return e;
        }

        public bool Draw(Entity e)
        {
            Debug.Clear();
            World.PropagateTransforms();
            Trs placement = World.Get<WorldTransform>(e).ToTrs();
            return JointGizmos.Draw(Debug, World, e, placement, DebugColor.White);
        }

        public void Dispose() => _project.Dispose();
    }

    private static (Vector3 Min, Vector3 Max) Extent(DebugDraw debug)
    {
        Vector3 min = new(float.MaxValue);
        Vector3 max = new(float.MinValue);
        foreach (DebugLine line in debug.Lines)
        {
            foreach (Double3 p in new[] { line.From, line.To })
            {
                var v = new Vector3((float)p.X, (float)p.Y, (float)p.Z);
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }

        return (min, max);
    }

    [Fact]
    public void EveryKindIsDrawnAndAnEntityWithoutAJointIsNot()
    {
        using var rig = new GizmoRig();
        foreach (JointKind kind in Enum.GetValues<JointKind>())
        {
            Entity e = rig.Make(new Joint { Kind = kind, SwingLimit = 30, SwingLimit2 = 20, LowerLimit = -30, UpperLimit = 60, MoveX = JointAxisMode.Limited, LinearUpper = Vector3.One });
            Assert.True(rig.Draw(e));
            Assert.True(rig.Debug.LineCount > 0, $"{kind} draws nothing");
            Assert.True(JointGizmos.HasShape(rig.World, e));
        }

        Entity plain = rig.Make(default);
        rig.World.Remove<Joint>(plain);
        Assert.False(rig.Draw(plain));
        Assert.Equal(0, rig.Debug.LineCount);
        Assert.False(JointGizmos.HasShape(rig.World, plain));
    }

    [Fact]
    public void AHingesArcSpansItsLimitsAndAFreeHingeIsACircle()
    {
        using var rig = new GizmoRig();
        Entity limited = rig.Make(new Joint { Kind = JointKind.Hinge, LowerLimit = -45, UpperLimit = 45 }, new Double3(10, 0, 0));
        Assert.True(rig.Draw(limited));
        int limitedLines = rig.Debug.LineCount;
        (Vector3 min, Vector3 max) = Extent(rig.Debug);
        Assert.True(min.X >= 9.4f && max.X <= 10.6f, $"x from {min.X} to {max.X}");     // the arrow is along the axis (+Y by default: hinge default) or the arc is around it; either way it stays near the anchor
        Assert.True(limitedLines > 5);

        Entity free = rig.Make(new Joint { Kind = JointKind.Hinge }, new Double3(10, 0, 0));
        Assert.True(rig.Draw(free));
        Assert.True(rig.Debug.LineCount > limitedLines);                                  // 36 segments for a circle against 9 for a quarter
    }

    [Fact]
    public void ASlidersRangeIsDrawnAlongItsAxisAndALinkLeadsToTheConnectedEntity()
    {
        using var rig = new GizmoRig();
        Entity frame = rig.Make(default, new Double3(0, 5, 0));
        Entity e = rig.Make(new Joint { Kind = JointKind.Slider, Axis = Vector3.UnitX, LowerLimit = -1, UpperLimit = 2, Connected = frame }, new Double3(10, 0, 0));
        Assert.True(rig.Draw(e));
        bool range = rig.Debug.Lines.ToArray().Any(l => Math.Abs(l.From.X - 9) < 1e-4 && Math.Abs(l.To.X - 12) < 1e-4 && Math.Abs(l.From.Y) < 1e-4);
        Assert.True(range, "the slider's range, from 1 m behind the anchor to 2 m ahead along X");
        bool link = rig.Debug.Lines.ToArray().Any(l => Math.Abs(l.To.Y - 5) < 1e-4 || Math.Abs(l.From.Y - 5) < 1e-4);
        Assert.True(link, "the line to the connected entity");
    }
}
