using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Graphs;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Host.Editing;
using Weft.Native.CImGui;
using Weft.Rendering.Animation;
using ContentGraphNode = Weft.Content.Graphs.GraphNode;
using ContentGraphPin = Weft.Content.Graphs.GraphPin;

namespace Weft.Editor.Panels;

/// <summary>What the side panel of the animation graph shows of a node: its properties, each with a widget for what it holds, and what it tells scripts while it plays.</summary>
internal static unsafe class AnimationNodeView
{
    private const string ClipProperty = "clip";
    private const string GraphFileProperty = "graph";
    private const string MaskProperty = "mask";
    private const string SkeletonType = "skeleton";
    private const string AnimationGraphType = "animationgraph";

    /// <summary>What a person reads for an asset a node names: the name of a clip of the model, or for one of another file the file's and its own (<c>walk.glb#Walk</c>).</summary>
    public static string AssetText(GraphProperty asset) => ClipText(asset.Value);

    /// <summary>The same of what the property says.</summary>
    public static string ClipText(string asset) => VfsPath.IsVirtual(asset) && AssetRef.TryParse(asset, out AssetRef reference) ? AssetCatalog.NameOf(reference.HasPath ? reference.Path : asset) : asset;

    /// <summary>The path of the graph that a sub-graph node names, or null.</summary>
    public static string? FileOf(EditorContext ctx, ContentGraphNode node) =>
        node.Type == AnimationGraphRegistry.Use && node.FindProperty(GraphFileProperty) is { Value.Length: > 0 } file && AssetRef.TryParse(file.Value, out AssetRef reference)
            ? ctx.Project.Session.World.Assets?.Resolve(reference) ?? (reference.HasPath ? reference.Path : null)
            : null;

    /// <summary>Draws the properties and the events of <paramref name="node"/>. <paramref name="open"/> opens the graph inside a node, or the file it names. <paramref name="plane"/> shows the points of a blend over two parameters, and while the graph is tried <paramref name="playing"/> is what plays it.</summary>
    public static void Draw(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode> open, BlendPlaneView plane, AnimationGraphInstance? playing)
    {
        ImGui.BeginDisabled(model.ReadOnly);
        Gui.PushId(node.Id);
        Gui.SeparatorText("Properties");
        switch (node.Type)
        {
            case AnimationGraphRegistry.Clip:
                DrawClip(ctx, model, node);
                DrawPlaying(model, node, ofClip: true);
                DrawEvents(ctx, model, node);
                break;

            case AnimationGraphRegistry.State:
                DrawState(ctx, model, node, open);
                break;

            case AnimationGraphRegistry.Blend or AnimationGraphRegistry.Layer:
                DrawBlend(ctx, model, node);
                break;

            case AnimationGraphRegistry.Slot:
                DrawSlot(ctx, model, node);
                break;

            case AnimationGraphRegistry.Release:
                DrawRelease(ctx, model, node);
                break;

            case AnimationGraphRegistry.Blend1D:
                DrawBlendAlong(model, node);
                break;

            case AnimationGraphRegistry.Blend2D:
                DrawBlendOver(ctx, model, node, plane, playing);
                break;

            case AnimationGraphRegistry.Machine:
                DrawMachine(ctx, model, node, open);
                break;

            case AnimationGraphRegistry.Use:
                DrawFile(ctx, model, node, open);
                break;

            default:
                TransitionView.Dim(node.Type == AnimationGraphRegistry.AnyState ? "Its transitions may begin whatever state plays." : "This node has no properties.");
                break;
        }

        DrawOthers(model, node);
        Gui.PopId();
        ImGui.EndDisabled();
    }

    // ---- The kinds of nodes -------------------------------------------------------------------------------------------------------------

    private static void DrawState(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode> open)
    {
        string name = Text(node, "name");
        if (Gui.InputText(Gui.Field("Name"), ref name))
        {
            Set(model, node, "name", name, merge: true);
        }

        Gui.Tooltip("Scripts are told which state plays by its name");
        StatePlays plays = GraphEditorModel.PlaysOf(node);
        int chosen = plays == StatePlays.Clip ? 0 : 1;
        if (Ui.Combo(Gui.Field("Plays"), ref chosen, "A clip", "A graph") && model.SetPlays(node.Id, chosen == 0 ? StatePlays.Clip : StatePlays.Graph))
        {
            return; // the node is another one now
        }

        Gui.Tooltip("A graph can blend clips, or hold states of its own");
        if (plays == StatePlays.Clip)
        {
            DrawClip(ctx, model, node);
        }
        else
        {
            DrawOpen(ctx, model, node, open, "Open the graph");
        }

        DrawPlaying(model, node, ofClip: plays == StatePlays.Clip);
        DrawEvents(ctx, model, node);
    }

