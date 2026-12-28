using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Editor.Inspector;

namespace Weft.Editor.Curves;

/// <summary>How the slopes of a key are made from the keys beside it (<see cref="CurveEditorModel.SetSlopes(CurveSlopes)"/>).</summary>
public enum CurveSlopes
{
    /// <summary>The curve goes through the key without a corner, and is level on a peak and in a valley, so that it does not pass the values of its keys.</summary>
    Smooth,

    /// <summary>The curve is level at the key.</summary>
    Flat,

    /// <summary>The curve leaves towards the next key, and comes from the one before, in a straight line.</summary>
    Straight,
}

/// <summary>
/// A curve (<c>.wcur</c>) that is being edited: its keys, which of them are selected, and what the curve does before and after them. An edit is written to the file at once, or when a drag ends
/// (<see cref="AssetFileModel"/>). No ImGui.
/// </summary>
public sealed class CurveEditorModel : AssetFileModel
{
    private readonly SortedSet<int> _selected = [];
    private CurveAsset? _asset;
    private Curve? _shapedFrom; // what the curve was before a shape took its place, and the keys that gave
    private IReadOnlyList<CurveKey> _shaped = [];

    /// <summary>Reads the curve at <paramref name="path"/> of <paramref name="project"/>.</summary>
    public CurveEditorModel(EditorProject project, string path)
        : base(project, path)
    {
        Reload();
    }

    /// <summary>The curve, or null when <see cref="AssetFileModel.LoadProblem"/> says why there is none.</summary>
    public Curve? Curve => _asset?.Curve;

    /// <summary>The identity of the file, which stays when it is moved.</summary>
    public AssetUid Uid => _asset?.Uid ?? AssetUid.None;

    /// <summary>The indices of the selected keys, in order.</summary>
    public IReadOnlyCollection<int> Selected => _selected;

    /// <summary>The index of the selected key when exactly one is, or -1.</summary>
    public int OnlySelected => _selected.Count == 1 ? _selected.Min : -1;

    /// <inheritdoc/>
    protected override void Read(VirtualFileSystem files, AssetDatabase assets)
    {
        _asset = CurveAsset.Load(files, Path);
        _ = _selected.RemoveWhere(i => i >= _asset.Curve.Keys.Count);
    }

    /// <inheritdoc/>
    protected override void Forget() => _asset = null;

    /// <inheritdoc/>
    protected override string ToText() => _asset!.ToXml();

    // ---- What is selected --------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the key number <paramref name="index"/> is selected.</summary>
    public bool IsSelected(int index) => _selected.Contains(index);

    /// <summary>Selects the key number <paramref name="index"/>, alone, or for <paramref name="add"/> takes it into the selection or out of it.</summary>
    public void Select(int index, bool add = false)
    {
        if (!add)
        {
            _selected.Clear();
        }

        if (Curve is { } curve && (uint)index < (uint)curve.Keys.Count && !_selected.Add(index))
        {
            _ = _selected.Remove(index);
        }
    }

    /// <summary>Selects the keys between two places, in place of the others or beside them.</summary>
    public void SelectWithin(double fromTime, double toTime, double fromValue, double toValue, bool add = false)
    {
        if (!add)
        {
            _selected.Clear();
        }

        for (int i = 0; i < (Curve?.Keys.Count ?? 0); i++)
        {
            CurveKey key = Curve!.Keys[i];
            if (key.Time >= Math.Min(fromTime, toTime) && key.Time <= Math.Max(fromTime, toTime) && key.Value >= Math.Min(fromValue, toValue) && key.Value <= Math.Max(fromValue, toValue))
            {
                _ = _selected.Add(i);
            }
        }
    }

    /// <summary>Selects every key.</summary>
    public void SelectAll() => _selected.UnionWith(Enumerable.Range(0, Curve?.Keys.Count ?? 0));

    /// <summary>Selects nothing.</summary>
    public void ClearSelection() => _selected.Clear();

    // ---- Edits -------------------------------------------------------------------------------------------------------------------------

