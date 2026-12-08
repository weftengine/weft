using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Editor.Assets;
using Weft.Editor.Icons;

namespace Weft.Editor.Inspector;

/// <summary>
/// Draws the import settings of one asset through <see cref="IInspectorUi"/>, the way the inspector draws components: <see cref="ImportSettingsModel"/> decides everything, this turns it into widgets and the
/// person's changes into calls on the model. Only the ImGui implementation of the interface touches ImGui, so a test drives this with a fake that clicks and types.
/// <para>
/// The form is: one widget for each setting of the importer (a checkbox, a list of words, a number, a frame count) with its help as the tooltip, a <i>Reset</i> beside a setting that is not at its default and the
/// problem under one that is wrong; what the file has that the form does not edit; <i>Apply and re-import</i> and <i>Revert</i>; how the import goes; and the read-only information.
/// </para>
/// </summary>
public static class ImportSettingsView
{
    /// <summary>How many lines of the settings file the read-only text shows.</summary>
    public const int MaxTextLines = 40;

    /// <summary>The settings, the buttons and the import's state (no information: see <see cref="DrawInfo"/>).</summary>
    public static void DrawForm(IInspectorUi ui, ImportSettingsModel model)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        if (!model.HasImporter)
        {
            ui.Text("No importer takes this file: the game uses it as it is, and it has no import settings.");
            DrawText(ui, model);
            return;
        }

        ui.Heading("Import settings");
        if (model.LoadProblem is { } problem)
        {
            ui.ErrorText(problem);
            ui.Text("The settings file is shown as it is below. Fix it in a text editor, then Revert to read it again.");
        }
        else if (model.ReadOnly)
        {
            ui.Text("This file is not in the game's own folder: its import settings are shown and cannot be changed here.");
        }
        else if (!model.SidecarExists)
        {
            ui.Text($"No {Weft.Content.Assets.ImportSidecar.Suffix} file yet: these are the defaults. Applying a change makes one.");
        }

        bool locked = model.LoadProblem is not null || model.ReadOnly || model.IsImporting;
        ui.BeginDisabled(locked);
        foreach (ImportField field in model.Fields)
        {
            DrawField(ui, model, field);
        }

        ui.EndDisabled();
        if (model.Fields.Count == 0)
        {
            ui.Text("This importer has no settings to change here.");
        }

        if (model.Elements.Count > 0)
        {
            ui.Text("Also in the file, not edited here (change the text of the file): " + string.Join(", ", model.Elements) + ".");
        }

        foreach (string general in model.Problems)
        {
            ui.ErrorText(general);
        }

        if (model.ChangedOnDisk)
        {
            ui.ErrorText("The settings file changed on disk since it was read. Revert to read it again, then make your changes again.");
        }

