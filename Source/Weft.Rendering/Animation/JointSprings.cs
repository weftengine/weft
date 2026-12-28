using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;

namespace Weft.Rendering.Animation;

/// <summary>
/// The springs and the colliders of a skeleton (<see cref="SkeletonAsset.Springs"/>, <see cref="SkeletonAsset.Colliders"/>) for the joints of one skin, found by their names. It holds nothing of a character: how the joints of one swing
/// is in its <see cref="SpringMotion"/>.
/// </summary>
public sealed class JointSprings
{
    /// <summary>A joint that swings, or that hangs from one that does. Those above come first.</summary>
    internal readonly record struct Node(int Joint, int Above, bool Swings, Vector3 Tail, float Speed, float Damping, float Gravity, float Limit)
    {
        /// <summary>The nearest node above it that swings, -1 for none and for a branch that stands off to its side: that begins a chain of its own. For each metre that the tail of that one goes aside, this joint goes <see cref="Reach"/> metres, and the end of its bone one and <see cref="Lever"/>.</summary>
        public int On { get; init; } = -1;

        /// <inheritdoc cref="On"/>
        public float Reach { get; init; }

        /// <inheritdoc cref="On"/>
        public float Lever { get; init; }

        /// <summary>One over the mass, and how hard the joint pulls for each metre that the tail is off, for steps of one second.</summary>
        public float Lightness { get; init; }

        /// <inheritdoc cref="Lightness"/>
        public float Stiffness { get; init; }

        /// <summary>What a step leaves of the speed of the tail, for the damping of the spring. It is more than 1 for a small one: the way a step is reckoned takes some of the speed, and this gives it back.</summary>
        public float Keeps { get; init; }

        /// <summary>The joints of a chain are solved together, from its ends to its first and back: what this one gives to the one before it and to the one before that, and one over what is left for itself.</summary>
        public float Gives { get; init; }

        /// <inheritdoc cref="Gives"/>
        public float GivesNext { get; init; }

        /// <inheritdoc cref="Gives"/>
        public float Own { get; init; }

        /// <summary>What the joint holds at rest across the bone, as it has it, and the pull along the bone then: both for a gravity of 1, the first for a mass of 1.</summary>
        public Vector3 Held { get; init; }

        /// <inheritdoc cref="Held"/>
        public float Pull { get; init; }
    }

    /// <summary>A collider: along the axes of its joint, in metres.</summary>
    internal readonly record struct Solid(int Joint, Vector3 From, Vector3 To);

    /// <summary>How long a step is, in seconds.</summary>
    internal const float Step = 1f / 240f;

