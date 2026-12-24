using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Reflection;
using Xunit;

namespace Weft.Rendering.Tests;

/// <summary>The first part needs no GPU: which override a mesh instance gets. The second draws a model of two materials and looks at the pixels of each.</summary>
public class MaterialSlotRenderingTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 64;
    private const int Height = 64;

    [Fact]
    public void ASlotOverrideBeatsTheOneForEverySlotWhichBeatsTheModelsOwn()
    {
        string?[] slots = ["skip", null, "red", null, "blue"];   // a placement whose entries start at 1: null, red, null, blue for slots 0 to 3

        Assert.Equal("red", SlotOverrides.Pick(1u, 1, 4, slots, "all"));     // slot 1: its own override
        Assert.Equal("all", SlotOverrides.Pick(0u, 1, 4, slots, "all"));     // slot 0 has none: the one for every slot
        Assert.Equal("all", SlotOverrides.Pick(2u, 1, 4, slots, "all"));
        Assert.Equal("blue", SlotOverrides.Pick(3u, 1, 4, slots, "all"));
        Assert.Null(SlotOverrides.Pick(0u, 1, 4, slots, null));              // neither: the model's own
        Assert.Equal("red", SlotOverrides.Pick(1u, 1, 4, slots, null));
    }

    [Fact]
    public void ASlotTheModelOrThePlacementDoesNotHaveIsIgnored()
    {
        string?[] slots = ["red", "blue"];

        Assert.Equal("all", SlotOverrides.Pick(2u, 0, 2, slots, "all"));      // beyond the entries the placement has
        Assert.Null(SlotOverrides.Pick(7u, 0, 2, slots, null));
        Assert.Equal("all", SlotOverrides.Pick(0u, 0, 0, slots, "all"));      // a placement with no slot overrides at all
        Assert.Null(SlotOverrides.Pick(uint.MaxValue, 0, 2, slots, null));
    }

    [Fact]
    public void TheSlotsOfTheComponentAreNumberedFromZeroAndOutOfRangeOnesAreNothing()
    {
        var slots = default(MaterialSlots);
        Assert.True(slots.Set(0, 10));
        Assert.True(slots.Set(15, 25));
        Assert.False(slots.Set(16, 99));
        Assert.False(slots.Set(-1, 99));

        Assert.Equal(10u, slots.Slot0);
        Assert.Equal(25u, slots.Slot15);
        Assert.Equal(10u, slots.Get(0));
        Assert.Equal(25u, slots.Get(15));
        Assert.Equal(0u, slots.Get(16));
        Assert.Equal(0u, slots.Get(-1));
        Assert.Equal(0u, slots.Get(7));
    }

    // Two quads side by side, the left one drawn with the model's material 0 (an unlit green) and the right one with material 1 (an unlit yellow).
    private static ModelData TwoMaterialModel()
    {
        static MeshData Quad(string name, float left, int material)
        {
            var vertices = new Vertex[]
            {
                new() { Position = new(left, -0.5f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
                new() { Position = new(left + 1f, -0.5f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
                new() { Position = new(left + 1f, 0.5f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
                new() { Position = new(left, 0.5f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
            };
            return new MeshData(name, vertices, [0, 1, 2, 0, 2, 3], material, new(left, -0.5f, 0f), new(left + 1f, 0.5f, 0f));
        }

        MeshData left = Quad("Left", -1.2f, 0);
        MeshData right = Quad("Right", 0.2f, 1);
        return new ModelData
        {
            Name = "TwoMaterials",
            Meshes = [left, right],
            Instances = [new MeshInstance(0, Matrix4x4.Identity), new MeshInstance(1, Matrix4x4.Identity)],
            Materials =
            [
                new MaterialData { Name = "body", BaseColorFactor = new Vector4(0f, 1f, 0f, 1f), Unlit = true },
                new MaterialData { Name = "glass", BaseColorFactor = new Vector4(1f, 1f, 0f, 1f), Unlit = true },
            ],
            Textures = [],
            Lights = [],
            BoundsMin = new(-1.2f, -0.5f, 0f),
            BoundsMax = new(1.2f, 0.5f, 0f),
        };
    }

    private static MaterialData Unlit(string name, float r, float g, float b) => new() { Name = name, BaseColorFactor = new Vector4(r, g, b, 1f), Unlit = true };

    private sealed class Rig : IDisposable
    {
        public Rig(GraphicsDevice device)
        {
            Device = device;
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            var files = new VirtualFileSystem();
            var content = new ContentLoader(files);
            Models = new ModelLibrary(files, content);
            Materials = new MaterialLibrary(files, content);
            var caps = new TextureCaps(device.SupportsBc, device.SupportsAstc);
            Models.Attach(Renderer, caps);
            Materials.Attach(Renderer, caps);
            World = new World();
            View = new RenderWorld(World, Models, materials: Materials) { WaitForModels = true };
            Entity = World.CreateEntity("Model");
            World.Set(Entity, Transform.Identity);
        }

        public GraphicsDevice Device { get; }

        public SceneRenderer Renderer { get; }

        public ModelLibrary Models { get; }

        public MaterialLibrary Materials { get; }

        public World World { get; }

        public RenderWorld View { get; }

        public Entity Entity { get; }

        public uint Red => Materials.Add(Unlit("red", 1f, 0f, 0f));

        public uint Blue => Materials.Add(Unlit("blue", 0f, 0f, 1f));

        /// <summary>Draws the world and gives the colours of the middle of the left quad, then of the right one.</summary>
        public ((byte R, byte G, byte B) Left, (byte R, byte G, byte B) Right) Render()
        {
            World.Progress(0f);
            using GpuImage target = Device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "SlotOut");
            using FrameLoop loop = Device.CreateFrameLoop(framesInFlight: 1);
            var camera = new Camera { Position = new(0, 0, 2.5), Pitch = 0f, Yaw = 0f };
            var settings = new RenderSettings
            {
                ExposureMode = ExposureMode.Fixed,
                Ev100 = 0f,
                Tonemapper = Tonemapper.PbrNeutral,
                Shadows = false,
                Gtao = false,
                Taa = false,
                Bloom = false,
            };

            Frame frame = loop.BeginFrame()!;
            Renderer.Render(frame, View, camera, RenderTarget.Offscreen(target), settings);
            loop.EndFrame(frame);
            Device.WaitIdle();
            byte[] pixels = Device.ReadImage(target, ImageState.TransferSource);
            (byte, byte, byte) At(int x)
            {
                int at = ((Height / 2 * Width) + x) * 4;
                return (pixels[at], pixels[at + 1], pixels[at + 2]);
            }

            return (At(Width / 4), At(Width * 3 / 4));
        }

        public void Dispose()
        {
            View.Dispose();
            Models.Dispose();
            Materials.Dispose();
            World.Dispose();
            Renderer.Dispose();
        }
    }

    private static void AssertColor((byte R, byte G, byte B) actual, string name, bool r, bool g, bool b)
    {
        bool Matches(byte channel, bool on) => on ? channel > 200 : channel < 50;
        Assert.True(Matches(actual.R, r) && Matches(actual.G, g) && Matches(actual.B, b), $"Expected {name}, got ({actual.R},{actual.G},{actual.B})");
    }

    [Fact]
    public void ASlotIsDrawnWithItsOwnMaterialAndTheOtherKeepsTheModels()
    {
        using var rig = new Rig(Device);
        uint model = rig.Models.Add(TwoMaterialModel());
        rig.World.Set(rig.Entity, new ModelRenderer { Model = model });

        (var left, var right) = rig.Render();
        AssertColor(left, "the model's green body", false, true, false);
        AssertColor(right, "the model's yellow glass", true, true, false);

        rig.World.Set(rig.Entity, new MaterialSlots { Slot1 = rig.Red });
        (left, right) = rig.Render();
        AssertColor(left, "the body, still green", false, true, false);
        AssertColor(right, "the glass overridden with red", true, false, false);

        rig.World.Set(rig.Entity, new MaterialSlots { Slot0 = rig.Blue });
        (left, right) = rig.Render();
        AssertColor(left, "the body overridden with blue", false, false, true);
        AssertColor(right, "the glass, still yellow", true, true, false);
    }

    [Fact]
    public void ASlotOverrideWinsOverTheMaterialForEverySlot()
    {
        using var rig = new Rig(Device);
        uint model = rig.Models.Add(TwoMaterialModel());
        rig.World.Set(rig.Entity, new ModelRenderer { Model = model, Material = rig.Blue });

        (var left, var right) = rig.Render();
        AssertColor(left, "blue from the material for every slot", false, false, true);
        AssertColor(right, "blue from the material for every slot", false, false, true);

        rig.World.Set(rig.Entity, new MaterialSlots { Slot1 = rig.Red });
        (left, right) = rig.Render();
        AssertColor(left, "blue: no override of slot 0", false, false, true);
        AssertColor(right, "red: slot 1 wins", true, false, false);
    }

    [Fact]
    public void ASlotTheModelDoesNotHaveAndAnIdThatIsNotLoadedChangeNothing()
    {
        using var rig = new Rig(Device);
        uint model = rig.Models.Add(TwoMaterialModel());
        rig.World.Set(rig.Entity, new ModelRenderer { Model = model });

        // The model has two slots: the third one, the last one, and an id no library has are all ignored.
        rig.World.Set(rig.Entity, new MaterialSlots { Slot2 = rig.Red, Slot15 = rig.Blue, Slot0 = 9999 });
        (var left, var right) = rig.Render();
        AssertColor(left, "the model's green body", false, true, false);
        AssertColor(right, "the model's yellow glass", true, true, false);

        // Taking the component away puts the model's own back.
        rig.World.Set(rig.Entity, new MaterialSlots { Slot1 = rig.Red });
        (_, right) = rig.Render();
        AssertColor(right, "red", true, false, false);
        rig.World.Remove<MaterialSlots>(rig.Entity);
        (left, right) = rig.Render();
        AssertColor(left, "the model's green body", false, true, false);
        AssertColor(right, "the model's yellow glass", true, true, false);
    }

    [Fact]
    public void TwoEntitiesWithTheSameModelEachKeepTheirOwnSlots()
    {
        using var rig = new Rig(Device);
        uint model = rig.Models.Add(TwoMaterialModel());
        rig.World.Set(rig.Entity, new ModelRenderer { Model = model });
        rig.World.Set(rig.Entity, new MaterialSlots { Slot1 = rig.Red });

        // A second one, moved far to the side and then out of the picture, with the other slot overridden: it must not change the first one's colours.
        Entity other = rig.World.CreateEntity("Other");
        rig.World.Set(other, Transform.Identity with { Position = new(0, 0, -50) });
        rig.World.Set(other, new ModelRenderer { Model = model });
        rig.World.Set(other, new MaterialSlots { Slot0 = rig.Blue });

        (var left, var right) = rig.Render();
        AssertColor(left, "the first entity's body, its own green", false, true, false);
        AssertColor(right, "the first entity's glass, red", true, false, false);
    }
}
