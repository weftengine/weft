using System;
using System.IO;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Weft.Editor.Graphs;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Editing the graphs inside the nodes of an animation graph, and the states and transitions of its state machines.</summary>
public sealed class AnimationGraphEditorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("weft-animation-editor").FullName;
    private readonly VirtualFileSystem _files = new();

    public AnimationGraphEditorTests() => _files.Mount("res://", new DirectorySource(_root, writable: true));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GraphEditorModel Open(GraphDocument document, string path = "res://hero.wagh")
    {
        _files.WriteAllText(path, document.ToXml());
        return new GraphEditorModel(_files, path, AnimationGraphRegistry.CreateNode);
    }

    /// <summary>A new graph whose state machine, <paramref name="machine"/>, was entered.</summary>
    private GraphEditorModel OpenMachine(out string machine)
    {
        GraphEditorModel model = Open(AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()));
        machine = model.AddNode(AnimationGraphRegistry.Machine, 100f, 300f).Id;
        Assert.True(model.LinkToNode(machine, "out", GraphPinDirection.Out, model.Document.Nodes.First(static n => n.Type == AnimationGraphRegistry.Output).Id));
        Assert.False(model.IsMachine);
        Assert.True(model.Enter(machine));
        Assert.True(model.IsMachine);
        return model;
    }

    [Fact]
    public void AnEditInsideANodeIsOneOfTheFile()
    {
        GraphEditorModel model = OpenMachine(out string machine);
        GraphNode first = Assert.Single(model.Document.Nodes);
        Assert.Equal((first.Id, "State"), (model.StartState, GraphEditorModel.NameOf(first)));
        GraphNode run = model.AddNode(AnimationGraphRegistry.State, 200f, 0f);
        Assert.Equal("State 2", GraphEditorModel.NameOf(run));
        model.SetProperty(run.Id, GraphProperty.Text("name", "Run"));
        model.SetProperty(first.Id, GraphProperty.Text("clip", "Idle"));
        Assert.True(model.SetPlays(run.Id, StatePlays.Graph));
        Assert.True(model.Enter(run.Id));
        Assert.False(model.IsMachine);
        model.SetProperty("n1", GraphProperty.Text("clip", "Run"));
        Assert.Equal(["", "State Machine", "Run"], model.Levels().Select(static level => level.Name));

        Assert.True(model.Save(), model.SaveProblem);
        GraphDocument saved = GraphDocument.Load(_files, model.Path);
        Assert.Equal(model.Root.ToXml(), saved.ToXml());
        Assert.Equal("Run", saved.FindNode(machine)!.Inner!.FindNode(run.Id)!.Inner!.FindNode("n1")!.FindProperty("clip")!.Value);
        Assert.True(model.LastAnimationCompile!.Success, string.Join(" ", model.LastAnimationCompile.Diagnostics));

        model.Reload();                                                   // what is read again is shown where it was
        Assert.Equal([machine, run.Id], model.Level);
        Assert.True(model.GoTo([]));
        Assert.Same(model.Root, model.Document);
        Assert.False(model.Enter("n1"));                                  // a clip has no graph
        Assert.False(model.GoTo([machine, "nothing"]));
        Assert.Equal([machine], model.Level);
    }

    [Fact]
    public void AnUndoneEditIsShownWhereItWasMade()
    {
        GraphEditorModel model = OpenMachine(out string machine);
        GraphNode state = model.AddNode(AnimationGraphRegistry.State, 200f, 0f);
        model.GoTo([]);
        model.SetProperty(machine, GraphProperty.Text("default", state.Id));
        Assert.True(model.Undo());
        Assert.Empty(model.Level);
        Assert.True(model.Undo());
        Assert.Equal([machine], model.Level);
        Assert.Null(model.Document.FindNode(state.Id));
        Assert.True(model.Undo());                                        // its link, and the machine itself
        Assert.True(model.Undo());
        Assert.Empty(model.Level);
        Assert.Null(model.Document.FindNode(machine));
        Assert.True(model.Redo());
        Assert.True(model.Redo());
        Assert.True(model.Redo());
        Assert.Equal([machine], model.Level);
        Assert.NotNull(model.Document.FindNode(state.Id));
    }

    [Fact]
    public void ANodeThatIsEnteredAndIsGoneInTheFileIsLeft()
    {
        GraphEditorModel model = OpenMachine(out _);
        Assert.True(model.Save());
        _files.WriteAllText(model.Path, AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        Assert.True(model.FollowDisk());
        Assert.Empty(model.Level);
        Assert.Same(model.Root, model.Document);
    }

    [Fact]
    public void TransitionsAreAddedOrderedAndGoWithTheirStates()
    {
        GraphEditorModel model = OpenMachine(out _);
        string idle = model.Document.Nodes[0].Id;
        string walk = model.AddNode(AnimationGraphRegistry.State, 200f, 0f).Id;
        string any = model.AddNode(AnimationGraphRegistry.AnyState, 0f, 200f).Id;
        Assert.Equal(0, model.AddTransition(idle, walk));
        Assert.Equal(1, model.AddTransition(any, idle));
        Assert.Equal(-1, model.AddTransition(idle, any));                 // nothing goes to any state
        Assert.Equal(-1, model.AddTransition(idle, "nothing"));
        Assert.Equal(2, model.AddStateAfter(idle, 400f, 0f));
        string run = model.Document.Transitions[2].To;
        Assert.Equal("State 3", GraphEditorModel.NameOf(model.Document.FindNode(run)!));

        Assert.True(model.SetTransition(0, model.Document.Transitions[0] with { Conditions = [new GraphCondition("speed", TransitionCompare.Greater, "0.1")] }));
        Assert.False(model.SetTransition(0, model.Document.Transitions[0] with { Conditions = [new GraphCondition("speed", TransitionCompare.Greater, "0.1")] }));
        Assert.True(model.SetTransition(0, model.Document.Transitions[0] with { Duration = 0.3f }, merge: true));
        Assert.True(model.SetTransition(0, model.Document.Transitions[0] with { Duration = 0.4f }, merge: true));
        Assert.True(model.Undo());
        Assert.Equal(GraphTransition.DefaultDuration, model.Document.Transitions[0].Duration);
        Assert.True(model.Redo());

        Assert.Equal([0, 2], model.TransitionsFrom(idle));
        Assert.Equal(-1, model.MoveTransition(0, -1));
        Assert.Equal(2, model.MoveTransition(0, 1));                      // tried after the one to the third state: any state's stays where it is
        Assert.Equal([(idle, run), (any, idle), (idle, walk)], model.Document.Transitions.Select(static t => (t.From, t.To)));

        Assert.True(model.RemoveNode(run));
        Assert.Equal([(any, idle), (idle, walk)], model.Document.Transitions.Select(static t => (t.From, t.To)));
        Assert.True(model.RemoveTransition(0));
        Assert.Equal((idle, walk), (model.Document.Transitions[0].From, model.Document.Transitions[0].To));
        Assert.True(model.Save(), model.SaveProblem);
    }

    [Fact]
    public void AMachineStartsInAStateThatItHas()
    {
        GraphEditorModel model = OpenMachine(out string machine);
        string first = model.Document.Nodes[0].Id;
        string any = model.AddNode(AnimationGraphRegistry.AnyState, 0f, 200f).Id, second = model.AddNode(AnimationGraphRegistry.State, 200f, 0f).Id;
        Assert.False(model.SetStartState(any));
        Assert.True(model.SetStartState(second));
        Assert.Equal(second, model.StartState);
        Assert.True(model.RemoveNode(second));
        Assert.Equal((first, first), (model.StartState, model.Root.FindNode(machine)!.FindProperty("default")!.Value));
        Assert.True(model.Undo());
        Assert.Equal(second, model.StartState);
        Assert.True(model.Remove([first, second], []));
        Assert.Null(model.StartState);
        Assert.Equal(model.AddNode(AnimationGraphRegistry.State, 0f, 0f).Id, model.StartState);
        Assert.False(model.LastAnimationCompile!.Success);                // it has no clip, and that is all that is wrong
        Assert.Single(model.LastAnimationCompile.Problems);
    }

    [Fact]
    public void AStateKeepsItsClipWhenItGetsAGraphAndGivesItBack()
    {
        GraphEditorModel model = OpenMachine(out _);
        string state = model.Document.Nodes[0].Id;
        model.SetProperty(state, GraphProperty.Text("clip", "Walk"));
        model.SetProperty(state, GraphProperty.Text("mirror", "true"));
        model.SetProperty(state, GraphProperty.Text("speed", "2"));
        Assert.True(model.SetEvents(state, [new GraphEvent("Go", GraphEventMoment.Enter), new GraphEvent("Step", GraphEventMoment.Time, 0.3f)]));
        Assert.True(model.LastAnimationCompile!.Success, string.Join(" ", model.LastAnimationCompile.Diagnostics));

        Assert.True(model.SetPlays(state, StatePlays.Graph));
        GraphNode with = model.Document.FindNode(state)!;
        GraphNode clip = with.Inner!.Nodes.First(static n => n.Type == AnimationGraphRegistry.Clip);
        Assert.Equal(("Walk", "true", "1", "2"), (clip.FindProperty("clip")!.Value, clip.FindProperty("mirror")!.Value, clip.FindProperty("speed")!.Value, with.FindProperty("speed")!.Value));
        Assert.Equal(("Go", "Step"), (Assert.Single(with.Events).Name, Assert.Single(clip.Events).Name));
        Assert.True(model.LastAnimationCompile!.Success, string.Join(" ", model.LastAnimationCompile.Diagnostics));

        GraphNode copy = model.DuplicateNode(state, 40f, 40f)!;
        Assert.Equal(("State 2", 2), (GraphEditorModel.NameOf(copy), copy.Inner!.Nodes.Count));
        Assert.True(model.SetPlays(state, StatePlays.Clip));
        GraphNode without = model.Document.FindNode(state)!;
        Assert.Null(without.Inner);
        Assert.Equal(("Walk", 2), (without.FindProperty("clip")!.Value, without.Events.Count));
    }

    [Fact]
    public void AGraphIsCompiledWithTheOnesItUses()
    {
        _files.WriteAllText("res://legs.wagh", AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        GraphNode use = AnimationGraphRegistry.CreateNode("u", AnimationGraphRegistry.Use, 0f, 0f) with { Properties = [GraphProperty.Text("graph", "res://legs.wagh")] };
        GraphEditorModel model = Open(AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()) with { Nodes = [use, AnimationGraphRegistry.CreateNode("o", AnimationGraphRegistry.Output, 0f, 0f)], Links = [new GraphLink("u", "out", "o", "in")] });
        Assert.True(model.LastAnimationCompile!.Success, string.Join(" ", model.LastAnimationCompile.Diagnostics));
        model.SetProperty("u", GraphProperty.Text("graph", "res://hero.wagh"));
        Assert.Contains("uses itself", Assert.Single(model.LastAnimationCompile!.Problems).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AParameterIsRenamedWhereverItIsNamed()
    {
        GraphEditorModel model = OpenMachine(out string machine);
        Assert.Equal(0, model.AddParameter(GraphParameterType.Number));
        Assert.Equal(1, model.AddParameter(GraphParameterType.Number));
        Assert.Equal(["value", "value2"], model.Root.Parameters.Select(static p => p.Name));
        GraphNode run = model.AddNode(AnimationGraphRegistry.State, 200f, 0f);
        model.SetProperty(run.Id, GraphProperty.Text("clip", "Run"));
        model.SetProperty(model.StartState!, GraphProperty.Text("clip", "Idle"));
        int transition = model.AddTransition(model.StartState!, run.Id);
        Assert.True(model.SetTransition(transition, model.Document.Transitions[transition] with { Conditions = [new GraphCondition("value", TransitionCompare.Greater, "0.5"), new GraphCondition("value2", TransitionCompare.Less, "3")] }));
        Assert.True(model.SetPlays(run.Id, StatePlays.Graph));
        Assert.True(model.Enter(run.Id));
        GraphNode blend = model.AddNode(AnimationGraphRegistry.Blend, 0f, 300f);
        model.SetProperty(blend.Id, GraphProperty.Text("param", "value"));
        Assert.Equal((2, 1), (model.UsesOf("value"), model.UsesOf("value2")));

        Assert.False(model.RenameParameter(0, "value2", out string? error));
        Assert.Contains("value2", error, StringComparison.Ordinal);
        Assert.False(model.RenameParameter(0, "  ", out error));
        Assert.NotNull(error);
        Assert.False(model.RenameParameter(0, "value", out error));                                       // the name it has: nothing to do, nothing wrong
        Assert.Null(error);
        Assert.True(model.RenameParameter(0, " speed ", out error), error);
        Assert.Equal((0, 2), (model.UsesOf("value"), model.UsesOf("speed")));
        Assert.Equal("speed", model.Document.FindNode(blend.Id)!.FindProperty("param")!.Value);           // the level that is open is the one it was
        Assert.Equal([machine, run.Id], model.Level);
        model.GoTo([]);
        Assert.True(model.Undo());
        Assert.Equal((2, 0), (model.UsesOf("value"), model.UsesOf("speed")));
        Assert.Empty(model.Level);                                                                        // the parameters are seen at every level: the one that is open stays
    }

    [Fact]
    public void AParameterOfAnotherTypeIsAskedWhatItCanAnswer()
    {
        GraphEditorModel model = OpenMachine(out _);
        _ = model.AddParameter(GraphParameterType.Number);
        GraphNode run = model.AddNode(AnimationGraphRegistry.State, 200f, 0f);
        model.SetProperty(run.Id, GraphProperty.Text("clip", "Run"));
        model.SetProperty(model.StartState!, GraphProperty.Text("clip", "Idle"));
        int transition = model.AddTransition(model.StartState!, run.Id);
        Assert.True(model.SetTransition(transition, model.Document.Transitions[transition] with { Conditions = [new GraphCondition("value", TransitionCompare.Greater, "2.5")] }));
        Assert.True(model.SetParameterValue(0, 1.6f));
        Assert.Equal("1.6", model.Root.Parameters[0].Value);
        GraphCondition Condition() => Assert.Single(model.Document.Transitions[transition].Conditions);

        Assert.True(model.SetParameterType(0, GraphParameterType.Integer));
        Assert.Equal(("2", TransitionCompare.Greater, "2.5"), (model.Root.Parameters[0].Value, Condition().Compare, Condition().Value));
        Assert.True(model.SetParameterType(0, GraphParameterType.Boolean));
        Assert.Equal(("true", new GraphCondition("value")), (model.Root.Parameters[0].Value, Condition()));
        Assert.True(model.SetTransition(transition, model.Document.Transitions[transition] with { Conditions = [new GraphCondition("value", TransitionCompare.Equal, "false")] }));
        Assert.True(model.SetParameterType(0, GraphParameterType.Trigger));
        Assert.Equal(("", new GraphCondition("value")), (model.Root.Parameters[0].Value, Condition()));   // a trigger is set or it is not
        Assert.False(model.SetParameterValue(0, 1f));
        Assert.True(model.LastAnimationCompile!.Success, string.Join(" ", model.LastAnimationCompile.Diagnostics));

        Assert.False(model.MoveParameter(0, 1));
        _ = model.AddParameter(GraphParameterType.Boolean);
        Assert.True(model.MoveParameter(1, -1));
        Assert.Equal(["flag", "value"], model.Root.Parameters.Select(static p => p.Name));
        Assert.True(model.RemoveParameter(1));
        Assert.Equal(transition, Assert.Single(model.Problems).Transition);                              // what asked for it is for the author to change
    }

    [Fact]
    public void AProblemSaysWhereItIsInTheNamesOfTheGraph()
    {
        GraphEditorModel model = OpenMachine(out string machine);
        GraphNode run = model.AddNode(AnimationGraphRegistry.State, 200f, 0f);
        model.SetProperty(run.Id, GraphProperty.Text("name", "Run"));
        model.SetProperty(model.StartState!, GraphProperty.Text("clip", "Idle"));
        model.SetProperty(run.Id, GraphProperty.Text("clip", "Run"));
        int transition = model.AddTransition(model.StartState!, run.Id);
        model.GoTo([]);

        GraphProblem problem = Assert.Single(model.Problems);
        Assert.StartsWith("State Machine: The transition State -> Run ", problem.Text, StringComparison.Ordinal);
        Assert.True(problem.HasPlace);
        Assert.True(model.GoTo(problem));
        Assert.Equal([machine], model.Level);
        Assert.Equal((null, transition), (problem.Node, problem.Transition));

        Assert.True(model.RemoveTransition(transition));
        Assert.False(model.GoTo(problem));                                                                // what it was about is gone
        model.SetProperty(run.Id, GraphProperty.Text("speed", "fast"));
        model.GoTo([]);
        problem = Assert.Single(model.Problems);
        Assert.StartsWith("State Machine > Run: ", problem.Text, StringComparison.Ordinal);
        Assert.True(model.GoTo(problem));
        Assert.Equal([machine], model.Level);
        Assert.Equal(run.Id, problem.Node);
    }

    [Fact]
    public void AGraphIsCompiledAgainWhenOneItUsesChanges()
    {
        GraphDocument used = AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New());
        _files.WriteAllText("res://arms.wagh", used.ToXml());
        GraphEditorModel model = Open(AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()));
        GraphNode use = model.AddNode(AnimationGraphRegistry.Use, 0f, 300f);
        Assert.True(model.LinkToNode(use.Id, "out", GraphPinDirection.Out, model.Document.Nodes.First(static n => n.Type == AnimationGraphRegistry.Output).Id));
        model.SetProperty(use.Id, GraphProperty.Asset("graph", AssetRef.Parse("res://arms.wagh")));
        Assert.Empty(model.Problems);

        _files.WriteAllText("res://arms.wagh", (used with { Links = [], Nodes = [used.Nodes[0]] }).ToXml());
        Assert.False(model.FollowDisk());
        Assert.Equal(use.Id, Assert.Single(model.Problems).Node);
        _files.WriteAllText("res://arms.wagh", used.ToXml());
        Assert.False(model.FollowDisk());
        Assert.Empty(model.Problems);
    }

    [Fact]
    public void ABlendHasAValueForEachInput()
    {
        GraphNode node = AnimationGraphRegistry.CreateNode("n1", AnimationGraphRegistry.Blend1D, 0f, 0f);
        Assert.Equal([0f, 1f], BlendThresholds.Of(node));
        GraphNode With(string text) => node with
        {
            Pins = [.. Enumerable.Range(0, 4).Select(static i => new GraphPin($"p{i}", GraphPinDirection.In, "pose"))],
            Properties = [GraphProperty.Text(BlendThresholds.Property, text)],
        };
        Assert.Equal([0f, 2f, 4f, 6f], BlendThresholds.Of(With("0, 2")));
        Assert.Equal([-1f, 0f, 5f, 10f], BlendThresholds.Of(With("-1, fast, 5, NaN, 7")));
        Assert.Equal("0,0.25,3", BlendThresholds.ToProperty([0f, 0.25f, 3f]).Value);
    }

    [Fact]
    public void ABlendHasAFreeInputAfterEachLink()
    {
        GraphEditorModel model = Open(AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()));
        string blend = model.AddNode(AnimationGraphRegistry.Blend1D, 300f, 0f).Id;
        string Inputs() => string.Join(' ', model.Document.FindNode(blend)!.Pins.Where(static p => p.Direction == GraphPinDirection.In).Select(static p => p.Name));
        string Values() => model.Document.FindNode(blend)!.FindProperty(BlendThresholds.Property)!.Value;
        string[] clips = [.. Enumerable.Range(0, 6).Select(i => model.AddNode(AnimationGraphRegistry.Clip, 0f, 100f * i).Id)];
        Assert.Equal("p0 p1", Inputs());

        Assert.True(model.LinkToNode(clips[0], "out", GraphPinDirection.Out, blend));
        Assert.Equal("p0 p1", Inputs());
        Assert.True(model.LinkToNode(clips[1], "out", GraphPinDirection.Out, blend));
        Assert.Equal("p0 p1 p2", Inputs());
        model.SetProperty(blend, GraphProperty.Text(BlendThresholds.Property, "0,1.5,3"));
        foreach (string clip in clips[2..])
        {
            Assert.True(model.LinkToNode(clip, "out", GraphPinDirection.Out, blend));
        }

        Assert.Equal("p0 p1 p2 p3 p4 p5 p6", Inputs());
        Assert.Equal("0,1.5,3,4.5,6,7.5,9", Values());

        Assert.True(model.Undo()); // the link, the input and its value are one step
        Assert.Equal("p0 p1 p2 p3 p4 p5", Inputs());
        Assert.Equal(5, model.Document.Links.Count(l => l.ToNode == blend));
        Assert.True(model.Redo());

        Assert.True(model.RemoveLink(model.Document.Links.Single(l => l.ToNode == blend && l.ToPin == "p1"))); // in the middle: the others stay where they are
        Assert.Equal("p0 p1 p2 p3 p4 p5 p6", Inputs());
        Assert.True(model.Remove([clips[4], clips[5]], []));
        Assert.Equal("p0 p1 p2 p3 p4", Inputs());
        Assert.Equal("0,1.5,3,4.5,6", Values());

        GraphNode copy = model.DuplicateNode(blend, 40f, 40f)!; // without its links it is the same blend
        Assert.Equal(model.Document.FindNode(blend)!.Pins, copy.Pins);
        model.MoveNode(copy.Id, 500f, 500f);
        Assert.Equal(copy.Pins, model.Document.FindNode(copy.Id)!.Pins);
    }

    [Fact]
    public void ABlendWhoseInputsAreAllLinkedInTheFileHasAFreeOneWhenItIsOpened()
    {
        GraphNode Clip(string id) => AnimationGraphRegistry.CreateNode(id, AnimationGraphRegistry.Clip, 0f, 0f);
        var inner = new GraphDocument
        {
            Format = AssetFormats.AnimationGraph,
            Nodes = [Clip("a"), Clip("c"), AnimationGraphRegistry.CreateNode("b", AnimationGraphRegistry.Blend1D, 0f, 0f), AnimationGraphRegistry.CreateNode("o", AnimationGraphRegistry.Output, 0f, 0f)],
            Links = [new GraphLink("a", "out", "b", "p0"), new GraphLink("c", "out", "b", "p1"), new GraphLink("b", "out", "o", "in")],
        };
        GraphNode machine = AnimationGraphRegistry.CreateNode("m", AnimationGraphRegistry.Machine, 0f, 0f);
        GraphNode state = machine.Inner!.Nodes[0];
        machine = machine with { Inner = machine.Inner with { Nodes = [state with { Inner = inner }] } };

        GraphEditorModel model = Open(new GraphDocument { Uid = AssetUid.New(), Format = AssetFormats.AnimationGraph, Nodes = [machine] });

        GraphNode blend = model.Root.FindNode("m")!.Inner!.Nodes[0].Inner!.FindNode("b")!;
        Assert.Equal(["p0", "p1", "p2", "out"], blend.Pins.Select(static p => p.Name));
        Assert.Equal("0,1", blend.FindProperty(BlendThresholds.Property)!.Value);
        Assert.False(model.Dirty);
        Assert.False(model.CanUndo);
    }

    [Fact]
    public void ABlendStopsAtTheInputsThatANodeMayHave()
    {
        GraphEditorModel model = Open(AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()));
        string blend = model.AddNode(AnimationGraphRegistry.Blend1D, 300f, 0f).Id;
        for (int i = 0; i < GraphDocument.MaxPinsPerNode - 1; i++)
        {
            Assert.True(model.LinkToNode(model.AddNode(AnimationGraphRegistry.Clip, 0f, 0f).Id, "out", GraphPinDirection.Out, blend));
        }

        Assert.Equal(GraphDocument.MaxPinsPerNode, model.Document.FindNode(blend)!.Pins.Count);
        Assert.Equal(GraphDocument.MaxPinsPerNode - 1, model.Document.Links.Count(l => l.ToNode == blend));
        Assert.True(model.Save());
    }
}
