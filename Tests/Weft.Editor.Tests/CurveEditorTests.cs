using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Curves;
using Weft.Core.Numerics;
using Weft.Editor.Curves;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A curve edited in the editor: its keys, their slopes, the shapes, the numbers beside the picture and the maths of the picture.</summary>
[Collection("editor")]
public sealed class CurveEditorTests : IDisposable
{
    private const string Text = "<Curve version=\"1\"><Key time=\"0\" value=\"0\"/><Key time=\"1\" value=\"2\"/><Key time=\"2\" value=\"1\"/></Curve>";

    private readonly ProjectRig _rig = new();
    private readonly CurveEditorModel _model;

    public CurveEditorTests()
    {
        _rig.Write("game/hop.wcur", Text);
        _model = new CurveEditorModel(_rig.Project, "res://hop.wcur");
        Assert.Null(_model.LoadProblem);
    }

    public void Dispose() => _rig.Dispose();

    private string OnDisk => File.ReadAllText(Path.Combine(_rig.Root, "game", "hop.wcur"));

    private Curve Written => CurveAsset.Parse(OnDisk, "hop.wcur").Curve;

    [Fact]
    public void AKeyIsAddedOnTheCurveWithoutChangingItsShape()
    {
        _model.SelectAll();
        Assert.True(_model.SetSlopes(CurveSlopes.Smooth));
        Curve before = _model.Curve!;
        Assert.True(_model.AddKey(0.3f));
        Assert.Equal(1, _model.OnlySelected);
        Assert.Equal(4, Written.Keys.Count);
        for (int i = 0; i <= 40; i++)
        {
            Assert.Equal(before.Evaluate(i / 20.0), Written.Evaluate(i / 20.0), 1e-5);
        }

        Assert.True(_model.AddKey(1.5f, 7f));
        Assert.Equal(7f, Written.Evaluate(1.5f));
        Assert.Equal(0f, Written.Keys[3].OutTangent); // a peak
        Assert.False(_model.AddKey(1.5f));
        Assert.Contains("1.5 already", _model.SaveProblem, StringComparison.Ordinal);
        Assert.Equal(5, Written.Keys.Count);
        Assert.True(_model.AddKey(-1f, 3f));
        Assert.Equal(-1f, Written.StartTime);
    }

    [Fact]
    public void KeysAreDraggedPastOthersAndTheSelectionGoesAlong()
    {
        _model.Select(0);
        CurveKey[] from = [.. _model.Curve!.Keys];
        _model.Preview(() => Assert.True(_model.Move(from, _model.Selected.ToHashSet(), 0.5f, 1f)));
        Assert.Equal(0f, Written.StartTime);
        var held = new System.Collections.Generic.HashSet<int> { 0 };
        _model.Preview(() => Assert.True(_model.Move(from, held, 1.5f, 4f)));
        Assert.Equal(1, _model.OnlySelected);
        _model.Preview(() => Assert.False(_model.Move(from, held, 2f, 4f))); // onto the last one
        Assert.Null(_model.SaveProblem);
        _model.Commit();
        Assert.Equal([1f, 1.5f, 2f], Written.Keys.Select(key => key.Time));
        Assert.Equal(4f, Written.Keys[1].Value);
        Assert.True(_rig.Project.Undo());
        Assert.Equal([0f, 1f, 2f], Written.Keys.Select(key => key.Time));
    }

    [Fact]
    public void KeysAreSelectedDeletedAndGivenNumbers()
    {
        _model.SelectWithin(0.5, 3, 0, 5);
        Assert.Equal([1, 2], _model.Selected);
        _model.Select(1, add: true);
        Assert.Equal([2], _model.Selected);
        Assert.True(_model.SetTime(0.25f));
        Assert.Equal([1], _model.Selected);
        Assert.False(_model.SetTime(1f));
        Assert.NotNull(_model.SaveProblem);
        Assert.False(_model.SetTime(float.NaN));
        Assert.True(_model.SetValue(9f));
        Assert.Equal([0f, 9f, 2f], Written.Keys.Select(key => key.Value));
        Assert.True(_model.RemoveSelected());
        Assert.Equal([0f, 2f], Written.Keys.Select(key => key.Value));
        Assert.Empty(_model.Selected);
        _model.SelectAll();
        Assert.False(_model.RemoveSelected());
        Assert.Contains("one key at least", _model.SaveProblem, StringComparison.Ordinal);
    }

