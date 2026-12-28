using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;

namespace Weft.Editor.Settings;

/// <summary>
/// Draws a <see cref="GameSettingsForm"/> with the inspector's widgets (<see cref="IInspectorUi"/>), so that what a field shows and what an edit does is tested through a fake and only
/// <see cref="ImGuiInspectorUi"/> knows ImGui: the fields by section, each with its problem under it, the status of the engine range, the banners (a file that changed on disk, a read-only file, the
/// paths a move changed) and <i>Apply</i> / <i>Revert</i> / <i>Reload</i>. The window around it is <c>ProjectSettingsWindow</c>.
/// </summary>
public sealed class GameSettingsView
{
    private readonly Dictionary<string, string> _notices = new(StringComparer.Ordinal);
    private int _seenAssets = -1;

    /// <summary>The pages the fields are on in a window, with the sections each has: what the game is, how it starts, what an export of it is called, and how its files are imported.</summary>
    public static IReadOnlyList<GameSettingsPage> Pages { get; } =
    [
        new("Game", IconId.Settings, ["Game", "Engine"]),
        new("Start and window", IconId.Play, ["Start and icon", "Window"]),
        new("Export", IconId.Export, ["Names of an export", "Steam"]),
        new("Import", IconId.Import, ["Import defaults"]),
    ];

    /// <summary>The page that has the section <paramref name="section"/>.</summary>
    public static GameSettingsPage PageOf(string section) => Pages.First(page => page.Sections.Contains(section));

    /// <summary>The lines of text under the buttons that the window reserves, so that a message appearing there does not move the fields: <see cref="DrawFooter"/> draws the buttons with what they did beside them, and at most this many.</summary>
    public const int FooterTextLines = 1;

    /// <summary>Draws the form for one frame: the fields and then the buttons (see <see cref="DrawBody"/> and <see cref="DrawFooter"/>, which a window with a scrolling body and pinned buttons draws apart).</summary>
    /// <param name="ui">The widgets.</param>
    /// <param name="form">The form to draw and change.</param>
    /// <param name="catalog">The game's assets, for the pickers of the entry scene and the icon.</param>
    /// <param name="assetsVersion">Counts the times the game's files changed (<see cref="EditorProject.AssetsVersion"/>): the files the manifest names are looked at again when it differs from the last frame.</param>
    public void Draw(IInspectorUi ui, GameSettingsForm form, AssetCatalog catalog, int assetsVersion)
    {
        DrawBody(ui, form, catalog, assetsVersion);
        if (HasFooter(form))
        {
            DrawFooter(ui, form);
        }
    }

    /// <summary>Whether the form has fields and buttons to draw (the file is there or can be made); otherwise <see cref="DrawBody"/> only says why, with a <i>Reload</i> button, and there is no footer.</summary>
    public static bool HasFooter(GameSettingsForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return form.State is GameFileState.Present or GameFileState.Missing;
    }

    /// <summary>Draws what the form says and its fields: the banners, then each field under the heading of its section. What is wrong with a field is said under it.</summary>
    /// <param name="ui">The widgets.</param>
    /// <param name="form">The form to draw and change.</param>
    /// <param name="catalog">The game's assets, for the pickers of the entry scene and the icon.</param>
    /// <param name="assetsVersion">Counts the times the game's files changed: the files the manifest names are looked at again when it differs from the last frame.</param>
    /// <param name="page">The one page of <see cref="Pages"/> to draw the fields of, or null for all.</param>
    public void DrawBody(IInspectorUi ui, GameSettingsForm form, AssetCatalog catalog, int assetsVersion, GameSettingsPage? page = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(catalog);
        if (_seenAssets != assetsVersion)
        {
            _seenAssets = assetsVersion;
            form.RecheckFiles();
        }

        DrawBanners(ui, form);
        if (HasFooter(form))
        {
            string section = page is { Sections: [var only] } ? only : "";     // a page of one section has the name of the page alone
            foreach (GameField field in form.Fields.Where(f => page is null || page.Sections.Contains(f.Section)))
            {
                if (field.Section != section)
                {
                    section = field.Section;
                    ui.Heading(section);
                }

                ui.PushId(field.Id);
                DrawField(ui, form, field, catalog);
                ui.PopId();
            }
        }
        else if (ui.Button("Reload", IconId.Refresh))
        {
            form.Reload();
        }
    }

    private static void DrawBanners(IInspectorUi ui, GameSettingsForm form)
    {
        string file = GameSettingsText.FileName;
        switch (form.State)
        {
            case GameFileState.Missing:
                ui.Text($"This game has no {file}. Fill in the fields and press Create: it is needed to export the game, and it holds the name, the version and the window.");
                break;
            case GameFileState.Invalid:
                ui.ErrorText($"{file} has problems the engine refuses, so it is not edited here (the form could not tell a field from the damage). Fix it in a text editor, then press Reload:");
                foreach (string problem in form.FileProblems)
                {
                    ui.ErrorText(problem);
                }

                break;
            case GameFileState.Unreadable:
                foreach (string problem in form.FileProblems)
                {
                    ui.ErrorText(problem);
                }

                break;
        }

        if (form.DiskChanged)
        {
            ui.ErrorText($"{file} changed on disk since this form read it. Nothing is written until you reload it.");
            if (ui.Button("Reload and keep my edits", IconId.Refresh))
            {
                form.Reload(keepEdits: true);
            }

            ui.SameLine();
            if (ui.Button("Reload and drop my edits", IconId.Refresh))
            {
                form.Reload();
            }
        }

        if (form.IsReadOnly)
        {
            ui.ErrorText($"{file} is read-only: it can be looked at here, but not saved. Clear the mark in the file's properties to edit it.");
        }

        foreach (ManifestPathMove move in form.OfferedMoves)
        {
            ui.Text($"A move changed a file the manifest names: the {form.Field(move.FieldId).Label.ToLowerInvariant()} {move.Old} is now {move.New}. Apply to update {file}, or Revert to keep the old path.");
        }
    }

