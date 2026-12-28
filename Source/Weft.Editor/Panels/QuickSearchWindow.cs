using System;
using System.Numerics;
using Weft.DevTools;
using Weft.Editor.Icons;
using Weft.Editor.Search;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>The window of the <see cref="QuickSearch"/>, at the top of the editor: a field, the kinds as buttons and the results, moved through with the arrows and chosen with Enter. Escape or a click outside closes it.</summary>
/// <param name="search">What it shows.</param>
public sealed unsafe class QuickSearchWindow(QuickSearch search)
{
    private const string PopupId = "##quick_search";

    private static readonly (SearchKind? Kind, string Label, IconId Icon)[] s_kinds =
    [
        (null, "All", IconId.Search),
        (SearchKind.Entity, "Entities", IconId.EntityEmpty),
        (SearchKind.Asset, "Assets", IconId.Document),
        (SearchKind.Command, "Commands", IconId.Console),
    ];

    private bool _open;
    private bool _follow;
    private double _clickedAt = double.NegativeInfinity;

    /// <summary>Opens it with an empty field.</summary>
    public void Open()
    {
        _open = true;
        search.Reset();
    }

    /// <summary>A result is chosen with one click, which closes the window: the second one of a double click must not go to the panel behind it. Call once per frame, after the frame began.</summary>
    public void SwallowSecondClick()
    {
        if (Gui.MouseClicked(ImGuiMouseButton.Left) && ImGui.GetTime() - _clickedAt < ImGui.GetIONil()->MouseDoubleClickTime)
        {
            Gui.SwallowClick();
        }
    }