    [Fact]
    public void SlopesAreMadeFromTheKeysBesideAndTheRestKeepsItsLine()
    {
        _model.Select(1);
        Assert.True(_model.SetSlopes(CurveSlopes.Smooth));
        Assert.Equal(CurveInterpolation.Cubic, Written.Keys[0].Interpolation);
        Assert.Equal(2f, Written.Keys[0].OutTangent);   // as the line was
        Assert.Equal(0f, Written.Keys[1].InTangent);    // the peak
        Assert.Equal(-1f, Written.Keys[2].InTangent);
        Assert.True(_model.SetSlopes(CurveSlopes.Straight));
        Assert.Equal((2f, -1f), (Written.Keys[1].InTangent, Written.Keys[1].OutTangent));
        Assert.Equal(1f, Written.Evaluate(0.5f), 1e-5f);
        Assert.True(_model.SetSlopesOf(1, 3f, null));
        Assert.Equal((3f, -1f), (Written.Keys[1].InTangent, Written.Keys[1].OutTangent));
        Assert.True(_model.SetInterpolation(CurveInterpolation.Constant));
        Assert.Equal(2f, Written.Evaluate(1.9f));
        Assert.True(_model.SetWraps(CurveWrap.Loop, CurveWrap.PingPong));
        Assert.Equal((CurveWrap.Loop, CurveWrap.PingPong), (Written.PreWrap, Written.PostWrap));
    }

    [Fact]
    public void AShapeTakesTheTimesAndTheValuesOfTheCurve()
    {
        foreach (CurveShape shape in CurveShape.All)
        {
            Assert.True(_model.SetShape(shape));
            Assert.Null(_model.SaveProblem);
        }

        Assert.True(_model.SetShape(CurveShape.All.First(shape => shape.Name == "Straight down")));
        Assert.Equal([(0f, 2f), (2f, 0f)], Written.Keys.Select(key => (key.Time, key.Value)));
        _rig.Write("game/level.wcur", "<Curve version=\"1\"><Key time=\"3\" value=\"5\"/></Curve>");
        var level = new CurveEditorModel(_rig.Project, "res://level.wcur");
        Assert.True(level.SetShape(CurveShape.All.First(shape => shape.Name == "Slow at both ends")));
        Assert.Equal([(3f, 5f), (4f, 6f)], level.Curve!.Keys.Select(key => (key.Time, key.Value)));
    }

    [Fact]
    public void AnotherProgramsChangeIsFollowedAndABrokenFileIsSaid()
    {
        _model.SelectAll();
        _rig.Write("game/hop.wcur", "<Curve version=\"1\"><Key time=\"0\" value=\"4\"/></Curve>");
        Assert.True(_model.SetValue(5f)); // the edit goes on top of what the file says
        Assert.Equal([5f], Written.Keys.Select(key => key.Value));
        _rig.Write("game/hop.wcur", "<Curve version=\"1\"/>");
        _model.Reload();
        Assert.Null(_model.Curve);
        Assert.NotNull(_model.LoadProblem);
        Assert.False(_model.AddKey(1f));
    }

