using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;

namespace Weft.Content.Models;

/// <summary>What a part of a ragdoll is shaped like. A byte, which is what the model file stores. Every shape is centred on the middle of the bone and has its long axis along the part's Y axis.</summary>
public enum RagdollShape : byte
{
    /// <summary>A capsule: a cylinder with a hemisphere at each end, <see cref="RagdollPart.Length"/> long from tip to tip (the default).</summary>
    Capsule = 0,

    /// <summary>A box of <see cref="RagdollPart.Length"/> along the bone and <c>2 * Radius</c> across.</summary>
    Box = 1,

    /// <summary>A sphere of <see cref="RagdollPart.Radius"/>, in the middle of the bone.</summary>
    Sphere = 2,
}

/// <summary>
/// One body of a ragdoll, in the model's space at the bind pose. It hangs from <see cref="Parent"/> by a swing-twist joint at <see cref="Anchor"/>: the twist axis and a plane axis fix the joint's frame (the twist is about
/// <see cref="TwistAxis"/>, the swing is a cone about <see cref="PlaneAxis"/> and about the axis at a right angle to both), the limits are from the pose the part has here.
/// </summary>
/// <param name="Name">The name of the joint of the skeleton the part is attached to.</param>
/// <param name="Joint">The index of that joint in the model's skin.</param>
/// <param name="Parent">The index of the part it hangs from, below its own; -1 for the root, which is part 0.</param>
/// <param name="Shape">What it is shaped like.</param>
/// <param name="Radius">The radius of a capsule or a sphere, half the width of a box (metres).</param>
/// <param name="Length">The length along the bone, tip to tip (metres).</param>
/// <param name="Mass">Kilograms.</param>
/// <param name="Position">The middle of the part.</param>
/// <param name="Rotation">Turns the part's Y axis (the long one) to the bone's direction.</param>
/// <param name="Anchor">Where the joint to the parent is: the start of the bone.</param>
/// <param name="TwistAxis">The joint's twist axis (a unit vector).</param>
/// <param name="PlaneAxis">The joint's plane axis (a unit vector at a right angle to the twist axis).</param>
/// <param name="TwistMin">The twist range, radians.</param>
/// <param name="TwistMax">The twist range, radians.</param>
/// <param name="SwingNormal">The half angle of the swing cone about the plane axis, radians.</param>
/// <param name="SwingPlane">The half angle of the swing cone about the axis at a right angle to the twist and plane axes, radians.</param>
public sealed record RagdollPart(
    string Name,
    int Joint,
    int Parent,
    RagdollShape Shape,
    float Radius,
    float Length,
    float Mass,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Anchor,
    Vector3 TwistAxis,
    Vector3 PlaneAxis,
    float TwistMin,
    float TwistMax,
    float SwingNormal,
    float SwingPlane);

/// <summary>
/// The ragdoll of a skinned model: the bodies and the joints between them, in the model's space at the bind pose. <see cref="Generate"/> makes it from the skeleton and the skin's weights when the model is imported (its
/// sidecar's <c>&lt;Ragdoll/&gt;</c> element), the <c>.wmdl</c> stores it (<see cref="WmdlFile"/>, the <c>RAGD</c> block) and the physics world builds its bodies from it. The rules that make it are in
/// <c>Docs/manual/physics/ragdolls.md</c>.
/// </summary>
public sealed class ModelRagdoll
{
    /// <summary>The most parts a ragdoll has: what the format holds. A generated one has at most <see cref="MaxGeneratedParts"/>.</summary>
    public const int MaxParts = 64;

    /// <summary>The most parts <see cref="Generate"/> makes by itself (a model that names its bones may go to <see cref="MaxParts"/>).</summary>
    public const int MaxGeneratedParts = 32;

    private const float Degrees = MathF.PI / 180f;

    /// <summary>Whether a vertex counts as belonging to the joint it is most weighted to: at least this weight.</summary>
    private const float DominantWeight = 0.5f;

    /// <summary>The share of the skinned vertices a joint needs to have to be a part (with at least <see cref="MinimumVertices"/>).</summary>
    private const float MinimumVertexShare = 0.003f;

    private const int MinimumVertices = 3;

    /// <summary>The shortest bone that is a part, as a share of the height of the skinned geometry: a finger and a toe are not parts, a hand, a head and a foot are.</summary>
    private const float MinimumBoneShare = 0.04f;