    /// <summary>Draws it while it is open.</summary>
    public void Draw(EditorIcons? icons)
    {
        if (_open)
        {
            _open = false;
            Gui.OpenPopup(PopupId);
        }

        ImGuiViewport* main = ImGui.GetMainViewport();
        float width = MathF.Min(Gui.Scaled(620f), main->WorkSize.X - Gui.Scaled(24f));
        ImGui.SetNextWindowPos(new ImVec2 { X = main->WorkPos.X + (main->WorkSize.X * 0.5f), Y = main->WorkPos.Y + Gui.Scaled(48f) }, ImGuiCond.Always, new ImVec2 { X = 0.5f, Y = 0f });
        ImGui.SetNextWindowSize(new ImVec2 { X = width, Y = 0f }, ImGuiCond.Always);
        bool visible;
        fixed (byte* id = Weft.Interop.Utf8.ToZeroTerminated(PopupId))
        {
            visible = ImGui.BeginPopup(id, ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize);
        }

        if (!visible)
        {
            return;
        }

        search.Update();
        string query = search.Query;
        if (EditorUi.SearchField(icons, "##qs_input", ref query, Gui.Available.X, "Entities, assets and commands", focus: ImGui.IsWindowAppearing()))
        {
            search.Query = query;
            _follow = true;
        }

        for (int i = 0; i < s_kinds.Length; i++)
        {
            (SearchKind? kind, string label, IconId icon) = s_kinds[i];
            if (i > 0)
            {
                Gui.SameLine(0f);
            }

            if (EditorUi.ToolButton(icons, icon, "qs_" + label, kind is null ? "Look for everything" : $"Look for {label.ToLowerInvariant()} only", active: search.Kind == kind, text: label))
            {
                search.Kind = kind;
            }
        }

        string count = search.Found switch { 0 => "Nothing found", 1 => "1 found", > QuickSearch.MaxResults => $"{QuickSearch.MaxResults} of {search.Found} shown", _ => $"{search.Found} found" };
        Gui.SameLine(0f);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, Gui.Available.X - IconUi.TextWidth(count)));
        ImGui.AlignTextToFramePadding();
        EditorUi.Muted(count);

        if (Gui.KeyPressed(ImGuiKey.ImGuiKeyDownArrow, repeat: true))
        {
            search.Move(1);
            _follow = true;
        }
        else if (Gui.KeyPressed(ImGuiKey.ImGuiKeyUpArrow, repeat: true))
        {
            search.Move(-1);
            _follow = true;
        }

        SearchItem? chosen = DrawResults(icons);
        if ((Gui.KeyPressed(ImGuiKey.ImGuiKeyEnter) || Gui.KeyPressed(ImGuiKey.ImGuiKeyKeypadEnter)) && search.Highlight < search.Results.Count)
        {
            chosen = search.Results[search.Highlight];
        }

        if (chosen is not null || Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape))
        {
            Gui.ClosePopup();
        }

        ImGui.EndPopup();
        chosen?.Run();
    }

    private SearchItem? DrawResults(EditorIcons? icons)
    {
        SearchItem? chosen = null;
        ImGui.PushStyleVarVec2(ImGuiStyleVar.WindowPadding, new ImVec2 { X = 0f, Y = 0f });
        bool open = Gui.BeginChild("##qs_list", new Vector2(0f, Gui.Scaled(340f)), ImGuiChildFlags.Borders, ImGuiWindowFlags.NoNav);
        ImGui.PopStyleVar(1);
        if (open)
        {
            float row = ImGui.GetFrameHeight();
            float points = IconUi.TextPoints;
            float width = Gui.Available.X;
            ImGui.PushStyleVarVec2(ImGuiStyleVar.ItemSpacing, new ImVec2 { X = 0f, Y = 0f });
            ImDrawList* draw = ImGui.GetWindowDrawList();
            for (int i = 0; i < search.Results.Count; i++)
            {
                SearchItem item = search.Results[i];
                Vector2 at = Gui.CursorScreen;
                Gui.PushId(i);
                if (Gui.InvisibleButton("##row", new Vector2(MathF.Max(1f, width), row)))
                {
                    chosen = item;
                    _clickedAt = ImGui.GetTime();
                }

                bool hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.None);
                Gui.PopId();
                bool lit = i == search.Highlight;
                if (lit && _follow)
                {
                    ImGui.SetScrollHereY(0.5f);
                    _follow = false;
                }

                if (!ImGui.IsRectVisibleVec2(Gui.V(at), Gui.V(at + new Vector2(width, row))))
                {
                    continue;
                }

                if (lit || hovered)
                {
                    ImGui.ImDrawListAddRectFilled(draw, Gui.V(at), Gui.V(at + new Vector2(width, row)), ImGui.GetColorU32Col(lit ? ImGuiCol.Header : ImGuiCol.HeaderHovered, 1f), 0f, ImDrawFlags.None);
                }

                float y = at.Y + ImGui.GetStyle()->FramePadding.Y;
                float x = at.X + Gui.Scaled(6f);
                IconUi.Draw(draw, IconUi.Pick(icons, item.Icon, points), new Vector2(x, y), points, IconUi.TintOf(item.Icon));
                x += points + Gui.Scaled(6f);
                float right = at.X + width - Gui.Scaled(8f);
                if (item.Shortcut is { } keys)
                {
                    right -= IconUi.TextWidth(keys);
                    Text(draw, new Vector2(right, y), EditorTheme.TextMuted, keys);
                    right -= Gui.Scaled(12f);
                }

                Text(draw, new Vector2(x, y), IconUi.TextTint, item.Title);
                x += IconUi.TextWidth(item.Title) + Gui.Scaled(12f);
                if (item.Detail.Length > 0 && right - x > Gui.Scaled(24f))
                {
                    string shown = IconUi.TextWidth(item.Detail) > right - x ? Assets.LabelLayout.Wrap(item.Detail, right - x, 1, IconUi.TextWidth)[0] : item.Detail;
                    Text(draw, new Vector2(x, y), EditorTheme.TextMuted, shown);
                }
            }

            ImGui.PopStyleVar(1);
        }

        Gui.EndChild();
        return chosen;
    }

    private static void Text(ImDrawList* draw, Vector2 at, uint color, string text)
    {
        fixed (byte* bytes = Weft.Interop.Utf8.ToZeroTerminated(text))
        {
            ImGui.ImDrawListAddTextVec2(draw, Gui.V(at), color, bytes, null);
        }
    }
}