    [Fact]
    public void TheNumbersBesideThePictureEditWhatIsSelected()
    {
        var ui = new FakeInspectorUi();
        CurveInspectorView.Draw(ui, _model);
        Assert.Contains(ui.Texts, text => text.Contains("Click a key", StringComparison.Ordinal));
        Assert.DoesNotContain("Time", ui.Drawn.Select(widget => widget.Label));

        _model.Select(1);
        ui = new FakeInspectorUi();
        ui.DragTo["Value"] = [3.5];
        CurveInspectorView.Draw(ui, _model);
        Assert.Equal(3.5f, Written.Keys[1].Value);
        Assert.Contains("Time", ui.Drawn.Select(widget => widget.Label));
        Assert.DoesNotContain("Slope before", ui.Drawn.Select(widget => widget.Label)); // straight lines have none

        ui = new FakeInspectorUi();
        ui.Pressed.Add("Smooth");
        CurveInspectorView.Draw(ui, _model);
        ui = new FakeInspectorUi();
        CurveInspectorView.Draw(ui, _model);
        Assert.Contains("Slope before", ui.Drawn.Select(widget => widget.Label));
        Assert.Contains("Slope after", ui.Drawn.Select(widget => widget.Label));

        _model.SelectAll();
        ui = new FakeInspectorUi();
        ui.PickIndex["To the next"] = 0;
        ui.PickIndex["After the keys"] = 1;
        CurveInspectorView.Draw(ui, _model);
        Assert.Contains("3 keys", ui.Headings);
        Assert.DoesNotContain("Time", ui.Drawn.Select(widget => widget.Label));
        Assert.All(Written.Keys, key => Assert.Equal(CurveInterpolation.Constant, key.Interpolation));
        Assert.Equal(CurveWrap.Loop, Written.PostWrap);
    }

    [Fact]
    public void ThePictureGoesBetweenPlacesAndNumbers()
    {
        CurveFrame frame = CurveFrame.Of(_model.Curve!, new Vector2(100f, 50f), new Vector2(400f, 200f), 0.1f);
        Assert.Equal(new Vector2(140f, 230f), frame.ToScreen(0, 0));
        Assert.Equal(new Vector2(300f, 70f), frame.ToScreen(1, 2));
        (double time, double value) = frame.ToCurve(new Vector2(300f, 70f));
        Assert.Equal((1.0, 2.0), (Math.Round(time, 6), Math.Round(value, 6)));

        CurveFrame closer = frame.Zoom(new Vector2(300f, 70f), 2, 1);
        Assert.Equal(300f, closer.ToScreen(1, 2).X, 0.01f);
        Assert.Equal(frame.TimeSpan / 2, closer.TimeSpan, 1e-9);
        Assert.Equal(frame.ValueSpan, closer.ValueSpan);
        Assert.Equal(new Vector2(310f, 65f), frame.Pan(new Vector2(10f, -5f)).ToScreen(1, 2));

        CurveFrame level = CurveFrame.Of(Curve.Constant(5f), Vector2.Zero, new Vector2(100f), 0.1f);
        Assert.True(level.TimeSpan > 0 && level.ValueSpan > 0);
        for (int i = 0; i < 400; i++)
        {
            level = level.Zoom(new Vector2(50f), 1.15, 1.15);
        }

        Assert.True(level.TimeSpan > 0);
        Assert.True(float.IsFinite(level.ToScreen(1e30, -1e30).X));
    }

    [Theory]
    [InlineData(1, 500f, 0.1, 5, "0.5")]
    [InlineData(10, 500f, 1, -3, "-3")]
    [InlineData(0.03, 500f, 0.005, 1, "0.005")]
    [InlineData(700, 500f, 100, 0, "0")]
    [InlineData(4000, 500f, 500, 2, "1000")]
    public void AGridHasRoundNumbersWithAsManyDecimalsAsItNeeds(double span, float size, double step, int line, string label)
    {
        double found = CurveFrame.Step(span, size, 50f);
        Assert.Equal(step, found, 1e-12);
        Assert.Equal(label, CurveFrame.Label(line * found, found));
    }

    [Fact]
    public void TheLinesOfAGridAreThoseInThePictureAndADragLeavesShortNumbers()
    {
        Assert.Equal((-1L, 4), CurveFrame.Lines(-0.15, 0.4, 0.1));
        Assert.Equal((0L, 0), CurveFrame.Lines(1e30, 1e10, 0.1));
        Assert.Equal(0.345f, CurveFrame.Round(0.3451234, 1, 500f));
        Assert.Equal(12f, CurveFrame.Round(12.3451234, 800, 500f));
    }
}
