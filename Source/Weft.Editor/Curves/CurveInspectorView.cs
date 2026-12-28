using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Core.Numerics;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;

namespace Weft.Editor.Curves;

/// <summary>Draws what is edited beside the picture of a curve: the selected keys, and what the curve does outside its keys. It draws through <see cref="IInspectorUi"/>, so that a test drives it.</summary>
public static class CurveInspectorView
{
    private static readonly CurveInterpolation[] s_interpolations = [CurveInterpolation.Constant, CurveInterpolation.Linear, CurveInterpolation.Cubic];
    private static readonly CurveWrap[] s_wraps = [CurveWrap.Clamp, CurveWrap.Loop, CurveWrap.PingPong];
    private static readonly string[] s_wrapNames = ["Stays as it is", "Begins again", "Goes back and forth"];

    /// <summary>What a person reads for the ways a curve goes from a key to the next, in the order of <see cref="CurveInterpolation"/>.</summary>
    public static IReadOnlyList<string> InterpolationNames { get; } = ["Hold", "Straight", "Smooth"];

    /// <summary>Draws the sections.</summary>
    public static void Draw(IInspectorUi ui, CurveEditorModel model)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        if (model.Curve is null)
        {
            return;
        }

        if (model.SaveProblem is { } problem)
        {
            ui.ErrorText(problem);
        }

        ui.BeginDisabled(model.ReadOnly);
        DrawKeys(ui, model, model.Curve);
        DrawCurve(ui, model);
        ui.EndDisabled();
    }

    private static void DrawKeys(IInspectorUi ui, CurveEditorModel model, Curve curve)
    {
        int count = model.Selected.Count;
        ui.Heading(count > 1 ? $"{count.ToString(CultureInfo.InvariantCulture)} keys" : "Key");
        if (count == 0)
        {
            ui.Text("Click a key to edit it. A double click on the curve, or beside it, adds one.");
            return;
        }

        int single = model.OnlySelected;
        CurveKey[] keys = [.. model.Selected.Select(i => curve.Keys[i])];
        if (single >= 0)
        {
            Number(ui, model, "Time", keys[0].Time, mixed: false, time => _ = model.SetTime(time));
        }

        Number(ui, model, "Value", keys[0].Value, keys.Any(key => key.Value != keys[0].Value), value => _ = model.SetValue(value));

        bool mixed = keys.Any(key => key.Interpolation != keys[0].Interpolation);
        int selected = mixed ? -1 : Array.IndexOf(s_interpolations, keys[0].Interpolation);
        int picked = ui.Combo("To the next", mixed ? "Several" : InterpolationNames[selected], InterpolationNames, selected);
        ui.Tooltip("How the curve goes from the key to the next one: it holds the value until then, goes there in a straight line, or in a smooth curve with the slopes of the two keys.");
        if (picked >= 0 && picked != selected)
        {
            _ = model.SetInterpolation(s_interpolations[picked]);
        }

        // A slope counts on a side where the curve is smooth.
        bool arrives = model.Selected.Any(i => i > 0 && curve.Keys[i - 1].Interpolation == CurveInterpolation.Cubic);
        bool leaves = model.Selected.Any(i => i < curve.Keys.Count - 1 && curve.Keys[i].Interpolation == CurveInterpolation.Cubic);
        if (arrives)
        {
            Number(ui, model, "Slope before", keys[0].InTangent, keys.Any(key => key.InTangent != keys[0].InTangent), slope => _ = model.SetSlopes(slope, null));
            ui.Tooltip("How much the value grows in one unit of time as the curve arrives at the key. 0 is level.");
        }

        if (leaves)
        {
            Number(ui, model, "Slope after", keys[0].OutTangent, keys.Any(key => key.OutTangent != keys[0].OutTangent), slope => _ = model.SetSlopes(null, slope));
            ui.Tooltip("How much the value grows in one unit of time as the curve leaves the key. 0 is level.");
        }

        foreach ((string label, CurveSlopes slopes, string tip) in s_slopes)
        {
            if (slopes != CurveSlopes.Smooth)
            {
                ui.SameLine();
            }

            if (ui.Button(label))
            {
                _ = model.SetSlopes(slopes);
            }

            ui.Tooltip(tip);
        }

        if (ui.Button(count > 1 ? "Delete the keys" : "Delete the key", IconId.Delete))
        {
            _ = model.RemoveSelected();
        }
    }

    private static readonly (string Label, CurveSlopes Slopes, string Tip)[] s_slopes =
    [
        ("Smooth", CurveSlopes.Smooth, "The curve goes through the key without a corner, and is level on a peak and in a valley."),
        ("Level", CurveSlopes.Flat, "The curve is level at the key."),
        ("Pointed", CurveSlopes.Straight, "The curve has a corner at the key: it comes straight from the key before and leaves straight to the next one."),
    ];

    private static void DrawCurve(IInspectorUi ui, CurveEditorModel model)
    {
        Curve curve = model.Curve!;
        ui.Heading("Curve");
        int before = Array.IndexOf(s_wraps, curve.PreWrap);
        int picked = ui.Combo("Before the keys", s_wrapNames[before], s_wrapNames, before);
        ui.Tooltip("What the curve does before its first key.");
        if (picked >= 0 && picked != before)
        {
            _ = model.SetWraps(s_wraps[picked], curve.PostWrap);
        }

        int after = Array.IndexOf(s_wraps, curve.PostWrap);
        picked = ui.Combo("After the keys", s_wrapNames[after], s_wrapNames, after);
        ui.Tooltip("What the curve does after its last key.");
        if (picked >= 0 && picked != after)
        {
            _ = model.SetWraps(curve.PreWrap, s_wraps[picked]);
        }

        Describe(ui, curve);
    }

    /// <summary>Writes how many keys a curve has and what they span.</summary>
    internal static void Describe(IInspectorUi ui, Curve curve)
    {
        ui.Row("Keys", curve.Keys.Count.ToString(CultureInfo.InvariantCulture));
        ui.Row("Times", $"{Text(curve.StartTime)} to {Text(curve.EndTime)}");
        ui.Row("Values", $"{Text(curve.Keys.Min(key => key.Value))} to {Text(curve.Keys.Max(key => key.Value))}");
    }

    internal static string Text(double number) => number.ToString("0.###", CultureInfo.InvariantCulture);

    private static void Number(IInspectorUi ui, CurveEditorModel model, string label, float now, bool mixed, Action<float> set)
    {
        Span<double> value = [now];
        double speed = Math.Max(0.001, Math.Pow(10, Math.Floor(Math.Log10(Math.Max(Math.Abs(now), 0.1)))) * 0.01);
        bool changed = ui.Drag(label, value, speed, double.NaN, double.NaN, "%.3f", mixed);
        float to = (float)value[0];
        if (changed)
        {
            model.Preview(() => set(to));
        }

        if (ui.ItemDeactivatedAfterEdit || (changed && !ui.ItemActive))
        {
            model.Commit();
        }
    }
}