    /// <summary>Finds the joints of <paramref name="springs"/> and of <paramref name="colliders"/> in <paramref name="skin"/>. What is on a joint that the skin does not have is left out.</summary>
    public JointSprings(IReadOnlyList<SkeletonSpring> springs, IReadOnlyList<SkeletonCollider> colliders, SkinData skin)
    {
        ArgumentNullException.ThrowIfNull(springs);
        ArgumentNullException.ThrowIfNull(colliders);
        ArgumentNullException.ThrowIfNull(skin);
        var on = new SkeletonSpring?[skin.Joints.Length];
        foreach (SkeletonSpring spring in springs)
        {
            if (skin.FindJoint(spring.Joint) is >= 0 and int joint)
            {
                on[joint] = spring;
            }
        }

        ILookup<int, int> below = Enumerable.Range(0, skin.Joints.Length).ToLookup(i => skin.Joints[i].ParentIndex);
        var nodes = new List<Node>();
        var radii = new List<float>();
        var nodeOf = new int[skin.Joints.Length];
        Array.Fill(nodeOf, -1);
        var next = new Queue<int>(Enumerable.Range(0, on.Length).Where(joint => on[joint] is not null && !HangsFromOne(joint)));
        while (next.TryDequeue(out int joint))
        {
            int parent = skin.Joints[joint].ParentIndex;
            int above = (uint)parent < (uint)nodeOf.Length ? nodeOf[parent] : -1;
            SkeletonSpring spring = on[joint] ??= on[parent]!; // as the joint it hangs from, when nothing is said about it
            nodeOf[joint] = nodes.Count;
            Vector3 tail = TailOf(joint, below[joint], spring, skin);
            nodes.Add(new Node(
                joint,
                above,
                tail != Vector3.Zero,
                tail,
                spring.Frequency * MathF.Tau,
                spring.Damping,
                spring.Gravity,
                spring.LimitDegrees > 0f ? spring.LimitDegrees * (MathF.PI / 180f) : MathF.PI));
            radii.Add(spring.Radius);
            foreach (int child in below[joint])
            {
                next.Enqueue(child);
            }
        }

        // What swings itself stops nothing. How near a tail may come is no more than where it is at rest: a braid that begins inside the head is not thrown out of it.
        SkeletonCollider[] solid = [.. colliders.Where(collider => skin.FindJoint(collider.Joint) is >= 0 and int joint && nodeOf[joint] < 0)];
        Solids = [.. solid.Select(collider => new Solid(skin.FindJoint(collider.Joint), collider.Position, collider.End ?? collider.Position))];
        Nodes = [.. nodes];
        Weigh(Nodes, skin);
        Room = new float[Nodes.Length * Solids.Length];
        for (int i = 0; i < Nodes.Length; i++)
        {
            Vector3 end = Vector3.Transform(Nodes[i].Tail, skin.RestMatrices[Nodes[i].Joint]);
            for (int j = 0; j < Solids.Length; j++)
            {
                var place = JointPlace.Of(skin.RestMatrices[Solids[j].Joint]);
                Vector3 nearest = NearestOn(place.Position + Vector3.Transform(Solids[j].From, place.Rotation), place.Position + Vector3.Transform(Solids[j].To, place.Rotation), end);
                Room[(i * Solids.Length) + j] = MathF.Min(solid[j].Radius + radii[i], Vector3.Distance(nearest, end));
            }
        }

        bool HangsFromOne(int joint)
        {
            int guard = on.Length;
            for (int up = skin.Joints[joint].ParentIndex; (uint)up < (uint)on.Length && guard-- > 0; up = skin.Joints[up].ParentIndex)
            {
                if (on[up] is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>How many joints swing.</summary>
    public int Count => Nodes.Count(node => node.Swings);

    internal Node[] Nodes { get; }

    internal Solid[] Solids { get; }

    /// <summary>How far the tail of each node stays from each collider, one after the other.</summary>
    internal float[] Room { get; }

    // Where the bone of a joint ends, as the joint has it: at what hangs from it (between them, for several on one side), and for the last one at the tip that is given, or as far on as it is from the one before.
    private static Vector3 TailOf(int joint, IEnumerable<int> children, SkeletonSpring spring, SkinData skin)
    {
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        if (!Matrix4x4.Invert(rest[joint], out Matrix4x4 inJoint))
        {
            return Vector3.Zero;
        }

        Vector3 at = rest[joint].Translation;
        Vector3 sum = Vector3.Zero;
        Vector3 farthest = Vector3.Zero;
        int count = 0;
        bool isLast = true;
        foreach (int child in children)
        {
            isLast = false;
            if (Vector3.Distance(rest[child].Translation, at) > 1e-4f)
            {
                sum += rest[child].Translation - at;
                farthest = Vector3.Distance(rest[child].Translation, at) > farthest.Length() ? rest[child].Translation - at : farthest;
                count++;
            }
        }

        Vector3 way = count > 0 ? sum / count : Vector3.Zero;
        if (way.Length() < farthest.Length() * 0.5f)
        {
            way = farthest; // they stand off to all sides
        }

        if (isLast)
        {
            way = spring.Tip != Vector3.Zero ? Vector3.Transform(spring.Tip, JointPlace.Of(rest[joint]).Rotation) : at - skin.ParentWorld(joint, rest).Translation;
        }

        return way.Length() > 1e-4f ? Vector3.Transform(at + way, inJoint) : Vector3.Zero;
    }

    // How the bones hold on to each other. A bone weighs as much as it is long, and all of that is at its tail. How stiff a joint is goes by what hangs from it, so that a chain bends evenly, and is such that the whole of it swings as often
    // as the frequency of its first joint says.
    private static void Weigh(Node[] nodes, SkinData skin)
    {
        ReadOnlySpan<Matrix4x4> rest = skin.RestMatrices;
        var heads = new Vector3[nodes.Length];
        var ways = new Vector3[nodes.Length]; // the bones at rest
        var top = new int[nodes.Length];
        float unit = 0f; // the mass of the longest bone is 1, whatever the model is measured in
        for (int i = 0; i < nodes.Length; i++)
        {
            Node node = nodes[i];
            heads[i] = rest[node.Joint].Translation;
            ways[i] = node.Swings ? Vector3.Transform(node.Tail, rest[node.Joint]) - heads[i] : Vector3.Zero;
            unit = MathF.Max(unit, ways[i].Length());
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            Node node = nodes[i];
            if (!node.Swings)
            {
                continue;
            }

            int on = node.Above;
            while (on >= 0 && !nodes[on].Swings)
            {
                on = nodes[on].Above;
            }

            if (on >= 0 && Vector3.Distance(heads[i], heads[on] + ways[on]) > ways[on].Length() * 0.1f)
            {
                on = -1; // one that stands off to a side is carried along and does not pull back
            }

            top[i] = on < 0 ? i : top[on];
            nodes[i] = node with { On = on };
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            Node node = nodes[i];
            if (!node.Swings)
            {
                continue;
            }

            int on = node.On;
            float length = ways[i].Length();
            float carries = 0f; // how hard what hangs from the joint pulls at it when all of it is pushed to a side
            var hangs = new bool[nodes.Length];
            for (int j = i; j < nodes.Length; j++)
            {
                hangs[j] = j == i || (nodes[j].Swings && nodes[j].On >= 0 && hangs[nodes[j].On]);
                carries += hangs[j] && nodes[j].Swings ? ways[j].Length() / unit * Vector3.Distance(heads[j] + ways[j], heads[i]) : 0f;
            }

            float reach = on >= 0 ? Vector3.Dot(heads[i] - heads[on], ways[on]) / ways[on].LengthSquared() : 0f;
            float lever = on >= 0 ? reach - 1f + (Vector3.Dot(ways[i], ways[on]) / ways[on].LengthSquared()) : 0f;
            nodes[i] = node with { Lightness = unit / length, Reach = reach, Lever = lever, Stiffness = node.Speed * node.Speed * carries / (length * length) };
        }

        foreach (int first in Enumerable.Range(0, nodes.Length).Where(i => nodes[i].Swings && nodes[i].On < 0))
        {
            int[] chain = [.. Enumerable.Range(first, nodes.Length - first).Where(i => top[i] == first && nodes[i].Swings)];
            // A swing goes from one step to the next as x'' (1 + s) = x' + k (x' - x), where s is the stiffness for each mass and k what is kept of the speed. From these two follow how often it swings and how it fades, and the other way round.
            float slowest = SlowestOf(nodes, chain);
            float stiffness = StepOf(nodes[chain[0]]).Stiffness;
            foreach (int i in chain)
            {
                nodes[i] = nodes[i] with { Stiffness = nodes[i].Stiffness * stiffness / slowest, Keeps = StepOf(nodes[i]).Keeps };
            }
        }

        Factor(nodes);

        // At rest, each joint holds what pulls across its bone, and the bone what pulls along it, with all that it carries.
        var carried = new Vector3[nodes.Length];
        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            Node node = nodes[i];
            if (!node.Swings)
            {
                continue;
            }

            var along = Vector3.Normalize(ways[i]);
            Vector3 weight = carried[i] - (Vector3.UnitY * node.Gravity / node.Lightness);
            float pull = Vector3.Dot(weight, along);
            nodes[i] = node with { Pull = pull, Held = Vector3.Transform((weight - (along * pull)) * node.Lightness, Quaternion.Conjugate(JointPlace.Of(rest[node.Joint]).Rotation)) };
            if (node.On >= 0)
            {
                carried[node.On] += along * (pull * node.Reach);
            }
        }
    }

    // The masses and the joints as a system of equations. A joint has to do with its own tail and with the two before it, and to take one out from the end leaves that so for the others: there is one number for each of the three and no more.
    private static void Factor(Node[] nodes)
    {
        var own = new double[nodes.Length];
        var before = new double[nodes.Length];
        var next = new double[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            Node node = nodes[i];
            if (!node.Swings)
            {
                continue;
            }

            double stiff = node.Stiffness;
            double lever = node.Lever;
            own[i] += (1 / (double)node.Lightness) + stiff;
            if (node.On >= 0)
            {
                before[i] -= stiff * (1 + lever);
                own[node.On] += stiff * (1 + lever) * (1 + lever);
                if (nodes[node.On].On is >= 0 and int far)
                {
                    next[i] += stiff * lever;
                    before[node.On] -= stiff * (1 + lever) * lever;
                    own[far] += stiff * lever * lever;
                }
            }
        }

        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            Node node = nodes[i];
            if (!node.Swings)
            {
                continue;
            }

            double gives = before[i] / own[i];
            double givesNext = next[i] / own[i];
            nodes[i] = node with { Own = (float)(1 / own[i]), Gives = (float)gives, GivesNext = (float)givesNext };
            if (node.On >= 0)
            {
                own[node.On] -= gives * before[i];
                if (nodes[node.On].On is >= 0 and int far)
                {
                    before[node.On] -= gives * next[i];
                    own[far] -= givesNext * next[i];
                }
            }
        }
    }

    private static (float Stiffness, float Keeps) StepOf(in Node node)
    {
        double fades = Math.Exp(-node.Damping * node.Speed * Step);
        double along = node.Damping < 1f ? Math.Cos(node.Speed * Math.Sqrt(1 - (node.Damping * node.Damping)) * Step) : Math.Cosh(node.Speed * Math.Sqrt((node.Damping * node.Damping) - 1) * Step);
        double stiff = 1 / ((2 * fades * along) - (fades * fades));
        return ((float)(stiff - 1), (float)(stiff * fades * fades));
    }

    // The square of how fast a chain swings about its first joint, for small swings: the least eigenvalue, by the inverse power method. How far each joint is bent follows from how far the tails are to the side, and the other way round, one
    // bone after the other: there is no system of equations to solve.
    private static float SlowestOf(Node[] nodes, int[] chain)
    {
        var side = new double[nodes.Length];
        var force = new double[nodes.Length];
        foreach (int i in chain)
        {
            side[i] = 1;
        }

        double slowest = 0;
        for (int round = 0; round < 50; round++)
        {
            double kinetic = 0;
            double before = 0;
            foreach (int i in chain)
            {
                force[i] = side[i] / nodes[i].Lightness;
                before += force[i] * side[i];
            }

            foreach (int i in chain.Reverse())
            {
                if (nodes[i].On is >= 0 and int on)
                {
                    force[on] += force[i] * (1 + nodes[i].Lever);
                    if (nodes[on].On is >= 0 and int next)
                    {
                        force[next] -= force[i] * nodes[i].Lever;
                    }
                }
            }

            foreach (int i in chain)
            {
                double at = force[i] / nodes[i].Stiffness;
                if (nodes[i].On is >= 0 and int on)
                {
                    at += side[on] * (1 + nodes[i].Lever);
                    at -= nodes[on].On is >= 0 and int next ? side[next] * nodes[i].Lever : 0;
                }

                side[i] = at;
                kinetic += at * at / nodes[i].Lightness;
            }

            slowest = Math.Sqrt(before / kinetic);
            foreach (int i in chain)
            {
                side[i] /= Math.Sqrt(kinetic);
            }
        }

        return (float)slowest;
    }

    internal static Vector3 NearestOn(Vector3 from, Vector3 to, Vector3 point)
    {
        Vector3 along = to - from;
        float length = along.LengthSquared();
        return length < 1e-12f ? from : from + (along * Math.Clamp(Vector3.Dot(point - from, along) / length, 0f, 1f));
    }
}
