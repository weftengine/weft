using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Weft.DevTools;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>What dragging from one window of the editor to another stands on: a payload of one ImGui context that another one delivers, and an arrangement of panels that is put back.</summary>
[Collection("editor")]
public sealed unsafe class WindowDraggingTests : IDisposable
{
    private readonly ImGuiHost _first;
    private readonly ImGuiHost _second;

    public WindowDraggingTests()
    {
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        _first = new ImGuiHost();
        _first.EnableDocking();
        Frame(_first, () => { });
        _second = new ImGuiHost(_first);
    }

    public void Dispose()
    {
        _second.Dispose();
        _first.Dispose();
    }

    private static void Frame(ImGuiHost host, Action draw)
    {
        host.BeginFrame(800, 600, 1f, 1f / 60f);
        draw();
        host.EndFrame();
    }

    private static void Panel(Action draw)
    {
        Ui.SetNextWindow(new Vector2(0, 0), new Vector2(400, 300), ImGuiCond.Always);
        Ui.Begin("panel");
        draw();
        Ui.End();
    }

    [Theory]
    [InlineData(100f, 100f, 1)]
    [InlineData(600f, 500f, 0)] // over nothing that takes it
    public void WhatWasDraggedInOneWindowIsDeliveredInAnother(float x, float y, int times)
    {
        // Dragged in the first window, with the button down.
        string type = "";
        byte[] data = [];
        ImGui.ImGuiIOAddMousePosEvent(_first.IO, 50f, 60f);
        for (int frame = 0; frame < 10; frame++)
        {
            Frame(_first, () => Panel(() =>
            {
                _ = Gui.Button("source", new Vector2(200f, 200f));
                if (Gui.BeginDragSource())
                {
                    Gui.PayloadText("asset", "res://car.glb");
                    Gui.EndDragSource();
                }

                Assert.False(Gui.IsWindowDragged());
                if (Gui.DraggedPayload(out string dragged, out byte[] bytes))
                {
                    (type, data) = (dragged, bytes);
                }
            }));
            if (frame > 2) // ImGui lets a button be pressed once the pointer has been over it
            {
                ImGui.ImGuiIOAddMouseButtonEvent(_first.IO, 0, true);
                ImGui.ImGuiIOAddMousePosEvent(_first.IO, 50f + (30f * (frame - 3)), 60f);
            }
        }

        Assert.Equal("asset", type);
        Assert.Equal("res://car.glb", Encoding.UTF8.GetString(data));

        // Let go over the second window, which has seen no button: it knows where the pointer is one frame later.
        var got = new List<string>();
        for (int frame = 0; frame < 12; frame++)
        {
            Frame(_second, () =>
            {
                if (frame < 3)
                {
                    Gui.OfferPayload(type, data);
                }

                Panel(() =>
                {
                    if (Gui.Button("target", new Vector2(200f, 200f)))
                    {
                        got.Add("a click");
                    }

                    if (Gui.BeginDropTarget())
                    {
                        if (Gui.AcceptText("asset") is { } path)
                        {
                            got.Add(path);
                        }

                        Gui.EndDropTarget();
                    }
                });
            });
            if (frame == 0)
            {
                ImGui.ImGuiIOAddMousePosEvent(_second.IO, x, y);
            }
        }

        Assert.Equal(times == 0 ? [] : ["res://car.glb"], got);
        Frame(_second, () => Assert.False(Gui.DraggedPayload(out _, out _)));
    }

    [Fact]
    public void APanelThatWasDraggedOutGoesBackToItsPlace()
    {
        uint dock = 0;
        uint left = 0;
        uint right = 0;
        uint floating = 1;
        void Draw(bool undock)
        {
            dock = ImGui.DockSpaceOverViewport(0, ImGui.GetMainViewport(), ImGuiDockNodeFlags.None, null);
            if (left == 0)
            {
                uint a;
                uint b;
                _ = ImGui.DockBuilderSplitNode(dock, ImGuiDir.Left, 0.3f, &a, &b);
                (left, right) = (a, b);
                fixed (byte* list = "List"u8, scene = "Scene"u8)
                {
                    ImGui.DockBuilderDockWindow(list, left);
                    ImGui.DockBuilderDockWindow(scene, right);
                }

                ImGui.DockBuilderFinish(dock);
            }

            Ui.Begin("Scene");
            Ui.End();
            if (undock)
            {
                ImGui.SetNextWindowDockID(0, ImGuiCond.Always);
            }

            Ui.Begin("List");
            floating = ImGui.GetWindowDockID();
            Ui.End();
        }

        for (int frame = 0; frame < 4; frame++)
        {
            Frame(_first, () => Draw(undock: false));
        }

        Assert.Equal(left, floating);
        string before = "";
        Frame(_first, () =>
        {
            before = Gui.Arrangement();
            Draw(undock: false);
        });
        for (int frame = 0; frame < 4; frame++)
        {
            Frame(_first, () => Draw(undock: true));
        }

        Assert.Equal(0u, floating);
        _first.MakeCurrent();
        Gui.Arrange(before);
        for (int frame = 0; frame < 4; frame++)
        {
            Frame(_first, () => Draw(undock: false));
        }

        Assert.Equal(left, floating);
    }
}
