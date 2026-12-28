using System;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Import;
using Weft.Core.Numerics;

namespace Weft.Rendering.Animation;

/// <summary>
/// How the joints of one character swing (<see cref="JointSprings"/>). It goes on in steps of the same length whatever the frame rate is, so that hair swings alike on every machine. Everything is in the space of the model as it stands in
/// the frame, and is carried over from the one before by how the character has moved: far from the middle of a large world it is as exact as at it.
/// </summary>
public sealed class SpringMotion
{
    private const float Step = JointSprings.Step;
    private const int Rounds = 4;
    private const int MostSteps = 24; // a frame that took longer goes on from a tenth of a second before its end
    private const float Jump = 1f; // metres that a character is off its way in one frame when it was put elsewhere
    private const float JumpInside = 0.5f; // the same for the joint that something hangs from, in the model: a clip that begins again

    private struct Swing
    {
        /// <summary>The joint as the animation has it in its parent, with the scale of all above it once it is placed.</summary>
        public JointPlace Local;
        public JointPlace Placed;

        /// <summary>What the first of a chain hangs from, in the frame before and in this one.</summary>
        public JointPlace HungBefore;
        public JointPlace Hung;

        /// <summary>The first of the chain, and for it whether what it hangs from has jumped in this frame, from where, and how fast that moved in the model before.</summary>
        public int Top;
        public bool Jumps;
        public JointPlace HungFrom;
        public Vector3 HungSpeed;

        public Vector3 Head;
        public Vector3 Tail;
        public Vector3 Velocity;
        public Vector3 Before; // the tail before the step
        public Vector3 Force;
        public Vector3 Free; // where it would go if the joints did not pull
        public Vector3 WayBefore; // the directions of the bone after the last two steps
        public Vector3 Way;
    }

    private readonly Swing[] _swings;
    private readonly (Vector3 From, Vector3 To)[] _solidsBefore;
    private readonly (Vector3 From, Vector3 To)[] _solids;
    private Trs _place;
    private Vector3 _velocity;
    private Vector3 _jumped; // how fast it would have been in the frame before, when that was a jump
    private float _left; // of the time that has gone, less than a step
    private int _frames;

    /// <summary>A character that is at rest.</summary>
    public SpringMotion(JointSprings springs)
    {
        Springs = springs ?? throw new ArgumentNullException(nameof(springs));
        _swings = new Swing[springs.Nodes.Length];
        _solids = new (Vector3, Vector3)[springs.Solids.Length];
        _solidsBefore = new (Vector3, Vector3)[springs.Solids.Length];
    }

    /// <summary>What swings.</summary>
    public JointSprings Springs { get; }

    /// <summary>Has everything hang still where the animation has it, from the next update on.</summary>
    public void Reset() => _frames = 0;

    /// <summary>Goes on by <paramref name="deltaSeconds"/>, and turns the joints of <paramref name="pose"/> that swing. The pose is that of the animation, to which nothing of an earlier update was done.</summary>
    /// <param name="pose">The pose.</param>
    /// <param name="skin">The skin that the springs were found in.</param>
    /// <param name="world">Room for a matrix for each joint.</param>
    /// <param name="place">Where the character is.</param>
    /// <param name="gravity">The gravity there, in the world.</param>
    /// <param name="deltaSeconds">How long the frame is. Without any time, what swings goes along with the character.</param>
    public void Update(AnimationPose pose, SkinData skin, Span<Matrix4x4> world, in Trs place, Vector3 gravity, float deltaSeconds)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(skin);
        if (_swings.Length == 0)
        {
            return;
        }

        float seconds = float.IsFinite(deltaSeconds) ? MathF.Max(deltaSeconds, 0f) : 0f;
        pose.ComputeWorldMatrices(skin, world);
        TakePose(pose, skin, world);
        float scale = MathF.Max(MathF.Max(MathF.Abs(place.Scale.X), MathF.Abs(place.Scale.Y)), MathF.Max(MathF.Abs(place.Scale.Z), 1e-6f));
        if (_frames == 0 || !IsSound())
        {
            Begin();
        }
        else
        {
            CarryOver(place, scale, seconds);
        }

        _place = place;
        _frames = Math.Min(_frames + 1, 2);

