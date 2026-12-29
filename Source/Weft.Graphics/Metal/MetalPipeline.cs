using System;
using Weft.Native.Metal;
using MtlComputePipeline = Weft.Native.Metal.ComputePipeline;
using MtlDepthStencil = Weft.Native.Metal.DepthStencil;
using MtlRenderPipeline = Weft.Native.Metal.RenderPipeline;

namespace Weft.Graphics.Metal;

/// <summary>A Metal compute pipeline, or a render pipeline with the fixed-function state Metal sets on the encoder (depth test, culling, winding).</summary>
public sealed unsafe class MetalPipeline : Pipeline
{
    private MtlComputePipeline* _compute;
    private MtlRenderPipeline* _render;
    private MtlDepthStencil* _depthStencil;

    internal MetalPipeline(MtlComputePipeline* compute, ThreadGroupSize group)
    {
        _compute = compute;
        Group = group;
    }

    internal MetalPipeline(MtlRenderPipeline* render, MtlDepthStencil* depthStencil, int cull, bool frontCounterClockwise, int primitive, bool edges)
    {
        _render = render;
        _depthStencil = depthStencil;
        Cull = cull;
        FrontCounterClockwise = frontCounterClockwise;
        Primitive = primitive;
        Edges = edges;
    }

    public bool IsCompute => _compute is not null;

    internal MtlComputePipeline* Compute => _compute;

    internal MtlRenderPipeline* Render => _render;

    internal MtlDepthStencil* DepthStencil => _depthStencil;

    internal ThreadGroupSize Group { get; }

    /// <summary>MTLCullMode: 0 none, 1 front, 2 back (the engine's <see cref="CullMode"/>).</summary>
    internal int Cull { get; }

    internal bool FrontCounterClockwise { get; }

    /// <summary>MTLPrimitiveType (the engine's <see cref="PrimitiveTopology"/>).</summary>
    internal int Primitive { get; }

    /// <summary>The triangles' edges are drawn, not their surfaces (<see cref="GraphicsPipelineDescription.Edges"/>).</summary>
    internal bool Edges { get; }

    public override void Dispose()
    {
        if (_compute is not null)
        {
            Mtl.Release(_compute);
            _compute = null;
        }

        if (_render is not null)
        {
            Mtl.Release(_render);
            _render = null;
        }

        if (_depthStencil is not null)
        {
            Mtl.Release(_depthStencil);
            _depthStencil = null;
        }
    }
}