    private static void DrawMachine(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode> open)
    {
        ContentGraphNode[] states = [.. (node.Inner?.Nodes ?? []).Where(static n => n.Type == AnimationGraphRegistry.State)];
        int start = Array.FindIndex(states, s => s.Id == GraphEditorModel.StartOf(node));
        if (Ui.Combo(Gui.Field("Starts in"), ref start, [.. states.Select(GraphEditorModel.NameOf)]) && start >= 0)
        {
            Set(model, node, "default", states[start].Id);
        }

        DrawOpen(ctx, model, node, open, "Open the states");
    }

    private static void DrawBlend(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        bool isLayer = node.Type == AnimationGraphRegistry.Layer;
        DrawParameter(model, node, "Always the same", "Goes from 0, only the first pose, to 1, only the second");
        if (Text(node, "param").Length == 0)
        {
            DrawNumber(model, node, "weight", isLayer ? "Strength" : "Share", isLayer ? 1f : 0.5f, 0.005f, 0f, 1f, isLayer ? "How much the layer shows over the pose under it" : "How much of the second pose shows");
        }

        if (isLayer)
        {
            DrawOver(ctx, model, node);
        }
        else
        {
            DrawInStep(model, node);
        }
    }

    // Where scripts have actions show.
    private static void DrawSlot(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        string slot = Text(node, "slot");
        if (Gui.InputText(Gui.Field("Slot"), ref slot, hint: "no name"))
        {
            Set(model, node, "slot", slot.Trim(), merge: true);
        }

        Gui.Tooltip("Actions that scripts play in the slot of this name show here, over the pose that comes in: animation:play_action(hero, \"Wave\", \"arms\")");
        DrawOver(ctx, model, node);
        TransitionView.Dim("Without an action the pose goes through as it is.");
    }

    // The goal that is let go while the pose shows: the ground, what the character looks at, or a joint, typed (the graph does not know the model it will play on) or picked from those of the skeletons there are.
    private static void DrawRelease(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        string goal = Text(node, "goal");
        int kind = goal switch { AnimationGraphRegistry.GoalFeet => 0, AnimationGraphRegistry.GoalLook => 1, _ => 2 };
        if (Ui.Combo(Gui.Field("Lets go of"), ref kind, "The ground (Foot IK)", "What it looks at (Look at)", "A goal (IK goal)"))
        {
            goal = kind switch { 0 => AnimationGraphRegistry.GoalFeet, 1 => AnimationGraphRegistry.GoalLook, _ => "" };
            Set(model, node, "goal", goal);
        }

        if (kind == 2)
        {
            if (Gui.InputText(Gui.Field("Joint"), ref goal, hint: "LeftHand"))
            {
                Set(model, node, "goal", goal.Trim(), merge: true);
            }

            Gui.Tooltip("The joint or the socket that the IK goal names");
        }

        DrawParameter(model, node, "Always the same", "Goes from 0, held, to 1, let go");
        if (Text(node, "param").Length == 0)
        {
            DrawNumber(model, node, "weight", "Amount", 1f, 0.005f, 0f, 1f, "1 lets go wholly, 0 not at all");
        }

        TransitionView.Dim("While this pose shows, the character does not reach for the goal. It fades as the pose does.");
    }