        DrawButtons(ui, model);
        DrawState(ui, model);
        DrawText(ui, model);
    }

    private static void DrawField(IInspectorUi ui, ImportSettingsModel model, ImportField field)
    {
        ImportSettingDef def = field.Def;
        ui.PushId(def.Name);
        string next = field.Text;
        bool changed = false;
        switch (def.Kind)
        {
            case ImportSettingKind.Bool:
                bool on = field.Def.Check(field.Text, out string canonical) is null ? canonical == "true" : def.CanonicalDefault == "true";
                changed = ui.Toggle(def.Label, ref on, mixed: false);
                next = on ? "true" : "false";
                break;
            case ImportSettingKind.Choice:
                int selected = def.Choices.ToList().IndexOf(field.Text.Trim());
                int picked = ui.Combo(def.Label, field.Text, def.Choices, selected);
                changed = picked >= 0 && picked != selected;
                next = picked >= 0 && picked < def.Choices.Count ? def.Choices[picked] : next;
                break;
            case ImportSettingKind.Whole or ImportSettingKind.Number:
                double[] value = [double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : double.Parse(def.CanonicalDefault, CultureInfo.InvariantCulture)];
                bool whole = def.Kind == ImportSettingKind.Whole;
                changed = ui.Drag(def.Label, value, whole ? 1 : 0.01, def.Min ?? double.NaN, def.Max ?? double.NaN, whole ? "%.0f" : "%.3f", mixed: false);
                next = whole ? Math.Round(value[0]).ToString("0", CultureInfo.InvariantCulture) : ((float)value[0]).ToString("R", CultureInfo.InvariantCulture);
                break;
            default:
                string text = field.Text;
                changed = ui.TextInput(def.Label, ref text, multiline: false);
                next = text;
                break;
        }

        ui.Tooltip(def.Help);
        if (changed)
        {
            _ = model.Set(def.Name, next);
        }

        if (!field.IsDefault)
        {
            ui.SameLine();
            if (ui.Button("Reset", IconId.Undo))
            {
                _ = model.Reset(def.Name);
            }

            ui.Tooltip($"Put {def.Label} back to its default{(def.IsOptional ? " (not set)" : " (" + def.CanonicalDefault + ")")}: it is taken out of the file.");
        }

        if (field.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }

        ui.PopId();
    }

    private static void DrawButtons(IInspectorUi ui, ImportSettingsModel model)
    {
        string? refusal = model.CannotApply;
        ui.BeginDisabled(refusal is not null);
        if (ui.Button(model.ApplyLabel, IconId.Refresh))
        {
            _ = model.Apply();
        }

        ui.EndDisabled();
        ui.Tooltip(model.Dirty
            ? "Saves the changed settings to the settings file, then imports the asset again. If the import fails the settings stay saved: Restore previous settings puts the earlier ones back."
            : "Imports the asset again with the settings it has.");
        if (refusal is not null && !model.IsImporting && model.Dirty)
        {
            ui.Tooltip(refusal);
        }

        ui.SameLine();
        ui.BeginDisabled(!model.Dirty && !model.ChangedOnDisk && model.LoadProblem is null);
        if (ui.Button("Revert", IconId.Undo))
        {
            model.Revert();
        }

        ui.EndDisabled();
        ui.Tooltip("Throw away what was changed here and read the settings file again.");
        if (model.CanRestore && model.Phase != ImportPhase.Done)
        {
            ui.SameLine();
            if (ui.Button("Restore previous settings", IconId.History))
            {
                _ = model.Restore();
            }

            ui.Tooltip("Write the settings file as it was before the last Apply: the settings that were saved with the import that failed are taken back.");
        }

        if (model.ApplyProblem is { } problem)
        {
            ui.ErrorText(problem);
        }
    }

    private static void DrawState(IInspectorUi ui, ImportSettingsModel model)
    {
        switch (model.Phase)
        {
            case ImportPhase.Importing:
                ui.Text(model.ResultMessage);
                break;
            case ImportPhase.Done:
                ui.Text($"{model.ResultMessage} ({model.ResultElapsed.TotalSeconds:0.0} s)");
                break;
            case ImportPhase.Failed:
                ui.ErrorText(model.ResultMessage);
                ui.Text("The asset keeps the artifact it had, and the settings are saved in the file. Change them and import again, put the previous ones back (Restore previous settings), or Revert.");
                break;
            default:
                break;
        }
    }

    // The settings file, as text and read-only: the one place the elements the form does not edit can be seen whole.
    private static void DrawText(IInspectorUi ui, ImportSettingsModel model)
    {
        if (!model.SidecarExists || model.SidecarText.Length == 0)
        {
            return;
        }

        if (ui.BeginNode("sidecar", $"{Weft.Content.Assets.ImportSidecar.Suffix} as text (read-only)"))
        {
            string[] lines = model.SidecarText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            foreach (string line in lines.Take(MaxTextLines))
            {
                ui.Text(line);
            }

            if (lines.Length > MaxTextLines)
            {
                ui.Text($"... {lines.Length - MaxTextLines} more lines");
            }

            ui.EndNode();
        }
    }

    /// <summary>The read-only information about the asset's import: <see cref="ImportSettingsModel.InfoRows"/>.</summary>
    public static void DrawInfo(IInspectorUi ui, ImportSettingsModel model)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        ui.Heading("Information");
        foreach ((string label, string value) in model.InfoRows)
        {
            ui.Text($"{label}: {value}");
        }
    }
}
