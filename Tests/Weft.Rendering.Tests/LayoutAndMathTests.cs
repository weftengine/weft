using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Content;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The CPU side of the renderer: the structs the shaders read, the camera and the cluster grid. No GPU.</summary>
public class LayoutAndMathTests
{
    [Fact]
    public void TheStructsHaveTheSizesTheShadersExpect()
    {
        Assert.Equal(56, Unsafe.SizeOf<Vertex>());
        Assert.Equal(224, Unsafe.SizeOf<GpuInstance>());      // two matrices, two boxes, two addresses and eight uints, the bottom-level structure address and the index buffer's
        Assert.Equal(784, Unsafe.SizeOf<GpuMaterial>());      // 49 16-byte rows: three of factors, four of indices, four of layer factors, four more of indices, 26 of texture transforms, eight of stream ids and sizes
        Assert.Equal(64, Unsafe.SizeOf<GpuLight>());
        Assert.Equal(80, Unsafe.SizeOf<GpuShadowCascade>());
        Assert.Equal(96, Unsafe.SizeOf<GpuLocalShadow>());
        Assert.Equal(16, Unsafe.SizeOf<GpuShadowPush>());
        Assert.Equal(240, Unsafe.SizeOf<GpuCullData>());
        Assert.Equal(192, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Chunks)));   // cull.slang's CullData: after the camera's delta, the chunks, two uints and the choice's float4
        Assert.Equal(208, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Lod)));
        Assert.Equal(48, Unsafe.SizeOf<GpuLodCluster>());       // cull.slang's LodCluster: two spheres, two uints, two errors
        Assert.Equal(16, Unsafe.SizeOf<GpuClusterChunk>());     // cull.slang's ClusterChunk: an address and two uints
        Assert.Equal(96, Unsafe.SizeOf<GpuCullView>());
        Assert.Equal(8, Unsafe.SizeOf<GpuCullRange>());
        Assert.Equal(16, Unsafe.SizeOf<GpuCullPush>());
        Assert.Equal(656, Unsafe.SizeOf<GpuFrameData>());
        Assert.Equal(112, Unsafe.SizeOf<GpuGiVolume>());     // common.slang's GiVolumeRecord: seven 16-byte rows
        Assert.Equal(32, Unsafe.SizeOf<GpuGiTracePush>());   // gi_trace.slang's GiTracePush: two addresses, then four 4-byte words
        Assert.Equal(32, Unsafe.SizeOf<GpuGiBlendPush>());   // gi_blend.slang's GiBlendPush (gi_relocate.slang's too)
        Assert.Equal(48, Unsafe.SizeOf<GpuGiProbesPush>());  // gi_probes.slang's push: the frame and the three buffers' addresses, then four 4-byte words
        Assert.Equal(64, Unsafe.SizeOf<GpuAtmospherePush>());
        Assert.Equal(48, Unsafe.SizeOf<GpuIblPush>());
        Assert.Equal(48, Unsafe.SizeOf<GpuSkyPush>());
        Assert.Equal(16, Unsafe.SizeOf<GpuDrawPush>());
        Assert.Equal(8, (int)Marshal.OffsetOf<GpuDrawPush>(nameof(GpuDrawPush.Commands)));
        Assert.Equal(40, Unsafe.SizeOf<GpuTonemapPush>());
        Assert.Equal(24, (int)Marshal.OffsetOf<GpuTonemapPush>(nameof(GpuTonemapPush.GradeFlags)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuTonemapPush>(nameof(GpuTonemapPush.Grading)));
        Assert.Equal(112, Unsafe.SizeOf<GpuTonemapGrading>());
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.WhiteBalance1)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.WhiteBalance2)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.Lift)));
        Assert.Equal(64, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.Gain)));
        Assert.Equal(80, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.InvGamma)));
        Assert.Equal(96, (int)Marshal.OffsetOf<GpuTonemapGrading>(nameof(GpuTonemapGrading.Lut)));
        Assert.Equal(80, Unsafe.SizeOf<GpuExposurePush>());
        Assert.Equal(40, Unsafe.SizeOf<GpuGtaoPush>());
        Assert.Equal(48, Unsafe.SizeOf<GpuRtAoPush>());   // rt_ao.slang's RtAoPush: two addresses, then eight 4-byte words
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuRtAoPush>(nameof(GpuRtAoPush.Depth)));
        Assert.Equal(36, (int)Marshal.OffsetOf<GpuRtAoPush>(nameof(GpuRtAoPush.Rays)));
        Assert.Equal(128, Unsafe.SizeOf<GpuTaaPush>());
        Assert.Equal(48, Unsafe.SizeOf<GpuBloomPush>());
        Assert.Equal(80, Unsafe.SizeOf<GpuPathTracePush>());
        Assert.Equal(64, (int)Marshal.OffsetOf<GpuPathTracePush>(nameof(GpuPathTracePush.SkySun)));   // pathtrace.slang's PathTracePush: two addresses, then twelve 4-byte words, then a float4
        Assert.Equal(44, (int)Marshal.OffsetOf<GpuPathTracePush>(nameof(GpuPathTracePush.SunRadius)));
    }

    [Fact]
    public void TheParticleRecordsHaveTheSizesAndOffsetsTheShadersExpect()
    {
        // particles_common.slang's Particle: four float4 rows.
        Assert.Equal(64, Unsafe.SizeOf<GpuParticle>());
        Assert.Equal(12, (int)Marshal.OffsetOf<GpuParticle>(nameof(GpuParticle.Age)));
        Assert.Equal(28, (int)Marshal.OffsetOf<GpuParticle>(nameof(GpuParticle.Lifetime)));
        Assert.Equal(40, (int)Marshal.OffsetOf<GpuParticle>(nameof(GpuParticle.Spin)));
        Assert.Equal(44, (int)Marshal.OffsetOf<GpuParticle>(nameof(GpuParticle.Seed)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuParticle>(nameof(GpuParticle.Random)));

        // The range counters: eight words, the draw arguments are five words each.
        Assert.Equal(32, Unsafe.SizeOf<GpuParticleRange>());
        Assert.Equal(8, (int)Marshal.OffsetOf<GpuParticleRange>(nameof(GpuParticleRange.Alive)));
        Assert.Equal(20, (int)Marshal.OffsetOf<GpuParticleRange>(nameof(GpuParticleRange.Current)));

        // ParticleJob: seven float4 and uint4 rows, then the emitter's velocity, where it was and where the anchor is in the noise's cells.
        Assert.Equal(160, Unsafe.SizeOf<GpuParticleJob>());
        Assert.Equal(64, (int)Marshal.OffsetOf<GpuParticleJob>(nameof(GpuParticleJob.Range)));
        Assert.Equal(96, (int)Marshal.OffsetOf<GpuParticleJob>(nameof(GpuParticleJob.First)));
        Assert.Equal(112, (int)Marshal.OffsetOf<GpuParticleJob>(nameof(GpuParticleJob.Velocity)));
        Assert.Equal(144, (int)Marshal.OffsetOf<GpuParticleJob>(nameof(GpuParticleJob.Noise)));

        // ParticleSortJob: two uint4 rows.
        Assert.Equal(32, Unsafe.SizeOf<GpuParticleSortJob>());
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuParticleSortJob>(nameof(GpuParticleSortJob.B)));

        // ParticlePush: nine addresses, then eight words; the push constants of a pass fit in 128 bytes.
        Assert.Equal(104, Unsafe.SizeOf<GpuParticlePush>());
        Assert.Equal(72, (int)Marshal.OffsetOf<GpuParticlePush>(nameof(GpuParticlePush.Budget)));
        Assert.Equal(92, (int)Marshal.OffsetOf<GpuParticlePush>(nameof(GpuParticlePush.Sampler)));
        Assert.Equal(100, (int)Marshal.OffsetOf<GpuParticlePush>(nameof(GpuParticlePush.SortJ)));

        // ParticleEmitter: twelve rows, 32 float4 of size and speed samples (two to an element) and 64 colours.
        Assert.Equal(1728, Unsafe.SizeOf<GpuEmitter>());
        Assert.Equal(192, (int)Marshal.OffsetOf<GpuEmitter>(nameof(GpuEmitter.SizeSpeed)));
        Assert.Equal(704, (int)Marshal.OffsetOf<GpuEmitter>(nameof(GpuEmitter.Colors)));
        Assert.Equal(7 * 16 + 12, GpuEmitter.TextureOffset);   // the texture's bindless index is the last word of the render row
        Assert.Equal(GpuEmitter.TextureOffset, (int)Marshal.OffsetOf<GpuEmitter>(nameof(GpuEmitter.Render)) + 12);
    }

    [Fact]
    public void TheTerrainStructsAreWhatTerrainSlangReads()
    {
        // TerrainPush: the frame, the (unused) commands, the draw, the nodes and a cascade's matrix, five pointers.
        Assert.Equal(40, Unsafe.SizeOf<GpuTerrainPush>());
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuTerrainPush>(nameof(GpuTerrainPush.Draw)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuTerrainPush>(nameof(GpuTerrainPush.ViewProj)));

        // TerrainDraw: five float4/uint4 rows, ten levels' morph ranges (five rows), eight layers of a pointer and two floats.
        Assert.Equal(288, Unsafe.SizeOf<GpuTerrainDraw>());
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuTerrainDraw>(nameof(GpuTerrainDraw.Maps)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuTerrainDraw>(nameof(GpuTerrainDraw.Splats)));
        Assert.Equal(80, (int)Marshal.OffsetOf<GpuTerrainDraw>(nameof(GpuTerrainDraw.Morph)));
        Assert.Equal(160, (int)Marshal.OffsetOf<GpuTerrainDraw>(nameof(GpuTerrainDraw.Layers)));
        Assert.Equal(16, Unsafe.SizeOf<GpuTerrainLayer>());
        Assert.Equal(16, Unsafe.SizeOf<GpuTerrainNode>());
        Assert.Equal(12, (int)Marshal.OffsetOf<GpuTerrainNode>(nameof(GpuTerrainNode.Grid)));
    }

    [Fact]
    public void FrameDataPutsEachFieldWhereCommonSlangDoes()
    {
        // common.slang: three matrices, nine 16-byte vectors, then eight 8-byte pointers.
        Assert.Equal(192, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.CameraPosition)));
        Assert.Equal(240, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Counts)));
        Assert.Equal(320, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ProjScale)));
        Assert.Equal(336, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Instances)));
        Assert.Equal(352, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Feedback)));
        Assert.Equal(376, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ClusterLights)));
        Assert.Equal(400, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Exposure)));
        Assert.Equal(416, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ExposureState)));
        Assert.Equal(424, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.DfgTexture)));
        Assert.Equal(428, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.DfgSampler)));
        Assert.Equal(384, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Irradiance)));
        Assert.Equal(432, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Environment)));
        Assert.Equal(448, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.EnvironmentScale)));
        Assert.Equal(464, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.EnvironmentRotation)));
        Assert.Equal(480, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ShadowCascades)));
        Assert.Equal(488, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.LocalShadows)));
        Assert.Equal(496, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ShadowMaps)));
        Assert.Equal(512, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.ShadowParams)));
        Assert.Equal(528, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Jitter)));
        Assert.Equal(544, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.PostMaps)));
        Assert.Equal(560, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.RayShadows)));
        Assert.Equal(576, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.RayReflections)));
        Assert.Equal(592, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.GiVolumes)));
        Assert.Equal(600, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.GiCount)));
        Assert.Equal(604, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.GiFlagBits)));
        Assert.Equal(392, (int)Marshal.OffsetOf<GpuFrameData>(nameof(GpuFrameData.Tlas)));
        // gi.slang's GiVolumeRecord: origin, counts, params, irradiance, distance, update, misc.
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuGiVolume>(nameof(GpuGiVolume.Counts)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuGiVolume>(nameof(GpuGiVolume.Irradiance)));
        Assert.Equal(80, (int)Marshal.OffsetOf<GpuGiVolume>(nameof(GpuGiVolume.Update)));
        Assert.Equal(96, (int)Marshal.OffsetOf<GpuGiVolume>(nameof(GpuGiVolume.Misc)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuGiTracePush>(nameof(GpuGiTracePush.Volume)));
        Assert.Equal(16, Unsafe.SizeOf<GpuDfgPush>());
        // common.slang's Instance: two matrices, two float4 boxes, two pointers, then eight uints.
        Assert.Equal(128, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.BoxCenter)));
        Assert.Equal(144, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.BoxExtents)));
        Assert.Equal(160, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Vertices)));
        Assert.Equal(168, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Materials)));
        Assert.Equal(176, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.VertexOffset)));
        Assert.Equal(184, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.FirstIndex)));
        Assert.Equal(192, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Flags)));
        Assert.Equal(196, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Bucket)));
        Assert.Equal(200, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Range)));
        Assert.Equal(208, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Blas)));
        Assert.Equal(216, (int)Marshal.OffsetOf<GpuInstance>(nameof(GpuInstance.Indices)));
        // tlas_instances.slang and rt_trace.slang: the push constants and the records of the ray query shaders.
        Assert.Equal(32, Unsafe.SizeOf<GpuTlasPush>());
        Assert.Equal(8, (int)Marshal.OffsetOf<GpuTlasPush>(nameof(GpuTlasPush.Output)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuTlasPush>(nameof(GpuTlasPush.Count)));
        Assert.Equal(32, Unsafe.SizeOf<GpuTraceRay>());
        Assert.Equal(32, Unsafe.SizeOf<GpuTraceResult>());
        Assert.Equal(40, Unsafe.SizeOf<GpuTracePush>());
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuTracePush>(nameof(GpuTracePush.Tlas)));
        // GpuShadowPush: the frame, the view-projection. GpuDrawPush: the frame, the first command of an indirect draw. The instance of a draw is its first instance.
        Assert.Equal(8, (int)Marshal.OffsetOf<GpuShadowPush>(nameof(GpuShadowPush.ViewProj)));
        // cull.slang's CullData: the pointers to the views, the ranges, the commands and the counters, then the counts and the switch. CullView: a kind, then five vectors.
        Assert.Equal(8, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Ranges)));
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Commands)));
        Assert.Equal(24, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Counters)));
        Assert.Equal(32, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.InstanceCount)));
        Assert.Equal(44, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.TotalCommands)));
        Assert.Equal(48, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.CullEnabled)));
        Assert.Equal(52, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Occlusion)));
        Assert.Equal(60, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.OccludedCounter)));
        Assert.Equal(64, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Marks)));
        Assert.Equal(72, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Pyramid)));
        Assert.Equal(88, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.DepthWidth)));
        Assert.Equal(96, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.Params)));
        Assert.Equal(112, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.ViewProj)));
        Assert.Equal(176, (int)Marshal.OffsetOf<GpuCullData>(nameof(GpuCullData.CameraDelta)));
        Assert.Equal(32, Unsafe.SizeOf<GpuHizPush>());
        Assert.Equal(16, (int)Marshal.OffsetOf<GpuCullView>(nameof(GpuCullView.Data0)));
        Assert.Equal(80, (int)Marshal.OffsetOf<GpuCullView>(nameof(GpuCullView.Data4)));
        Assert.Equal(240, (int)Marshal.OffsetOf<GpuMaterial>(nameof(GpuMaterial.Transforms)));
        Assert.Equal(656, (int)Marshal.OffsetOf<GpuMaterial>(nameof(GpuMaterial.StreamIds0)));
        Assert.Equal(720, (int)Marshal.OffsetOf<GpuMaterial>(nameof(GpuMaterial.StreamSizes0)));
        Assert.Equal(0, Unsafe.SizeOf<GpuMaterial>() % 16);
        Assert.Equal(112, (int)Marshal.OffsetOf<GpuMaterial>(nameof(GpuMaterial.Clearcoat)));
        Assert.Equal(176, (int)Marshal.OffsetOf<GpuMaterial>(nameof(GpuMaterial.Textures2)));
    }

    [Fact]
    public void ABucketNamesTheClassTheFacesAndTheCustomShaderOfADraw()
    {
        var seen = new System.Collections.Generic.HashSet<uint>();
        foreach (uint shader in new uint[] { 0, 1, 2, 7 })
        {
            foreach (DrawClass drawClass in Enum.GetValues<DrawClass>())
            {
                foreach ((bool mirrored, bool doubleSided) in new[] { (false, false), (false, true), (true, false), (true, true) })
                {
                    uint bucket = DrawBuckets.BucketOf(drawClass, mirrored, doubleSided, shader);
                    Assert.True(seen.Add(bucket), $"bucket {bucket} is given twice");
                    Assert.Equal(drawClass, DrawBuckets.ClassOf(bucket));
                    Assert.Equal(mirrored, DrawBuckets.IsMirrored(bucket));
                    Assert.Equal(doubleSided, DrawBuckets.IsDoubleSided(bucket));
                    Assert.Equal(shader, DrawBuckets.CustomShaderOf(bucket));
                }
            }
        }

        Assert.Equal(0u, DrawBuckets.BucketOf(DrawClass.Opaque, false, false, 0));      // the engine's plain opaque draws are bucket 0
        Assert.Equal(DrawBuckets.PerShader, DrawBuckets.BucketOf(DrawClass.Opaque, false, false, 1));
    }

    [Fact]
    public void TheInstanceFlagsCarryTheClassTheCullModeAndSkinning()
    {
        Assert.Equal(0u, DrawBuckets.FlagsOf(DrawClass.Opaque, false, false));
        Assert.Equal(GpuInstanceFlags.Mask | GpuInstanceFlags.DoubleSided, DrawBuckets.FlagsOf(DrawClass.Mask, true, false));
        Assert.Equal(GpuInstanceFlags.Blend | GpuInstanceFlags.Skinned, DrawBuckets.FlagsOf(DrawClass.Blend, false, true));
    }

    [Fact]
    public void ReverseZMapsTheNearPlaneToOneAndInfinityToZero()
    {
        Matrix4x4 projection = Camera.ReverseZ(MathF.PI / 2f, 1f, 0.5f);

        static float Depth(Vector3 viewPoint, Matrix4x4 m)
        {
            Vector4 clip = Vector4.Transform(new Vector4(viewPoint, 1f), m);
            return clip.Z / clip.W;
        }

        Assert.Equal(1f, Depth(new Vector3(0, 0, -0.5f), projection), 1e-6f);
        Assert.Equal(0.5f, Depth(new Vector3(0, 0, -1f), projection), 1e-6f);
        Assert.Equal(0.5f / 10000f, Depth(new Vector3(0, 0, -10000f), projection), 1e-7f);
    }

    [Fact]
    public void TheProjectionFlipsYSoThatNdcYPointsDown()
    {
        Matrix4x4 projection = Camera.ReverseZ(MathF.PI / 2f, 1f, 0.1f);

        Vector4 above = Vector4.Transform(new Vector4(0, 1, -1, 1), projection);

        Assert.True(above.Y / above.W < 0);         // a point above the axis lands in the top half of the image, which is negative y
    }

    [Fact]
    public void ACameraLooksDownMinusZAtYawZeroAndTurnsLeft()
    {
        var camera = new Camera();
        Assert.Equal(-Vector3.UnitZ, camera.Forward);

        camera.Yaw = MathF.PI / 2f;
        Assert.Equal(-1f, camera.Forward.X, 1e-6f);        // positive yaw turns left (towards -X)
        camera.Yaw = 0;
        camera.Pitch = MathF.PI / 2f;
        Assert.Equal(1f, camera.Forward.Y, 1e-6f);
    }

    [Fact]
    public void LookingStraightDownGivesAValidViewWithNorthUp()
    {
        var camera = new Camera { Position = new Vector3(0, 10, 0), Pitch = -MathF.PI / 2f };

        Matrix4x4 view = camera.View;

        Assert.False(float.IsNaN(view.M11) || float.IsNaN(view.M42));
        Assert.Equal(1f, Vector3.Transform(new Vector3(1, 0, 0), view).X, 1e-5f);     // +X is to the right
        Assert.True(Vector3.Transform(new Vector3(0, 0, -1), view).Y > 0.99f);         // -Z (north) is up on the screen
        Assert.Equal(-10f, camera.WorldToView(Weft.Core.Numerics.Double3.Zero).Z, 1e-4f);     // the origin is 10 m in front
        Assert.Equal(0f, Vector3.Transform(Vector3.Zero, view).Z, 1e-6f);              // the view itself has the camera at the origin
    }

    [Fact]
    public void LookAtAimsTheCamera()
    {
        var camera = new Camera { Position = new Vector3(1, 2, 3) };
        camera.LookAt(new Vector3(1, 2, -7));
        Assert.Equal(-Vector3.UnitZ, camera.Forward);

        camera.LookAt(new Vector3(11, 12, 3));
        Vector3 expected = Vector3.Normalize(new Vector3(10, 10, 0));
        Assert.Equal(expected.X, camera.Forward.X, 1e-5f);
        Assert.Equal(expected.Y, camera.Forward.Y, 1e-5f);
        Assert.Equal(expected.Z, camera.Forward.Z, 1e-5f);
    }

    [Fact]
    public void SlicesStartAtNearEndAtFarAndGrowGeometrically()
    {
        Assert.Equal(0.1f, ClusterGrid.SliceDepth(0.1f, 100f, 0), 1e-6f);
        Assert.Equal(100f, ClusterGrid.SliceDepth(0.1f, 100f, 24), 1e-3f);

        float previousRatio = 0f;
        for (int k = 0; k < ClusterGrid.CountZ; k++)
        {
            float ratio = ClusterGrid.SliceDepth(0.1f, 100f, k + 1) / ClusterGrid.SliceDepth(0.1f, 100f, k);
            if (k > 0)
            {
                Assert.Equal(previousRatio, ratio, 1e-4f);
            }

            previousRatio = ratio;
        }
    }

    [Fact]
    public void SliceOfIsTheInverseOfSliceDepth()
    {
        for (int k = 0; k < ClusterGrid.CountZ; k++)
        {
            float start = ClusterGrid.SliceDepth(0.1f, 100f, k);
            float end = ClusterGrid.SliceDepth(0.1f, 100f, k + 1);
            Assert.Equal(k, ClusterGrid.SliceOf(0.1f, 100f, start * 1.001f));
            Assert.Equal(k, ClusterGrid.SliceOf(0.1f, 100f, end * 0.999f));
        }

        Assert.Equal(0, ClusterGrid.SliceOf(0.1f, 100f, 0.01f));                       // closer than near
        Assert.Equal(ClusterGrid.CountZ - 1, ClusterGrid.SliceOf(0.1f, 100f, 5000f));   // beyond far
    }

    [Fact]
    public void AClusterBoxContainsEveryPointThatProjectsIntoItsCell()
    {
        const float near = 0.1f;
        const float far = 100f;
        Matrix4x4 projection = Camera.ReverseZ(60f * MathF.PI / 180f, 16f / 9f, near);
        var random = new Random(7);

        for (int i = 0; i < 2000; i++)
        {
            // A random point in front of the camera, and the cell the projection says it is in.
            var view = new Vector3((float)(random.NextDouble() * 20 - 10), (float)(random.NextDouble() * 12 - 6), -(float)(near + random.NextDouble() * (far - near)));
            Vector4 clip = Vector4.Transform(new Vector4(view, 1f), projection);
            float ndcX = clip.X / clip.W;
            float ndcY = clip.Y / clip.W;
            if (MathF.Abs(ndcX) >= 1f || MathF.Abs(ndcY) >= 1f)
            {
                continue;
            }

            int x = (int)((ndcX * 0.5f + 0.5f) * ClusterGrid.CountX);
            int y = (int)((ndcY * 0.5f + 0.5f) * ClusterGrid.CountY);
            int z = ClusterGrid.SliceOf(near, far, -view.Z);
            (Vector3 min, Vector3 max) = ClusterGrid.Bounds(x, y, z, near, far, projection.M11, projection.M22);

            const float slack = 1e-3f;
            Assert.True(view.X >= min.X - slack && view.X <= max.X + slack && view.Y >= min.Y - slack && view.Y <= max.Y + slack && view.Z >= min.Z - slack && view.Z <= max.Z + slack,
                $"{view} is outside cluster ({x},{y},{z}) {min}..{max}");
        }
    }

    [Fact]
    public void ClusterIndexOrdersXThenYThenZ()
    {
        Assert.Equal(0, ClusterGrid.Index(0, 0, 0));
        Assert.Equal(1, ClusterGrid.Index(1, 0, 0));
        Assert.Equal(ClusterGrid.CountX, ClusterGrid.Index(0, 1, 0));
        Assert.Equal(ClusterGrid.CountX * ClusterGrid.CountY, ClusterGrid.Index(0, 0, 1));
        Assert.Equal(ClusterGrid.Total - 1, ClusterGrid.Index(ClusterGrid.CountX - 1, ClusterGrid.CountY - 1, ClusterGrid.CountZ - 1));
    }

    [Fact]
    public void TextureTransformRowsFollowTheKhrSpec()
    {
        (Vector4 identity0, Vector4 identity1) = RenderScene.TransformRows(null);
        Assert.Equal(new Vector4(1, 0, 0, 0), identity0);
        Assert.Equal(new Vector4(0, 1, 0, 0), identity1);

        // Offset only.
        (Vector4 row0, Vector4 row1) = RenderScene.TransformRows(new TextureRef(0, 0, new Vector2(0.25f, 0.5f), Vector2.One, 0f));
        Assert.Equal(new Vector4(1, 0, 0.25f, 0), row0);
        Assert.Equal(new Vector4(0, 1, 0.5f, 0), row1);

        // A quarter turn with scale: uv' = T * R * S * uv.
        (row0, row1) = RenderScene.TransformRows(new TextureRef(0, 0, Vector2.Zero, new Vector2(2, 3), MathF.PI / 2f));
        Assert.Equal(0f, row0.X, 1e-6f);
        Assert.Equal(3f, row0.Y, 1e-6f);
        Assert.Equal(-2f, row1.X, 1e-6f);
        Assert.Equal(0f, row1.Y, 1e-6f);
    }
}