    // How a layer or an action is put over the pose under it.
    private static void DrawOver(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        DrawMask(ctx, model, node);
        DrawWord(model, node, "mode", "Shows", "In place of the pose", "Added to the pose", AnimationGraphRegistry.LayerReplaces, AnimationGraphRegistry.LayerAdds, "Added, it leaves what is under it visible: a breath, a recoil, a head that looks aside");
        if (Text(node, "mode") == AnimationGraphRegistry.LayerAdds)
        {
            DrawWord(model, node, "from", "Adds", "What its clips do", "What it is", AnimationGraphRegistry.LayerFromStart, AnimationGraphRegistry.LayerFromRest, "What its clips do away from their first frame, or how the pose differs from the rest pose");
        }

        bool keeps = Text(node, "space") == AnimationGraphRegistry.LayerInCharacter;
        if (Gui.FieldCheckbox("Keeps direction", ref keeps))
        {
            Set(model, node, "space", keeps ? AnimationGraphRegistry.LayerInCharacter : AnimationGraphRegistry.LayerInJoints);
        }

        Gui.Tooltip("The part of the body points where the layer has it in the character, whatever the hips do under it: a weapon stays on its target");
    }

    private static void DrawBlendAlong(GraphEditorModel model, ContentGraphNode node)
    {
        DrawParameter(model, node, "Choose one", "The parameter the blend follows");
        DrawInStep(model, node);
        string parameter = Text(node, "param");
        Gui.SeparatorText(parameter.Length > 0 ? $"Plays alone when {parameter} is" : "Plays alone at");
        float[] values = BlendThresholds.Of(node);
        IReadOnlyList<(int Index, ContentGraphPin Pin, ContentGraphNode Source)> inputs = model.FedInputs(node);
        foreach ((int index, ContentGraphPin pin, ContentGraphNode source) in inputs)
        {
            Gui.PushId(pin.Name);
            float value = values[index];
            if (Gui.DragFloat(Gui.Field(PoseText(source)), ref value, 0.01f, -1e6f, 1e6f, "%.3g"))
            {
                values[index] = value;
                model.SetProperty(node.Id, BlendThresholds.ToProperty(values), merge: true);
            }

            Gui.PopId();
        }

        if (inputs.Count == 0)
        {
            TransitionView.Dim("Link a pose to its inputs: each then has a value here.");
        }
    }

    private static void DrawBlendOver(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, BlendPlaneView plane, AnimationGraphInstance? playing)
    {
        DrawParameter(model, node, "Choose one", "The parameter that goes from left to right", "param", "Across");
        DrawParameter(model, node, "Choose one", "The parameter that goes from the bottom to the top", "paramY", "Up");
        DrawInStep(model, node);
        ImGui.Spacing();
        plane.Draw(ctx, model, node, playing);
        Vector2[] points = BlendPoints.Of(node);
        IReadOnlyList<(int Index, ContentGraphPin Pin, ContentGraphNode Source)> inputs = model.FedInputs(node);
        foreach ((int index, ContentGraphPin pin, ContentGraphNode source) in inputs)
        {
            Gui.PushId(pin.Name);
            Span<double> place = [points[index].X, points[index].Y];
            if (Gui.DragDoubles(Gui.Field(PoseText(source)), place, 0.01, double.NaN, double.NaN, "%.3g") && float.IsFinite((float)place[0]) && float.IsFinite((float)place[1]))
            {
                model.SetBlendPoint(node.Id, index, new Vector2((float)place[0], (float)place[1]));
            }

            Gui.PopId();
        }

        TransitionView.Dim(inputs.Count == 0 ? "Drop a clip on the plane, or link a pose to its inputs: each has a point where it plays alone." : "Drag the points, or drop a clip on the plane to add it.");
    }

    private static void DrawInStep(GraphEditorModel model, ContentGraphNode node) =>
        DrawFlag(model, node, "sync", "In step", false, "Clips of different lengths play in the same rhythm, so that the feet of a walk and a run meet the ground together");

    /// <summary>What a person reads for a pose that is linked to a blend: the clip, or the name of the node.</summary>
    public static string PoseText(ContentGraphNode source) => source.FindProperty(ClipProperty) is { Value.Length: > 0 } clip ? AssetText(clip) : GraphEditorModel.NameOf(source);

    /// <summary>The clip that a file or a clip dropped from the Assets panel is, or null: of a model file the first.</summary>
    public static string? ClipOf(AssetCatalog catalog, string dropped) =>
        AssetPart.TrySplit(dropped, out _, out _) ? dropped : AssetKinds.TypeOfPath(dropped) == "model" && catalog.ClipsOf(dropped) is [string first, ..] ? AssetPart.Join(dropped, first) : null;

