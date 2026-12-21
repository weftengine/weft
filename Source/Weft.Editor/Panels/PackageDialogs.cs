using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary>
/// The two questions about packages, drawn by the editor itself so that they appear wherever they were asked from (the File menu, the Assets panel's New menu, in whichever tab the panel is): "which package?" for a
/// script that has none to be in (<see cref="AssetBrowserModel.PackageQuestion"/>), and "what is the package called?" (<see cref="AssetBrowserModel.NewPackagePrompt"/>).
/// </summary>
public sealed unsafe class PackageDialogs
{
    private const string ChoosePopup = "Which package?###package_choice";
    private const string NamePopup = "New package###package_name";

    private PackageChoice? _shownChoice;
    private PackagePrompt? _shownName;
    private bool _nameNeedsFocus;

    /// <summary>Draws the dialogs that wait for an answer.</summary>
    public void Draw(AssetBrowserModel model)
    {
        DrawChoice(model);
        DrawName(model);
    }

    private void DrawChoice(AssetBrowserModel model)
    {
        if (model.PackageQuestion is { } asked && !ReferenceEquals(asked, _shownChoice))
        {
            _shownChoice = asked;
            Gui.OpenPopup(ChoosePopup);
        }

        if (!Modal(ChoosePopup))
        {
            if (_shownChoice is not null && ReferenceEquals(model.PackageQuestion, _shownChoice))
            {
                model.CancelPackageQuestion();    // closed with Escape or a click outside
            }

            _shownChoice = null;
            return;
        }

        if (model.PackageQuestion is not { } choice)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        Ui.Text(choice.Question);
        if (choice.Packages.Count > 0)
        {
            if (Gui.BeginChild("##packagelist", Gui.Scaled(360, System.Math.Min(180, 24 + (choice.Packages.Count * 22)))))
            {
                foreach (string id in choice.Packages)
                {
                    if (Gui.Selectable(id + "##pkg_" + id, false))
                    {
                        _ = choice.Choose(id);
                        Gui.ClosePopup();
                    }
                }
            }

            Gui.EndChild();
        }

        if (Gui.Button("New package..."))
        {
            _ = choice.NewPackage();
            Gui.ClosePopup();
        }

        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelPackageQuestion();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private void DrawName(AssetBrowserModel model)
    {
        if (model.NewPackagePrompt is { } asked && !ReferenceEquals(asked, _shownName))
        {
            _shownName = asked;
            _nameNeedsFocus = true;
            Gui.OpenPopup(NamePopup);
        }

        if (!Modal(NamePopup))
        {
            if (_shownName is not null && ReferenceEquals(model.NewPackagePrompt, _shownName))
            {
                model.CancelNewPackage();
            }

            _shownName = null;
            return;
        }

        if (model.NewPackagePrompt is not { } current)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        Ui.Text("A package is a folder of scripts and content with a mod.wmod. Its id is the name of the folder.");
        if (_nameNeedsFocus)
        {
            ImGui.SetKeyboardFocusHere(0);
            _nameNeedsFocus = false;
        }

        string text = current.Text;
        ImGui.SetNextItemWidth(Gui.Scaled(260));
        bool enter = Gui.InputText("##packageid", ref text, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        current.Text = text;
        Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), $"It is made in packages/{current.Id}, and its files are mod://{current.Id}/...");
        if (current.Then is { } then)
        {
            Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), $"The {then.Label.ToLowerInvariant()} is made in it next.");
        }

        string? problem = current.Problem;
        if (problem is not null)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), problem);
        }

        Gui.Disabled(problem is not null, () =>
        {
            if (Gui.Button("Create") || (enter && problem is null))
            {
                _ = model.AcceptNewPackage();
                Gui.ClosePopup();
            }
        });
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelNewPackage();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private static bool Modal(string title)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(title))
        {
            return ImGui.BeginPopupModal(name, null, ImGuiWindowFlags.AlwaysAutoResize);
        }
    }
}