    /// <summary>Which of the distances of a part's vertices to its bone is the radius: the one that 80 per cent of them are within, so that a flare or a stray vertex does not make a part fat.</summary>
    private const float RadiusPercentile = 0.8f;

    /// <summary>Which of the distances along a bone that has no child (a hand, a head) is where it ends.</summary>
    private const float EndPercentile = 0.95f;

    /// <summary>A model without a ragdoll.</summary>
    public static ModelRagdoll None { get; } = new([]);

    private ModelRagdoll(RagdollPart[] parts) => Parts = parts;

    /// <summary>The parts, a parent before its children.</summary>
    public IReadOnlyList<RagdollPart> Parts { get; }

    /// <summary>Whether there are no parts.</summary>
    public bool IsEmpty => Parts.Count == 0;

    /// <summary>A ragdoll made of parts that are checked: a parent comes before its children, every number is finite and every size is positive.</summary>
    /// <exception cref="ArgumentException">A part is not valid.</exception>
    public static ModelRagdoll FromParts(IReadOnlyList<RagdollPart> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count > MaxParts)
        {
            throw new ArgumentException($"A ragdoll has at most {MaxParts} parts, not {parts.Count}.", nameof(parts));
        }

        var joints = new HashSet<int>();
        for (int i = 0; i < parts.Count; i++)
        {
            RagdollPart part = parts[i];
            if (part.Parent >= i || part.Parent < -1 || (i == 0) != (part.Parent == -1))
            {
                throw new ArgumentException($"Part {i} ('{part.Name}') hangs from part {part.Parent}: only the first part is a root, and every other part hangs from one before it.", nameof(parts));
            }

            if (part.Joint < 0 || !joints.Add(part.Joint) || part.Name.Length == 0 || part.Name.Length > 256 || !Enum.IsDefined(part.Shape))
            {
                throw new ArgumentException($"Part {i} ('{part.Name}') has a joint, name or shape that is not valid, or shares its joint with another part.", nameof(parts));
            }

            float sum = part.Radius + part.Length + part.Mass + part.TwistMin + part.TwistMax + part.SwingNormal + part.SwingPlane
                + part.Position.X + part.Position.Y + part.Position.Z + part.Anchor.X + part.Anchor.Y + part.Anchor.Z
                + part.TwistAxis.X + part.TwistAxis.Y + part.TwistAxis.Z + part.PlaneAxis.X + part.PlaneAxis.Y + part.PlaneAxis.Z
                + part.Rotation.X + part.Rotation.Y + part.Rotation.Z + part.Rotation.W;
            if (!float.IsFinite(sum) || !(part.Radius > 0) || !(part.Length > 0) || !(part.Mass > 0) || part.TwistMin > part.TwistMax || part.SwingNormal < 0 || part.SwingPlane < 0
                || !(MathF.Abs(part.Rotation.LengthSquared() - 1f) < 0.01f) || !(MathF.Abs(part.TwistAxis.LengthSquared() - 1f) < 0.01f) || !(MathF.Abs(part.PlaneAxis.LengthSquared() - 1f) < 0.01f))
            {
                throw new ArgumentException($"Part {i} ('{part.Name}') has a size, mass, limit, axis or rotation that is not valid.", nameof(parts));
            }
        }

