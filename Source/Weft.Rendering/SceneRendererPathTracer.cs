using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Core.Graphics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Graphics;
using Weft.Graphics.Shaders;
using Weft.Rendering.Shaders;

namespace Weft.Rendering;

/// <summary>
/// The reference path tracer's share of <see cref="SceneRenderer"/> (Docs/engine/graphics/path-tracer.md): the compute pipeline, the buffer the samples add up in, and the hash that says when the picture changed and
/// the sum must start again.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    /// <summary>The most samples a sum may be asked for (a sample's number is a 32-bit integer in the shader, and the sub-pixel sequence is exact up to far more than this).</summary>
    internal const int MaxPathTracerSamples = 1 << 24;

    private sealed record PathTracerPipelines(Pipeline Trace);

    private ReloadablePipelines<PathTracerPipelines>? _pathTracer;
    private bool _pathTracerFailed;
    private GpuBuffer? _pathAccumulation;
    private ulong _pathHash;
    private bool _pathHashValid;
    private int _pathSamples;

    /// <summary>
    /// How many samples each pixel of the path tracer's sum holds after the frame rendered last (0 when the frame was not path traced). It rises by one a frame until <see cref="RenderSettings.PathTracerSamples"/>, and goes back
    /// to the first sample when the picture changes.
    /// </summary>
    public int PathTracerSamples => _pathSamples;

    /// <summary>Whether the frame rendered last was made by the path tracer. For tests.</summary>
    internal bool PathTracedLastFrame { get; private set; }

    /// <summary>The preprocessor-free name of the path tracer's shader module.</summary>
    private const string PathTracerModule = "shaders://pathtrace.slang";

    /// <summary>
    /// Makes the path tracer's pipeline the first time a frame asks for it, and says whether the frame can be path traced with it. It compiles on the calling thread that one time (the shader cache keeps the code
    /// for the next run, and an import ahead of time has it already). Without it (a device that cannot trace rays, or a shader that does not compile: logged once) the frame is drawn by the raster passes.
    /// </summary>
    private bool EnsurePathTracerPipelines()
    {
        if (_pathTracerFailed || !_device.SupportsRayQuery)
        {
            return false;
        }

        if (_pathTracer is null)
        {
            try
            {
                _pathTracer = new ReloadablePipelines<PathTracerPipelines>(_shaders, "Path tracer pipelines", [PathTracerModule], scope =>
                {
                    CompiledShader trace = _shaders.Load(PathTracerModule, backend: _device.ShaderBackend);
                    return new PathTracerPipelines(scope.Add(_device.CreateComputePipeline(trace.Code("pathTrace"), "Path tracer")));
                });
            }
            catch (Exception e) when (e is ShaderCompileException or InvalidOperationException)
            {
                _pathTracerFailed = true;
                Log.Error("Rendering", $"Path tracer: the shader did not build, the frame is drawn by the raster passes: {e.Message}");
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Decides this frame's sample: makes the sum's buffer (a <c>float4</c> a pixel: the sum of the radiance and the count) when it is missing or the frame's size changed, starts it again when the picture's hash is not the
    /// last one's, and counts the sample unless the sum is at its target. Returns the buffer, the number of samples it held before this frame, and whether this frame adds one.
    /// </summary>
    private (GpuBuffer Buffer, uint SampleIndex, bool Add) PlanPathTracerSample(Frame frame, uint width, uint height, ulong hash, int target)
    {
        ulong needed = (ulong)Math.Max(width, 1u) * Math.Max(height, 1u) * 16UL;
        if (_pathAccumulation is null || _pathAccumulation.Size != needed)
        {
            if (_pathAccumulation is not null)
            {
                frame.Defer(_pathAccumulation);
            }

            // The contents are whatever the memory held: the first sample of a sum (sample index 0) does not read them.
            _pathAccumulation = _device.CreateBuffer(needed, BufferUsage.Storage, MemoryKind.DeviceLocal, "Path tracer sum");
            _pathHashValid = false;
        }

        if (!_pathHashValid || hash != _pathHash)
        {
            _pathHash = hash;
            _pathHashValid = true;
            _pathSamples = 0;
        }

        int limit = Math.Clamp(target, 1, MaxPathTracerSamples);
        uint index = (uint)_pathSamples;
        bool add = _pathSamples < limit;
        if (add)
        {
            _pathSamples++;
        }

        return (_pathAccumulation, index, add);
    }

    /// <summary>The push constants of a frame's path tracer pass, except the image it writes (<c>Output</c>, which the graph resolves when the pass runs).</summary>
    private static GpuPathTracePush PathTracePush(uint width, uint height, uint sampleIndex, bool addSample, ulong sum, ulong frameAddress, RenderSettings settings, float sunRadius, bool sunShadows, bool hasScene, GpuSkyPush? sky)
    {
        uint flags = (addSample ? PathTraceFlags.AddSample : 0u)
            | (settings.PathTracerBsdfOnly ? PathTraceFlags.BsdfOnly : 0u)
            | (sunShadows ? PathTraceFlags.SunShadows : 0u)
            | (hasScene ? 0u : PathTraceFlags.NoScene);
        var push = new GpuPathTracePush
        {
            Frame = frameAddress,
            Accum = sum,
            Width = width,
            Height = height,
            SampleIndex = sampleIndex,
            MaxBounces = (uint)Math.Clamp(settings.PathTracerMaxBounces, 0, 64),
            ClampLuminance = float.IsFinite(settings.PathTracerClamp) ? MathF.Max(settings.PathTracerClamp, 0f) : 0f,
            SunRadius = sunRadius,
        };
        if (sky is { } skyPush)
        {
            flags |= skyPush.Atmosphere != 0 ? PathTraceFlags.SkyAtmosphere : PathTraceFlags.SkyMap;
            push.SkyTexture = skyPush.Texture;
            push.SkySampler = skyPush.Sampler;
            push.SkyTransmittance = skyPush.Transmittance;
            push.SkyAltitude = skyPush.Altitude;
            push.SkySun = skyPush.SunDirection;
        }

        push.Flags = flags;
        return push;
    }

    /// <summary>The frame is not path traced: the sum goes (deferred until the GPU is done with it) and the next path traced frame starts a new one.</summary>
    private void ReleasePathTracer(Frame frame)
    {
        if (_pathAccumulation is not null)
        {
            frame.Defer(_pathAccumulation);
            _pathAccumulation = null;
        }

        _pathHashValid = false;
        _pathSamples = 0;
    }

    /// <summary>
    /// The average of the path tracer's sum, per pixel, as the GPU holds it (rgb in cd/m2, before the exposure; the frame's width times its height texels, row by row from the top), after waiting for the GPU. Null when no
    /// frame has been path traced. For tests.
    /// </summary>
    internal Vector3[]? ReadPathTracerAverage()
    {
        if (_pathAccumulation is not { } buffer)
        {
            return null;
        }

        _device.WaitIdle();
        byte[] bytes = _device.ReadBuffer(buffer, 0, (int)buffer.Size);
        ReadOnlySpan<float> values = MemoryMarshal.Cast<byte, float>(bytes);
        var average = new Vector3[values.Length / 4];
        for (int i = 0; i < average.Length; i++)
        {
            float count = Math.Max(values[(i * 4) + 3], 1f);
            average[i] = new Vector3(values[i * 4], values[(i * 4) + 1], values[(i * 4) + 2]) / count;
        }

        return average;
    }

    /// <summary>Whether the path tracer holds a sum right now. For tests.</summary>
    internal bool HasPathTracerSum => _pathAccumulation is not null;

    /// <summary>
    /// A 64-bit hash of everything that changes the picture the path tracer makes, kept up to date as the frame is gathered (the camera, the instances, the lights, the sky): when it differs from the last frame's the sum
    /// starts again. The streaming of a texture or a model's detail is not in it: the picture is what it was, only sharper.
    /// </summary>
    private struct PathTraceHash
    {
        private ulong _state;

        public PathTraceHash()
        {
            _state = 0x9E3779B97F4A7C15UL;
        }

        public readonly ulong Value => _state;

        public void Add(ulong value)
        {
            _state ^= value + 0x9E3779B97F4A7C15UL + (_state << 6) + (_state >> 2);
            _state *= 0xBF58476D1CE4E5B9UL;
            _state ^= _state >> 31;
        }

        public void Add(uint value) => Add((ulong)value);

        public void Add(int value) => Add((ulong)(uint)value);

        public void Add(float value) => Add((ulong)BitConverter.SingleToUInt32Bits(value));

        public void Add(double value) => Add((ulong)BitConverter.DoubleToUInt64Bits(value));

        public void Add(bool value) => Add(value ? 1UL : 0UL);

        public void Add(Vector3 value)
        {
            Add(value.X);
            Add(value.Y);
            Add(value.Z);
        }

        public void Add(Vector4 value)
        {
            Add(value.X);
            Add(value.Y);
            Add(value.Z);
            Add(value.W);
        }

        public void Add(in Matrix4x4 value)
        {
            ReadOnlySpan<float> floats = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in value).M11, 16);
            foreach (float f in floats)
            {
                Add(f);
            }
        }

        public void Add(ReadOnlySpan<byte> bytes)
        {
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(bytes[..(bytes.Length & ~7)]);
            foreach (ulong word in words)
            {
                Add(word);
            }

            for (int i = bytes.Length & ~7; i < bytes.Length; i++)
            {
                Add((ulong)bytes[i]);
            }
        }

        /// <summary>The fields of an instance record that decide what the instance looks like and where it is (not its place in the cull ranges, which varies with what else is drawn).</summary>
        public void Add(in GpuInstance instance)
        {
            Add(instance.World);
            Add(instance.Vertices);
            Add(instance.Materials);
            Add(instance.VertexOffset);
            Add(instance.Material);
            Add(instance.FirstIndex);
            Add(instance.IndexCount);
            Add(instance.Flags);
            Add(instance.Blas != 0);
        }
    }
}
