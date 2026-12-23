using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Weft.Content.Import;
using Weft.Content.Models;

namespace Weft.Editor.Assets;

/// <summary>
/// The ragdoll of a skinned model as the import settings form edits it: the <c>&lt;Ragdoll/&gt;</c> element of its <c>.wimp</c> (<see cref="ImportRagdoll"/>), which is an element and not an attribute of the root, so it is
/// not an <see cref="ImportField"/>. The form edits whether there is one, its mass, the scale of the radii and the joints that get a part; the <c>&lt;Bone/&gt;</c> overrides the file holds are kept as they are and
/// written back, and edited in the text of the file. What the person has typed and what the file had are kept apart (<see cref="Changed"/>), the numbers are checked against the schema's ranges, and
/// <see cref="ElementText"/> is what the file should hold.
/// </summary>
public sealed class ImportRagdollField
{
    /// <summary>The range of <see cref="Mass"/>, in kilograms (above the lower end).</summary>
    public static readonly (double Min, double Max) MassRange = (0, 100000);

    /// <summary>The range of <see cref="RadiusScale"/>.</summary>
    public static readonly (double Min, double Max) RadiusScaleRange = (0.01, 10);

    private readonly string? _original;
    private readonly IReadOnlyList<ImportRagdollBone> _overrides;

    internal ImportRagdollField(ImportRagdoll? settings)
    {
        Enabled = settings is not null;
        Mass = settings?.Mass ?? ImportRagdoll.DefaultMass;
        RadiusScale = settings?.RadiusScale ?? 1f;
        Bones = settings is null ? "" : string.Join(' ', settings.Bones);
        _overrides = settings?.Overrides ?? [];
        _original = ElementText();
    }

    /// <summary>The model gets a ragdoll when it is imported (the file has the element).</summary>
    public bool Enabled { get; internal set; }

    /// <summary>The mass of the whole ragdoll in kilograms.</summary>
    public float Mass { get; internal set; }

    /// <summary>What the radius of every part made from the vertices is multiplied by.</summary>
    public float RadiusScale { get; internal set; }

    /// <summary>The names of the joints that get a part, separated by spaces; empty lets the import choose the joints that are big enough.</summary>
    public string Bones { get; internal set; }

    /// <summary>How many <c>&lt;Bone/&gt;</c> overrides the file has: the form keeps them and the text of the file edits them.</summary>
    public int OverrideCount => _overrides.Count;

    /// <summary>What is wrong with the values, or null.</summary>
    public string? Problem { get; internal set; }

    /// <summary>What the file would hold now differs from what it held.</summary>
    public bool Changed => !string.Equals(ElementText(), _original, StringComparison.Ordinal);

    /// <summary>There is no ragdoll (and so no element in the file).</summary>
    public bool IsDefault => !Enabled;

    /// <summary>Checks the values; sets <see cref="Problem"/>.</summary>
    internal void Validate()
    {
        Problem = null;
        if (!Enabled)
        {
            return;
        }

        if (!(Mass > MassRange.Min && Mass <= MassRange.Max))
        {
            Problem = $"mass is {Mass.ToString(CultureInfo.InvariantCulture)}: it has to be above 0 and at most {MassRange.Max.ToString(CultureInfo.InvariantCulture)} kilograms.";
        }
        else if (!(RadiusScale >= RadiusScaleRange.Min && RadiusScale <= RadiusScaleRange.Max))
        {
            Problem = $"radiusScale is {RadiusScale.ToString(CultureInfo.InvariantCulture)}: it has to be from {RadiusScaleRange.Min.ToString(CultureInfo.InvariantCulture)} to {RadiusScaleRange.Max.ToString(CultureInfo.InvariantCulture)}.";
        }
        else if (Names().Count > ModelRagdoll.MaxParts)
        {
            Problem = $"bones names {Names().Count} joints: a ragdoll has at most {ModelRagdoll.MaxParts} parts.";
        }
        else if (Names().Distinct(StringComparer.Ordinal).Count() != Names().Count)
        {
            Problem = "bones names a joint twice.";
        }
        else if (Bones.Any(c => char.IsControl(c) && c != ' '))
        {
            Problem = "bones has a control character.";
        }
    }

    private List<string> Names() => [.. Bones.Split([' ', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>The element the file should hold (<c>&lt;Ragdoll mass="60" bones="Hips Spine"/&gt;</c>), with only the attributes that are not the default and the overrides it had; null when there is no ragdoll (no element).</summary>
    public string? ElementText()
    {
        if (!Enabled)
        {
            return null;
        }

        var text = new StringBuilder("<Ragdoll");
        if (Names() is { Count: > 0 } names)
        {
            _ = text.Append(" bones=\"").Append(Escape(string.Join(' ', names))).Append('"');
        }

        if (Mass != ImportRagdoll.DefaultMass)
        {
            _ = text.Append(" mass=\"").Append(Number(Mass)).Append('"');
        }

        if (RadiusScale != 1f)
        {
            _ = text.Append(" radiusScale=\"").Append(Number(RadiusScale)).Append('"');
        }

        if (_overrides.Count == 0)
        {
            return text.Append("/>").ToString();
        }

        _ = text.Append('>');
        foreach (ImportRagdollBone bone in _overrides)
        {
            _ = text.Append("<Bone name=\"").Append(Escape(bone.Name)).Append('"');
            if (bone.Shape is { } shape)
            {
                _ = text.Append(" shape=\"").Append(shape switch { RagdollShape.Box => "box", RagdollShape.Sphere => "sphere", _ => "capsule" }).Append('"');
            }

            Attribute(text, "radius", bone.Radius);
            Attribute(text, "length", bone.Length);
            Attribute(text, "mass", bone.Mass);
            Attribute(text, "twistMin", bone.TwistMin);
            Attribute(text, "twistMax", bone.TwistMax);
            Attribute(text, "swing1", bone.Swing1);
            Attribute(text, "swing2", bone.Swing2);
            _ = text.Append("/>");
        }

        return text.Append("</Ragdoll>").ToString();
    }

    private static void Attribute(StringBuilder text, string name, float? value)
    {
        if (value is { } number)
        {
            _ = text.Append(' ').Append(name).Append("=\"").Append(Number(number)).Append('"');
        }
    }

    private static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Escape(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    /// <summary>Takes the ragdoll out (the element is taken out of the file when the settings are applied) and puts the numbers to their defaults.</summary>
    internal void Reset()
    {
        Enabled = false;
        Mass = ImportRagdoll.DefaultMass;
        RadiusScale = 1f;
        Bones = "";
    }
}
