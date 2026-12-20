using Weft.DevTools;

namespace Weft.Editor.Panels;

/// <summary>Frame times and the GPU time of every pass, as ImPlot plots (the same drawing as the dev overlay's).</summary>
public static class ProfilerPanel
{
    public static void Draw(EditorContext ctx)
    {
        if (Ui.Begin("Profiler"))
        {
            if (ctx.ProfilerData.GpuName.Length > 0)
            {
                Ui.Text(ctx.ProfilerData.GpuName);
            }

            ctx.Profiler.FrameTimeColor = EditorTheme.Palette.IsLight ? EditorTheme.Palette.Accent.ToVector4() : new System.Numerics.Vector4(0.35f, 0.75f, 1f, 1f);
            ctx.Profiler.DrawProfiler(ctx.ProfilerData);
        }

        Ui.End();
    }
}