    private static void DrawFile(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode> open)
    {
        AssetPicker picker = ctx.Project.Catalog.PickerFor(AnimationGraphType);
        if (DrawAsset(ctx, model, node, GraphFileProperty, "Graph", picker, "Pick an animation graph", dropped => AssetKinds.TypeOfPath(dropped) == AnimationGraphType ? dropped : null) is { } picked)
        {
            model.SetProperty(node.Id, GraphProperty.Asset(GraphFileProperty, ctx.Project.Catalog.RefOf(picked)));
        }

        if (FileOf(ctx, node) is not null)
        {
            DrawOpen(ctx, model, node, open, "Open it");
        }

        TransitionView.Dim("Its parameters join those of this graph: one of the same name is the same.");
    }

    // ---- Fields -------------------------------------------------------------------------------------------------------------------------

    // The clip of a node: the name of one of the model's, typed (the graph does not know the model it will play on), or one of another file, picked from the list of the clips there are or dropped as a model file.
    private static void DrawClip(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        AssetCatalog catalog = ctx.Project.Catalog;
        string? picked = DrawAsset(ctx, model, node, ClipProperty, "Clip", catalog.PickerFor(AssetCatalog.ClipType), "Pick a clip of a model file", dropped => ClipOf(catalog, dropped));
        if (picked is not null)
        {
            model.SetProperty(node.Id, GraphProperty.Asset(ClipProperty, catalog.RefOf(picked)));
        }
    }

    // The part of the body that a layer is for: a mask of one of the skeletons there are, or a joint, typed (the graph does not know the model it will play on).
    private static void DrawMask(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        Gui.PushId(MaskProperty);
        string mask = Text(node, MaskProperty);
        if (Gui.InputText(Gui.Field("Part of the body", ImGui.GetFrameHeight() + 6f + ImGui.GetStyle()->ItemInnerSpacing.X), ref mask, hint: "all of it"))
        {
            Set(model, node, MaskProperty, mask.Trim(), merge: true);
        }

        Gui.Tooltip("A mask of the model's skeleton (UpperBody), or a joint: it is then for that and those that hang from it");
        ImGui.SameLine(0f, ImGui.GetStyle()->ItemInnerSpacing.X);
        if (IconUi.IconButton(ctx.Icons, IconId.Expand, "pick_mask", "Pick a mask of a skeleton of the project"))
        {
            Gui.OpenMenu("masks");
        }

        if (Gui.BeginPopup("masks"))
        {
            if (Gui.MenuItem("All of it"))
            {
                Set(model, node, MaskProperty, "");
            }

            IReadOnlyList<(string Name, string Skeletons)> masks = MasksOf(ctx);
            foreach ((string name, string skeletons) in masks)
            {
                if (Gui.MenuItem(name))
                {
                    Set(model, node, MaskProperty, name);
                }

                Gui.Tooltip($"Of {skeletons}");
            }

            if (masks.Count == 0)
            {
                _ = Gui.MenuItem("No skeleton of the project has masks", enabled: false);
            }

            Gui.EndPopup();
        }

        Gui.PopId();
    }

    /// <summary>The masks of the skeletons of the project, by name, and the files that have each.</summary>
    internal static IReadOnlyList<(string Name, string Skeletons)> MasksOf(EditorContext ctx) =>
    [
        .. ctx.Project.Catalog.Entries(SkeletonType)
            .SelectMany(file => (ctx.Project.Session.Models.Skeletons.Find(ctx.Project.Catalog.RefOf(file.Path))?.Masks ?? []).Select(mask => (mask.Name, File: VfsPath.FileName(file.Path))))
            .GroupBy(static mask => mask.Name)
            .Select(static mask => (mask.Key, string.Join(", ", mask.Select(static m => m.File))))
            .OrderBy(static mask => mask.Key, StringComparer.OrdinalIgnoreCase),
    ];

    // How a clip or a graph is played.
    private static void DrawPlaying(GraphEditorModel model, ContentGraphNode node, bool ofClip)
    {
        if (ofClip)
        {
            DrawFlag(model, node, "loop", "Loops", true, "Begins again when it has ended; without it, it stays at its last pose");
        }

        DrawNumber(model, node, "speed", "Speed", 1f, 0.01f, -100f, 100f, "1 is as it was made, 2 twice as fast; below 0 it plays backwards");
        DrawNumber(model, node, "offset", "Starts at", 0f, 0.005f, 0f, 1f, "Where in the clip it begins: 0 at its start, 0.5 half way");
        DrawFlag(model, node, "mirror", "Mirrored", false, "What the left side does, the right side does");
    }

