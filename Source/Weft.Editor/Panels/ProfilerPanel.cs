using System.Numerics;
using Weft.Core.Diagnostics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>Frame times and the GPU time of every pass, as ImPlot plots (the same drawing as the dev overlay's).</summary>
public static class ProfilerPanel
{
    /// <summary>What the "Profiling with Tracy" window says, a line each (the page <c>engine/core/tracy.md</c> has the rest).</summary>
    public static readonly string[] TracyHelp =
    [
        "Tracy is the frame profiler of the engine: zones for what the CPU does, the GPU passes, plots and frame marks.",
        "",
        "1. Download the Tracy viewer of the same version as the engine's client (0.15, see below) from the project's releases page:",
        "    https://github.com/wolfpld/tracy/releases",
        "2. Run it on this machine and press Connect: it finds this editor (nothing is recorded, and nothing slows the editor, until it connects).",
        "3. A game run from the editor (Play) and the runtime's development builds (--game) show up the same way.",
        "",
        "The viewer and the client must have the same major and minor version. A shipped game has no profiler.",
        "Scripts add their own zones with the profiler table: profiler.zone(name, f), profiler.begin, profiler.end, profiler.plot.",
    ];

    /// <summary>The line at the top of the panel: whether the Tracy library is there, and whether a viewer is connected.</summary>
    public static string TracyStatus => !Profiler.Enabled ? "Tracy: not built in (the weft_tracy library is missing or was built without profiling)"
        : Profiler.Connected ? "Tracy: connected" : "Tracy: not connected (Debug > Profiling with Tracy... says how)";

    public static void Draw(EditorContext ctx)
    {
        if (Ui.Begin("Profiler", Gui.PanelFlags))
        {
            ImGui.AlignTextToFramePadding();
            IconUi.Inline(ctx.Icons, IconId.Speed, field: true);
            Ui.Text(ctx.ProfilerData.GpuName);
            EditorUi.ToolbarSeparator();
            ImGui.AlignTextToFramePadding();
            EditorUi.State(ctx.Icons, Profiler.Connected ? IconId.Check : IconId.Info, !Profiler.Enabled ? "Tracy is not built in" : Profiler.Connected ? "Tracy is connected" : "Tracy is not connected", Profiler.Connected ? EditorTheme.Good.ToAbgr() : EditorTheme.TextMuted);
            Gui.Tooltip(TracyStatus);
            Ui.Separator();

            ctx.Profiler.FrameTimeColor = EditorTheme.Palette.IsLight ? EditorTheme.Palette.Accent.ToVector4() : new Vector4(0.35f, 0.75f, 1f, 1f);
            ctx.Profiler.DrawProfiler(ctx.ProfilerData);
        }

        Ui.End();
    }
}
