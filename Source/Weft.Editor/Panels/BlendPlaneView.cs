using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Native.CImGui;
using Weft.Rendering.Animation;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>
/// The plane of a blend over two parameters: its poses at their points, which are dragged, and the triangles between them. A clip that is dropped on it is added there. While the graph is tried it shows where the parameters
/// are, and a drag beside the points moves them.
/// </summary>
internal sealed unsafe class BlendPlaneView
{
    private const float Reach = 11f; // how near a point the pointer takes it

    // What is dragged: the number of an input, or the place of the parameters. The plane does not follow a point that is dragged: it would run away from the pointer.
    private int _dragged = -1;
    private bool _movesPlace;
    private BlendPlaneFrame? _held;

    /// <summary>Draws the plane of <paramref name="node"/>, as wide as there is room.</summary>
    public void Draw(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, AnimationGraphInstance? playing)
    {
        IReadOnlyList<(int Index, ContentGraphPin Pin, ContentGraphNode Source)> inputs = model.FedInputs(node);
        Vector2[] all = BlendPoints.Of(node);
        Vector2[] points = [.. inputs.Select(input => all[input.Index])];
        string across = node.FindProperty("param")?.Value ?? "";
        string up = node.FindProperty("paramY")?.Value ?? "";
        Vector2? live = playing is null ? null : new Vector2(playing.GetParam(across), playing.GetParam(up));

        Vector2 corner = Gui.CursorScreen;
        float width = MathF.Max(80f, Gui.Available.X);
        var size = new Vector2(width, MathF.Min(width, Gui.Scaled(260f)));
        BlendPlaneFrame frame = _held is { } held && held.Size == size ? held : BlendPlaneFrame.Around(points, size);
        Gui.InvisibleButton("plane", size);
        bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
        Vector2 pointer = Gui.Mouse - corner;
        int near = Nearest(points, frame, pointer);
        if (ImGui.IsItemActivated())
        {
            _held = frame;
            _dragged = near >= 0 ? inputs[near].Index : -1;
            _movesPlace = near < 0 && playing is not null;
        }

        if (!ImGui.IsItemActive())
        {
            _held = null;
            _dragged = -1;
            _movesPlace = false;
        }
        else if (_dragged >= 0 && ImGui.IsMouseDragging(ImGuiMouseButton.Left, -1f))
        {
            model.SetBlendPoint(node.Id, _dragged, frame.ToPlane(pointer));
        }
        else if (_movesPlace && frame.ToPlane(pointer) is var place)
        {
            _ = playing!.SetParam(across, place.X);
            _ = playing.SetParam(up, place.Y);
        }

        if (Gui.BeginDropTarget())
        {
            if (Gui.AcceptText("ASSET") is { } dropped && AnimationNodeView.ClipOf(ctx.Project.Catalog, dropped) is { } clip)
            {
                _ = model.AddBlendClip(node.Id, GraphProperty.Asset("clip", ctx.Project.Catalog.RefOf(clip)), frame.ToPlane(pointer));
            }

            Gui.EndDropTarget();
        }

        if (hovered && _dragged < 0 && !_movesPlace)
        {
            Gui.Tooltip(near >= 0 ? $"{AnimationNodeView.PoseText(inputs[near].Source)}: drag it to where it plays alone" : playing is not null ? "Drag to move the parameters" : "Tick Try it to see where the parameters are");
        }

        ImDrawList* draw = ImGui.GetWindowDrawList();
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(corner), Gui.V(corner + size), GraphStyle.Background, 3f, ImDrawFlags.None);
        ImGui.ImDrawListPushClipRect(draw, Gui.V(corner), Gui.V(corner + size), true);
        Vector2 middle = corner + frame.ToPicture(Vector2.Zero);
        Line(draw, new Vector2(corner.X, middle.Y), new Vector2(corner.X + size.X, middle.Y), GraphStyle.GridMajor, 1f);
        Line(draw, new Vector2(middle.X, corner.Y), new Vector2(middle.X, corner.Y + size.Y), GraphStyle.GridMajor, 1f);

        var plane = new BlendPlane(points);
        Vector2 At(int point) => corner + frame.ToPicture(points[point]);
        foreach ((int a, int b, int c) in plane.Triangles)
        {
            ImGui.ImDrawListAddTriangleFilled(draw, Gui.V(At(a)), Gui.V(At(b)), Gui.V(At(c)), GraphStyle.WithAlpha(GraphStyle.Transition, 22));
        }