    // What the curve becomes is asked for once the file was read again, if another program changed it: the keys in any order, each with whether it is selected, as the selection goes along with the keys it is of.
    private bool Edit(Func<Curve, IEnumerable<(CurveKey Key, bool Selected)>?> change, CurveWrap? before = null, CurveWrap? after = null)
    {
        if (!CanEdit() || _asset is not { } asset || change(asset.Curve) is not { } to)
        {
            return false;
        }

        (CurveKey Key, bool Selected)[] sorted = [.. to.OrderBy(k => k.Key.Time)];
        CurveKey[] keys = [.. sorted.Select(k => k.Key)];
        for (int i = 1; i < keys.Length; i++)
        {
            if (keys[i].Time == keys[i - 1].Time)
            {
                SaveProblem = $"There is a key at {keys[i].Time.ToString("0.####", CultureInfo.InvariantCulture)} already.";
                return false;
            }
        }

        if (Curve.Check(keys) is { } problem)
        {
            SaveProblem = $"It cannot be done: {problem}.";
            return false;
        }

        var curve = new Curve(keys, before ?? asset.Curve.PreWrap, after ?? asset.Curve.PostWrap);
        _selected.Clear();
        _selected.UnionWith(Enumerable.Range(0, sorted.Length).Where(i => sorted[i].Selected));
        if (curve.PreWrap == asset.Curve.PreWrap && curve.PostWrap == asset.Curve.PostWrap && curve.Keys.SequenceEqual(asset.Curve.Keys))
        {
            return true;
        }

        _asset = new CurveAsset { Uid = asset.Uid, Version = asset.Version, Curve = curve };
        EditApplied();
        return true;
    }

    private bool EditSelected(Func<CurveKey, CurveKey> change) =>
        _selected.Count > 0 && Edit(curve => curve.Keys.Select((key, i) => _selected.Contains(i) ? (change(key), true) : (key, false)));

    /// <summary>
    /// Adds a key at <paramref name="time"/> and selects it: on the curve, whose shape then stays as it is, or for a <paramref name="value"/> there, with the slopes that <see cref="CurveSlopes.Smooth"/> gives it where the
    /// curve is smooth.
    /// </summary>
    public bool AddKey(float time, float? value = null) => Edit(curve =>
    {
        int next = curve.Keys.TakeWhile(key => key.Time < time).Count();
        CurveInterpolation goes = curve.Keys[Math.Clamp(next - 1, 0, curve.Keys.Count - 1)].Interpolation;
        float slope = value is null ? SlopeAt(curve, time) : 0f;
        List<CurveKey> keys = [.. curve.Keys];
        keys.Insert(next, new CurveKey(time, value ?? curve.Evaluate(time), slope, slope, goes));
        if (value is not null && goes == CurveInterpolation.Cubic && (next + 1 == keys.Count || keys[next + 1].Time > time))
        {
            (float arriving, float leaving) = SlopesFor(keys, next, CurveSlopes.Smooth);
            keys[next] = keys[next] with { InTangent = arriving, OutTangent = leaving };
        }

        return keys.Select((key, i) => (key, i == next));
    });

    /// <summary>Takes the selected keys out. A curve keeps one key at least: false, with a problem, when all are selected.</summary>
    public bool RemoveSelected()
    {
        if (Curve is not { } curve || _selected.Count == 0)
        {
            return false;
        }

        if (_selected.Count == curve.Keys.Count)
        {
            SaveProblem = "A curve has one key at least.";
            return false;
        }

        return Edit(now => now.Keys.Where((_, i) => !_selected.Contains(i)).Select(key => (key, false)));
    }

