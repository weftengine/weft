using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Weft.DevTools;
using Weft.Editor.Panels;
using Weft.Native.CImGui;
using Weft.Native.Tests;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>The render graph panel's node view, drawn for real in a headless ImGui frame.</summary>
[Collection("editor")]
public sealed unsafe partial class RenderGraphPanelTests
{
    [LibraryImport("libc", EntryPoint = "dup")]
    private static partial int Dup(int fd);

    [LibraryImport("libc", EntryPoint = "dup2")]
    private static partial int Dup2(int from, int to);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "fflush")]
    private static partial int FlushAll(nint stream);

    /// <summary>
    /// ImGui reports a mistake it recovers from (an item missing after a SetCursorPos, say) on the process's standard output; this runs <paramref name="draw"/> with that output going to a file and returns what
    /// was written. A Windows C runtime is not the one libc names, so there the test cannot look.
    /// </summary>
    internal static string CaptureNativeOutput(Action draw)
    {
        string path = Path.Combine(Path.GetTempPath(), "weft-imgui-" + Guid.NewGuid().ToString("N") + ".txt");
        _ = FlushAll(0);
        int saved = Dup(1);
        try
        {
            using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                _ = Dup2((int)file.SafeFileHandle.DangerousGetHandle(), 1);
                try
                {
                    draw();
                }
                finally
                {
                    _ = FlushAll(0);
                    _ = Dup2(saved, 1);
                }
            }

            return File.ReadAllText(path);
        }
        finally
        {
            _ = Close(saved);
            File.Delete(path);
        }
    }

    private static List<GraphNode> Nodes() =>
    [
        // A pass that reads and writes nothing is a title bar alone.
        new GraphNode(1, "Barrier only", 0, 0, [], []),
        new GraphNode(2, "Depth prepass", 0, 1, [], [new GraphPin(250, "Depth")]),
        new GraphNode(3, "Forward", 1, 0, [new GraphPin(300, "Depth")], []),
    ];

    [Fact]
    public void ANodeThatReadsAndWritesNothingDrawsWithoutAnImGuiError()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("ImGui's output is read through libc here.");
        }

        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        using var host = new ImGuiHost();
        List<GraphNode> nodes = Nodes();
        List<GraphLink> links = [new GraphLink(1, 250, 300)];

        string output = CaptureNativeOutput(() =>
        {
            for (int frame = 0; frame < 3; frame++)
            {
                host.BeginFrame(800, 600, 1f, 1f / 60f);
                Assert.True(Ui.Begin("Render graph"));
                RenderGraphPanel.DrawGraph(nodes, links, place: frame == 0, minimap: frame > 0);
                Ui.End();
                host.EndFrame();
            }
        });

        Assert.True(!output.Contains("imgui-error", StringComparison.Ordinal), output);
    }

    [Fact]
    public void TheCaptureSeesWhatImGuiReports()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("ImGui's output is read through libc here.");
        }

        // The check above would pass for ever if the capture saw nothing: a SetCursorPos with no item after it is reported, and the capture has to show it.
        NativeRequirements.Require(typeof(ImGui).Assembly, "cimgui");
        using var host = new ImGuiHost();
        string output = CaptureNativeOutput(() =>
        {
            host.BeginFrame(800, 600, 1f, 1f / 60f);
            Assert.True(Ui.Begin("Mistake"));
            ImGui.SetCursorPos(new ImVec2 { X = 50, Y = 50 });
            Ui.End();
            host.EndFrame();
        });

        Assert.Contains("imgui-error", output);
    }
}
