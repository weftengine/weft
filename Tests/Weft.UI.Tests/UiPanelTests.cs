using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content;
using Weft.Content.Import;
using Weft.Core.Graphics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Graphics;
using Weft.Graphics.Tests;
using Weft.Reflection;
using Weft.Scripting;
using Weft.Rendering;
using Xunit;

namespace Weft.UI.Tests;

/// <summary>Panels in the world: a document on a quad that the renderer draws, the pointer reaches and a script gets hold of.</summary>
public sealed class UiPanelTests(GpuFixture gpu) : GpuTest(gpu)
{
    private const int Width = 200;
    private const int Height = 100;

    private const string Red = """
        <!DOCTYPE html><head><style>
        body { width: 100%; height: 100%; }
        #fill { position: absolute; left: 0px; top: 0px; width: 100%; height: 100%; background-color: #ff0000; }
        </style></head><body><div id="fill"></div></body>
        """;

    /// <summary>A world with a camera two metres in front of the origin, drawn headless by the scene renderer, and a game's UI with its panels.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly GraphicsDevice _device;
        private readonly GpuImage _target;
        private readonly FrameLoop _loop;
        private UiRenderer? _ui;

        public Rig(GraphicsDevice device, bool isGame = true, Func<ScriptOwner, string, bool, bool>? canAccessFile = null)
        {
            _device = device;
            Scripts = new ScriptedRig(Width, Height, canAccessFile);
            Scripts.Rig.Write("panel.html", Red);
            Renderer = new SceneRenderer(device, cacheDirectory: GpuFixture.ShaderCacheFolder);
            var content = new ContentLoader(Scripts.Rig.Files);
            Models = new ModelLibrary(Scripts.Rig.Files, content);
            Models.Attach(Renderer, new TextureCaps(device.SupportsBc, device.SupportsAstc));
            World = new World();
            Panels = new UiPanels(World, Scripts.Ui, isGame);
            View = new RenderWorld(World, Models) { WaitForModels = true, Panels = Panels };
            _target = device.CreateImage(new ImageDescription(PixelFormat.R8G8B8A8Unorm, Width, Height, ImageUsage.ColorAttachment | ImageUsage.TransferSource), "Panel out");
            _loop = device.CreateFrameLoop(framesInFlight: 1);
        }

        public ScriptedRig Scripts { get; }

        public UiSystem Ui => Scripts.Ui;

        public SceneRenderer Renderer { get; }

        public ModelLibrary Models { get; }

        public World World { get; }

        public UiPanels Panels { get; }

        public RenderWorld View { get; }

        public Camera Camera { get; } = new() { Position = new Double3(0, 0, 2), Pitch = 0f, Yaw = 0f };

        /// <summary>A panel of 2 x 1 metres at <paramref name="z"/>, facing the camera.</summary>
        public Entity Panel(Func<UiPanel, UiPanel>? change = null, double z = 0, string document = "res://panel.html", string? name = null)
        {
            Entity entity = World.CreateEntity(name);
            World.Set(entity, Transform.Identity with { Position = new Double3(0, 0, z) });
            var panel = new UiPanel { Document = Ui.LoadPanel(document), Width = 200, Height = 100, PixelsPerMeter = 100f, Interactive = true };
            World.Set(entity, change?.Invoke(panel) ?? panel);
            return entity;
        }

        /// <summary>One frame of a game (unless <paramref name="update"/> is false, as in an editor); the image is RGBA bytes.</summary>
        public byte[] Frame(bool update = true)
        {
            World.Progress(0f);
            if (update)
            {
                Ui.Update(0.016f);
            }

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
            Frame frame = _loop.BeginFrame()!;
            Renderer.Render(frame, View, Camera, RenderTarget.Offscreen(_target), settings);
            _loop.EndFrame(frame);
            _device.WaitIdle();
            if (_ui is null && Ui.DocumentsLoaded > 0)
            {
                _ui = new UiRenderer(_device, Ui, cacheDirectory: GpuFixture.ShaderCacheFolder); // as the hosts do: from the frame after the first document
            }

            return _device.ReadImage(_target, ImageState.TransferSource);
        }

        /// <summary>The pixel in the middle of the picture, once the panel had the frames it needs to show.</summary>
        public (byte R, byte G, byte B) Middle(bool update = true)
        {
            Frame(update);
            byte[] image = Frame(update);
            int at = ((Height / 2 * Width) + (Width / 2)) * 4;
            return (image[at], image[at + 1], image[at + 2]);
        }