    private static string? DrawAsset(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, string property, string label, AssetPicker picker, string pick, Func<string, string?> accept)
    {
        Gui.PushId(property);
        string value = Text(node, property);
        string field = Gui.Field(label, ImGui.GetFrameHeight() + 6f + ImGui.GetStyle()->ItemInnerSpacing.X);
        if (Gui.InputText(field, ref value))
        {
            Set(model, node, property, value, merge: true);
        }

        if (VfsPath.IsVirtual(value))
        {
            Gui.Tooltip(value);
        }

        string? picked = null;
        if (Gui.BeginDropTarget())
        {
            picked = Gui.AcceptText("ASSET") is { } dropped ? accept(dropped) : null;
            Gui.EndDropTarget();
        }

        ImGui.SameLine(0f, ImGui.GetStyle()->ItemInnerSpacing.X);
        if (IconUi.IconButton(ctx.Icons, IconId.Animation, "pick_asset", pick))
        {
            picker.Open();
            Gui.OpenMenu("pick");
        }

        picked = AssetPictures.DrawPicker(picker, ctx.Icons, ctx.Thumbnails) ?? picked;
        Gui.PopId();
        return picked;
    }

    // The parameter a blend follows: those that are numbers, or yes or no. One that is not there is shown as it is.
    private static void DrawParameter(GraphEditorModel model, ContentGraphNode node, string none, string says, string property = "param", string label = "Follows")
    {
        string now = Text(node, property);
        List<string> names = [none, .. model.Root.Parameters.Where(static p => p.Type != GraphParameterType.Trigger).Select(static p => p.Name)];
        int chosen = now.Length == 0 ? 0 : names.IndexOf(now, 1);
        bool isThere = chosen >= 0;
        if (!isThere)
        {
            chosen = names.Count;
            names.Add($"{now} ({(model.Root.FindParameter(now) is null ? "not there" : "a trigger")})");
        }

        if (Ui.Combo(Gui.Field(label), ref chosen, [.. names]) && (isThere || chosen < names.Count - 1))
        {
            Set(model, node, property, chosen == 0 ? "" : names[chosen]);
        }

        Gui.Tooltip(says);
    }

    private static void DrawNumber(GraphEditorModel model, ContentGraphNode node, string property, string label, float usual, float speed, float min, float max, string says)
    {
        float value = float.TryParse(Text(node, property), NumberStyles.Float, CultureInfo.InvariantCulture, out float number) && float.IsFinite(number) ? number : usual;
        if (Gui.DragFloat(Gui.Field(label), ref value, speed, min, max, "%.3g"))
        {
            Set(model, node, property, AnimationGraphText.Number(value), merge: true);
        }

        Gui.Tooltip(says);
    }

    private static void DrawFlag(GraphEditorModel model, ContentGraphNode node, string property, string label, bool usual, string says)
    {
        bool value = bool.TryParse(Text(node, property), out bool flag) ? flag : usual;
        if (Gui.FieldCheckbox(label, ref value))
        {
            Set(model, node, property, value ? "true" : "false");
        }

        Gui.Tooltip(says);
    }

    // A property that is one of two words. A word that is neither is shown as the first, and is a problem of the graph.
    private static void DrawWord(GraphEditorModel model, ContentGraphNode node, string property, string label, string usual, string other, string usualWord, string otherWord, string says)
    {
        int chosen = Text(node, property) == otherWord ? 1 : 0;
        if (Ui.Combo(Gui.Field(label), ref chosen, usual, other))
        {
            Set(model, node, property, chosen == 1 ? otherWord : usualWord);
        }

        Gui.Tooltip(says);
    }

    private static void DrawOpen(EditorContext ctx, GraphEditorModel model, ContentGraphNode node, Action<ContentGraphNode> open, string label)
    {
        ImGui.EndDisabled(); // what is read-only can be looked at
        if (IconUi.Button(ctx.Icons, IconId.FolderOpen, label))
        {
            open(node);
        }

        ImGui.BeginDisabled(model.ReadOnly);
    }