        foreach ((int a, int b) in plane.Triangles.SelectMany(static t => new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) }).Concat(plane.Edges).Select(static e => (Math.Min(e.Item1, e.Item2), Math.Max(e.Item1, e.Item2))).Distinct())
        {
            Line(draw, At(a), At(b), GraphStyle.WithAlpha(GraphStyle.Transition, 110), 1f);
        }

        float[] shares = live is { } now ? Shares(plane, now) : new float[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            bool hot = inputs[i].Index == _dragged || (hovered && _dragged < 0 && !_movesPlace && i == near);
            uint colour = shares[i] > 0.005f ? GraphStyle.Good : GraphStyle.Transition;
            ImGui.ImDrawListAddCircleFilled(draw, Gui.V(At(i)), Gui.Scaled(4f + (3f * shares[i]) + (hot ? 1.5f : 0f)), hot ? GraphStyle.Selection : colour, 0);
            string name = AnimationNodeView.PoseText(inputs[i].Source);
            Text(draw, At(i), Gui.Scaled(10f), corner.X + size.X, shares[i] > 0.005f ? $"{name} {shares[i] * 100f:0}%" : name, GraphStyle.PinText);
        }

        if (live is { } here)
        {
            Vector2 spot = corner + Vector2.Clamp(frame.ToPicture(here), Vector2.Zero, size); // at the border when it is farther out
            ImGui.ImDrawListAddCircle(draw, Gui.V(spot), Gui.Scaled(6f), GraphStyle.Good, 0, 2f, ImDrawFlags.None);
            Line(draw, spot - new Vector2(Gui.Scaled(9f), 0f), spot + new Vector2(Gui.Scaled(9f), 0f), GraphStyle.Good, 1f);
            Line(draw, spot - new Vector2(0f, Gui.Scaled(9f)), spot + new Vector2(0f, Gui.Scaled(9f)), GraphStyle.Good, 1f);
        }

        uint dim = GraphStyle.WithAlpha(GraphStyle.PinText, 130);
        float line = ImGui.GetTextLineHeight();
        Text(draw, new Vector2(corner.X + size.X, middle.Y + (line * 0.6f)), Gui.Scaled(4f), corner.X + size.X, across, dim);
        Text(draw, new Vector2(middle.X, corner.Y + (line * 0.7f)), Gui.Scaled(4f), corner.X + size.X, up, dim);
        ImGui.ImDrawListPopClipRect(draw);
    }

    private static int Nearest(Vector2[] points, BlendPlaneFrame frame, Vector2 pointer)
    {
        int nearest = -1;
        float least = Gui.Scaled(Reach);
        for (int i = 0; i < points.Length; i++)
        {
            float far = Vector2.Distance(frame.ToPicture(points[i]), pointer);
            if (far < least)
            {
                (nearest, least) = (i, far);
            }
        }

        return nearest;
    }

    // How much of each pose shows.
    private static float[] Shares(BlendPlane plane, Vector2 at)
    {
        var shares = new float[plane.Points.Count];
        BlendPlace place = plane.Place(at);
        void Add(int point, float share)
        {
            if (point >= 0)
            {
                shares[point] += share;
            }
        }

        Add(place.A, (1f - place.MixB) * (1f - place.MixC));
        Add(place.B, place.MixB * (1f - place.MixC));
        Add(place.C, place.MixC);
        return shares;
    }

    private static void Line(ImDrawList* draw, Vector2 from, Vector2 to, uint colour, float thickness) => ImGui.ImDrawListAddLine(draw, Gui.V(from), Gui.V(to), colour, thickness, ImDrawFlags.None);

    // On the right of a point, or on its left when the plane ends before the text does.
    private static void Text(ImDrawList* draw, Vector2 point, float gap, float right, string text, uint colour)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            float width = ImGui.CalcTextSize(bytes, null, false, -1f).X;
            var at = new Vector2(point.X + gap + width > right ? point.X - gap - width : point.X + gap, point.Y - (ImGui.GetTextLineHeight() * 0.5f));
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), colour, bytes, null);
        }
    }
}
