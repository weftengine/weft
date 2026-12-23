using System;
using System.Runtime.InteropServices;
using Weft.Content.Terrain;
using Weft.Core.Graphics;
using Weft.Graphics;

namespace Weft.Rendering;

/// <summary>
/// The maps of one <see cref="TerrainData"/> on the GPU: the heights (R16 unorm, one sample a texel), the splat maps (RGBA8, linear, one or two) and the map of holes (R8), each a sampled image with a slot in the bindless
/// heap. They are made the first time a frame draws the ground and brought up to date at the start of each frame (<see cref="Update"/>): an edit of the heights (<see cref="TerrainData.HeightsChangedSince"/>) uploads
/// the rectangle it changed and nothing else (a full upload where the backend cannot copy to an offset of an image, or has forgotten the edit), an edit of the splat maps or of the holes uploads that map again. The ground is
/// shared by every terrain that has it; the renderer frees these with the frame (<see cref="Frame.Defer"/>) when no terrain has the ground any more. The normals are not stored: the shader works them out from the heights.
/// </summary>
internal sealed class GpuTerrain : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly GpuImage _heights;
    private readonly uint _heightsSlot;
    private readonly GpuImage?[] _splats = new GpuImage?[2];
    private readonly uint[] _splatSlots = new uint[2];
    private GpuImage? _holes;
    private uint _holesSlot;
    private int _heightsRevision;
    private int _splatRevision = -1;
    private int _holesRevision = -1;

    public GpuTerrain(GraphicsDevice device, TerrainData data)
    {
        _device = device;
        _heights = device.CreateImage(new ImageDescription(PixelFormat.R16Unorm, (uint)data.Samples, (uint)data.Samples, ImageUsage.Sampled | ImageUsage.TransferDestination), "Terrain heights");
        _heightsSlot = device.Bindless.AddSampledImage(_heights);
        _heightsRevision = -1;
    }

    /// <summary>Whether the frame that last drew this ground (<see cref="TerrainState"/>) drew it: the renderer lets go of the maps of ground that no terrain has.</summary>
    public bool Seen { get; set; }

    /// <summary>The bindless index of the heightmap.</summary>
    public uint HeightsIndex => _heightsSlot;

    /// <summary>The bindless index of splat map <paramref name="map"/> (0 or 1), 0 when the ground has none (the index 0 is a white texel the shader does not read for it).</summary>
    public uint SplatIndex(int map) => _splats[map] is null ? 0 : _splatSlots[map];

    /// <summary>The bindless index of the map of holes, 0 for ground that has none.</summary>
    public uint HolesIndex => _holes is null ? 0 : _holesSlot;

    /// <summary>The samples the last <see cref="Update"/> uploaded to the heightmap (a rectangle's, or all of them), 0 when it left them as they were: what a test checks.</summary>
    public long LastHeightSamplesUploaded { get; private set; }

    /// <summary>The bytes the last <see cref="Update"/> uploaded in all.</summary>
    public long LastBytesUploaded { get; private set; }

    /// <summary>Records the uploads the maps need to be what <paramref name="data"/> is now, into the frame's commands (which run before the frame's passes).</summary>
    public void Update(Frame frame, TerrainData data)
    {
        LastHeightSamplesUploaded = 0;
        LastBytesUploaded = 0;
        UpdateHeights(frame, data);
        if (_splatRevision != data.SplatRevision)
        {
            for (int map = 0; map < Math.Min(2, data.Splats.Count); map++)
            {
                UploadMap(frame, data.Splats[map], ref _splats[map], ref _splatSlots[map], "Terrain splat map");
            }

            _splatRevision = data.SplatRevision;
        }

        if (data.Holes is { } holes && _holesRevision != data.HolesRevision)
        {
            UploadMap(frame, holes, ref _holes, ref _holesSlot, "Terrain holes");
            _holesRevision = data.HolesRevision;
        }
    }

    private void UpdateHeights(Frame frame, TerrainData data)
    {
        if (_heightsRevision == data.HeightsRevision)
        {
            return;
        }

        bool first = _heightsRevision < 0;
        TerrainRect? changed = first ? null : data.HeightsChangedSince(_heightsRevision);
        if (changed is { IsEmpty: true })
        {
            _heightsRevision = data.HeightsRevision;
            return;
        }

        CommandRecorder recorder = frame.Recorder;
        recorder.Barrier(ImageBarrier.For(_heights, first ? ImageState.Undefined : ImageState.ShaderRead, ImageState.TransferDestination));

        // The rectangle that changed when the backend can copy to an offset of the image (and the edit is remembered, and is not most of the map anyway); else every sample.
        TerrainRect rect = changed is { } r && _device.SupportsImageRegionOffsets && ((long)r.Width * r.Height * 2) < ((long)data.Samples * data.Samples)
            ? r
            : new TerrainRect(0, 0, data.Samples, data.Samples);
        ushort[] values = new ushort[rect.Width * rect.Height];
        data.GetHeights(rect, values);
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(values.AsSpan());
        GpuBuffer staging = _device.CreateBuffer((ulong)bytes.Length, BufferUsage.TransferSource, MemoryKind.Upload, "Terrain heights staging");
        staging.Write(bytes);
        recorder.CopyBufferToImage(staging, _heights, [new ImageRegion(0, 0, 0, (uint)rect.Width, (uint)rect.Height, 1, rect.X, rect.Z)]);
        recorder.Barrier(ImageBarrier.For(_heights, ImageState.TransferDestination, ImageState.ShaderRead));
        frame.Defer(staging);
        LastHeightSamplesUploaded = (long)rect.Width * rect.Height;
        LastBytesUploaded += bytes.Length;
        _heightsRevision = data.HeightsRevision;
    }

    // A whole map, made the first time and written again after that.
    private void UploadMap(Frame frame, TerrainMap map, ref GpuImage? image, ref uint slot, string name)
    {
        bool first = image is null;
        if (first || image!.Description.Width != (uint)map.Width || image.Description.Height != (uint)map.Height)
        {
            if (!first)
            {
                frame.Defer(new Retired(_device, image!, slot));
            }

            image = _device.CreateImage(new ImageDescription(map.Channels == 4 ? PixelFormat.R8G8B8A8Unorm : PixelFormat.R8Unorm, (uint)map.Width, (uint)map.Height, ImageUsage.Sampled | ImageUsage.TransferDestination), name);
            slot = _device.Bindless.AddSampledImage(image);
            first = true;
        }

        CommandRecorder recorder = frame.Recorder;
        recorder.Barrier(ImageBarrier.For(image, first ? ImageState.Undefined : ImageState.ShaderRead, ImageState.TransferDestination));
        GpuBuffer staging = _device.CreateBuffer((ulong)map.Pixels.Length, BufferUsage.TransferSource, MemoryKind.Upload, name + " staging");
        staging.Write(map.Pixels);
        recorder.CopyBufferToImage(staging, image, [new ImageRegion(0, 0, 0, (uint)map.Width, (uint)map.Height)]);
        recorder.Barrier(ImageBarrier.For(image, ImageState.TransferDestination, ImageState.ShaderRead));
        frame.Defer(staging);
        LastBytesUploaded += map.Pixels.Length;
    }

    /// <summary>An image that was replaced: it and its slot are freed together once the frames that may use them are done.</summary>
    private sealed class Retired(GraphicsDevice device, GpuImage image, uint slot) : IDisposable
    {
        public void Dispose()
        {
            device.Bindless.RemoveSampledImage(slot);
            image.Dispose();
        }
    }

    /// <summary>Frees the images and their slots; the frames that drew with them must have finished (<see cref="Frame.Defer"/>).</summary>
    public void Dispose()
    {
        _device.Bindless.RemoveSampledImage(_heightsSlot);
        _heights.Dispose();
        for (int map = 0; map < 2; map++)
        {
            if (_splats[map] is { } splat)
            {
                _device.Bindless.RemoveSampledImage(_splatSlots[map]);
                splat.Dispose();
            }
        }

        if (_holes is { } holes)
        {
            _device.Bindless.RemoveSampledImage(_holesSlot);
            holes.Dispose();
        }
    }
}
