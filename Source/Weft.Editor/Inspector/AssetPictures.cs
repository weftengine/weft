using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Editor.Icons;
using Weft.Editor.Thumbnails;
using Weft.Native.CImGui;

namespace Weft.Editor.Inspector;

/// <summary>The pictures of assets in the fields that hold one, and the popup such a field is filled from: what an image, a material or a model looks like says more than its name.</summary>
internal static unsafe class AssetPictures
{
    private const float RowPicture = 34f;

    /// <summary>Draws the thumbnail of the asset at <paramref name="path"/> into a square. False, with nothing drawn, when it has none, or has none yet.</summary>
    public static bool Draw(ImDrawList* draw, ThumbnailService? thumbnails, string path, Vector2 min, float side)
    {
        if (thumbnails is null || KindOf(path) is not (not ThumbnailKind.Icon and var kind))
        {
            return false;
        }

        ThumbnailPicture picture = thumbnails.PictureOf(path, kind, BrowserEntry.IconOf(AssetFormats.Find(path)));
        if (picture.IsPlaceholder || picture.IsIcon)
        {
            return false;
        }

        float scale = Math.Min(side / picture.Width, side / picture.Height);
        var shown = new Vector2(Math.Max(1f, picture.Width * scale), Math.Max(1f, picture.Height * scale));
        Vector2 at = min + ((new Vector2(side, side) - shown) * 0.5f);
        ImGui.ImDrawListAddRectFilled(draw, Gui.V(min), Gui.V(min + new Vector2(side, side)), EditorTheme.TileWell, 0f, ImDrawFlags.None);
        ImGui.ImDrawListAddImage(draw, new ImTextureRef { TexID = picture.Texture }, Gui.V(at), Gui.V(at + shown), new ImVec2 { X = 0, Y = 0 }, new ImVec2 { X = 1, Y = 1 }, 0xFFFFFFFF);
        return true;
    }

    /// <summary>The tooltip of a field that holds an asset: its picture, larger, over <paramref name="text"/>.</summary>
    public static void Tooltip(ThumbnailService? thumbnails, string? path, string text)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal) || !ImGui.BeginTooltip())
        {
            return;
        }

        float side = Gui.Scaled(128f);
        if (path is not null && Draw(ImGui.GetWindowDrawList(), thumbnails, path, Gui.CursorScreen, side))
        {
            ImGui.Dummy(new ImVec2 { X = side, Y = side });
        }

        Ui.Text(text);
        ImGui.EndTooltip();
    }

    /// <summary>
    /// The popup <c>pick</c> of an asset field, when it is open: a search field (Enter takes the first that is found) and the files that match, with their pictures when they are of a kind that has them. The rows go through a clipper, so that only those on the screen cost
    /// anything. Returns the path chosen this frame.
    /// </summary>
    public static string? DrawPicker(AssetPicker picker, EditorIcons? icons, ThumbnailService? thumbnails)
    {
        if (!Gui.BeginPopup("pick"))
        {
            return null;
        }

        string? picked = null;
        Ui.Text($"Pick {Plural.A(picker.Label.ToLowerInvariant())}");
        string filter = picker.Filter;
        if (EditorUi.PopupSearch(icons, ref filter, Gui.Scaled(420f), "Search by name or folder", out bool take))
        {
            picker.Filter = filter;
        }

        IReadOnlyList<CatalogEntry> results = picker.Results;
        if (take && results.Count > 0)
        {
            picked = results[0].Path;
        }

        if (picker.Loading)
        {
            Ui.Text("Listing the assets...");
        }
        else if (results.Count == 0)
        {
            Ui.Text(picker.Filter.Length == 0 ? $"The game has no {picker.Label.ToLowerInvariant()}{(picker.Noun == "file" ? " files" : "s")}." : "Nothing matches.");
        }
        else
        {
            Ui.Text(picker.Truncated ? $"{Plural.Of(results.Count, picker.Noun)} (the list is cut short: the project has too many)" : Plural.Of(results.Count, picker.Noun));
        }

        if (Gui.BeginChild("##list", Gui.Scaled(420, 300)))
        {
            // Every row has the height of the first: the files of a picker are of one kind.
            bool pictured = thumbnails is not null && results.Count > 0 && KindOf(results[0].Path) != ThumbnailKind.Icon;
            float height = pictured ? Gui.Scaled(RowPicture) : ImGui.GetTextLineHeight();
            ImGuiListClipper* clipper = ImGui.ImGuiListClipperImGuiListClipper();
            ImGui.ImGuiListClipperBegin(clipper, results.Count, -1f);
            while (ImGui.ImGuiListClipperStep(clipper))
            {
                for (int i = clipper->DisplayStart; i < clipper->DisplayEnd; i++)
                {
                    CatalogEntry entry = results[i];
                    Vector2 at = Gui.CursorScreen;
                    if (Gui.Selectable($"##{i}", new Vector2(0f, height), selected: i == 0 && picker.Filter.Length > 0))
                    {
                        picked = entry.Path;
                    }

                    Tooltip(thumbnails, entry.Path, entry.Path);
                    DrawRow(entry, icons, pictured ? thumbnails : null, at, height, pictured);
                }
            }

            ImGui.ImGuiListClipperEnd(clipper);
            ImGui.ImGuiListClipperDestroy(clipper);
        }

        Gui.EndChild();
        if (picked is not null)
        {
            Gui.ClosePopup();
        }

        Gui.EndPopup();
        return picked;
    }

    // The picture (or the icon of the kind of file), the name, and the folder in grey: under the name when the row is high enough for it, after it otherwise.
    private static void DrawRow(CatalogEntry entry, EditorIcons? icons, ThumbnailService? thumbnails, Vector2 at, float height, bool tall)
    {
        ImDrawList* draw = ImGui.GetWindowDrawList();
        if (!Draw(draw, thumbnails, entry.Path, at, height))
        {
            float points = IconUi.TextPoints;
            IconId icon = IconCatalog.ForPath(entry.Path);
            IconUi.Draw(draw, IconUi.Pick(icons, icon, points), at + (new Vector2(height - points, height - points) * 0.5f), points, IconUi.TintOf(icon));
        }

        string folder = FolderOf(entry.Path);
        float line = ImGui.GetTextLineHeight();
        float left = at.X + height + Gui.Scaled(8f);
        float top = tall ? at.Y + MathF.Round((height - (line * 2f)) * 0.5f) : at.Y;
        Gui.DrawText(draw, new Vector2(left, top), IconUi.TextTint, entry.Name);
        Gui.DrawText(draw, tall ? new Vector2(left, top + line) : new Vector2(left + IconUi.TextWidth(entry.Name) + Gui.Scaled(12f), top), EditorTheme.TextMuted, folder);
    }

    private static ThumbnailKind KindOf(string path) => AssetPart.TrySplit(path, out _, out _) ? ThumbnailKind.Icon : AssetThumbnails.KindOf(AssetFormats.Find(path));

    private static string FolderOf(string path)
    {
        path = AssetPart.FileOf(path);
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path[..slash] : "";
    }
}