        return parts.Count == 0 ? None : new ModelRagdoll([.. parts]);
    }

    /// <summary>The part for the joint named <paramref name="joint"/>, or -1.</summary>
    public int FindPart(string joint)
    {
        ArgumentNullException.ThrowIfNull(joint);
        for (int i = 0; i < Parts.Count; i++)
        {
            if (Parts[i].Name == joint)
            {
                return i;
            }
        }

        return -1;
    }

    // ---- Generation ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Makes the ragdoll the settings ask for from the model's first skin and the weights of its vertices, deterministically (the same model and settings make the same parts on every machine). The rules are in
    /// <c>Docs/manual/physics/ragdolls.md</c>: which joints are parts, the capsule from each joint to its main child, its radius from the vertices weighted mostly to it, the mass split by volume, and the limits of each joint
    /// by what its name says it is (the character is taken to stand along +Y and face +Z, as glTF says).
    /// </summary>
    /// <param name="model">The model; it must have a skin and meshes with skin weights.</param>
    /// <param name="settings">What to make.</param>
    /// <exception cref="ContentException">The model has no skin, a listed bone does not exist, or no joint qualifies.</exception>
    public static ModelRagdoll Generate(ModelData model, ImportRagdoll settings)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(settings);
        if (model.Skins.Count == 0 || model.Skins[0].Joints.Length == 0)
        {
            throw new ContentException($"'{model.Name}' has no skin, so there is no skeleton to make a ragdoll from. Remove <Ragdoll/> from its import settings.");
        }

        return new Generator(model, settings).Run();
    }

    private sealed class Generator
    {
        private readonly ModelData _model;
        private readonly ImportRagdoll _settings;
        private readonly SkinData _skin;
        private readonly int _count;
        private readonly Vector3[] _position;
        private readonly List<int>[] _children;
        private readonly List<Vector3>[] _owned; // the vertices that are mostly weighted to each joint
        private readonly int[] _subtreeVertices;
        private float _height;
        private float _minimumLength;

        public Generator(ModelData model, ImportRagdoll settings)
        {
            _model = model;
            _settings = settings;
            _skin = model.Skins[0];
            _count = _skin.Joints.Length;
            _position = new Vector3[_count];
            _children = new List<int>[_count];
            _owned = new List<Vector3>[_count];
            _subtreeVertices = new int[_count];
            for (int j = 0; j < _count; j++)
            {
                _children[j] = [];
                _owned[j] = [];
            }
        }

        public ModelRagdoll Run()
        {
            SkeletonJoint[] joints = _skin.Joints;
            for (int j = 0; j < _count; j++)
            {
                _position[j] = Matrix4x4.Invert(joints[j].InverseBindMatrix, out Matrix4x4 bind) && IsFinite(bind.Translation) ? Vector3.Transform(bind.Translation, _skin.MeshToModel) : Vector3.Zero;
                int parent = joints[j].ParentIndex;
                if (parent >= 0 && parent < _count && parent != j)
                {
                    _children[parent].Add(j);
                }
            }

            int skinned = CollectVertices();
            if (skinned == 0)
            {
                throw new ContentException($"'{_model.Name}' has a skin and no vertices weighted to it, so a ragdoll cannot be made from its skin.");
            }

            for (int j = 0; j < _count; j++)
            {
                _subtreeVertices[j] = -1;
            }

            for (int j = 0; j < _count; j++)
            {
                Subtree(j, 0);
            }

            bool[] isPart = _settings.Bones.Count > 0 ? ListedBones() : SelectBones(skinned);
            int[] owner = Owners(isPart);
            int[] partParent = PartParents(isPart, out int root);
            int[] order = Order(isPart, partParent, root);

            // The parts are in the order of `order`: a parent before its children.
            var index = new int[_count];
            Array.Fill(index, -1);
            for (int i = 0; i < order.Length; i++)
            {
                index[order[i]] = i;
            }

            var parts = new RagdollPart[order.Length];
            var volumes = new double[order.Length];
            var fixedMass = new float?[order.Length];
            var shapes = new Shaped[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                shapes[i] = Shape(order[i], isPart, partParent, owner);
            }

            // A person's joints are what the whole skeleton says they are; of any other skeleton, and for a joint that is nothing in particular, the name alone says it.
            var person = HumanoidMap.Guess(_skin);
            bool isPerson = person.IsHumanoid;
            var categories = new Category[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                int parent = partParent[order[i]];
                categories[i] = (isPerson && person.RoleOf(order[i]) is { } role ? CategoryOf(role) : null) ?? Categorize(joints[order[i]].Name, parent < 0 ? Category.Root : categories[index[parent]]);
            }

            for (int i = 0; i < order.Length; i++)
            {
                int joint = order[i];
                ImportRagdollBone? bone = _settings.Overrides.FirstOrDefault(b => b.Name == joints[joint].Name);
                Shaped shape = shapes[i];
                RagdollShape kind = bone?.Shape ?? RagdollShape.Capsule;
                float radius = bone?.Radius ?? Math.Max(shape.Radius * _settings.RadiusScale, 0.01f * _height);
                float length = bone?.Length ?? shape.Length;
                volumes[i] = Volume(kind, radius, length);
                fixedMass[i] = bone?.Mass;

                int parent = partParent[joint];
                Limits limits = LimitsOf(categories[i], shape.Direction);
                if (bone is not null)
                {
                    limits = limits with
                    {
                        TwistMin = bone.TwistMin is { } low ? low * Degrees : limits.TwistMin,
                        TwistMax = bone.TwistMax is { } high ? high * Degrees : limits.TwistMax,
                        SwingNormal = bone.Swing1 is { } swing1 ? swing1 * Degrees : limits.SwingNormal,
                        SwingPlane = bone.Swing2 is { } swing2 ? swing2 * Degrees : limits.SwingPlane,
                    };
                }

                if (limits.TwistMin > limits.TwistMax)
                {
                    limits = limits with { TwistMin = limits.TwistMax, TwistMax = limits.TwistMin };
                }

                Vector3 anchor = _position[joint];
                Vector3 middle = anchor + (shape.Direction * (length * 0.5f));
                parts[i] = new RagdollPart(
                    joints[joint].Name,
                    joint,
                    parent < 0 ? -1 : index[parent],
                    kind,
                    radius,
                    Math.Max(length, 0.001f),
                    1f,
                    middle,
                    TurnYTo(shape.Direction),
                    anchor,
                    limits.TwistAxis,
                    limits.PlaneAxis,
                    limits.TwistMin,
                    limits.TwistMax,
                    Math.Clamp(limits.SwingNormal, 0f, MathF.PI),
                    Math.Clamp(limits.SwingPlane, 0f, MathF.PI));
            }

            // The mass: what the bones that name one have, and the rest of the total split by the volume of the others.
            double named = 0;
            double volume = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (fixedMass[i] is { } m)
                {
                    named += m;
                }
                else
                {
                    volume += volumes[i];
                }
            }

            double rest = Math.Max(_settings.Mass - named, _settings.Mass * 0.1);
            for (int i = 0; i < parts.Length; i++)
            {
                float mass = fixedMass[i] ?? (float)(rest * volumes[i] / Math.Max(volume, 1e-12));
                parts[i] = parts[i] with { Mass = Math.Max(mass, 0.01f) };
            }

            foreach (ImportRagdollBone bone in _settings.Overrides)
            {
                if (!order.Any(j => joints[j].Name == bone.Name))
                {
                    Weft.Core.Logging.Log.Warn("Content", $"'{_model.Name}': the ragdoll has overrides for '{bone.Name}', which is not one of its parts.");
                }
            }

            return FromParts(parts);
        }

        // The vertices that are mostly weighted to each joint; the number of skinned vertices, and the height of their box.
        private int CollectVertices()
        {
            int skinned = 0;
            Vector3 min = new(float.MaxValue);
            Vector3 max = new(float.MinValue);
            foreach (MeshData mesh in _model.Meshes)
            {
                if (mesh.SkinVertices is not { } weights)
                {
                    continue;
                }

                for (int v = 0; v < weights.Length && v < mesh.Vertices.Length; v++)
                {
                    SkinVertex skin = weights[v];
                    Vector3 position = Vector3.Transform(mesh.Vertices[v].Position, _skin.MeshToModel);
                    skinned++;
                    min = Vector3.Min(min, position);
                    max = Vector3.Max(max, position);
                    (int joint, float weight) = (skin.J0, skin.Weights.X);
                    if (skin.Weights.Y > weight)
                    {
                        (joint, weight) = (skin.J1, skin.Weights.Y);
                    }

                    if (skin.Weights.Z > weight)
                    {
                        (joint, weight) = (skin.J2, skin.Weights.Z);
                    }

                    if (skin.Weights.W > weight)
                    {
                        (joint, weight) = (skin.J3, skin.Weights.W);
                    }

                    if (weight >= DominantWeight && joint < _count)
                    {
                        _owned[joint].Add(position);
                    }
                }
            }

            Vector3 size = max - min;
            _height = skinned == 0 ? 0 : size.Y > 1e-6f ? size.Y : Math.Max(size.X, size.Z);
            _minimumLength = MinimumBoneShare * _height;
            return skinned;
        }

        private int Subtree(int joint, int depth)
        {
            if (_subtreeVertices[joint] >= 0)
            {
                return _subtreeVertices[joint];
            }

            int total = _owned[joint].Count;
            if (depth < _count)
            {
                foreach (int child in _children[joint])
                {
                    total += Subtree(child, depth + 1);
                }
            }

            return _subtreeVertices[joint] = total;
        }

        private bool[] ListedBones()
        {
            var isPart = new bool[_count];
            foreach (string name in _settings.Bones)
            {
                int joint = _skin.FindJoint(name);
                if (joint < 0)
                {
                    throw new ContentException($"'{_model.Name}': the ragdoll's bones list '{name}', which is not a joint of its skin (the joints are: {string.Join(", ", _skin.Joints.Take(24).Select(j => j.Name))}{(_count > 24 ? ", ..." : "")}).");
                }

                isPart[joint] = true;
            }

            if (isPart.Count(p => p) > MaxParts)
            {
                throw new ContentException($"'{_model.Name}': the ragdoll's bones list more than {MaxParts} joints.");
            }

            return isPart;
        }

        // The joints with enough vertices, a long enough bone and (for the joints that are left) a part to hang from; the weakest of them go when there are more than the cap.
        private bool[] SelectBones(int skinned)
        {
            int minimum = Math.Max(MinimumVertices, (int)(skinned * MinimumVertexShare));
            var isPart = new bool[_count];
            for (int j = 0; j < _count; j++)
            {
                isPart[j] = _owned[j].Count >= minimum;
            }

            // A joint whose bone is too short is not a part; taking it out changes the bones of the joints above it, so this goes on until nothing changes.
            for (bool changed = true; changed;)
            {
                changed = false;
                int[] owner = Owners(isPart);
                for (int j = 0; j < _count; j++)
                {
                    if (isPart[j] && BoneLength(j, isPart, owner) < _minimumLength)
                    {
                        isPart[j] = false;
                        changed = true;
                    }
                }
            }

            if (!isPart.Any(p => p))
            {
                throw new ContentException($"'{_model.Name}': no joint of its skin has enough vertices weighted to it and a long enough bone to be a part of a ragdoll. List the joints in the bones attribute of <Ragdoll/>.");
            }

            // The cap: the part with the fewest vertices that nothing hangs from goes, into its parent.
            while (isPart.Count(p => p) > MaxGeneratedParts)
            {
                int[] owner = Owners(isPart);
                int[] parents = PartParents(isPart, out int root);
                var hasChild = new bool[_count];
                for (int j = 0; j < _count; j++)
                {
                    if (isPart[j] && parents[j] >= 0)
                    {
                        hasChild[parents[j]] = true;
                    }
                }

                int weakest = -1;
                int weakestCount = int.MaxValue;
                for (int j = _count - 1; j >= 0; j--)
                {
                    if (!isPart[j] || hasChild[j] || j == root)
                    {
                        continue;
                    }

                    int vertices = 0;
                    for (int v = 0; v < _count; v++)
                    {
                        if (owner[v] == j)
                        {
                            vertices += _owned[v].Count;
                        }
                    }

                    if (vertices <= weakestCount)
                    {
                        weakest = j;
                        weakestCount = vertices;
                    }
                }

                if (weakest < 0)
                {
                    break;
                }

                isPart[weakest] = false;
            }

            return isPart;
        }

        // For each joint the nearest part above it or at it (-1 when there is none).
        private int[] Owners(bool[] isPart)
        {
            var owner = new int[_count];
            for (int j = 0; j < _count; j++)
            {
                int up = j;
                owner[j] = -1;
                for (int steps = 0; up >= 0 && up < _count && steps <= _count; steps++)
                {
                    if (isPart[up])
                    {
                        owner[j] = up;
                        break;
                    }

                    up = _skin.Joints[up].ParentIndex;
                }
            }

            return owner;
        }

        // For each part the part it hangs from (the nearest part above it; the other parts without one hang from the root, which is the one with the most vertices below it).
        private int[] PartParents(bool[] isPart, out int root)
        {
            var parents = new int[_count];
            Array.Fill(parents, -1);
            root = -1;
            for (int j = 0; j < _count; j++)
            {
                if (!isPart[j])
                {
                    continue;
                }

                int above = _skin.Joints[j].ParentIndex;
                int found = -1;
                for (int steps = 0; above >= 0 && above < _count && steps <= _count; steps++)
                {
                    if (isPart[above])
                    {
                        found = above;
                        break;
                    }

                    above = _skin.Joints[above].ParentIndex;
                }

                parents[j] = found;
                if (found < 0 && (root < 0 || _subtreeVertices[j] > _subtreeVertices[root]))
                {
                    root = j;
                }
            }

            if (root >= 0)
            {
                for (int j = 0; j < _count; j++)
                {
                    if (isPart[j] && parents[j] < 0 && j != root)
                    {
                        parents[j] = root;
                    }
                }
            }

            return parents;
        }

        // The parts, the root first and every part after the one it hangs from; children by joint index.
        private int[] Order(bool[] isPart, int[] partParent, int root)
        {
            var order = new List<int> { root };
            var queue = new Queue<int>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                for (int j = 0; j < _count; j++)
                {
                    if (isPart[j] && partParent[j] == current && j != root)
                    {
                        order.Add(j);
                        queue.Enqueue(j);
                    }
                }
            }

            return [.. order];
        }

        // The main child of a part: the part below it with the most vertices below that (the lowest joint index when they tie), or -1.
        private int MainChild(int joint, bool[] isPart)
        {
            int best = -1;
            for (int child = 0; child < _count; child++)
            {
                if (isPart[child] && child != joint && NearestPartAbove(child, isPart) == joint && (best < 0 || _subtreeVertices[child] > _subtreeVertices[best]))
                {
                    best = child;
                }
            }

            return best;
        }

        private int NearestPartAbove(int joint, bool[] isPart)
        {
            int up = _skin.Joints[joint].ParentIndex;
            for (int steps = 0; up >= 0 && up < _count && steps <= _count; steps++)
            {
                if (isPart[up])
                {
                    return up;
                }

                up = _skin.Joints[up].ParentIndex;
            }

            return -1;
        }

        // The length of the bone of a part: to its main child, or for a part with none to where its vertices end.
        private float BoneLength(int joint, bool[] isPart, int[] owner)
        {
            int child = MainChild(joint, isPart);
            if (child >= 0)
            {
                return Vector3.Distance(_position[joint], _position[child]);
            }

            return LeafLength(joint, Direction(joint, -1, isPart), owner);
        }

        private Vector3 Direction(int joint, int child, bool[] isPart)
        {
            if (child >= 0 && TryNormalize(_position[child] - _position[joint], out Vector3 toChild))
            {
                return toChild;
            }

            int parent = NearestPartAbove(joint, isPart);
            return parent >= 0 && TryNormalize(_position[joint] - _position[parent], out Vector3 fromParent) ? fromParent : Vector3.UnitY;
        }

        private float LeafLength(int joint, Vector3 direction, int[] owner)
        {
            var reach = new List<float>();
            for (int j = 0; j < _count; j++)
            {
                if (owner[j] == joint)
                {
                    foreach (Vector3 vertex in _owned[j])
                    {
                        float along = Vector3.Dot(vertex - _position[joint], direction);
                        if (along > 0)
                        {
                            reach.Add(along);
                        }
                    }
                }
            }

            return reach.Count == 0 ? 0 : Percentile(reach, EndPercentile);
        }

        private readonly record struct Shaped(Vector3 Direction, float Length, float Radius);

        // The direction, length and radius of a part's capsule, from its bone and the vertices that belong to it.
        private Shaped Shape(int joint, bool[] isPart, int[] partParent, int[] owner)
        {
            int child = MainChild(joint, isPart);
            Vector3 direction = Direction(joint, child, isPart);
            float length = child >= 0 ? Vector3.Distance(_position[joint], _position[child]) : Math.Max(LeafLength(joint, direction, owner), _minimumLength);
            Vector3 start = _position[joint];
            Vector3 end = start + (direction * length);
            var distances = new List<float>();
            for (int j = 0; j < _count; j++)
            {
                if (owner[j] == joint)
                {
                    foreach (Vector3 vertex in _owned[j])
                    {
                        distances.Add(DistanceToSegment(vertex, start, end));
                    }
                }
            }

            float radius = distances.Count == 0 ? 0.1f * length : Percentile(distances, RadiusPercentile);
            return new Shaped(direction, length, radius);
        }

        private static float Percentile(List<float> values, float share)
        {
            values.Sort();
            return values[(int)MathF.Floor(share * (values.Count - 1))];
        }

        private static float DistanceToSegment(Vector3 point, Vector3 start, Vector3 end)
        {
            Vector3 segment = end - start;
            float lengthSquared = segment.LengthSquared();
            float t = lengthSquared > 0 ? Math.Clamp(Vector3.Dot(point - start, segment) / lengthSquared, 0f, 1f) : 0f;
            return Vector3.Distance(point, start + (segment * t));
        }
    }

    // ---- Shapes and masses ---------------------------------------------------------------------------------------------------------

    private static double Volume(RagdollShape shape, float radius, float length)
    {
        double r = radius;
        switch (shape)
        {
            case RagdollShape.Box:
                return 4.0 * r * r * length;
            case RagdollShape.Sphere:
                return 4.0 / 3.0 * Math.PI * r * r * r;
            default:
                double cylinder = Math.Max(length - (2.0 * r), 0.0);
                return (Math.PI * r * r * cylinder) + (4.0 / 3.0 * Math.PI * r * r * r);
        }
    }

    // ---- The limits of a joint ------------------------------------------------------------------------------------------------------

    /// <summary>What a joint is, from its name (and the joint above it for the rigs that call a shin only "leg").</summary>
    internal enum Category
    {
        Root,
        Pelvis,
        Spine,
        Neck,
        Head,
        Clavicle,
        UpperArm,
        Forearm,
        Hand,
        Thigh,
        Shin,
        Foot,
        Toe,
        Other,
    }

    /// <summary>The twist axis, the plane axis and the limits of a joint, in the model's space.</summary>
    private readonly record struct Limits(Vector3 TwistAxis, Vector3 PlaneAxis, float TwistMin, float TwistMax, float SwingNormal, float SwingPlane);

    /// <summary>The kind of joint that a person's has, or null for the parts of a face and the fingers, which have no limits of their own.</summary>
    private static Category? CategoryOf(HumanoidRole role) => role switch
    {
        HumanoidRole.Hips => Category.Pelvis,
        HumanoidRole.Spine or HumanoidRole.Chest or HumanoidRole.UpperChest => Category.Spine,
        HumanoidRole.Neck => Category.Neck,
        HumanoidRole.Head => Category.Head,
        HumanoidRole.LeftShoulder or HumanoidRole.RightShoulder => Category.Clavicle,
        HumanoidRole.LeftUpperArm or HumanoidRole.RightUpperArm => Category.UpperArm,
        HumanoidRole.LeftLowerArm or HumanoidRole.RightLowerArm => Category.Forearm,
        HumanoidRole.LeftHand or HumanoidRole.RightHand => Category.Hand,
        HumanoidRole.LeftUpperLeg or HumanoidRole.RightUpperLeg => Category.Thigh,
        HumanoidRole.LeftLowerLeg or HumanoidRole.RightLowerLeg => Category.Shin,
        HumanoidRole.LeftFoot or HumanoidRole.RightFoot => Category.Foot,
        HumanoidRole.LeftToes or HumanoidRole.RightToes => Category.Toe,
        _ => null,
    };

    /// <summary>
    /// The kind of joint a joint is called: names are matched as the common rigs write them (lower case, letters only: <c>mixamorig:LeftUpLeg</c>, <c>upper_arm.L</c>, <c>thigh_l</c>, <c>CC_Base_L_Calf</c>); anything else is
    /// <see cref="Category.Other"/>. <paramref name="above"/> is the category of the part it hangs from.
    /// </summary>
    internal static Category Categorize(string joint, Category above)
    {
        var letters = new System.Text.StringBuilder(joint.Length);
        foreach (char c in joint)
        {
            if (char.IsAsciiLetter(c))
            {
                letters.Append(char.ToLowerInvariant(c));
            }
        }

        string name = letters.ToString();
        bool Has(params string[] words)
        {
            foreach (string word in words)
            {
                if (name.Contains(word, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        if (Has("forearm", "lowerarm", "armlower", "elbow"))
        {
            return Category.Forearm;
        }

        if (Has("upperarm", "armupper", "uparm"))
        {
            return Category.UpperArm;
        }

        if (Has("clavicle", "collar", "shoulder"))
        {
            return Category.Clavicle;
        }

        if (Has("hand", "wrist"))
        {
            return Category.Hand;
        }

        if (Has("upleg", "upperleg", "legupper", "thigh"))
        {
            return Category.Thigh;
        }

        if (Has("calf", "shin", "lowerleg", "leglower", "knee"))
        {
            return Category.Shin;
        }

        if (Has("foot", "ankle"))
        {
            return Category.Foot;
        }

        if (Has("toe", "ball"))
        {
            return Category.Toe;
        }

        if (Has("neck"))
        {
            return Category.Neck;
        }

        if (Has("head"))
        {
            return Category.Head;
        }

        if (Has("spine", "chest", "abdomen", "torso", "waist"))
        {
            return Category.Spine;
        }

        if (Has("pelvis", "hips", "hip", "root"))
        {
            return Category.Pelvis;
        }

        if (Has("leg"))
        {
            return above == Category.Thigh ? Category.Shin : Category.Thigh; // "Leg" under "UpLeg" is the shin
        }

        if (Has("arm"))
        {
            return above == Category.UpperArm ? Category.Forearm : Category.UpperArm;
        }

        return Category.Other;
    }

    // The character: Y up, facing +Z (glTF's own convention), so that its left and right are along X.
    private static readonly Vector3 s_up = Vector3.UnitY;
    private static readonly Vector3 s_forward = Vector3.UnitZ;
    private static readonly Vector3 s_lateral = Vector3.UnitX;

    private static Limits LimitsOf(Category category, Vector3 bone)
    {
        // Elbows and knees bend one way about one axis: that axis is the twist axis (the twist range is how far they bend, from straight), and the swing is almost nothing.
        // The axis is the one that turns the bone towards the way the joint bends: forward for an elbow, back for a knee.
        if (category is Category.Forearm or Category.Shin)
        {
            Vector3 bends = category == Category.Forearm ? s_forward : -s_forward;
            Vector3 hinge = Vector3.Cross(bone, bends);
            if (!TryNormalize(hinge, out hinge))
            {
                hinge = s_lateral;
            }

            float flexion = category == Category.Forearm ? 145f : 140f;
            return new Limits(hinge, bone, 0f, flexion * (MathF.PI / 180f), 5f * (MathF.PI / 180f), 5f * (MathF.PI / 180f));
        }

        // The others are ball joints: twist about the bone, the swing about a reference axis (the side-to-side one for the trunk and the legs, the up one for the arms) and about the one at a right angle to both.
        (float twist, float swing1, float swing2, bool arm) = category switch
        {
            Category.Spine => (20f, 25f, 20f, false),
            Category.Neck => (35f, 30f, 25f, false),
            Category.Head => (40f, 35f, 30f, false),
            Category.Clavicle => (10f, 15f, 15f, true),
            Category.UpperArm => (50f, 85f, 80f, true),
            Category.Hand => (20f, 40f, 30f, true),
            Category.Thigh => (35f, 80f, 45f, false),
            Category.Foot => (15f, 35f, 20f, false),
            Category.Toe => (5f, 30f, 10f, false),
            Category.Pelvis => (20f, 25f, 20f, false),
            _ => (30f, 45f, 45f, false),
        };
        Vector3 reference = arm ? s_up : s_lateral;
        Vector3 plane = reference - (bone * Vector3.Dot(bone, reference));
        if (!TryNormalize(plane, out plane))
        {
            reference = arm ? s_forward : s_up;
            plane = reference - (bone * Vector3.Dot(bone, reference));
            if (!TryNormalize(plane, out plane))
            {
                plane = Vector3.UnitX;
            }
        }

        const float Rad = MathF.PI / 180f;
        return new Limits(bone, plane, -twist * Rad, twist * Rad, swing1 * Rad, swing2 * Rad);
    }

    // ---- Small math (no trigonometry, so that the numbers are the same on every machine) ----------------------------------------------

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool TryNormalize(Vector3 v, out Vector3 unit)
    {
        float length = v.Length();
        if (length > 1e-6f && float.IsFinite(length))
        {
            unit = v / length;
            return true;
        }

        unit = Vector3.UnitY;
        return false;
    }

    /// <summary>The rotation that turns +Y to <paramref name="direction"/> (a unit vector) by the shortest way.</summary>
    internal static Quaternion TurnYTo(Vector3 direction)
    {
        float dot = direction.Y;
        if (dot > 0.999999f)
        {
            return Quaternion.Identity;
        }

        if (dot < -0.999999f)
        {
            return new Quaternion(1, 0, 0, 0);
        }

        // The axis is Y x direction; the half angle's sine and cosine come from 1 + dot without an angle.
        var q = new Quaternion(direction.Z, 0f, -direction.X, 1f + dot);
        return Quaternion.Normalize(q);
    }

    /// <summary>A short text of what it is, for messages and dumps: <c>ragdoll, 15 parts, 70 kg</c>.</summary>
    public override string ToString() => Parts.Count == 0 ? "none" : $"ragdoll, {Parts.Count.ToString(CultureInfo.InvariantCulture)} parts, {Parts.Sum(p => p.Mass).ToString("0.#", CultureInfo.InvariantCulture)} kg";
}
