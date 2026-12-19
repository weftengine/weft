using System.Numerics;
using Weft.Core.Logging;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The log: the engine's and the game's messages, filtered by level, scrolled to the newest.</summary>
public sealed class ConsolePanel
{
    private int _level = (int)LogLevel.Information;
    private long _seen;

    public void Draw(EditorContext ctx)
    {
        if (!Ui.Begin("Console"))
        {
            Ui.End();
            return;
        }

        ImGui.SetNextItemWidth(IconUi.TextWidth("Information") + (ImGui.GetFrameHeight() * 2f));
        Ui.Combo("Level", ref _level, "Trace", "Debug", "Information", "Warning", "Error");
        Gui.SameLine();
        if (IconUi.SmallButton(ctx.Icons, IconId.Delete, "Clear"))
        {
            ctx.Log.Clear();
        }

        if (ctx.Drops is { Progress: { } progress } drops)
        {
            // Files being copied and imported (see DropFlow): how far, what now, and a way to stop it.
            Gui.SameLine();
            Ui.ProgressBar(progress, Gui.Scaled(260, 0), drops.Status);
            Gui.SameLine();
            if (IconUi.SmallButton(ctx.Icons, IconId.Close, "Cancel import"))
            {
                drops.Cancel();
            }
        }

        else if (ctx.Project.AutoImport is { Progress: { } autoProgress } auto)
        {
            // What the editor imports by itself (a file that was made or changed): how far, what now. No Cancel: it is small, and it is imported when it changes again.
            Gui.SameLine();
            Ui.ProgressBar(autoProgress, Gui.Scaled(260, 0), auto.Status ?? "");
        }

        Ui.Separator();
        if (Gui.BeginChild("##log"))
        {
            foreach (LogEntry entry in ctx.Log.Entries((LogLevel)_level))
            {
                Vector4 color = entry.Level switch
                {
                    LogLevel.Error => new Vector4(1f, 0.45f, 0.4f, 1f),
                    LogLevel.Warning => new Vector4(1f, 0.85f, 0.4f, 1f),
                    LogLevel.Debug or LogLevel.Trace => new Vector4(0.6f, 0.6f, 0.6f, 1f),
                    _ => new Vector4(0.9f, 0.9f, 0.9f, 1f),
                };
                DrawLevel(ctx.Icons, entry.Level, color);
                Ui.TextColored(color, $"{entry.Time:HH:mm:ss} [{entry.Category}] {entry.Message}");
            }

            if (_seen != ctx.Log.Version)
            {
                _seen = ctx.Log.Version;
                ImGui.SetScrollHereY(1f);
            }
        }

        Gui.EndChild();
        Ui.End();
    }

    /// <summary>The picture in front of a line: a warning and an error have one in their color, the other lines the room of one, so that the times line up.</summary>
    private static void DrawLevel(EditorIcons? icons, LogLevel level, Vector4 color)
    {
        IconId icon = level switch
        {
            LogLevel.Warning => IconId.Warning,
            >= LogLevel.Error => IconId.Error,
            _ => IconId.Info,
        };
        uint tint = level >= LogLevel.Warning ? ImGui.GetColorU32Vec4(new ImVec4 { X = color.X, Y = color.Y, Z = color.Z, W = color.W }) : 0u; // clear: room without a picture
        IconUi.Inline(icons, icon, tint: tint);
    }
}
