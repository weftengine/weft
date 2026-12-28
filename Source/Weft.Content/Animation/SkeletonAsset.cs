using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Xml;
using Weft.Core.Assets;

namespace Weft.Content.Animation;

/// <summary>A joint of a <see cref="SkeletonAsset"/>.</summary>
/// <param name="Name">Its name, which is that of the joint in the models.</param>
/// <param name="Parent">The index of the joint it hangs from, lower than its own; -1 for a root.</param>
/// <param name="Position">Where it is in the reference pose, in metres along the axes of its parent (of the model, for a root).</param>
/// <param name="Rotation">How it is turned in the reference pose, relative to its parent.</param>
/// <param name="Role">What it is in a person, or null.</param>
public sealed record ReferenceJoint(string Name, int Parent, Vector3 Position, Quaternion Rotation, HumanoidRole? Role = null);

/// <summary>A line of a <see cref="SkeletonMask"/>.</summary>
/// <param name="Joint">The joint it is about.</param>
/// <param name="Weight">How much of the joint is in the mask, 0 to 1.</param>
/// <param name="Below">Whether everything that hangs from the joint is meant too.</param>
public sealed record SkeletonMaskPart(string Joint, float Weight = 1f, bool Below = true);

/// <summary>A part of the body, by name (<c>UpperBody</c>): the joints that are in it, and how much of each.</summary>
/// <param name="Name">The name, unique in the skeleton.</param>
/// <param name="Parts">The lines, in order: a later one changes what an earlier one says about the same joint. A joint that none is about is not in the mask.</param>
public sealed record SkeletonMask(string Name, IReadOnlyList<SkeletonMaskPart> Parts);

/// <summary>
/// A skeleton document (<c>.wskl</c>): the joints that several models have in common, by name, with the pose they are in when nothing moves them (the reference pose), what each is in a person
/// (<see cref="Humanoid"/>), the sockets that things hang from, the masks that name a part of the body, the constraints by which a joint is moved by another, and the springs and colliders of what swings. <see cref="FromSkin"/> makes one from the skeleton of a model.
/// <para>
/// The reference pose is in metres and has no scales: what the units and the axes of the tool that a model was made in left in its skeleton (an armature scaled by 0.01) is taken out, so that models of the same character from two tools
/// have the same skeleton. Read with <see cref="Parse(ReadOnlySpan{byte}, string)"/> or <see cref="Load"/>, which check the document against the embedded <c>Animation/skeleton.xsd</c> and the rules a schema cannot say, and refuse more
/// than <see cref="MaxBytes"/>.
/// </para>
/// </summary>
public sealed partial record SkeletonAsset
{
    /// <summary>The largest document read, in bytes.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    /// <summary>The most joints a skeleton has.</summary>
    public const int MaxJoints = 4096;

