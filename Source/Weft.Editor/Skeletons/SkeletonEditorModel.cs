using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Editor.Inspector;

namespace Weft.Editor.Skeletons;

/// <summary>
/// A skeleton (<c>.wskl</c>) that is being edited: what each joint is in a person, the sockets, the masks, and which of them are selected. An edit is written to the file at once, or when a drag ends (<see cref="AssetFileModel"/>),
/// so that the scene and a game that runs follow it. No ImGui.
/// </summary>
public sealed class SkeletonEditorModel : AssetFileModel
{
    private string? _joint;
    private string? _socket;
    private string? _mask;
    private float[]? _weights;

    /// <summary>Reads the skeleton at <paramref name="path"/> of <paramref name="project"/>.</summary>
    public SkeletonEditorModel(EditorProject project, string path)
        : base(project, path)
    {
        Reload();
    }

    /// <summary>The skeleton, or null when <see cref="AssetFileModel.LoadProblem"/> says why there is none.</summary>
    public SkeletonAsset? Skeleton { get; private set; }

    /// <summary>The index of the selected joint, or -1.</summary>
    public int Joint => _joint is null ? -1 : Skeleton?.FindJoint(_joint) ?? -1;

    /// <summary>The selected socket, or null.</summary>
    public ImportSocket? Socket => _socket is null ? null : Skeleton?.Sockets.FirstOrDefault(s => s.Name == _socket);

    /// <summary>The mask that is shown and edited, or null.</summary>
    public SkeletonMask? Mask => _mask is null ? null : Skeleton?.Masks.FirstOrDefault(m => m.Name == _mask);

    /// <summary>How much of each joint is in <see cref="Mask"/>; null when none is selected.</summary>
    public IReadOnlyList<float>? Weights => Mask is { } mask ? _weights ??= Skeleton!.WeightsOf(mask) : null;

    /// <inheritdoc/>
    protected override void Read(VirtualFileSystem files, AssetDatabase assets) => Take(SkeletonAsset.Load(files, Path));

    /// <inheritdoc/>
    protected override void Forget()
    {
        Skeleton = null;
        _weights = null;
    }

    /// <inheritdoc/>
    protected override string ToText() => Skeleton!.ToXml();

    private void Take(SkeletonAsset skeleton)
    {
        Skeleton = skeleton;
        _weights = null;
    }

    // ---- What is selected --------------------------------------------------------------------------------------------------------------

    /// <summary>Selects a joint, by its index, or nothing for -1. The socket that was selected is not any more.</summary>
    public void SelectJoint(int joint)
    {
        _joint = Skeleton is { } skeleton && (uint)joint < (uint)skeleton.Joints.Count ? skeleton.Joints[joint].Name : null;
        _socket = null;
    }

    /// <summary>Selects a socket, with the joint it is on.</summary>
    public void SelectSocket(string name)
    {
        _socket = name;
        _joint = Socket is { Node.Length: > 0 } socket ? socket.Node : null;
    }

    /// <summary>Shows a mask, or none for null.</summary>
    public void SelectMask(string? name)
    {
        _mask = name;
        _weights = null;
    }

    // ---- Edits -------------------------------------------------------------------------------------------------------------------------

    // The rules of the format are those of its reader: what it would refuse is not written.
    private bool Edit(Func<SkeletonAsset, SkeletonAsset> change)
    {
        if (!CanEdit() || Skeleton is not { } before)
        {
            return false;
        }

        SkeletonAsset after = change(before);
        try
        {
            _ = SkeletonAsset.Parse(after.ToXml(), VfsPath.FileName(Path));
        }
        catch (ContentException e)
        {
            SaveProblem = e.Message;
            return false;
        }

        if (after.ToXml() == before.ToXml())
        {
            return true;
        }

        Take(after);
        EditApplied();
        return true;
    }

    private bool Refuse(string why)
    {
        SaveProblem = why;
        return false;
    }

    /// <summary>Says what the selected joint is in a person, or nothing for null. A joint that was that is nothing then.</summary>
    public bool SetRole(HumanoidRole? role) => Joint is >= 0 and int joint && Edit(s => s.WithRole(joint, role));

    /// <summary>Finds what the joints are in a person from their names and their places, in place of what they are said to be. False, with a problem, when the skeleton does not look like a person's.</summary>
    public bool GuessRoles()
    {
        if (Skeleton?.GuessRoles() is not { } map)
        {
            return false;
        }

        return map.Count == 0 ? Refuse("None of the joints has a name or a place that tells what it is in a person. Say it for each joint.") : Edit(s => s.WithRoles(map));
    }

    /// <summary>Says of every joint that it is nothing in a person.</summary>
    public bool ClearRoles() => Edit(s => s.WithRoles(HumanoidMap.None));