        Vector3 pull = Vector3.Transform(gravity, Quaternion.Conjugate(place.Rotation)) / scale;
        _left += seconds;
        int steps = (int)(_left / Step);
        _left -= steps * Step;
        for (int step = Math.Min(steps, MostSteps); step > 0; step--)
        {
            Go(seconds > 0f ? Math.Clamp(1f - ((_left + ((step - 1) * Step)) / seconds), 0f, 1f) : 1f, pull);
        }

        Turn(pose, skin, _left / Step);
        for (int i = 0; i < _swings.Length; i++)
        {
            _swings[i].HungBefore = _swings[i].Hung;
        }

        _solids.CopyTo(_solidsBefore, 0);
    }

    private void TakePose(AnimationPose pose, SkinData skin, ReadOnlySpan<Matrix4x4> world)
    {
        ReadOnlySpan<JointSprings.Node> nodes = Springs.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            int joint = nodes[i].Joint;
            ref Swing swing = ref _swings[i];
            swing.Local = new JointPlace(pose.Translations[joint], AnimationPose.NormalizeSafe(pose.Rotations[joint]), pose.Scales[joint]);
            if (nodes[i].Above < 0)
            {
                swing.Hung = JointPlace.Of(skin.ParentWorld(joint, world));
            }
            else if (!skin.Joints[joint].ParentTransform.IsIdentity)
            {
                swing.Local = JointPlace.Of(Matrix4x4.CreateScale(swing.Local.Scale) * Matrix4x4.CreateFromQuaternion(swing.Local.Rotation) * Matrix4x4.CreateTranslation(swing.Local.Position) * skin.Joints[joint].ParentTransform);
            }
        }

        for (int i = 0; i < _solids.Length; i++)
        {
            JointSprings.Solid solid = Springs.Solids[i];
            var on = JointPlace.Of(world[solid.Joint]);
            _solids[i] = (on.Position + Vector3.Transform(solid.From, on.Rotation), on.Position + Vector3.Transform(solid.To, on.Rotation));
        }
    }

    // A pose that was not finite for a frame does not stay for ever.
    private bool IsSound()
    {
        foreach (ref readonly Swing swing in _swings.AsSpan())
        {
            if (!float.IsFinite((swing.Tail + swing.Velocity + swing.Head + swing.Way).LengthSquared()))
            {
                return false;
            }
        }

        return true;
    }

    private void Begin()
    {
        ReadOnlySpan<JointSprings.Node> nodes = Springs.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref Swing swing = ref _swings[i];
            (swing.HungBefore, swing.HungSpeed) = (swing.Hung, Vector3.Zero);
            Put(ref swing, nodes[i].Above, 1f);
            Vector3 way = Vector3.Transform(swing.Placed.Scale * nodes[i].Tail, swing.Placed.Rotation);
            swing.Head = swing.Placed.Position;
            swing.Tail = swing.Head + way;
            swing.Velocity = Vector3.Zero;
            swing.Way = swing.WayBefore = nodes[i].Swings ? Vector3.Normalize(way) : Vector3.UnitY;
        }

        _solids.CopyTo(_solidsBefore, 0);
        (_frames, _left, _velocity) = (0, 0f, Vector3.Zero);
    }

    // What was in the space of the model in the frame before, in that of this one. What has jumped takes along what hangs from it.
    private void CarryOver(in Trs place, float scale, float seconds)
    {
        var moved = (Vector3)(place.Position - _place.Position);
        Vector3 velocity = seconds > 0f ? moved / seconds : _velocity;
        bool jumped = seconds <= 0f || (_frames > 1 && Vector3.Distance(moved, _velocity * seconds) > Jump);
        bool isFaster = jumped && seconds > 0f && Vector3.Distance(velocity, _jumped) * seconds <= Jump; // it goes on at the speed that looked like a jump
        Trs before = isFaster || !jumped ? _place : place with { Position = place.Position - (Double3)(_velocity * seconds) }; // as if it had gone on as it did
        Quaternion turn = AnimationPose.NormalizeSafe(Quaternion.Conjugate(place.Rotation) * before.Rotation);
        Vector3 start = isFaster || _frames == 1 ? Vector3.Transform(velocity - _velocity, Quaternion.Conjugate(place.Rotation)) / scale : Vector3.Zero; // one that is made in motion was in motion before
        _jumped = jumped && seconds > 0f ? velocity : new Vector3(float.PositiveInfinity);
        _velocity = jumped && !isFaster ? _velocity : velocity;

        ReadOnlySpan<JointSprings.Node> nodes = Springs.Nodes;
        bool isAnyJump = false;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref Swing swing = ref _swings[i];
            swing.Top = nodes[i].Above < 0 ? i : _swings[nodes[i].Above].Top;
            ref Swing first = ref _swings[swing.Top];
            if (i == swing.Top)
            {
                // The same inside the model: where what it hangs from would have been in the frame before, to be where it is now.
                swing.Jumps = Vector3.Distance(swing.Hung.Position, swing.HungBefore.Position) * scale > JumpInside;
                swing.HungFrom = swing.HungBefore;
                swing.HungBefore = swing.Jumps ? swing.Hung with { Position = swing.Hung.Position - (swing.HungSpeed * seconds) } : swing.HungBefore;
                swing.HungSpeed = swing.Jumps || seconds <= 0f ? swing.HungSpeed : (swing.Hung.Position - swing.HungBefore.Position) / seconds;
                isAnyJump |= swing.Jumps;
            }

            Quaternion turned = turn;
            if (first.Jumps)
            {
                Quaternion jump = AnimationPose.NormalizeSafe(first.HungBefore.Rotation * Quaternion.Conjugate(first.HungFrom.Rotation));
                swing.Head = first.HungBefore.Position + Vector3.Transform(swing.Head - first.HungFrom.Position, jump);
                swing.Tail = first.HungBefore.Position + Vector3.Transform(swing.Tail - first.HungFrom.Position, jump);
                turned *= jump;
            }

            swing.Head = Carried(swing.Head, before, place);
            swing.Tail = Carried(swing.Tail, before, place);
            swing.Velocity = Vector3.Transform(swing.Velocity, turned) + start;
            swing.Way = Vector3.Transform(swing.Way, turned);
            swing.WayBefore = Vector3.Transform(swing.WayBefore, turned);
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref Swing swing = ref _swings[i];
            swing.HungBefore = swing.HungBefore with { Position = Carried(swing.HungBefore.Position, before, place), Rotation = AnimationPose.NormalizeSafe(turn * swing.HungBefore.Rotation) };
        }

        for (int i = 0; i < _solids.Length; i++)
        {
            (Vector3 from, Vector3 to) = isAnyJump ? _solids[i] : _solidsBefore[i];
            _solidsBefore[i] = (Carried(from, before, place), Carried(to, before, place));
        }
    }

    private static Vector3 Carried(Vector3 point, in Trs before, in Trs now) => now.InverseTransformPoint(before.TransformPoint(point));

    // Where a joint is: below the one above it as that one swings, or below what the first hangs from, at a time between the frame before (0) and this one (1).
    private void Put(ref Swing swing, int above, float time)
    {
        JointPlace parent = above >= 0
            ? _swings[above].Placed
            : new JointPlace(Vector3.Lerp(swing.HungBefore.Position, swing.Hung.Position, time), Quaternion.Slerp(swing.HungBefore.Rotation, swing.Hung.Rotation, time), swing.Hung.Scale);
        swing.Placed = new JointPlace(
            parent.Position + Vector3.Transform(parent.Scale * swing.Local.Position, parent.Rotation),
            AnimationPose.NormalizeSafe(parent.Rotation * swing.Local.Rotation),
            parent.Scale * swing.Local.Scale);
    }

    // One step: the tails go on as they did and as they are pulled, and then the joints and the bones between them have their say, some times over. Each pulls at both of its ends, as things do: a chain whose bones only followed
    // the one before would crack like a whip at its end.
    private void Go(float time, Vector3 gravity)
    {
        ReadOnlySpan<JointSprings.Node> nodes = Springs.Nodes;
        float weight = gravity.Length();
        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            Put(ref swing, node.Above, time);
            swing.Force = Vector3.Zero;
            if (!node.Swings)
            {
                continue;
            }

            swing.Force = (gravity * (node.Gravity / node.Lightness)) - (Vector3.Transform(node.Held, swing.Placed.Rotation) * (weight / node.Lightness)) - (swing.Way * (node.Pull * weight));
            if (node.On >= 0)
            {
                _swings[node.On].Force += swing.Way * (node.Pull * node.Reach * weight);
            }

            swing.Placed = swing.Placed with { Rotation = Turned(swing, node) };
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            if (!node.Swings)
            {
                swing.Head = swing.Placed.Position;
                continue;
            }

            // Held back in the air of what it all hangs from: hair does not stream in a train that goes at one speed.
            int top = TopOf(nodes, i);
            Vector3 carried = (_swings[top].Placed.Position - _swings[top].Head) / Step;
            swing.Before = swing.Tail;
            swing.WayBefore = swing.Way;
            swing.Velocity = carried + ((swing.Velocity - carried) * node.Keeps) + (swing.Force * (node.Lightness * Step));
            swing.Tail += swing.Velocity * Step;
            swing.Free = swing.Tail;
        }

        for (int round = 0; round < Rounds; round++)
        {
            Hold(nodes, time);
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            Put(ref swing, node.Above, time);
            swing.Head = swing.Placed.Position;
            if (!node.Swings)
            {
                continue;
            }

            Vector3 bone = Vector3.Transform(swing.Placed.Scale * node.Tail, swing.Placed.Rotation);
            float length = bone.Length();
            if (!(length > 1e-6f))
            {
                continue; // scaled to nothing
            }

            Vector3 along = bone / length;
            Vector3 way = Limited(Direction(swing.Tail - swing.Head, along), along, node.Limit);
            way = OutOfSolids(way, swing.Head, length, i, time);
            way = way + Vector3.One - Vector3.One; // what is nearly nothing is nothing, and so is the speed below: a processor is slow with numbers that go on getting smaller
            swing.Tail = swing.Head + (way * length);
            swing.Velocity = (swing.Tail - swing.Before) / Step;
            swing.Velocity = swing.Velocity.LengthSquared() > 1e-14f * length * length ? swing.Velocity : Vector3.Zero;
            swing.Way = way;
            swing.Placed = swing.Placed with { Rotation = Turned(swing, node) };
        }
    }

    // Has the joints pull the tails to where the animation has them, as the ones above now are, and then the bones keep their length. Each pulls at both of its ends.
    private void Hold(ReadOnlySpan<JointSprings.Node> nodes, float time)
    {
        for (int i = 0; i < nodes.Length; i++)
        {
            _swings[i].Force = Vector3.Zero;
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            Put(ref swing, node.Above, time);
            if (!node.Swings)
            {
                continue;
            }

            Vector3 head = swing.Placed.Position;
            swing.Way = Direction(swing.Tail - head, swing.Way);
            Vector3 bent = head + Vector3.Transform(swing.Placed.Scale * node.Tail, swing.Placed.Rotation) - swing.Tail;
            bent = (bent - (swing.Way * Vector3.Dot(bent, swing.Way))) * node.Stiffness; // across the bone: along it, its length has the say
            swing.Force += bent + ((swing.Free - swing.Tail) / node.Lightness);
            if (node.On >= 0)
            {
                _swings[node.On].Force -= bent * (1f + node.Lever);
                if (nodes[node.On].On is >= 0 and int next)
                {
                    _swings[next].Force += bent * node.Lever;
                }
            }

            swing.Placed = swing.Placed with { Rotation = Turned(swing, node) };
        }

        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            if (node.Swings && node.On >= 0)
            {
                _swings[node.On].Force -= _swings[i].Force * node.Gives;
                if (nodes[node.On].On is >= 0 and int next)
                {
                    _swings[next].Force -= _swings[i].Force * node.GivesNext;
                }
            }
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            if (!node.Swings)
            {
                continue;
            }

            swing.Force *= node.Own; // how far it goes, from here on
            if (node.On >= 0)
            {
                swing.Force -= _swings[node.On].Force * node.Gives;
                if (nodes[node.On].On is >= 0 and int next)
                {
                    swing.Force -= _swings[next].Force * node.GivesNext;
                }
            }

            swing.Tail += swing.Force;
        }

        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            Put(ref swing, node.Above, time);
            if (!node.Swings)
            {
                continue;
            }

            Vector3 way = swing.Tail - swing.Placed.Position;
            float length = (swing.Placed.Scale * node.Tail).Length();
            float now = way.Length();
            float light = node.On >= 0 ? nodes[node.On].Lightness * node.Reach : 0f;
            Vector3 stretched = now > 1e-6f ? way * ((now - length) / (now * (node.Lightness + (light * node.Reach)))) : Vector3.Zero;
            swing.Tail -= stretched * node.Lightness;
            swing.Free -= stretched * node.Lightness;
            if (node.On >= 0)
            {
                _swings[node.On].Tail += stretched * light;
                _swings[node.On].Free += stretched * light;
            }

            swing.Way = Direction(way, swing.Way);
            swing.Placed = swing.Placed with { Rotation = Turned(swing, node) };
        }
    }

    private static int TopOf(ReadOnlySpan<JointSprings.Node> nodes, int node)
    {
        while (nodes[node].Above >= 0)
        {
            node = nodes[node].Above;
        }

        return node;
    }

    // The rotation of a joint, placed as the animation has it, that points its bone where it goes.
    private static Quaternion Turned(in Swing swing, in JointSprings.Node node) =>
        AnimationPose.NormalizeSafe(IkSolver.FromToRotation(Vector3.Transform(swing.Placed.Scale * node.Tail, swing.Placed.Rotation), swing.Way) * swing.Placed.Rotation);

    private static Vector3 Limited(Vector3 way, Vector3 along, float most)
    {
        if (most >= MathF.PI)
        {
            return way;
        }

        float angle = MathF.Acos(Math.Clamp(Vector3.Dot(way, along), -1f, 1f));
        return angle <= most ? way : Direction(Vector3.Transform(along, Quaternion.Slerp(Quaternion.Identity, IkSolver.FromToRotation(along, way), most / angle)), along);
    }

    private Vector3 OutOfSolids(Vector3 way, Vector3 head, float length, int node, float time)
    {
        int count = _solids.Length;
        ReadOnlySpan<float> room = Springs.Room.AsSpan(node * count, count);
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < count; i++)
            {
                Vector3 end = head + (way * length);
                Vector3 nearest = JointSprings.NearestOn(Vector3.Lerp(_solidsBefore[i].From, _solids[i].From, time), Vector3.Lerp(_solidsBefore[i].To, _solids[i].To, time), end);
                Vector3 off = end - nearest;
                if (off.LengthSquared() < room[i] * room[i])
                {
                    way = Direction(nearest + (Direction(off, way) * room[i]) - head, way);
                }
            }
        }

        return way;
    }

    // Turns the joints to where their bones point, between the last two steps, from where the frame has what they hang from.
    private void Turn(AnimationPose pose, SkinData skin, float time)
    {
        ReadOnlySpan<JointSprings.Node> nodes = Springs.Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly JointSprings.Node node = ref nodes[i];
            ref Swing swing = ref _swings[i];
            Put(ref swing, node.Above, 1f);
            if (!node.Swings)
            {
                continue;
            }

            Quaternion turned = swing.Placed.Rotation;
            Vector3 bone = Vector3.Transform(swing.Placed.Scale * node.Tail, turned);
            if (!(bone.LengthSquared() > 1e-12f))
            {
                continue;
            }

            Vector3 way = Direction(Vector3.Lerp(swing.WayBefore, swing.Way, time), swing.Way);
            Quaternion swung = IkSolver.FromToRotation(bone, way);
            swing.Placed = swing.Placed with { Rotation = AnimationPose.NormalizeSafe(swung * turned) };
            Quaternion inParent = node.Above < 0 ? swing.Hung.Rotation : _swings[node.Above].Placed.Rotation * JointPlace.Of(skin.Joints[node.Joint].ParentTransform).Rotation;
            pose.Rotations[node.Joint] = AnimationPose.NormalizeSafe(Quaternion.Conjugate(inParent) * swing.Placed.Rotation);
        }
    }

    private static Vector3 Direction(Vector3 v, Vector3 otherwise) => v.LengthSquared() is > 1e-14f and < float.PositiveInfinity and var square ? v / MathF.Sqrt(square) : otherwise;
}