    /// <summary>The most characters that the name of a joint, a socket or a mask has.</summary>
    public const int MaxNameLength = 256;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(SkeletonAsset).Assembly.GetManifestResourceStream(AssetFormats.Skeleton.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of skeletons is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "skeleton.xsd");
        return set;
    });

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.Skeleton.Version;

    /// <summary>The joints, each after the one it hangs from.</summary>
    public required IReadOnlyList<ReferenceJoint> Joints { get; init; }

    /// <summary>The places that things hang from: <see cref="ImportSocket.Node"/> is a joint of the skeleton, or empty for the model itself.</summary>
    public IReadOnlyList<ImportSocket> Sockets { get; init; } = [];

    /// <summary>The parts of the body that have a name.</summary>
    public IReadOnlyList<SkeletonMask> Masks { get; init; } = [];

    /// <summary>The joints that are moved by others. Their order does not matter, but for those of one joint: a later one goes on from what an earlier one has done.</summary>
    public IReadOnlyList<SkeletonConstraint> Constraints { get; init; } = [];

    /// <summary>The joints that swing, with what hangs from them.</summary>
    public IReadOnlyList<SkeletonSpring> Springs { get; init; } = [];

    /// <summary>What does not let through what swings.</summary>
    public IReadOnlyList<SkeletonCollider> Colliders { get; init; } = [];

    /// <summary>Which joint of <see cref="Joints"/> is what in a person, from their <see cref="ReferenceJoint.Role"/>s.</summary>
    public HumanoidMap Humanoid => new(Joints.Index().Where(j => j.Item.Role is not null).Select(j => KeyValuePair.Create(j.Item.Role!.Value, j.Index)));

    /// <summary>The same for the joints of <paramref name="skin"/>, a model's that has this skeleton: they are found by their names.</summary>
    public HumanoidMap HumanoidOf(SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(skin);
        return new HumanoidMap(Joints.Where(static joint => joint.Role is not null).Select(joint => KeyValuePair.Create(joint.Role!.Value, skin.FindJoint(joint.Name))).Where(static found => found.Value >= 0));
    }

    /// <summary>The index in <see cref="Joints"/> of the joint named <paramref name="name"/>, or -1.</summary>
    public int FindJoint(string name)
    {
        for (int i = 0; i < Joints.Count; i++)
        {
            if (Joints[i].Name == name)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Where each joint is in the reference pose, in the space of the model.</summary>
    public JointPlace[] ReferencePlaces()
    {
        var places = new JointPlace[Joints.Count];
        for (int i = 0; i < places.Length; i++)
        {
            ReferenceJoint joint = Joints[i];
            places[i] = joint.Parent < 0
                ? new JointPlace(joint.Position, joint.Rotation, Vector3.One)
                : new JointPlace(
                    places[joint.Parent].Position + Vector3.Transform(joint.Position, places[joint.Parent].Rotation),
                    Quaternion.Normalize(places[joint.Parent].Rotation * joint.Rotation),
                    Vector3.One);
        }

        return places;
    }

    // ---- From a model -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The skeleton of a model: its joints in the pose they rest in, what they are in a person (<see cref="HumanoidMap.Guess"/>; none when the skeleton is no person's), <paramref name="sockets"/> and, for a person, the masks
    /// <c>UpperBody</c>, <c>LowerBody</c>, <c>LeftArm</c>, <c>RightArm</c> and <c>Head</c>.
    /// </summary>
    /// <param name="skin">The skin of the model.</param>
    /// <param name="sockets">The sockets of the model, or null. One on a node that is no joint is left out.</param>
    /// <exception cref="ContentException">The skin has no joints, more than <see cref="MaxJoints"/>, two of one name, or a name that a document cannot hold.</exception>
    public static SkeletonAsset FromSkin(SkinData skin, IReadOnlyList<ImportSocket>? sockets = null)
    {
        ArgumentNullException.ThrowIfNull(skin);
        SkeletonJoint[] joints = skin.Joints;
        if (joints.Length is 0 or > MaxJoints)
        {
            throw new ContentException(joints.Length == 0 ? "The model has no joints, so there is no skeleton to make." : $"The model has {joints.Length} joints: a skeleton has at most {MaxJoints}.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (SkeletonJoint joint in joints)
        {
            if (!names.Add(joint.Name))
            {
                throw new ContentException($"The model has two joints that are called '{joint.Name}': a skeleton tells its joints apart by their names. Give one of them another name in the tool the model was made in.");
            }

            if (NameProblem(joint.Name) is { } problem)
            {
                throw new ContentException($"The joint '{joint.Name}' {problem}: a skeleton cannot name it.");
            }
        }

        // Parents first, and otherwise in the order of the model.
        var order = new List<int>(joints.Length);
        var index = new int[joints.Length];
        Array.Fill(index, -1);
        while (order.Count < joints.Length)
        {
            int before = order.Count;
            for (int i = 0; i < joints.Length; i++)
            {
                int parent = joints[i].ParentIndex;
                if (index[i] < 0 && ((uint)parent >= (uint)joints.Length || index[parent] >= 0))
                {
                    index[i] = order.Count;
                    order.Add(i);
                }
            }

            if (order.Count == before)
            {
                throw new ContentException("The joints of the model hang from each other in a circle.");
            }
        }

        HumanoidMap person = HumanoidMap.Guess(skin);
        person = person.IsHumanoid ? person : HumanoidMap.None;
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        var made = new ReferenceJoint[joints.Length];
        for (int i = 0; i < made.Length; i++)
        {
            int joint = order[i];
            int parent = joints[joint].ParentIndex;
            var place = JointPlace.Of(rest[joint]);
            (Vector3 position, Quaternion rotation) = (place.Position, place.Rotation);
            if ((uint)parent < (uint)joints.Length)
            {
                var above = JointPlace.Of(rest[parent]);
                var back = Quaternion.Conjugate(above.Rotation);
                (position, rotation) = (Vector3.Transform(position - above.Position, back), Quaternion.Normalize(back * rotation));
            }

            made[i] = new ReferenceJoint(joints[joint].Name, (uint)parent < (uint)joints.Length ? index[parent] : -1, Rounded(position), Rounded(rotation), person.RoleOf(joint));
        }

        return new SkeletonAsset
        {
            Uid = AssetUid.New(),
            Joints = made,
            Sockets = [.. (sockets ?? []).Where(s => s.Node.Length == 0 || names.Contains(s.Node))],
            Masks = person.IsHumanoid ? MasksOf(person, skin) : [],
        };
    }

    // The parts of a person that a game animates by themselves.
    private static SkeletonMask[] MasksOf(HumanoidMap person, SkinData skin)
    {
        SkeletonMaskPart Part(params ReadOnlySpan<HumanoidRole> roles)
        {
            foreach (HumanoidRole role in roles)
            {
                if (person[role] >= 0)
                {
                    return new SkeletonMaskPart(skin.Joints[person[role]].Name);
                }
            }

            throw new InvalidOperationException("A humanoid has none of the joints it has to have.");
        }

        return
        [
            new("UpperBody", [Part(HumanoidRole.Spine)]),
            new("LowerBody", [Part(HumanoidRole.Hips), Part(HumanoidRole.Spine) with { Weight = 0f }]),
            new("LeftArm", [Part(HumanoidRole.LeftShoulder, HumanoidRole.LeftUpperArm)]),
            new("RightArm", [Part(HumanoidRole.RightShoulder, HumanoidRole.RightUpperArm)]),
            new("Head", [Part(HumanoidRole.Neck, HumanoidRole.Head)]),
        ];
    }

    // To a thousandth of a millimetre: a file that people read and compare has no use for the last bits of a float.
    private static Vector3 Rounded(Vector3 v) => new(Rounded(v.X), Rounded(v.Y), Rounded(v.Z));

    private static Quaternion Rounded(Quaternion q) => new(Rounded(q.X), Rounded(q.Y), Rounded(q.Z), Rounded(q.W));

    private static float Rounded(float value) => (float)Math.Round((double)value, 6) + 0f; // no minus zero

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the skeleton at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not a skeleton, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static SkeletonAsset Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        using Stream stream = files.OpenRead(path);
        if (stream.CanSeek && stream.Length > MaxBytes)
        {
            throw TooBig(path);
        }

        using var copy = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (copy.Length + read > MaxBytes)
            {
                throw TooBig(path);
            }

            copy.Write(chunk, 0, read);
        }

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path);
    }

    /// <summary>Reads the skeleton in <paramref name="text"/>; <paramref name="origin"/> names it in errors.</summary>
    /// <exception cref="ContentException">The text is too long, not a skeleton, or breaks a rule of the format.</exception>
    public static SkeletonAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length > MaxBytes ? throw TooBig(origin) : Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the skeleton in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not a skeleton, or break a rule of the format (the message says which and where).</exception>
    public static SkeletonAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Skeleton, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        var joints = new List<ReferenceJoint>();
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        var roles = new Dictionary<HumanoidRole, string>();
        var sockets = new List<ImportSocket>();
        var masks = new List<SkeletonMask>();
        var constraints = new List<SkeletonConstraint>();
        var springs = new List<SkeletonSpring>();
        var colliders = new List<SkeletonCollider>();
        foreach (XmlNode node in document.Root.Children)
        {
            string name = Name(node, "name", origin) ?? "";
            switch (node.Name)
            {
                case "Constraint":
                    constraints.Add(ConstraintOf(node));
                    break;
                case "Spring":
                    springs.Add(SpringOf(node));
                    break;
                case "Collider":
                    colliders.Add(new SkeletonCollider(Known(node, "collider"), Number(node, "radius", 0f), Position(node, origin), node.Attribute("end") is null ? null : Position(node, origin, "end")));
                    break;
                case "Joint":
                    int parent = -1;
                    if (Name(node, "parent", origin) is { } above && !byName.TryGetValue(above, out parent))
                    {
                        throw Wrong(node, origin, $"the joint '{name}' hangs from '{above}', which is not a joint above it in the file");
                    }

                    if (!byName.TryAdd(name, joints.Count))
                    {
                        throw Wrong(node, origin, $"there are two joints called '{name}'");
                    }

                    HumanoidRole? role = node.Attribute("role") is { } text ? Enum.Parse<HumanoidRole>(text) : null;
                    if (role is { } taken && !roles.TryAdd(taken, name))
                    {
                        throw Wrong(node, origin, $"'{name}' is the {taken} of the skeleton, and so is '{roles[taken]}'");
                    }

                    joints.Add(new ReferenceJoint(name, parent, Position(node, origin), Rotation(node, origin), role));
                    break;
                case "Socket":
                    string joint = Name(node, "joint", origin) ?? "";
                    if (joint.Length > 0 && !byName.ContainsKey(joint))
                    {
                        throw Wrong(node, origin, $"the socket '{name}' is on '{joint}', which is not a joint of the skeleton");
                    }

                    if (sockets.Exists(s => s.Name == name))
                    {
                        throw Wrong(node, origin, $"there are two sockets called '{name}'");
                    }

                    sockets.Add(new ImportSocket(name, joint, Position(node, origin), Rotation(node, origin)));
                    break;
                default:
                    if (masks.Exists(m => m.Name == name))
                    {
                        throw Wrong(node, origin, $"there are two masks called '{name}'");
                    }

                    masks.Add(new SkeletonMask(name, [.. node.Children.Select(part => PartOf(part, name))]));
                    break;
            }
        }

        return new SkeletonAsset
        {
            Uid = document.Uid,
            Version = document.Version == 0 ? AssetFormats.Skeleton.Version : document.Version,
            Joints = joints,
            Sockets = sockets,
            Masks = masks,
            Constraints = constraints,
            Springs = springs,
            Colliders = colliders,
        };

        string Known(XmlNode node, string what)
        {
            string joint = Name(node, "joint", origin)!;
            return byName.ContainsKey(joint) ? joint : throw Wrong(node, origin, $"the {what} is on '{joint}', which is not a joint of the skeleton");
        }

        SkeletonSpring SpringOf(XmlNode node)
        {
            string joint = Known(node, "spring");
            if (springs.Exists(s => s.Joint == joint))
            {
                throw Wrong(node, origin, $"there are two springs on '{joint}'");
            }

            var usual = new SkeletonSpring(joint);
            return new SkeletonSpring(
                joint,
                Number(node, "frequency", usual.Frequency),
                Number(node, "damping", usual.Damping),
                Number(node, "gravity", usual.Gravity),
                Number(node, "radius", usual.Radius),
                Number(node, "limit", usual.LimitDegrees),
                Position(node, origin, "tip"));
        }

        SkeletonConstraint ConstraintOf(XmlNode node)
        {
            string joint = Name(node, "joint", origin)!;
            string source = Name(node, "source", origin)!;
            if (!byName.TryGetValue(joint, out int moved) || !byName.TryGetValue(source, out int by))
            {
                throw Wrong(node, origin, $"the constraint of '{joint}' to '{source}' has '{(byName.ContainsKey(joint) ? source : joint)}', which is not a joint of the skeleton");
            }

            for (int up = by; up >= 0; up = joints[up].Parent)
            {
                if (up == moved)
                {
                    throw Wrong(node, origin, by == moved ? $"the joint '{joint}' is constrained to itself" : $"the joint '{joint}' is constrained to '{source}', which hangs from it: each would move the other");
                }
            }

            SkeletonConstraintKind kind = Enum.Parse<SkeletonConstraintKind>(node.Attribute("kind")!);
            float weight = node.Attribute("weight") is { } text ? Numbers(text)[0] : 1f;
            return weight >= SkeletonConstraint.LeastWeight(kind)
                ? new SkeletonConstraint(joint, kind, source, weight)
                : throw Wrong(node, origin, $"the weight '{Text(weight)}' of the constraint of '{joint}' is below 0, which only a {nameof(SkeletonConstraintKind.Twist)} can have");
        }

        SkeletonMaskPart PartOf(XmlNode part, string mask)
        {
            string joint = Name(part, "joint", origin)!;
            return byName.ContainsKey(joint)
                ? new SkeletonMaskPart(joint, part.Attribute("weight") is { } weight ? Numbers(weight)[0] : 1f, part.Attribute("below") is null or "true" or "1")
                : throw Wrong(part, origin, $"the mask '{mask}' has '{joint}', which is not a joint of the skeleton");
        }
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the skeleton is larger than the {MaxBytes / 1024 / 1024} MB allowed.");

    private static ContentException Wrong(XmlNode node, string origin, string what) => new($"{origin} (line {node.Line}): {what}.");

    private static string? NameProblem(string name) =>
        name.Length == 0 ? "has no name"
        : name.Length > MaxNameLength ? $"has a name of more than {MaxNameLength} characters"
        : name.Any(char.IsControl) || XmlNode.FirstInvalidChar(name) is not null ? "has a control character in its name"
        : name != name.Trim() ? "has white space at an end of its name"
        : null;

    private static string? Name(XmlNode node, string attribute, string origin) =>
        node.Attribute(attribute) is not { } name ? null
        : NameProblem(name) is { } problem ? throw Wrong(node, origin, $"the {attribute} '{name}' of <{node.Name}> {problem}")
        : name;

    // The schema has checked that these are numbers, and how many.
    private static float[] Numbers(string text) => [.. text.Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(n => (float)double.Parse(n, NumberStyles.Float, CultureInfo.InvariantCulture))];

    private static float Number(XmlNode node, string attribute, float usual) => node.Attribute(attribute) is { } text ? Numbers(text)[0] : usual;

    private static Vector3 Position(XmlNode node, string origin, string attribute = "position")
    {
        if (node.Attribute(attribute) is not { } text)
        {
            return Vector3.Zero;
        }

        var position = new Vector3(Numbers(text));
        return float.IsFinite(position.LengthSquared()) ? position : throw Wrong(node, origin, $"the {attribute} '{text}' is too large");
    }

    private static Quaternion Rotation(XmlNode node, string origin)
    {
        if (node.Attribute("rotation") is not { } text)
        {
            return Quaternion.Identity;
        }

        float[] n = Numbers(text);
        var rotation = new Quaternion(n[0], n[1], n[2], n[3]);
        return float.IsFinite(rotation.LengthSquared()) && rotation.LengthSquared() > 1e-12f ? Quaternion.Normalize(rotation) : throw Wrong(node, origin, $"'{text}' is not a rotation (four numbers, not all zero)");
    }

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.Skeleton.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        foreach (ReferenceJoint joint in Joints)
        {
            XmlNode node = Add(root, "Joint", joint.Name);
            if (joint.Parent >= 0)
            {
                node.SetAttribute("parent", Joints[joint.Parent].Name);
            }

            if (joint.Role is { } role)
            {
                node.SetAttribute("role", role.ToString());
            }

            Place(node, joint.Position, joint.Rotation);
        }

        foreach (ImportSocket socket in Sockets)
        {
            XmlNode node = Add(root, "Socket", socket.Name);
            if (socket.Node.Length > 0)
            {
                node.SetAttribute("joint", socket.Node);
            }

            Place(node, socket.Position, socket.Rotation);
        }

        foreach (SkeletonMask mask in Masks)
        {
            XmlNode node = Add(root, "Mask", mask.Name);
            foreach (SkeletonMaskPart part in mask.Parts)
            {
                var line = new XmlNode("Part");
                line.SetAttribute("joint", part.Joint);
                if (part.Weight != 1f)
                {
                    line.SetAttribute("weight", Text(part.Weight));
                }

                if (!part.Below)
                {
                    line.SetAttribute("below", "false");
                }

                node.Children.Add(line);
            }
        }

        foreach (SkeletonConstraint constraint in Constraints)
        {
            var node = new XmlNode("Constraint");
            node.SetAttribute("joint", constraint.Joint);
            node.SetAttribute("kind", constraint.Kind.ToString());
            node.SetAttribute("source", constraint.Source);
            if (constraint.Weight != 1f)
            {
                node.SetAttribute("weight", Text(constraint.Weight));
            }

            root.Children.Add(node);
        }

        foreach (SkeletonCollider collider in Colliders)
        {
            var node = new XmlNode("Collider");
            node.SetAttribute("joint", collider.Joint);
            node.SetAttribute("radius", Text(collider.Radius));
            Place(node, collider.Position, Quaternion.Identity);
            if (collider.End is { } end)
            {
                node.SetAttribute("end", Text(end));
            }

            root.Children.Add(node);
        }

        foreach (SkeletonSpring spring in Springs)
        {
            var node = new XmlNode("Spring");
            var usual = new SkeletonSpring(spring.Joint);
            node.SetAttribute("joint", spring.Joint);
            node.SetAttribute("frequency", Text(spring.Frequency));
            node.SetAttribute("damping", Text(spring.Damping));
            foreach ((string attribute, float value, float is0) in new[] { ("gravity", spring.Gravity, usual.Gravity), ("radius", spring.Radius, usual.Radius), ("limit", spring.LimitDegrees, usual.LimitDegrees) })
            {
                if (value != is0)
                {
                    node.SetAttribute(attribute, Text(value));
                }
            }

            if (spring.Tip != Vector3.Zero)
            {
                node.SetAttribute("tip", Text(spring.Tip));
            }

            root.Children.Add(node);
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wskl</c> file.</summary>
    public string ToXml() => ToNode().ToXml();

    private static XmlNode Add(XmlNode root, string element, string name)
    {
        var node = new XmlNode(element);
        node.SetAttribute("name", name);
        root.Children.Add(node);
        return node;
    }

    private static void Place(XmlNode node, Vector3 position, Quaternion rotation)
    {
        if (position != Vector3.Zero)
        {
            node.SetAttribute("position", Text(position));
        }

        if (rotation != Quaternion.Identity)
        {
            node.SetAttribute("rotation", $"{Text(rotation.X)} {Text(rotation.Y)} {Text(rotation.Z)} {Text(rotation.W)}");
        }
    }

    private static string Text(Vector3 v) => $"{Text(v.X)} {Text(v.Y)} {Text(v.Z)}";

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);
}
