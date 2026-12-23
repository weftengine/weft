using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Effects;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws <see cref="ParticleEmitter"/>, past the generic rows: under the effect field the preview's controls (<i>Restart</i>, <i>Pause</i> or <i>Resume</i>, and <i>Stop</i>, which clears the particles at
/// once with Shift held), a line that says what the preview does with the emitter and how many particles are alive, and a line about the effect (its emitters, how long it lasts, whether it loops). The controls act on the
/// preview (<see cref="EffectPreview"/>), never on the component: nothing is written to the scene and the scene is not marked as changed.
/// </summary>
internal static class ParticleRows
{
    private const string EmitterName = nameof(ParticleEmitter);

    /// <summary>Registers the drawers of the particle components in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table) => table.RegisterField(EmitterName, nameof(ParticleEmitter.Effect), DrawEffect);

    private static bool DrawEffect(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.AssetReference(in edit);
        EditorProject project = edit.Project;
        if (edit.Entity.Id == 0 || !project.World.IsAlive(edit.Entity))
        {
            return changed;
        }

        EffectPreview preview = project.EffectPreview;
        List<Entity> targets = [.. project.Selected.Items.Where(e => project.World.IsAlive(e) && project.World.Has<ParticleEmitter>(e))];
        if (targets.Count == 0)
        {
            targets.Add(edit.Entity);
        }

        bool can = preview.CanControl;
        edit.Ui.BeginDisabled(!can);
        if (edit.Ui.Button("Restart"))
        {
            preview.Restart(targets);
        }

        edit.Ui.Tooltip("Plays the effect again from its start, and resumes a paused preview. It does not change the scene.");
        edit.Ui.SameLine();
        if (edit.Ui.Button(preview.Paused ? "Resume" : "Pause"))
        {
            preview.TogglePause();
        }

        edit.Ui.Tooltip("Pauses or resumes the preview in the viewport. It is not the Paused field below, which the scene keeps.");
        edit.Ui.SameLine();
        if (edit.Ui.Button("Stop"))
        {
            preview.Stop(targets, clear: edit.Ui.ShiftHeld);
        }

        edit.Ui.Tooltip("Stops the emitters spawning, so that what is alive plays out (hold Shift to clear the particles at once). Restart plays them again. It does not change the scene.");
        edit.Ui.EndDisabled();

        uint effectId = project.World.TryGet(edit.Entity, out ParticleEmitter emitter) ? emitter.Effect : 0;
        edit.Ui.Text(StateLine(project, preview, edit.Entity, effectId));
        if (effectId != 0)
        {
            edit.Ui.Text(DescribeEffect(project.Session.Effects.Find(effectId)));
        }

        return changed;
    }

    /// <summary>What the preview does with the emitter of <paramref name="entity"/>, and how many particles it has alive when that is known: the line under the preview's buttons.</summary>
    internal static string StateLine(EditorProject project, EffectPreview preview, Entity entity, uint effectId)
    {
        if (effectId == 0)
        {
            return "No effect chosen: nothing plays.";
        }

        if (project.IsPlaying)
        {
            return "The game runs it: the preview is for editing.";
        }

        if (project.InPrefabMode)
        {
            return "Effects are not previewed while a prefab is open.";
        }

        EffectPreviewState state = preview.StateOf(entity);
        int alive = preview.AliveOf(entity);
        string count = alive >= 0 ? $", {alive.ToString(CultureInfo.InvariantCulture)} particles alive" : "";
        return state switch
        {
            EffectPreviewState.Playing => "Playing in the viewport" + count + ".",
            EffectPreviewState.Paused => "Preview paused" + count + ".",
            EffectPreviewState.Stopped => "Stopped" + count + ": what is alive plays out.",
            EffectPreviewState.Finished => "Finished" + count + ": it plays again in a moment.",
            _ => preview.Effective == EffectPreviewMode.Off
                ? "Not previewed: the effects are off (Show list of the viewport, or the Effects menu)."
                : "Not previewed: it is not selected (the viewport can show every effect).",
        };
    }

    /// <summary>The line about an effect: its emitters, how long one cycle lasts and whether it loops; null (an effect that does not load) says to look in the Console.</summary>
    internal static string DescribeEffect(EffectAsset? effect)
    {
        if (effect is null)
        {
            return "The effect file does not load (the Console says why).";
        }

        float duration = effect.Emitters.Max(e => e.Delay + e.Duration);
        bool loops = effect.Emitters.Any(e => e.Loop);
        string emitters = effect.Emitters.Count == 1 ? "1 emitter" : $"{effect.Emitters.Count.ToString(CultureInfo.InvariantCulture)} emitters";
        return $"{emitters}, {duration.ToString("0.##", CultureInfo.InvariantCulture)} s long, {(loops ? "loops" : "plays once")}.";
    }
}
