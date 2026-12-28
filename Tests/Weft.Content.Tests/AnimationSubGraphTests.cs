using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>Animation graphs that use others: what the compiler makes of them and what it refuses.</summary>
public sealed class AnimationSubGraphTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly VirtualFileSystem _files = new();
    private readonly AssetDatabase _assets;

    public AnimationSubGraphTests()
    {
        _files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        _assets = new AssetDatabase(_files);
    }

    public void Dispose() => _folder.Dispose();

    private static string Uses(string id, string graph) => $"<Node id=\"{id}\" type=\"graph.use\"><Pin name=\"out\" direction=\"out\"/><Ref name=\"graph\" ref=\"{graph}\"/></Node>";

    private static string Clip(string id, string clip) => $"<Node id=\"{id}\" type=\"clip.sample\"><Pin name=\"out\" direction=\"out\"/><Property name=\"clip\" value=\"{clip}\"/></Node>";

    private static string Blend(string a, string b, string param) =>
        $"<Node id=\"mix\" type=\"blend.lerp\"><Pin name=\"a\" direction=\"in\"/><Pin name=\"b\" direction=\"in\"/><Pin name=\"out\" direction=\"out\"/><Property name=\"param\" value=\"{param}\"/></Node><Link from=\"{a}\" fromPin=\"out\" to=\"mix\" toPin=\"a\"/><Link from=\"{b}\" fromPin=\"out\" to=\"mix\" toPin=\"b\"/>";

    private static string Graph(string output, string body, string attributes = "") =>
        $"<AnimationGraph version=\"2\"{attributes}>{body}<Node id=\"o\" type=\"output.pose\"><Pin name=\"in\" direction=\"in\"/></Node><Link from=\"{output}\" fromPin=\"out\" to=\"o\" toPin=\"in\"/></AnimationGraph>";

    private AnimationGraphCompileResult Compile(string path) => AnimationGraphCompiler.Compile(GraphDocument.Load(_files, path), AnimationGraphCompiler.From(_files, _assets), path);

    [Fact]
    public void AGraphIsInThePlaceOfEachNodeThatUsesItAndItsParametersAreShared()
    {
        _folder.Write("legs.wagh", Graph("mix", "<Parameter name=\"speed\" type=\"number\" value=\"1\"/><Parameter name=\"tired\" type=\"boolean\" value=\"true\"/>" + Clip("w", "Walk") + Clip("r", "Run") + Blend("w", "r", "speed"), " uid=\"uid://4k2m9x7q1w3ze\""));
        _folder.Write("hero.wagh", Graph("mix", "<Parameter name=\"speed\" type=\"number\" value=\"0.5\"/>" + Uses("a", "res://legs.wagh") + Uses("b", "uid://4k2m9x7q1w3ze") + Blend("a", "b", "tired").Replace("tired", "speed", StringComparison.Ordinal)));

        AnimationGraphCompileResult result = Compile("res://hero.wagh");

        Assert.True(result.Success, string.Join(" ", result.Diagnostics));
        Assert.Equal(["a/w", "a/r", "a/mix", "b/w", "b/r", "b/mix", "mix", ""], result.Graph!.Nodes.Select(n => n.Id));
        Assert.Equal([2, 5], result.Graph.Nodes[6].InputNodeIndices);
        Assert.Equal([new("speed", GraphParameterType.Number, 0.5f), new("tired", GraphParameterType.Boolean, 1f)], result.Graph.Parameters);
        Assert.Equal(["res://legs.wagh"], result.Uses);
    }

    [Fact]
    public void WhatIsWrongInAUsedGraphIsSaidOfTheNodeWithTheFile()
    {
        _folder.Write("legs.wagh", Graph("mix", Clip("w", "Walk") + Clip("r", "Run") + Blend("w", "r", "sped")));
        _folder.Write("body.wagh", Graph("u", Uses("u", "res://legs.wagh")));
        _folder.Write("hero.wagh", Graph("b", Uses("b", "res://body.wagh")));

        AnimationGraphCompileResult result = Compile("res://hero.wagh");

        Assert.Null(result.Graph);
        Assert.Equal(new AnimationGraphProblem("b", "In res://legs.wagh: Node 'mix': 'sped' is no parameter of the graph."), Assert.Single(result.Problems));
        Assert.Equal(["res://body.wagh", "res://legs.wagh"], result.Uses.Order());
    }

    [Theory]
    [InlineData("res://gone.wagh", "no file at res://gone.wagh")]
    [InlineData("uid://4k2m9x7q1w3zz", "uid://4k2m9x7q1w3zz")]
    [InlineData("res://wall.vshd", "wall.vshd is no animation graph")]
    [InlineData("res://broken.wagh", "broken.wagh")]
    [InlineData("res://hero.wagh", "uses itself.")]
    [InlineData("res://loop.wagh", "res://hero.wagh uses itself, through res://loop.wagh")]
    [InlineData("res://other.wagh", "'speed' is a trigger here and a number")]
    public void AGraphThatCannotBeUsedIsAProblem(string graph, string mention)
    {
        _folder.Write("wall.vshd", "<VisualShader version=\"1\"/>");
        _folder.Write("broken.wagh", "<AnimationGraph version=\"2\"><Node/>");
        _folder.Write("loop.wagh", Graph("u", Uses("u", "res://hero.wagh")));
        _folder.Write("other.wagh", Graph("w", "<Parameter name=\"speed\" type=\"trigger\"/>" + Clip("w", "Walk")));
        _folder.Write("hero.wagh", Graph("u", "<Parameter name=\"speed\" type=\"number\"/>" + Uses("u", graph)));

        AnimationGraphCompileResult result = Compile("res://hero.wagh");

        AnimationGraphProblem problem = Assert.Single(result.Problems);
        Assert.Equal("u", problem.Node);
        Assert.Contains(mention, problem.Message, StringComparison.Ordinal);
        Assert.Equal(result.Uses.Distinct(), result.Uses);
        Assert.NotEmpty(result.Uses);
    }

    [Fact]
    public void WithoutFilesAGraphThatUsesOneDoesNotCompile()
    {
        GraphDocument document = GraphDocument.Parse(Graph("u", Uses("u", "res://legs.wagh")), "hero.wagh", AssetFormats.AnimationGraph);
        Assert.Contains("cannot be read", Assert.Single(AnimationGraphCompiler.Compile(document).Problems).Message, StringComparison.Ordinal);

        document = document with { Nodes = [AnimationGraphRegistry.CreateNode("u", AnimationGraphRegistry.Use, 0f, 0f), document.Nodes[1]] };
        Assert.Contains("names no graph", Assert.Single(AnimationGraphCompiler.Compile(document).Problems).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GraphsThatDoubleEachOtherStopAtTheLimitOfNodes()
    {
        // Each uses the next twice: 2^14 clips at the end of it.
        for (int i = 0; i < 14; i++)
        {
            _folder.Write($"g{i}.wagh", Graph("mix", "<Parameter name=\"p\" type=\"number\"/>" + Uses("a", $"res://g{i + 1}.wagh") + Uses("b", $"res://g{i + 1}.wagh") + Blend("a", "b", "p")));
        }

        _folder.Write("g14.wagh", Graph("c", Clip("c", "Walk")));

        Assert.Contains("nodes", Assert.Single(Compile("res://g0.wagh").Problems).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ALongRowOfGraphsIsRefused()
    {
        for (int i = 0; i < 40; i++)
        {
            _folder.Write($"g{i}.wagh", Graph("u", Uses("u", $"res://g{i + 1}.wagh")));
        }

        _folder.Write("g40.wagh", Graph("c", Clip("c", "Walk")));

        Assert.Contains("in a row", Assert.Single(Compile("res://g0.wagh").Problems).Message, StringComparison.Ordinal);
        Assert.True(Compile("res://g30.wagh").Success);
    }
}