    private void DrawField(IInspectorUi ui, GameSettingsForm form, GameField field, AssetCatalog catalog)
    {
        switch (field.Kind)
        {
            case GameFieldKind.Toggle:
                bool on = field.BoolValue;
                if (ui.Toggle(field.Label, ref on, false))
                {
                    _ = form.SetBool(field.Id, on);
                }

                break;

            case GameFieldKind.Scene:
            case GameFieldKind.Image:
                DrawPath(ui, form, field, catalog);
                break;

            default:
                string text = field.Value;
                if (ui.TextInput(field.Label, ref text, field.Kind == GameFieldKind.Multiline, field.Placeholder))
                {
                    _ = form.Set(field.Id, text);
                }

                break;
        }

        ui.Tooltip(field.Help);

        if (field.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }
        else if (field.Warning is { } warning)
        {
            ui.Text("Warning: " + warning);
        }

        switch (field.Id)
        {
            case "engine":
                if (form.Engine is { } engine)
                {
                    if (engine.Holds)
                    {
                        ui.Text(engine.Message);
                    }
                    else
                    {
                        ui.ErrorText(engine.Message);
                    }
                }

                break;
            case "userFolder":
                if (form.PlayerFolder is { } folder)
                {
                    ui.Text($"The player's files go in {DisplayPath.Of(folder, form.GameFolder)}");
                }

                break;
        }
    }

    private void DrawPath(IInspectorUi ui, GameSettingsForm form, GameField field, AssetCatalog catalog)
    {
        bool icon = field.Kind == GameFieldKind.Image;
        AssetPicker picker = icon
            ? catalog.PickerFor("texture", "icon", entry => entry.Path.StartsWith("res://", StringComparison.Ordinal) && AssetFormats.Png.Matches(entry.Path))   // the manifest takes a PNG, and only a file of the game folder
            : catalog.PickerFor("scene", "entryScene", entry => entry.Path.StartsWith("res://", StringComparison.Ordinal));
        string path = field.Canonical(field.Value);
        bool broken = path.Length > 0 && (field.Problem is not null || field.Warning is not null);
        string? notice = _notices.GetValueOrDefault(field.Id);
        var view = path.Length == 0
            ? new AssetFieldView("None", null, false, false, false, notice)
            : new AssetFieldView(broken ? path : VfsPath.FileName(path), broken ? field.Problem ?? field.Warning : "res://" + path, broken, false, !broken && form.FileExists(path), notice);
        AssetFieldResult result = ui.AssetReference(field.Label, in view, picker);
        switch (result.Action)
        {
            case AssetFieldAction.Pick:
            case AssetFieldAction.Drop:
                string? problem = form.SetPath(field.Id, result.Path!);
                if (problem is null)
                {
                    _ = _notices.Remove(field.Id);
                }
                else
                {
                    _notices[field.Id] = problem;
                }

                break;
            case AssetFieldAction.Clear:
                _ = _notices.Remove(field.Id);
                _ = form.Set(field.Id, "");
                break;
            case AssetFieldAction.Show:
                catalog.Reveal("res://" + path);
                break;
        }
    }

    /// <summary>Draws <i>Apply</i> (<i>Create</i> for a file that is not there yet), <i>Revert</i> and <i>Reload</i>, and what the last apply said or why it is not possible.</summary>
    public static void DrawFooter(IInspectorUi ui, GameSettingsForm form)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(form);
        bool creating = form.State == GameFileState.Missing;
        ui.BeginDisabled(!form.CanApply);
        if (ui.Button(creating ? "Create" : "Apply", creating ? IconId.NewFile : IconId.Check))
        {
            _ = form.Apply();
        }

        ui.EndDisabled();
        ui.SameLine();
        ui.BeginDisabled(!form.Fields.Any(f => f.IsDirty));
        if (ui.Button("Revert", IconId.Undo))
        {
            form.Revert();
        }

        ui.EndDisabled();
        ui.SameLine();
        if (ui.Button("Reload", IconId.Refresh))
        {
            form.Reload(keepEdits: false);
        }

        if (!form.CanApply && form.WhyNotApply is { } why && (form.IsDirty || form.IsReadOnly))
        {
            ui.SameLine();
            ui.Text(why);
        }
        else if (form.LastResult is { } last)
        {
            ui.SameLine();
            if (last.Success)
            {
                ui.Text(last.Message);
            }
            else
            {
                ui.ErrorText(last.Message);
            }
        }
    }
}

/// <summary>A page of the settings: what it is called in the list of pages, its icon, and the sections of the form it shows (see <see cref="GameField.Section"/>).</summary>
/// <param name="Name">Its name.</param>
/// <param name="Icon">Its icon.</param>
/// <param name="Sections">The sections, in the order of the form.</param>
public sealed record GameSettingsPage(string Name, IconId Icon, IReadOnlyList<string> Sections);

/// <summary>The words of the settings window that several places say.</summary>
internal static class GameSettingsText
{
    /// <summary>The file's name, as the messages spell it.</summary>
    public static string FileName => Weft.Content.Packages.GameManifest.FileName;
}
