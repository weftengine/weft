using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Animation;
using Weft.Core.Assets;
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
            DrawText(ui, model);
            return;
        }

        if (ui.BeginSection("import", "Import settings", true))
        {
            DrawSettings(ui, model);
            ui.EndSection();
        }
    }

    private static void DrawSettings(IInspectorUi ui, ImportSettingsModel model)
    {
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

        if (model.Collision is not null)
        {
            DrawCollision(ui, model);
        }

        if (model.Ragdoll is not null)
        {
            DrawRagdoll(ui, model);
        }

        if (model.ClipNames is { Count: > 0 } clips)
        {
            DrawClips(ui, model, clips);
        }

        ui.EndDisabled();
        if (model.Fields.Count == 0 && model.Collision is null)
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

    private const string CollisionHelp = "The collision shape made from the model when it is imported and stored in the model file: none (no collision), box (its bounding box), convex_hull (the smallest convex shape around it), decomposed (several convex hulls that follow a concave model: the shape a dynamic body of it has) or mesh (its triangles: static and kinematic bodies only).";

    // The collision shape of a model: its kind, the numbers of the kinds that have them, a reset, what is wrong, and what the last import baked.
    private static void DrawCollision(IInspectorUi ui, ImportSettingsModel model)
    {
        ImportCollisionField collision = model.Collision!;
        ui.Heading("Collision");
        ui.PushId("collision");
        int selected = ImportCollisionField.Kinds.ToList().IndexOf(collision.Kind);
        int picked = ui.Combo("Collision", collision.Kind, ImportCollisionField.Kinds, selected);
        ui.Tooltip(CollisionHelp);
        if (picked >= 0 && picked != selected)
        {
            _ = model.SetCollisionKind(ImportCollisionField.Kinds[picked]);
        }

        if (collision.UsesHulls)
        {
            DrawCollisionNumber(ui, model, "maxHulls", "Max hulls", collision.MaxHulls, ImportCollisionField.HullsRange, 1, "The most convex hulls to make (1 to 1024). More hulls follow the model closer and cost more in the physics world.");
        }

        if (collision.UsesResolution)
        {
            DrawCollisionNumber(ui, model, "resolution", "Resolution", collision.Resolution, ImportCollisionField.ResolutionRange, 1000, "The number of voxels the model is rasterized into before it is split (10000 to 64000000). More follows thin parts and small details and takes longer to import.");
        }

        if (collision.UsesVertices)
        {
            DrawCollisionNumber(ui, model, "maxVerticesPerHull", "Max vertices per hull", collision.MaxVerticesPerHull, ImportCollisionField.VerticesRange, 1, "The most points of a hull (4 to 1024).");
        }

        if (collision.Kind == "mesh")
        {
            ui.Text("A triangle mesh can only be on static and kinematic bodies.");
        }

        if (!collision.IsDefault)
        {
            ui.SameLine();
            if (ui.Button("Reset", IconId.Undo))
            {
                _ = model.ResetCollision();
            }

            ui.Tooltip("Take the collision shape out of the settings file (none).");
        }

        if (collision.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }

        if (model.BakedCollision is { } baked)
        {
            ui.Text(baked.Problem is null ? $"Baked in the model file: {baked.Describe()}" : "Baked in the model file: nothing yet (not imported, or the file could not be read).");
        }

        ui.PopId();
    }

    private const string RagdollHelp = "Makes a ragdoll from the skeleton and the skin when the model is imported and stores it in the model file: a capsule for each joint that moves enough of the skin, with its mass and the limits of its joint. A skinned model only.";

    // The ragdoll of a skinned model: whether there is one, its mass, the scale of its radii, the joints that get a part, what is wrong, and what the last import baked.
    private static void DrawRagdoll(IInspectorUi ui, ImportSettingsModel model)
    {
        ImportRagdollField ragdoll = model.Ragdoll!;
        ui.Heading("Ragdoll");
        ui.PushId("ragdoll");
        bool on = ragdoll.Enabled;
        if (ui.Toggle("Make a ragdoll", ref on, mixed: false))
        {
            _ = model.SetRagdollEnabled(on);
        }

        ui.Tooltip(RagdollHelp);
        if (ragdoll.Enabled)
        {
            double[] mass = [ragdoll.Mass];
            if (ui.Drag("Mass", mass, 0.5, ImportRagdollField.MassRange.Min, ImportRagdollField.MassRange.Max, "%.1f kg", mixed: false))
            {
                _ = model.SetRagdollNumber("mass", (float)mass[0]);
            }

            ui.Tooltip("The mass of the whole ragdoll in kilograms, split between the parts by their volume.");
            double[] scale = [ragdoll.RadiusScale];
            if (ui.Drag("Radius scale", scale, 0.01, ImportRagdollField.RadiusScaleRange.Min, ImportRagdollField.RadiusScaleRange.Max, "%.2f", mixed: false))
            {
                _ = model.SetRagdollNumber("radiusScale", (float)scale[0]);
            }

            ui.Tooltip("What the radius of every part is multiplied by: the radius is where most of the vertices of the joint are, and a smaller one keeps the limbs from catching each other.");
            string bones = ragdoll.Bones;
            if (ui.TextInput("Bones", ref bones, multiline: false))
            {
                _ = model.SetRagdollBones(bones);
            }

            ui.Tooltip("The names of the joints that get a part, separated by spaces. Empty lets the import choose the joints that move enough of the skin.");
            if (ragdoll.OverrideCount > 0)
            {
                ui.Text($"{ragdoll.OverrideCount} bone override{(ragdoll.OverrideCount == 1 ? "" : "s")}, kept as they are: change them in the text of the file.");
            }

            ui.SameLine();
            if (ui.Button("Reset", IconId.Undo))
            {
                _ = model.ResetRagdoll();
            }

            ui.Tooltip("Take the ragdoll out of the settings file.");
        }

        if (ragdoll.Problem is { } problem)
        {
            ui.ErrorText(problem);
        }

        if (model.BakedRagdollParts is { } parts)
        {
            ui.Text(parts == 0 ? "Baked in the model file, ragdoll: none." : $"Baked in the model file, ragdoll: {parts} parts.");
        }

        ui.PopId();
    }

    private static readonly (RootMotionParts Part, string Label, string Name, string Help)[] s_moves =
    [
        (RootMotionParts.Travel, "Moves over the ground", "travel", "The way the clip goes. Turn it off for a clip that has to stay in place, such as an idle that sways."),
        (RootMotionParts.Height, "Moves up and down", "height", "Turn it off when the physics or the script has the character jump and fall: the clip then bends the knees and stretches over it."),
        (RootMotionParts.Turn, "Turns", "turn", "How the clip turns the character. Turn it off for a clip that looks about, or leans, and ends as it began."),
    ];

    // The clips of the model, each with what it moves of a character that has root motion.
    private static void DrawClips(IInspectorUi ui, ImportSettingsModel model, IReadOnlyList<string> names)
    {
        ui.Heading("Clips");
        ui.Text("What each clip moves of a character with root motion. The rest stays in the pose.");
        ui.PushId("clips");
        foreach (string name in names)
        {
            RootMotionParts now = model.Clips![name];
            string[] kept = [.. s_moves.Where(move => (now & move.Part) == 0).Select(static move => move.Name)];
            if (!ui.BeginNode(name, kept.Length == 0 ? name : $"{name} (in the pose: {string.Join(", ", kept)})"))
            {
                continue;
            }

            foreach ((RootMotionParts part, string label, _, string help) in s_moves)
            {
                bool on = (now & part) != 0;
                if (ui.Toggle(label, ref on, mixed: false))
                {
                    _ = model.SetClipMoves(name, part, on);
                }

                ui.Tooltip(help);
            }

            ui.EndNode();
        }

        ui.PopId();
    }

    private static void DrawCollisionNumber(IInspectorUi ui, ImportSettingsModel model, string name, string label, int current, (int Min, int Max) range, double speed, string help)
    {
        double[] value = [current];
        if (ui.Drag(label, value, speed, range.Min, range.Max, "%.0f", mixed: false))
        {
            _ = model.SetCollisionNumber(name, (int)Math.Round(value[0]));
        }

        ui.Tooltip(help);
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
            case ImportSettingKind.Asset:
                EditorProject project = model.Project;
                _ = AssetRef.TryParse(field.Text, out AssetRef reference);
                AssetFileFields.Slot(ui, def.Label, reference, project.Catalog.PickerFor(def.AssetType), project.Session.World.Assets, overridden: false, chosen => _ = model.Set(def.Name, chosen.ToString()), () => _ = model.Reset(def.Name), target => project.Browser.Select([target]));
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

        if (!field.IsDefault && def.Kind != ImportSettingKind.Asset) // which has a button that clears it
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
        if (ui.BeginSection("info", "Information", true))
        {
            foreach ((string label, string value) in model.InfoRows)
            {
                ui.Row(label, value);
            }

            ui.EndSection();
        }
    }
}