    /// <summary>Makes a socket on the selected joint (on the model itself without one) and selects it.</summary>
    public bool AddSocket()
    {
        if (Skeleton is not { } skeleton)
        {
            return false;
        }

        string name = Free("Socket", [.. skeleton.Sockets.Select(s => s.Name)]);
        string joint = Joint >= 0 ? skeleton.Joints[Joint].Name : "";
        if (!Edit(s => s with { Sockets = [.. s.Sockets, new ImportSocket(name, joint, Vector3.Zero, Quaternion.Identity)] }))
        {
            return false;
        }

        SelectSocket(name);
        return true;
    }

    /// <summary>Changes the selected socket. It keeps the selection under another name.</summary>
    public bool SetSocket(ImportSocket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (Socket is not { } old)
        {
            return false;
        }

        if (socket.Name != old.Name && NameProblem(socket.Name, Skeleton!.Sockets.Select(s => s.Name), "socket") is { } problem)
        {
            return Refuse(problem);
        }

        if (!Edit(s => s with { Sockets = [.. s.Sockets.Select(o => o.Name == old.Name ? socket : o)] }))
        {
            return false;
        }

        SelectSocket(socket.Name);
        return true;
    }

    /// <summary>Takes the selected socket out.</summary>
    public bool RemoveSocket() => Socket is { } socket && Edit(s => s with { Sockets = [.. s.Sockets.Where(o => o.Name != socket.Name)] });

    /// <summary>Makes a mask with nothing in it and shows it.</summary>
    public bool AddMask()
    {
        if (Skeleton is not { } skeleton)
        {
            return false;
        }

        string name = Free("Mask", [.. skeleton.Masks.Select(m => m.Name)]);
        if (!Edit(s => s with { Masks = [.. s.Masks, new SkeletonMask(name, [])] }))
        {
            return false;
        }

        SelectMask(name);
        return true;
    }

    /// <summary>Gives the mask that is shown another name.</summary>
    public bool RenameMask(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Mask is not { } mask)
        {
            return false;
        }

        if (name != mask.Name && NameProblem(name, Skeleton!.Masks.Select(m => m.Name), "mask") is { } problem)
        {
            return Refuse(problem);
        }

        if (!Edit(s => s with { Masks = [.. s.Masks.Select(m => m.Name == mask.Name ? m with { Name = name } : m)] }))
        {
            return false;
        }

