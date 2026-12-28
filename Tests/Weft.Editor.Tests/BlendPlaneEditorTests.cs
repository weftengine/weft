using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Weft.Editor.Graphs;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What the editor does with a blend over two parameters: the points of its inputs, the frame its plane is shown in, and the clips that are dropped on it.</summary>
public sealed class BlendPlaneEditorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-plane-" + Guid.NewGuid().ToString("N"));
    private readonly VirtualFileSystem _files = new();
    private readonly GraphEditorModel _model;
    private readonly string _blend;

    public BlendPlaneEditorTests()
    {
        Directory.CreateDirectory(_root);
        _files.Mount("res://", new DirectorySource(_root, writable: true));
        _files.WriteAllText("res://walks.wagh", AnimationGraphRegistry.CreateDefaultGraph(AssetUid.New()).ToXml());
        _model = new GraphEditorModel(_files, "res://walks.wagh", AnimationGraphRegistry.CreateNode);
        _blend = _model.AddNode(AnimationGraphRegistry.Blend2D, 600f, 200f).Id;
        Assert.True(_model.LinkToNode(_blend, "out", GraphPinDirection.Out, _model.Document.Nodes.Single(static n => n.Type == AnimationGraphRegistry.Output).Id));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GraphNode Blend => _model.Document.FindNode(_blend)!;

    private Vector2[] Points => BlendPoints.Of(Blend);

    private void Link() => Assert.True(_model.LinkToNode(_model.AddNode(AnimationGraphRegistry.Clip, 0f, 0f).Id, "out", GraphPinDirection.Out, _blend));

    [Fact]
    public void EachPoseThatIsLinkedHasAPointOfItsOwn()
    {
        for (int i = 0; i < 12; i++)
        {
            Link();
        }

        Assert.Equal(13, Points.Length);
        Assert.Equal(13, Points.Distinct().Count());
        Assert.Equal([Vector2.Zero, Vector2.UnitY, -Vector2.UnitY, Vector2.UnitX, -Vector2.UnitX], Points[..5]);
        Assert.Empty(_model.Problems);
    }

    [Fact]
    public void ANewPointIsAsFarOutAsTheOthersAndNotWhereOneIs()
    {
        Link();
        Link();
        _model.SetProperty(_blend, GraphProperty.Text(BlendPoints.Property, "0 0, 0 3.5, 0 3.5")); // the free one is where the second is
        Link();

        Assert.Equal([Vector2.Zero, new(0f, 3.5f), new(0f, -3.5f), new(3.5f, 0f)], Points);
        Assert.True(_model.Undo());
        Assert.Equal("0 0, 0 3.5, 0 3.5", Blend.FindProperty(BlendPoints.Property)!.Value);
    }

    [Fact]
    public void APointThatIsDraggedOverAnotherLeavesThatWhereItIs()
    {
        Link();
        Link();
        Link();
        Vector2[] before = Points;
        _model.EndGesture();
        _model.SetBlendPoint(_blend, 0, new Vector2(0f, 0.5f));
        _model.SetBlendPoint(_blend, 0, before[1]);
        Assert.Equal([before[1], .. before[1..]], Points);
        Assert.Contains("same point", Assert.Single(_model.Problems).Text, StringComparison.Ordinal);
        _model.SetBlendPoint(_blend, 0, new Vector2(0.25f, 2f));
        Assert.Equal([new(0.25f, 2f), .. before[1..]], Points);

        Assert.True(_model.Undo()); // the drag is one step
        Assert.Equal(before, Points);
    }

    [Fact]
    public void AClipThatIsDroppedOnThePlanePlaysAtThatPoint()
    {
        Link();
        int nodes = _model.Document.Nodes.Count;
        var place = new Vector2(-1.5f, 0.75f);

        GraphNode? added = _model.AddBlendClip(_blend, GraphProperty.Asset("clip", AssetRef.Parse("res://hero.glb#Strafe")), place);

        Assert.NotNull(added);
        (int index, _, GraphNode source) = _model.FedInputs(Blend)[^1];
        Assert.Equal((1, added.Id), (index, source.Id));
        Assert.Equal("res://hero.glb#Strafe", source.FindProperty("clip")!.Value);
        Assert.Equal(place, Points[1]);
        Assert.Equal(3, Points.Length); // and there is a free input for the next
        Assert.True(_model.Undo());
        Assert.Equal(nodes, _model.Document.Nodes.Count);
        Assert.Single(_model.FedInputs(Blend));
        Assert.Null(_model.AddBlendClip("nobody", GraphProperty.Text("clip", "Walk"), place));
    }

    [Fact]
    public void TheFrameShowsThePointsWithRoomAndGoesBothWays()
    {
        var size = new Vector2(300f, 260f);
        BlendPlaneFrame frame = BlendPlaneFrame.Around([new(-180f, 0f), new(180f, 6f)], size);
        foreach (Vector2 point in new Vector2[] { new(-180f, 0f), new(180f, 6f), Vector2.Zero, new(90f, 1.5f) })
        {
            Vector2 at = frame.ToPicture(point);
            Assert.InRange(at.X, 20f, size.X - 20f);
            Assert.InRange(at.Y, 20f, size.Y - 20f);
            Vector2 back = frame.ToPlane(at);
            Assert.Equal(point.X, back.X, 2);
            Assert.Equal(point.Y, back.Y, 2);
        }

        Assert.True(frame.ToPicture(new Vector2(0f, 6f)).Y < frame.ToPicture(Vector2.Zero).Y); // up is up
        Assert.Equal(new Vector2(-288f, 7.8f), frame.ToPlane(new Vector2(-50f, -50f)));       // outside is the border
        Vector2 easy = frame.ToPlane(new Vector2(133.7f, 71.3f));
        Assert.Equal(MathF.Round(easy.X), easy.X);
        Assert.Equal(MathF.Round(easy.Y, 2), easy.Y);

        BlendPlaneFrame empty = BlendPlaneFrame.Around([], size);
        Assert.Equal(new Vector2(150f, 130f), empty.ToPicture(Vector2.Zero));
    }
}