        public void Dispose()
        {
            _device.WaitIdle();
            _ui?.Dispose();
            View.Dispose();
            Panels.Dispose();
            Models.Dispose();
            World.Dispose();
            Renderer.Dispose();
            _loop.Dispose();
            _target.Dispose();
            Scripts.Dispose();
        }
    }

    // A dark green wall of 4 x 4 metres, seen from the front.
    private static ModelData Wall()
    {
        var vertices = new Vertex[]
        {
            new() { Position = new(-2f, -2f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 0f) },
            new() { Position = new(2f, -2f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 0f) },
            new() { Position = new(2f, 2f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(1f, 1f) },
            new() { Position = new(-2f, 2f, 0f), Normal = Vector3.UnitZ, Tangent = new(1f, 0f, 0f, 1f), Uv0 = new(0f, 1f) },
        };
        return new ModelData
        {
            Name = "Wall",
            Meshes = [new MeshData("Wall", vertices, [0, 1, 2, 0, 2, 3], 0, new(-2f, -2f, 0f), new(2f, 2f, 0f))],
            Instances = [new MeshInstance(0, Matrix4x4.Identity)],
            Materials = [new MaterialData { Name = "green", BaseColorFactor = new Vector4(0f, 0.2f, 0f, 1f), Unlit = true }],
            Textures = [],
            Lights = [],
            BoundsMin = new(-2f, -2f, 0f),
            BoundsMax = new(2f, 2f, 0f),
        };
    }

    private static void AssertRed((byte R, byte G, byte B) color) => Assert.True(color.R > 180 && color.G < 90 && color.B < 90, $"expected red, got {color}");

    private static void AssertNotRed((byte R, byte G, byte B) color) => Assert.False(color.R > 150 && color.G < 100, $"expected no red, got {color}");

    [Fact]
    public void APanelShowsItsDocumentInTheWorldAndDrawsItAgainOnlyWhenItChanges()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel();

        Assert.Equal(((byte)255, (byte)0, (byte)0), rig.Middle()); // over the finished picture: the document's own colour
        rig.Frame();
        rig.Frame();
        Assert.Equal(1, rig.Panels.DrawsOf(panel));

        rig.Panels.DocumentOf(panel)!.ById("fill")!.SetProperty("background-color", "#0000ff");
        (byte R, byte G, byte B) after = rig.Middle();
        Assert.Equal(((byte)0, (byte)0, (byte)255), after);
        Assert.Equal(2, rig.Panels.DrawsOf(panel));
        Assert.Empty(rig.Scripts.Problems);
    }

    [Fact]
    public void ThePanelFacesTheWayItsEntityDoesUnlessItTurnsToTheCamera()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel();
        rig.World.Set(panel, Transform.Identity with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI) });

        AssertNotRed(rig.Middle()); // its back

        UiPanel component = rig.World.Get<UiPanel>(panel);
        rig.World.Set(panel, component with { TwoSided = true });
        AssertRed(rig.Middle());

        rig.World.Set(panel, component with { TwoSided = false, Facing = (byte)UiPanelFacing.Camera });
        AssertRed(rig.Middle());
    }

    [Fact]
    public void WhatStandsInFrontHidesAPanelUnlessItIsOnTop()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel();
        Entity wall = rig.World.CreateEntity("Wall");
        rig.World.Set(wall, Transform.Identity with { Position = new Double3(0, 0, 0.5) });
        rig.World.Set(wall, new ModelRenderer { Model = rig.Models.Add(Wall()) });

        AssertNotRed(rig.Middle());

        rig.World.Set(panel, rig.World.Get<UiPanel>(panel) with { OnTop = true });
        AssertRed(rig.Middle());
    }

    [Fact]
    public void WithABrightnessThePanelIsPartOfTheScene()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel(p => p with { Luminance = 1.2f }); // white at EV100 0

        AssertRed(rig.Middle());

        rig.World.Set(panel, rig.World.Get<UiPanel>(panel) with { Luminance = 0.05f });
        (byte R, byte G, byte B) dim = rig.Middle();
        Assert.InRange(dim.R, 20, 120);

        Entity wall = rig.World.CreateEntity("Wall");
        rig.World.Set(wall, Transform.Identity with { Position = new Double3(0, 0, 0.5) });
        rig.World.Set(wall, new ModelRenderer { Model = rig.Models.Add(Wall()) });
        Assert.True(rig.Middle().G > dim.G);
    }

    [Fact]
    public void AClickOnAPanelReachesItsDocumentUnlessSomethingIsInTheWay()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel();
        rig.Frame();
        rig.Frame();
        int clicks = 0;
        rig.Panels.DocumentOf(panel)!.ById("fill")!.Listen("click", new Handler(_ => clicks++));

        rig.Ui.MouseMove(Width / 2, Height / 2);
        rig.Frame();
        Assert.Equal(panel, rig.Panels.Aimed);
        Assert.True(rig.Panels.WantsPointer);
        Assert.False(rig.Ui.MouseButton(0, true)); // the game does not get it
        rig.Ui.MouseButton(0, false);
        rig.Frame();
        Assert.Equal(1, clicks);

        rig.Ui.MouseMove(2, 2); // beside the panel
        rig.Frame();
        Assert.Equal(default, rig.Panels.Aimed);
        Assert.True(rig.Ui.MouseButton(0, true));
        rig.Ui.MouseButton(0, false);

        rig.Panels.Blocked = (_, _, _, _) => true;
        rig.Ui.MouseMove(Width / 2, Height / 2);
        rig.Frame();
        Assert.Equal(default, rig.Panels.Aimed);
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void APanelOutOfReachIsSeenAndNotPointedAt()
    {
        using var rig = new Rig(Device);
        Entity panel = rig.Panel(p => p with { Reach = 1f }); // two metres away
        rig.Ui.MouseMove(Width / 2, Height / 2);
        AssertRed(rig.Middle());
        rig.Frame();
        Assert.Equal(default, rig.Panels.Aimed);

        rig.World.Set(panel, rig.World.Get<UiPanel>(panel) with { Reach = 3f });
        rig.Frame();
        rig.Frame();
        Assert.Equal(panel, rig.Panels.Aimed);
    }

    [Fact]
    public void EachPanelHasItsOwnDocumentDataAndScripts()
    {
        using var rig = new Rig(Device);
        rig.Scripts.Rig.Write("hp.html", "<!DOCTYPE html><head><script type='text/luau'>print(\"loaded\", entity == world:lookup('First'))</script></head><body data-model='hud'><div id='v'>{{hp}}</div></body>");
        Entity first = rig.Panel(document: "res://hp.html", name: "First");
        Entity second = rig.Panel(z: -1, document: "res://hp.html", name: "Second");
        rig.World.Adopt();
        rig.Scripts.Vm.SetGlobal("world", rig.World);
        rig.World.Progress(0f);
        rig.Scripts.Run("a = ui:open_data_model('hud', { hp = 5 }, world:lookup('First')) b = ui:open_data_model('hud', { hp = 7 }, world:lookup('Second'))");
        rig.Frame();
        rig.Frame();

        Assert.Equal("5", rig.Panels.DocumentOf(first)!.ById("v")!.InnerHtml);
        Assert.Equal("7", rig.Panels.DocumentOf(second)!.ById("v")!.InnerHtml);
        Assert.Equal(["loaded\tfalse", "loaded\ttrue"], Sorted(rig.Scripts.Output));
        Assert.Empty(rig.Scripts.Problems);
    }

    [Fact]
    public void APanelGoesWithItsComponentAndItsEntity()
    {
        using var rig = new Rig(Device);
        Entity first = rig.Panel();
        Entity second = rig.Panel(z: -1);
        rig.Frame();
        rig.Frame();
        Assert.Equal(2, rig.Panels.Count);
        UiElement document = rig.Panels.DocumentOf(first)!;

        rig.World.Remove<UiPanel>(first);
        rig.Frame();
        Assert.Equal(1, rig.Panels.Count);
        Assert.False(document.IsAlive);
        Assert.Null(rig.Panels.DocumentOf(first));

        rig.World.Destroy(second);
        rig.Frame();
        rig.Frame();
        Assert.Equal(0, rig.Panels.Count);
        AssertNotRed(rig.Middle());
        Assert.Empty(rig.Scripts.Problems);
    }

    [Fact]
    public void WithNoGameRunningADocumentIsShownWithoutItsScripts()
    {
        using var rig = new Rig(Device);
        rig.Scripts.Rig.Write("scripted.html", Red.Replace("<head>", "<head><script type='text/luau'>print(\"ran\")</script>", StringComparison.Ordinal));
        rig.Panel(document: "res://scripted.html");

        AssertRed(rig.Middle(update: false));
        Assert.Empty(rig.Scripts.Output);

        rig.Frame(); // the game starts: the document is loaded again, with them
        Assert.Equal(["ran"], rig.Scripts.Output);
        Assert.Empty(rig.Scripts.Problems);
    }

    [Fact]
    public void AModGetsTheElementsOnlyOfADocumentItMayRead()
    {
        using var rig = new Rig(Device, canAccessFile: (owner, path, _) => !owner.IsMod || !path.Contains("secret", StringComparison.Ordinal));
        rig.Scripts.Rig.Write("secret.html", Red);
        Entity theirs = rig.Panel(document: "res://secret.html", name: "Theirs");
        Entity open = rig.Panel(z: -1, name: "Open");
        rig.Frame();
        rig.World.Adopt();
        rig.Scripts.Vm.SetGlobal("world", rig.World);
        ScriptOwner mod = rig.Scripts.Vm.CreateOwner("some_mod", isMod: true);

        rig.Scripts.Vm.Execute(mod, "=mod", "print(ui:panel_document(world:lookup('Open')) ~= nil, pcall(function() return ui:panel_document(world:lookup('Theirs')) end))");

        Assert.Single(rig.Scripts.Output);
        Assert.StartsWith("true\tfalse\t", rig.Scripts.Output[0], StringComparison.Ordinal);
        Assert.NotNull(rig.Panels.DocumentOf(theirs));
        Assert.NotNull(rig.Panels.DocumentOf(open));
    }

    [Fact]
    public void AnEventOfOnePanelMayAskForTheDocumentOfANewOne()
    {
        using var rig = new Rig(Device);
        rig.Scripts.Rig.Write("growing.html", """
            <!DOCTYPE html><head><style>
            body { width: 100%; height: 100%; }
            #t { width: 10px; height: 10px; transition: width 0.02s linear-in; } #t.on { width: 90px; }
            </style><script type="text/luau">
            print(ui:panel_document(entity) == nil) -- its own, while it loads: there is none yet
            document:listen("transitionend", function()
                local made = world:create_entity("Made")
                world:set(made, world:component("Transform"), { Position = Vector3(0, 0, -1), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
                world:set(made, world:component("UiPanel"), { Document = ui:load_panel("res://panel.html") })
                print(ui:panel_document(made) ~= nil)
            end)
            </script></head><body><div id="t"></div></body>
            """);
        rig.World.Adopt();
        rig.Scripts.Vm.SetGlobal("world", rig.World);
        Entity first = rig.Panel(document: "res://growing.html");
        rig.Frame();
        rig.Panels.DocumentOf(first)!.ById("t")!.ClassName = "on";
        for (int i = 0; i < 8; i++)
        {
            rig.Frame();
        }

        Assert.Equal(["true", "true"], rig.Scripts.Output);
        Assert.Equal(2, rig.Panels.Count);
        Assert.Empty(rig.Scripts.Problems);
    }

    [Fact]
    public void ReloadPagesReloadsAPanelWhenItsJavaScriptChanges()
    {
        using var rig = new Rig(Device);
        rig.Scripts.Rig.Write("panel.js", "document.getElementById('fill').style.backgroundColor = '#ff0000';");
        rig.Scripts.Rig.Write("screen.html", "<!DOCTYPE html><head><style>body{width:100%;height:100%;} #fill{width:100%;height:100%;}</style></head><body><div id='fill'></div><script src='panel.js'></script></body>");
        _ = rig.Panel(document: "res://screen.html");
        AssertRed(rig.Middle());

        rig.Scripts.Rig.Write("panel.js", "document.getElementById('fill').style.backgroundColor = '#0000ff';");
        rig.Ui.ReloadPages(["res://panel.js"]);
        (byte r, byte g, byte b) = rig.Middle();

        Assert.True(b > 200 && r < 50 && g < 50, $"expected blue after reload, got ({r},{g},{b})");
        Assert.Empty(rig.Scripts.Problems);
    }

    private static List<string> Sorted(List<string> lines)
    {
        var sorted = new List<string>(lines);
        sorted.Sort(StringComparer.Ordinal);
        return sorted;
    }
}