        SelectMask(name);
        return true;
    }

    /// <summary>Takes the mask that is shown out.</summary>
    public bool RemoveMask() => Mask is { } mask && Edit(s => s with { Masks = [.. s.Masks.Where(m => m.Name != mask.Name)] });

    /// <summary>Puts <paramref name="weight"/> of a joint in the mask that is shown, with everything that hangs from it when <paramref name="below"/> is true.</summary>
    public bool SetWeight(int joint, float weight, bool below) =>
        Mask is { } mask && (uint)joint < (uint)Skeleton!.Joints.Count && Edit(s => s with { Masks = [.. s.Masks.Select(m => m.Name == mask.Name ? s.WithWeight(m, joint, weight, below) : m)] });

    /// <summary>Has the selected joint go by <paramref name="source"/>: it follows it, or for a joint that is called a twist joint takes half of its turn (back, when it hangs from it).</summary>
    public bool AddConstraint(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Joint is not (>= 0 and int joint) || Skeleton is not { } skeleton)
        {
            return false;
        }

        string name = skeleton.Joints[joint].Name;
        bool twists = name.Contains("twist", StringComparison.OrdinalIgnoreCase);
        float share = skeleton.FindJoint(source) is >= 0 and int by && skeleton.Below(by).Contains(joint) ? -0.5f : 0.5f;
        return Edit(s => s with { Constraints = [.. s.Constraints, twists ? new SkeletonConstraint(name, SkeletonConstraintKind.Twist, source, share) : new SkeletonConstraint(name, SkeletonConstraintKind.Follow, source)] });
    }

    /// <summary>Changes the constraint number <paramref name="index"/> of the skeleton. A weight that its kind cannot have becomes the nearest it can.</summary>
    public bool SetConstraint(int index, SkeletonConstraint constraint)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        constraint = constraint with { Weight = Math.Clamp(constraint.Weight, SkeletonConstraint.LeastWeight(constraint.Kind), 1f) };
        return Edit(s => s with { Constraints = [.. s.Constraints.Select((c, i) => i == index ? constraint : c)] });
    }

    /// <summary>Takes the constraint number <paramref name="index"/> out.</summary>
    public bool RemoveConstraint(int index) => Edit(s => s with { Constraints = [.. s.Constraints.Where((_, i) => i != index)] });

    /// <summary>Has the selected joint swing, with what hangs from it. On a joint that swings with one above it already, the spring begins as that one is.</summary>
    public bool AddSpring()
    {
        if (Joint is not (>= 0 and int joint) || Skeleton is not { } skeleton)
        {
            return false;
        }

        string name = skeleton.Joints[joint].Name;
        return Edit(s => s with { Springs = [.. s.Springs, s.SpringOver(joint) is { } above ? above with { Joint = name, Tip = Vector3.Zero } : new SkeletonSpring(name)] });
    }

    /// <summary>Changes the spring that is on the same joint as <paramref name="spring"/>.</summary>
    public bool SetSpring(SkeletonSpring spring)
    {
        ArgumentNullException.ThrowIfNull(spring);
        return Edit(s => s with { Springs = [.. s.Springs.Select(old => old.Joint == spring.Joint ? spring : old)] });
    }

    /// <summary>Takes the spring on the joint <paramref name="joint"/> out.</summary>
    public bool RemoveSpring(string joint) => Edit(s => s with { Springs = [.. s.Springs.Where(old => old.Joint != joint)] });

    /// <summary>Puts a sphere on the selected joint that stops what swings, as large as the head of a body of that size.</summary>
    public bool AddCollider()
    {
        if (Joint is not (>= 0 and int joint) || Skeleton is not { } skeleton)
        {
            return false;
        }

        JointPlace[] places = PlacesOf(skeleton, null, []);
        Vector3 min = places.Aggregate(places[0].Position, (least, place) => Vector3.Min(least, place.Position));
        Vector3 max = places.Aggregate(places[0].Position, (most, place) => Vector3.Max(most, place.Position));
        float radius = Vector3.Distance(min, max) is > 0f and var size ? MathF.Round(size * 0.05f, 3) : 0.1f;
        return Edit(s => s with { Colliders = [.. s.Colliders, new SkeletonCollider(s.Joints[joint].Name, radius)] });
    }

    /// <summary>Changes the collider number <paramref name="index"/> of the skeleton.</summary>
    public bool SetCollider(int index, SkeletonCollider collider)
    {
        ArgumentNullException.ThrowIfNull(collider);
        return Edit(s => s with { Colliders = [.. s.Colliders.Select((c, i) => i == index ? collider : c)] });
    }

    /// <summary>Takes the collider number <paramref name="index"/> out.</summary>
    public bool RemoveCollider(int index) => Edit(s => s with { Colliders = [.. s.Colliders.Where((_, i) => i != index)] });

    /// <summary>Takes the joints and the reference pose of a model (<see cref="SkeletonAsset.WithJointsOf"/>).</summary>
    public bool TakeJoints(SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        try
        {
            return Edit(s => s.WithJointsOf(skin));
        }
        catch (ContentException e)
        {
            return Refuse(e.Message);
        }
    }

    private static string? NameProblem(string name, IEnumerable<string> taken, string what) =>
        name.Trim().Length == 0 ? $"A {what} has to have a name."
        : name != name.Trim() ? $"The name of a {what} cannot begin or end with a space."
        : taken.Contains(name) ? $"There is a {what} called '{name}' already."
        : null;

    private static string Free(string name, HashSet<string> taken)
    {
        string free = name;
        for (int i = 2; taken.Contains(free); i++)
        {
            free = $"{name} {i}";
        }

        return free;
    }

    /// <summary>
    /// Where each joint of <paramref name="skeleton"/> is in the space of the model: where the body has the joint of the same name in <paramref name="pose"/>, else where the reference pose puts it under the joint it hangs from.
    /// </summary>
    /// <param name="skeleton">The skeleton.</param>
    /// <param name="skin">That of the body, or null for none.</param>
    /// <param name="pose">The matrices of the joints of <paramref name="skin"/>; empty for none.</param>
    public static JointPlace[] PlacesOf(SkeletonAsset skeleton, SkinData? skin, ReadOnlySpan<Matrix4x4> pose)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var places = new JointPlace[skeleton.Joints.Count];
        for (int i = 0; i < places.Length; i++)
        {
            ReferenceJoint joint = skeleton.Joints[i];
            int on = pose.IsEmpty ? -1 : skin?.FindJoint(joint.Name) ?? -1;
            places[i] = on >= 0 ? JointPlace.Of(pose[on]) with { Scale = Vector3.One }
                : joint.Parent < 0 ? new JointPlace(joint.Position, joint.Rotation, Vector3.One)
                : Under(places[joint.Parent], joint.Position, joint.Rotation);
        }

        return places;
    }

    /// <summary>Where <paramref name="socket"/> is when the joints of <paramref name="skeleton"/> are at <paramref name="joints"/> (<see cref="PlacesOf"/>).</summary>
    public static JointPlace PlaceOf(SkeletonAsset skeleton, IReadOnlyList<JointPlace> joints, ImportSocket socket)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(joints);
        ArgumentNullException.ThrowIfNull(socket);
        int joint = socket.Node.Length == 0 ? -1 : skeleton.FindJoint(socket.Node);
        return joint < 0 ? new JointPlace(socket.Position, socket.Rotation, Vector3.One) : Under(joints[joint], socket.Position, socket.Rotation);
    }

    private static JointPlace Under(JointPlace parent, Vector3 position, Quaternion rotation) =>
        new(parent.Position + Vector3.Transform(position, parent.Rotation), Quaternion.Normalize(parent.Rotation * rotation), Vector3.One);
}
