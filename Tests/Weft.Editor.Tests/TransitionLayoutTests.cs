using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Animation;
using Weft.Content.Graphs;
using Weft.Editor.Graphs;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>Where the arrows between the states go, which one the pointer is on, and what they are called.</summary>
public sealed class TransitionLayoutTests
{
    private static readonly Dictionary<string, CanvasRect> s_places = new()
    {
        ["a"] = new CanvasRect(new Vector2(0, 0), new Vector2(100, 50)),
        ["b"] = new CanvasRect(new Vector2(300, 0), new Vector2(400, 50)),
        ["over"] = new CanvasRect(new Vector2(10, 5), new Vector2(110, 55)),
    };

    private static IReadOnlyList<Vector2[]> Paths(params (string From, string To)[] transitions) =>
        TransitionLayout.Paths([.. System.Linq.Enumerable.Select(transitions, static t => new GraphTransition(t.From, t.To))], s_places);

    [Fact]
    public void AnArrowGoesFromEdgeToEdge() => Assert.Equal([new Vector2(100, 25), new Vector2(300, 25)], Assert.Single(Paths(("a", "b"))));

    [Fact]
    public void ArrowsBetweenTwoStatesDoNotCoverEachOther()
    {
        IReadOnlyList<Vector2[]> paths = Paths(("a", "b"), ("b", "a"), ("a", "b"));
        Assert.Equal(3, new HashSet<float>([paths[0][0].Y, paths[1][0].Y, paths[2][0].Y]).Count);
        for (int i = 0; i < paths.Count; i++)
        {
            Assert.InRange(paths[i][0].Y, 0f, 50f);
            Assert.Equal(i, TransitionLayout.Nearest(paths, new Vector2(200, paths[i][0].Y + 1f), 8f));
        }

        Assert.Equal(-1, TransitionLayout.Nearest(paths, new Vector2(200, 100), 8f));
    }

    [Fact]
    public void AnArrowToItselfGoesAroundAndOneWithNoRoomIsNotDrawn()
    {
        Vector2[] loop = Assert.Single(Paths(("a", "a")));
        Assert.True(loop.Length > 4 && loop[0].Y == 0f && loop[^1].Y == 0f && loop[loop.Length / 2].Y < -20f);
        Assert.All(Paths(("a", "over"), ("a", "gone"), ("gone", "gone")), static path => Assert.Empty(path));
        Assert.All(TransitionLayout.Paths([new GraphTransition("a", "b")], new Dictionary<string, CanvasRect> { ["a"] = default, ["b"] = default }), static path => Assert.Empty(path));
    }

    [Fact]
    public void ATransitionSaysWhenItBegins()
    {
        GraphDocument root = AnimationGraphRegistry.CreateDefaultGraph(default) with { Parameters = [new("speed", GraphParameterType.Number), new("grounded", GraphParameterType.Boolean), new("jump", GraphParameterType.Trigger)] };
        var transition = new GraphTransition("a", "b");
        Assert.Equal("", AnimationGraphText.When(transition, root));
        Assert.Equal("after 1 play", AnimationGraphText.When(transition with { Exit = 1f }, root));
        Assert.Equal("speed >= 0.5 and not grounded and grounded and jump, after 2.5 plays", AnimationGraphText.When(
            transition with
            {
                Exit = 2.5f,
                Conditions = [new("speed", TransitionCompare.GreaterOrEqual, "0.5"), new("grounded", TransitionCompare.Equal, "false"), new("grounded", TransitionCompare.NotEqual, "0"), AnimationGraphText.NewCondition(root.Parameters[2])],
            },
            root));
        Assert.Equal(new GraphCondition("speed", TransitionCompare.Greater, "0"), AnimationGraphText.NewCondition(root.Parameters[0]));
    }
}
