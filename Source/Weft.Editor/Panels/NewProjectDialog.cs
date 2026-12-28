using System;
using System.IO;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

/// <summary><b>File &gt; New project...</b>, on the start screen too: asks for the name, the maker and the place of a game, makes its folder (<see cref="NewProjectModel"/>) and hands it to <paramref name="open"/>.</summary>
/// <param name="dialogs">The system's dialogs, for the place.</param>
/// <param name="open">Opens the game folder that was made.</param>
internal sealed unsafe class NewProjectDialog(IFileDialogs dialogs, Action<string> open)
{
    private const string Title = "New project";

    private NewProjectModel _model = new();
    private string? _error;
    private bool _show;

    /// <summary>The icons of its buttons.</summary>
    public EditorIcons? Icons { get; init; }

    /// <summary>Opens the dialog, with <paramref name="beside"/> (the folder of a project that was opened lately, or null) as a hint of where projects are kept.</summary>
    public void Show(string? beside)
    {
        string? place = beside is null ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(beside));
        if (!Directory.Exists(place))
        {
            place = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        _model = new NewProjectModel { Place = place, Organization = _model.Organization };
        _error = null;
        _show = true;
    }

    /// <summary>Draws the dialog if it is open; call it every frame.</summary>
    public void Draw()
    {
        if (_show)
        {
            _show = false;
            Gui.OpenPopup(Title);
        }

        if (!Gui.Modal(Title))
        {
            return;
        }

        ImGui.Dummy(new ImVec2 { X = Gui.Scaled(480f), Y = 0f }); // the dialog is as wide as what is in it
        string name = _model.Name;
        if (ImGui.IsWindowAppearing())
        {
            ImGui.SetKeyboardFocusHere(0);
        }

        if (Gui.InputText(Gui.Field("Name"), ref name, ImGuiInputTextFlags.AutoSelectAll))
        {
            _model.Name = name;
        }

        string organization = _model.Organization;
        if (Gui.InputText(Gui.Field("Made by"), ref organization))
        {
            _model.Organization = organization;
        }

        Gui.Tooltip("A person or a studio. The files of the game's players are kept in a folder of this name.");
        string place = _model.Place;
        const string browse = "Browse...##place";
        if (Gui.InputText(Gui.Field("Place", IconUi.ButtonWidth(Icons, IconId.FolderOpen, browse) + ImGui.GetStyle()->ItemSpacing.X), ref place))
        {
            _model.Place = place;
        }

        Gui.SameLine();
        Gui.Disabled(dialogs.Busy, () =>
        {
            if (IconUi.Button(Icons, IconId.FolderOpen, browse))
            {
                NewProjectModel asked = _model;
                _ = dialogs.OpenFolder(Directory.Exists(asked.Place) ? asked.Place : null, result =>
                {
                    if (result.HasPaths)
                    {
                        asked.Place = result.Paths[0];
                    }
                    else if (result.Error is { } error)
                    {
                        _error = $"The system's file dialog is not available ({error}): type the folder.";
                    }
                });
            }
        });

        string? problem = _model.Problem;
        ImGui.PushTextWrapPos(0f);
        if ((_error ?? problem) is { } wrong)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), wrong);
        }
        else
        {
            EditorUi.Muted($"Makes {_model.Folder} with a scene in daylight, a camera and a package for scripts.");
        }

        ImGui.PopTextWrapPos();
        Ui.Separator();
        EditorTheme.PushAccentButton();
        Gui.Disabled(problem is not null, () =>
        {
            if (IconUi.Button(Icons, IconId.New, "Create"))
            {
                if (_model.TryCreate(out _error))
                {
                    Gui.ClosePopup();
                    open(_model.Folder);
                }
            }
        });
        EditorTheme.PopAccentButton();
        Gui.SameLine();
        if (Gui.Button("Cancel") || Gui.KeyPressed(ImGuiKey.ImGuiKeyEscape))
        {
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }
}
