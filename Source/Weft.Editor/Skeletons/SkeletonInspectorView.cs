using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;

namespace Weft.Editor.Skeletons;

/// <summary>Draws what is edited beside the 3D view of a skeleton: the selected joint or socket, the mask that is shown, and whether the skeleton is a person's. It draws through <see cref="IInspectorUi"/>, so that a test drives it.</summary>
public sealed class SkeletonInspectorView
{
    private const string Nothing = "Nothing in particular";
    private const string NoMask = "None";

    private static readonly SkeletonConstraintKind[] s_kinds = Enum.GetValues<SkeletonConstraintKind>();
    private static readonly string[] s_kindNames = [.. s_kinds.Select(NameOf)];
    private static readonly HumanoidRole[] s_roles = [.. Enumerable.Range(0, HumanoidRoles.Count).Select(i => (HumanoidRole)i)];
    private static readonly string[] s_roleNames = [Nothing, .. s_roles.Select(role => FieldLabels.Humanize(role.ToString()))];

    private (string Field, string Text)? _typed; // a name that is being typed: it is given when that ends, not letter by letter
    private bool _below = true;

    /// <summary>Whether the button that shakes the model was pressed in this frame.</summary>
    public bool Shake { get; private set; }

    /// <summary>What a person reads for a role.</summary>
    public static string NameOf(HumanoidRole role) => s_roleNames[(int)role + 1];

    /// <summary>What a person reads for a kind of constraint.</summary>
    public static string NameOf(SkeletonConstraintKind kind) => FieldLabels.Humanize(kind.ToString());

    /// <summary>Draws the sections. <paramref name="bodySockets"/> are those the model that is seen was imported with, and <paramref name="body"/> its name.</summary>
    public void Draw(IInspectorUi ui, SkeletonEditorModel model, IReadOnlyList<ImportSocket> bodySockets, string? body)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(bodySockets);
        Shake = false;
        if (model.Skeleton is not { } skeleton)
        {
            return;
        }

        if (model.SaveProblem is { } problem)
        {
            ui.ErrorText(problem);
        }

        ui.BeginDisabled(model.ReadOnly);
        if (model.Socket is { } socket)
        {
            DrawSocket(ui, model, skeleton, socket);
            if (body is not null && bodySockets.Any(own => own.Name == socket.Name))
            {
                ui.ErrorText($"{body} has a socket '{socket.Name}' of its own, in its import settings (.wimp), and uses that one.");
            }
        }
        else
        {
            DrawJoint(ui, model, skeleton);
            DrawConstraints(ui, model, skeleton);
            DrawSpring(ui, model, skeleton);
            DrawColliders(ui, model, skeleton);
        }