    /// <summary>
    /// Puts the curve back to <paramref name="keys"/> with the ones in <paramref name="moved"/> by so much elsewhere: a step of a drag, which counts from where the keys were when it began. A key may pass others; false, and
    /// everything stays, when one would come to be at the same time as another.
    /// </summary>
    public bool Move(IReadOnlyList<CurveKey> keys, IReadOnlySet<int> moved, float time, float value)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(moved);
        bool done = Edit(curve => HasPendingEdit || curve.Keys.SequenceEqual(keys) // else the file was changed since
            ? keys.Select((key, i) => moved.Contains(i) ? (key with { Time = key.Time + time, Value = key.Value + value }, true) : (key, false))
            : null);
        SaveProblem = done ? SaveProblem : null; // it is being dragged past the other: nothing to tell
        return done;
    }

    /// <summary>Puts the selected key at a time.</summary>
    public bool SetTime(float time) => OnlySelected >= 0 && EditSelected(key => key with { Time = time });

    /// <summary>Gives the selected keys a value.</summary>
    public bool SetValue(float value) => EditSelected(key => key with { Value = value });

    /// <summary>Says how the curve goes from the selected keys to the ones after them.</summary>
    public bool SetInterpolation(CurveInterpolation interpolation) => EditSelected(key => key with { Interpolation = interpolation });

    /// <summary>Gives the selected keys slopes: how fast the value changes as the curve arrives (<paramref name="arriving"/>) and as it leaves. Null leaves one as it is.</summary>
    public bool SetSlopes(float? arriving, float? leaving) => EditSelected(key => key with { InTangent = arriving ?? key.InTangent, OutTangent = leaving ?? key.OutTangent });

    /// <summary>Gives one key slopes, selected or not: what a drag of its handle does.</summary>
    public bool SetSlopesOf(int index, float? arriving, float? leaving) =>
        Edit(curve => curve.Keys.Select((key, i) => (i == index ? key with { InTangent = arriving ?? key.InTangent, OutTangent = leaving ?? key.OutTangent } : key, _selected.Contains(i))));

    /// <summary>Makes the slopes of the selected keys from the keys beside them, and the curve smooth on both sides of them: a slope is only seen there.</summary>
    public bool SetSlopes(CurveSlopes slopes) => _selected.Count > 0 && Edit(curve =>
    {
        IReadOnlyList<CurveKey> keys = curve.Keys;
        return keys.Select((key, i) =>
        {
            bool selected = _selected.Contains(i);
            if (selected)
            {
                (float arriving, float leaving) = SlopesFor(keys, i, slopes);
                key = key with { InTangent = arriving, OutTangent = leaving };
            }

            // A key before a selected one has its way to it made smooth, with the slope it had there.
            if (key.Interpolation != CurveInterpolation.Cubic && (selected || _selected.Contains(i + 1)))
            {
                key = key with { OutTangent = selected ? key.OutTangent : key.Interpolation == CurveInterpolation.Linear ? Slope(keys[i], keys[i + 1]) : 0f, Interpolation = CurveInterpolation.Cubic };
            }

            // And one after a selected one keeps the slope that the line to it had.
            if (!selected && _selected.Contains(i - 1) && keys[i - 1].Interpolation != CurveInterpolation.Cubic)
            {
                key = key with { InTangent = keys[i - 1].Interpolation == CurveInterpolation.Linear ? Slope(keys[i - 1], keys[i]) : 0f };
            }

            return (key, selected);
        });
    });

    /// <summary>Says what the curve does before its first key, and after its last.</summary>
    public bool SetWraps(CurveWrap before, CurveWrap after) => Edit(curve => curve.Keys.Select((key, i) => (key, _selected.Contains(i))), before, after);

    /// <summary>
    /// Replaces the keys by those of <paramref name="shape"/>, stretched to the times and the values that the curve has now. When it is a shape already, they are those it had before it: one shape after another can be tried.
    /// </summary>
    public bool SetShape(CurveShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        IReadOnlyList<CurveKey> keys = [];
        if (!Edit(curve =>
        {
            _shapedFrom = _shapedFrom is not null && curve.Keys.SequenceEqual(_shaped) ? _shapedFrom : curve;
            keys = shape.Within(_shapedFrom);
            return keys.Select(key => (key, false));
        }))
        {
            return false;
        }

        _shaped = keys;
        return true;
    }

    // ---- Slopes ------------------------------------------------------------------------------------------------------------------------

    private static float Slope(in CurveKey from, in CurveKey to) => Finite(((double)to.Value - from.Value) / ((double)to.Time - from.Time));

    private static float Finite(double slope) => (float)Math.Clamp(slope, float.MinValue, float.MaxValue);

    internal static (float Arriving, float Leaving) SlopesFor(IReadOnlyList<CurveKey> keys, int index, CurveSlopes slopes)
    {
        float? before = index > 0 ? Slope(keys[index - 1], keys[index]) : null;
        float? after = index < keys.Count - 1 ? Slope(keys[index], keys[index + 1]) : null;
        switch (slopes)
        {
            case CurveSlopes.Straight:
                return (before ?? after ?? 0f, after ?? before ?? 0f);
            case CurveSlopes.Smooth when before is { } a && after is { } b:
                float through = MathF.Sign(a) * MathF.Sign(b) <= 0 ? 0f : Slope(keys[index - 1], keys[index + 1]);
                return (through, through);
            case CurveSlopes.Smooth:
                return (before ?? after ?? 0f, before ?? after ?? 0f);
            default:
                return (0f, 0f);
        }
    }

    /// <summary>How fast <paramref name="curve"/> changes at <paramref name="time"/>, between its keys. 0 outside them, and where it holds a value.</summary>
    internal static float SlopeAt(Curve curve, float time)
    {
        IReadOnlyList<CurveKey> keys = curve.Keys;
        int next = keys.TakeWhile(key => key.Time <= time).Count();
        if (next == 0 || next == keys.Count)
        {
            return 0f;
        }

        CurveKey from = keys[next - 1];
        CurveKey to = keys[next];
        if (from.Interpolation == CurveInterpolation.Constant)
        {
            return 0f;
        }

        float straight = Slope(from, to);
        if (from.Interpolation == CurveInterpolation.Linear)
        {
            return straight;
        }

        double u = ((double)time - from.Time) / ((double)to.Time - from.Time);
        return Finite((6 * u * (1 - u) * straight) + ((((3 * u) - 4) * u + 1) * from.OutTangent) + (((3 * u) - 2) * u * to.InTangent));
    }
}