    // What the file says and the type of the node knows nothing of: written by hand, or by a newer engine.
    private static void DrawOthers(GraphEditorModel model, ContentGraphNode node)
    {
        AnimationNodeDef? def = AnimationGraphRegistry.Find(node.Type);
        GraphProperty[] others = [.. node.Properties.Where(p => !p.IsRef && def?.DefaultProperties.ContainsKey(p.Name) != true)];
        if (others.Length == 0)
        {
            return;
        }

        Gui.SeparatorText("Others in the file");
        foreach (GraphProperty property in others)
        {
            string value = property.Value;
            if (Gui.InputText(Gui.Field(property.Name), ref value))
            {
                Set(model, node, property.Name, value, merge: true);
            }
        }
    }

    // ---- Events -------------------------------------------------------------------------------------------------------------------------

    private static readonly (GraphEventMoment Moment, string Text)[] s_moments = [(GraphEventMoment.Enter, "On entering"), (GraphEventMoment.Leave, "On leaving"), (GraphEventMoment.Time, "At (s)")];

    // What scripts are told: a state when it is entered and left, a clip when it comes past a time.
    private static void DrawEvents(EditorContext ctx, GraphEditorModel model, ContentGraphNode node)
    {
        Gui.SeparatorText("Events");
        bool isState = node.Type == AnimationGraphRegistry.State;
        (GraphEventMoment Moment, string Text)[] moments = !isState ? s_moments[2..] : node.Inner is null ? s_moments : s_moments[..2];
        float gap = ImGui.GetStyle()->ItemInnerSpacing.X;
        float room = Gui.Available.X - ImGui.GetFrameHeight() - 6f - (3f * gap);
        for (int i = 0; i < node.Events.Count; i++)
        {
            Gui.PushId(i);
            GraphEvent item = node.Events[i];
            int moment = Array.FindIndex(moments, m => m.Moment == item.Moment);
            float used = 0f;
            if (isState)
            {
                ImGui.SetNextItemWidth(room * 0.36f);
                if (Ui.Combo("##moment", ref moment, [.. moments.Select(static m => m.Text)]) && moment >= 0)
                {
                    Change(model, node, i, item with { Moment = moments[moment].Moment, Time = 0f });
                }

                used = room * 0.36f;
                Gui.SameLine(gap);
            }

            if (item.Moment == GraphEventMoment.Time)
            {
                float time = item.Time;
                ImGui.SetNextItemWidth(room * 0.22f);
                if (Gui.DragFloat("##time", ref time, 0.005f, 0f, GraphDocument.MaxSeconds, "%.2f"))
                {
                    Change(model, node, i, item with { Time = time }, merge: true);
                }

                Gui.Tooltip("The second of the clip");
                used += room * 0.22f;
                Gui.SameLine(gap);
            }

            string name = item.Name;
            ImGui.SetNextItemWidth(room - used);
            if (Gui.InputText("##event", ref name, hint: "what scripts are told") && name.Length <= GraphDocument.MaxTitleLength)
            {
                Change(model, node, i, item with { Name = name }, merge: true);
            }

            ImGui.SameLine(Gui.Available.X + ImGui.GetCursorPosX() - ImGui.GetFrameHeight() - 6f, 0f);
            bool remove = IconUi.IconButton(ctx.Icons, IconId.Close, "remove", "Take the event away");
            Gui.PopId();
            if (remove)
            {
                _ = model.SetEvents(node.Id, [.. node.Events.Where((_, at) => at != i)]);
                return;
            }
        }

        if (IconUi.Button(ctx.Icons, IconId.New, "Add an event"))
        {
            _ = model.SetEvents(node.Id, [.. node.Events, new GraphEvent("event", moments[0].Moment)]);
        }

        Gui.Tooltip("Scripts are told of it with the events of the clips: a step, a hit, a door that opens");
    }

    private static void Change(GraphEditorModel model, ContentGraphNode node, int at, GraphEvent item, bool merge = false) =>
        model.SetEvents(node.Id, [.. node.Events.Select((e, i) => i == at ? item : e)], merge);

    private static string Text(ContentGraphNode node, string property) => node.FindProperty(property)?.Value ?? "";

    private static void Set(GraphEditorModel model, ContentGraphNode node, string property, string value, bool merge = false) => model.SetProperty(node.Id, GraphProperty.Text(property, value), merge);
}