        DrawMask(ui, model, skeleton);
        DrawPerson(ui, model, skeleton);
        ui.EndDisabled();
    }

    private static void DrawJoint(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        ui.Heading("Joint");
        if (model.Joint < 0)
        {
            ui.Text("Click a joint, in the picture or in the list.");
            if (ui.Button("Add a socket", IconId.New))
            {
                _ = model.AddSocket();
            }

            return;
        }

        ReferenceJoint joint = skeleton.Joints[model.Joint];
        ui.Text(joint.Name);
        ui.Text(joint.Parent < 0 ? "A root" : $"Hangs from {skeleton.Joints[joint.Parent].Name}");
        int selected = joint.Role is { } role ? (int)role + 1 : 0;
        int picked = ui.Combo("In a person", s_roleNames[selected], s_roleNames, selected);
        ui.Tooltip("What the joint is in a person, whatever its name is. It is what lets a motion that was made for one skeleton play on another.");
        if (picked >= 0 && picked != selected)
        {
            _ = model.SetRole(picked == 0 ? null : s_roles[picked - 1]);
        }

        if (ui.Button("Add a socket", IconId.New))
        {
            _ = model.AddSocket();
        }

        ui.Tooltip("A named place on this joint that things hang from: a palm, a holster.");
    }

    private static void DrawConstraints(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        if (model.Joint < 0)
        {
            return;
        }

        ui.Heading("Constraints");
        string joint = skeleton.Joints[model.Joint].Name;
        var hangs = skeleton.Below(model.Joint).ToHashSet();
        ListedName[] sources = [.. skeleton.Joints.Index().Where(j => !hangs.Contains(j.Index)).Select(j => new ListedName(j.Item.Name, DepthOf(skeleton, j.Index), j.Item.Role is { } role ? NameOf(role) : null))];
        for (int i = 0; i < skeleton.Constraints.Count; i++)
        {
            SkeletonConstraint constraint = skeleton.Constraints[i];
            if (constraint.Joint != joint)
            {
                continue;
            }

            ui.PushId($"constraint {i}");
            int index = i;
            int kind = Array.IndexOf(s_kinds, constraint.Kind);
            int picked = ui.Combo("Does", s_kindNames[kind], s_kindNames, kind);
            ui.Tooltip(constraint.Kind switch
            {
                SkeletonConstraintKind.Twist => "Takes a share of the turn of the other joint about the bone they are on: for the twist joints of an arm or a leg.",
                SkeletonConstraintKind.Follow => "Moves and turns along with the other joint, as if it hung from it.",
                SkeletonConstraintKind.FollowRotation => "Turns as far as the other joint does, and stays in its place.",
                SkeletonConstraintKind.FollowPosition => "Moves along with the other joint, and is turned as the animation has it.",
                _ => "Keeps the side pointed at the other joint that points at it at rest: for the halves of a piston.",
            });
            if (picked >= 0 && picked != kind)
            {
                _ = model.SetConstraint(index, constraint with { Kind = s_kinds[picked] });
            }

            AssetFieldResult result = ui.NameReference("Source", new AssetFieldView(constraint.Source, null, Broken: false, Mixed: false, CanShow: false), "Joints", sources);
            ui.Tooltip("The joint that it goes by.");
            if (result is { Action: AssetFieldAction.Pick, Path: { } source })
            {
                _ = model.SetConstraint(index, constraint with { Source = source });
            }

            bool twists = constraint.Kind == SkeletonConstraintKind.Twist;
            Span<double> weight = [constraint.Weight];
            bool changed = ui.Drag(twists ? "Share" : "Weight", weight, 0.01, SkeletonConstraint.LeastWeight(constraint.Kind), 1, "%.2f", mixed: false);
            float to = (float)weight[0];
            Gesture(ui, model, changed, () => _ = model.SetConstraint(index, constraint with { Weight = to }));
            ui.Tooltip(twists ? "How much of the turn: 0.5 is half of it, and -1 takes all of it back, for a joint that hangs from the one that turns." : "0 leaves the joint as it is animated, 1 has the constraint alone say where it is.");
            if (ui.Button("Remove the constraint", IconId.Delete) || result.Action == AssetFieldAction.Clear)
            {
                _ = model.RemoveConstraint(index);
                ui.PopId();
                return; // the others have other numbers now
            }

            ui.PopId();
        }

        ui.BeginDisabled(sources.Length == 0);
        AssetFieldResult added = ui.NameReference("Go by", new AssetFieldView(AssetFieldView.NoneText, null, Broken: false, Mixed: false, CanShow: false, Placeholder: "Choose a joint"), "Joints", sources);
        ui.Tooltip("Has this joint be moved by another one, on every character with this skeleton: a twist joint by the hand, a helper by the knee.");
        ui.EndDisabled();
        if (added is { Action: AssetFieldAction.Pick, Path: { } by })
        {
            _ = model.AddConstraint(by);
        }
    }

    private void DrawSpring(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        if (model.Joint < 0)
        {
            return;
        }

        ui.Heading("Swing");
        string joint = skeleton.Joints[model.Joint].Name;
        SkeletonSpring? spring = skeleton.SpringOver(model.Joint);
        if (spring is null || spring.Joint != joint)
        {
            if (spring is not null)
            {
                ui.Text($"Swings with {spring.Joint}.");
                ShakeButton(ui);
            }

            if (ui.Button(spring is null ? "Have it swing" : "Swing another way from here", IconId.New))
            {
                _ = model.AddSpring();
            }

            ui.Tooltip("The joint swings with all that hangs from it when the body moves, on every character with this skeleton: a ponytail, a tail, an antenna.");
            return;
        }

        ui.PushId("spring");
        Number(ui, model, "Frequency", spring.Frequency, 0.05, SkeletonSpring.LeastFrequency, double.NaN, "%.2f", to => _ = model.SetSpring(spring with { Frequency = to }));
        ui.Tooltip("How many times it swings in a second: 1 or 2 for long, heavy hair, 10 for a stiff antenna.");
        Number(ui, model, "Damping", spring.Damping, 0.01, 0, double.NaN, "%.2f", to => _ = model.SetSpring(spring with { Damping = to }));
        ui.Tooltip("How soon it comes to rest: 0 swings on and on, 1 goes back without swinging.");
        Number(ui, model, "Gravity", spring.Gravity, 0.01, double.NaN, double.NaN, "%.2f", to => _ = model.SetSpring(spring with { Gravity = to }));
        ui.Tooltip("How much of its weight it feels when the body leans. Upright, it hangs as it was made.");
        Number(ui, model, "Limit", spring.LimitDegrees, 0.5, 0, 180, "%.0f", to => _ = model.SetSpring(spring with { LimitDegrees = to }));
        ui.Tooltip("How far each joint turns from the animation at most, in degrees. 0 is no limit.");
        Number(ui, model, "Thickness", spring.Radius, 0.001, 0, double.NaN, "%.3f", to => _ = model.SetSpring(spring with { Radius = to }));
        ui.Tooltip("The radius it has for the colliders, in metres.");
        Place(ui, model, "Tip", spring.Tip, to => _ = model.SetSpring(spring with { Tip = to }));
        ui.Tooltip("Where the last joint ends, in metres along its axes. With zeros, it goes on as the bone before it does; a single joint needs one when nothing hangs from it.");
        ShakeButton(ui);
        ui.SameLine();
        if (ui.Button("Stop swinging", IconId.Delete))
        {
            _ = model.RemoveSpring(joint);
        }

        ui.PopId();
    }

    private void ShakeButton(IInspectorUi ui)
    {
        Shake |= ui.Button("Shake", IconId.Refresh);
        ui.Tooltip("Moves the model to and fro, to see how it swings.");
    }

    private static void DrawColliders(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        if (model.Joint < 0)
        {
            return;
        }

        ui.Heading("Colliders");
        string joint = skeleton.Joints[model.Joint].Name;
        bool any = false;
        for (int i = 0; i < skeleton.Colliders.Count; i++)
        {
            SkeletonCollider collider = skeleton.Colliders[i];
            if (collider.Joint != joint)
            {
                continue;
            }

            any = true;
            ui.PushId($"collider {i}");
            int index = i;
            Number(ui, model, "Radius", collider.Radius, 0.002, 0, double.NaN, "%.3f", to => _ = model.SetCollider(index, collider with { Radius = to }));
            Place(ui, model, "Position", collider.Position, to => _ = model.SetCollider(index, collider with { Position = to }));
            ui.Tooltip("Its middle, or that of one end of a capsule, in metres along the axes of the joint.");
            bool capsule = collider.End is not null;
            if (ui.Toggle("Capsule", ref capsule, mixed: false))
            {
                // To the next joint: what it is mostly for is a neck, an arm, a back.
                Vector3 next = skeleton.Joints.FirstOrDefault(j => j.Parent == model.Joint)?.Position ?? collider.Position + (Vector3.UnitY * collider.Radius * 2f);
                _ = model.SetCollider(index, collider with { End = capsule ? next : null });
            }

            ui.Tooltip("Goes on to another end: for a neck, an arm, a back.");
            if (collider.End is { } end)
            {
                Place(ui, model, "End", end, to => _ = model.SetCollider(index, collider with { End = to }));
                ui.Tooltip("The middle of the other end, in metres along the axes of the joint.");
            }

            if (ui.Button("Remove the collider", IconId.Delete))
            {
                _ = model.RemoveCollider(index);
                ui.PopId();
                return; // the others have other numbers now
            }

            ui.PopId();
        }

        if (any && skeleton.SpringOver(model.Joint) is not null)
        {
            ui.ErrorText("This joint swings itself: its colliders stop nothing.");
        }

        if (ui.Button("Add a collider", IconId.New))
        {
            _ = model.AddCollider();
        }

        ui.Tooltip("What swings does not go through it: a sphere on the head for the hair, a capsule along the back for a cape.");
    }

    private static void Number(IInspectorUi ui, SkeletonEditorModel model, string label, float now, double speed, double min, double max, string format, Action<float> set)
    {
        Span<double> value = [now];
        bool changed = ui.Drag(label, value, speed, min, max, format, mixed: false);
        float to = (float)value[0];
        Gesture(ui, model, changed, () => set(to));
    }

    private static void Place(IInspectorUi ui, SkeletonEditorModel model, string label, Vector3 now, Action<Vector3> set)
    {
        Span<double> value = [now.X, now.Y, now.Z];
        bool changed = ui.Drag(label, value, 0.002, double.NaN, double.NaN, "%.3f", mixed: false);
        var to = new Vector3((float)value[0], (float)value[1], (float)value[2]);
        Gesture(ui, model, changed, () => set(to));
    }

    private void DrawSocket(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton, ImportSocket socket)
    {
        ui.Heading("Socket");
        ui.PushId("socket");
        Name(ui, "socket", socket.Name, name => _ = model.SetSocket(socket with { Name = name }));
        ui.Tooltip("What an Attachment and a script call it. What is attached to it by its old name is not changed.");

        AssetFieldView joint = socket.Node.Length == 0
            ? new AssetFieldView(AssetFieldView.NoneText, null, Broken: false, Mixed: false, CanShow: false, Placeholder: "The model itself")
            : new AssetFieldView(socket.Node, null, Broken: false, Mixed: false, CanShow: false);
        AssetFieldResult result = ui.NameReference("Joint", in joint, "Joints", [.. skeleton.Joints.Select((j, i) => new ListedName(j.Name, DepthOf(skeleton, i), j.Role is { } role ? NameOf(role) : null))]);
        switch (result.Action)
        {
            case AssetFieldAction.Pick when result.Path is { } name:
                _ = model.SetSocket(socket with { Node = name });
                break;
            case AssetFieldAction.Clear:
                _ = model.SetSocket(socket with { Node = "" });
                break;
            default:
                break;
        }

        Place(ui, model, "Position", socket.Position, at => _ = model.SetSocket(socket with { Position = at }));
        ui.Tooltip("In metres, along the axes of the joint.");
        Span<double> angles = FieldCodec.AnglesOf(socket.Rotation);
        bool turned = ui.Drag("Rotation", angles, 0.5, double.NaN, double.NaN, "%.1f", mixed: false);
        Quaternion turn = FieldCodec.FromAngles(angles);
        Gesture(ui, model, turned, () => _ = model.SetSocket(socket with { Rotation = turn }));
        ui.Tooltip("Pitch, yaw and roll in degrees, from the axes of the joint.");
        if (ui.Button("Remove the socket", IconId.Delete))
        {
            _ = model.RemoveSocket();
        }

        ui.PopId();
    }

    private void DrawMask(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        ui.Heading("Masks");
        ui.PushId("mask");
        string[] names = [NoMask, .. skeleton.Masks.Select(m => m.Name)];
        int selected = model.Mask is { } shown ? Array.IndexOf(names, shown.Name, 1) : 0;
        int picked = ui.Combo("Shown", names[selected], names, selected);
        ui.Tooltip("A mask is a part of the body with a name: the joints that a clip moves when it plays on that part only. The one that is shown colours the skeleton, and the boxes in the list put joints in it.");
        if (picked >= 0 && picked != selected)
        {
            model.SelectMask(picked == 0 ? null : names[picked]);
        }

        if (ui.Button("New mask", IconId.New))
        {
            _ = model.AddMask();
        }

        if (model.Mask is not { } mask)
        {
            ui.PopId();
            return;
        }

        ui.SameLine();
        if (ui.Button("Remove", IconId.Delete))
        {
            _ = model.RemoveMask();
            ui.PopId();
            return;
        }

        Name(ui, "mask", mask.Name, name => _ = model.RenameMask(name));
        if (model.Joint >= 0 && model.Weights is { } weights)
        {
            int joint = model.Joint;
            Span<double> weight = [weights[joint]];
            bool changed = ui.Drag("Weight", weight, 0.01, 0, 1, "%.2f", mixed: false);
            float to = (float)weight[0];
            Gesture(ui, model, changed, () => _ = model.SetWeight(joint, to, _below));
            ui.Tooltip($"How much of {skeleton.Joints[joint].Name} is in the mask: 0 is nothing, 1 all of it.");
        }

        _ = ui.Toggle("With children", ref _below, mixed: false);
        ui.Tooltip("Whether a change is for the joint and all the joints below it, or for the joint alone.");
        ui.PopId();
    }

    /// <summary>Whether a change of a weight is for everything that hangs from the joint too.</summary>
    public bool WithBelow => _below;

    private static void DrawPerson(IInspectorUi ui, SkeletonEditorModel model, SkeletonAsset skeleton)
    {
        ui.Heading("Person");
        HumanoidMap map = skeleton.Humanoid;
        IReadOnlyList<HumanoidRole> missing = skeleton.MissingRoles();
        ui.Text(map.Count == 0 ? "This skeleton is not a person's: no joint says what it is in one."
            : missing.Count == 0 ? $"This skeleton is a person's: {map.Count} of its joints say what they are in one."
            : $"Not a person's yet: no joint is {string.Join(", ", missing.Select(NameOf))}.");
        if (ui.Button("Find by name", IconId.Search))
        {
            _ = model.GuessRoles();
        }

        ui.Tooltip("Finds what the joints are in a person from their names and their places, in place of what they say now.");
        ui.SameLine();
        ui.BeginDisabled(map.Count == 0);
        if (ui.Button("Clear", IconId.Undo))
        {
            _ = model.ClearRoles();
        }

        ui.EndDisabled();
    }

    // A name is given when it is typed to its end: letter by letter, it would be the name of others on its way.
    private void Name(IInspectorUi ui, string field, string now, Action<string> give)
    {
        string text = _typed is { } typed && typed.Field == field ? typed.Text : now;
        bool changed = ui.TextInput("Name", ref text, multiline: false);
        if (changed)
        {
            _typed = (field, text);
        }

        if (_typed is { } done && done.Field == field && (ui.ItemDeactivatedAfterEdit || !ui.ItemActive))
        {
            _typed = null;
            if (done.Text != now)
            {
                give(done.Text);
            }
        }
    }

    private static void Gesture(IInspectorUi ui, SkeletonEditorModel model, bool changed, Action edit)
    {
        if (changed)
        {
            model.Preview(edit);
        }

        if (ui.ItemDeactivatedAfterEdit || (changed && !ui.ItemActive))
        {
            model.Commit();
        }
    }

    internal static int DepthOf(SkeletonAsset skeleton, int joint)
    {
        int depth = 0;
        for (int up = skeleton.Joints[joint].Parent; up >= 0; up = skeleton.Joints[up].Parent)
        {
            depth++;
        }

        return depth;
    }
}
