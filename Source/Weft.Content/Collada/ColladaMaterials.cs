using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Xml.Linq;
using static Weft.Content.ColladaDocument;

namespace Weft.Content;

/// <summary>What a COLLADA material and its effect say, as far as a glTF material can.</summary>
internal sealed record ColladaMaterial(string Name)
{
    public Vector4 BaseColor { get; set; } = Vector4.One;

    public string? BaseColorPath { get; set; }

    public Vector3 Emissive { get; set; }

    public string? EmissivePath { get; set; }

    public string? NormalPath { get; set; }

    public float Roughness { get; set; } = 1f;

    public bool Blend { get; set; }

    public bool DoubleSided { get; set; }

    public bool Unlit { get; set; }

    /// <param name="effects">What each effect already read says: any number of materials may share one.</param>
    public static ColladaMaterial Read(ColladaDocument file, XElement material, Dictionary<XElement, ColladaMaterial> effects)
    {
        string name = Short(material.Attribute("name")?.Value ?? material.Attribute("id")?.Value ?? "");
        if (Child(material, "instance_effect") is not { } instance || file.Find(instance.Attribute("url")?.Value) is not { } effect)
        {
            return new ColladaMaterial(name);
        }

        if (!effects.TryGetValue(effect, out ColladaMaterial? read))
        {
            effects[effect] = read = ReadEffect(file, effect);
        }

        return read with { Name = name, DoubleSided = read.DoubleSided || SaysDoubleSided(material) };
    }

    private static ColladaMaterial ReadEffect(ColladaDocument file, XElement effect)
    {
        var result = new ColladaMaterial("");
        XElement profile = Child(effect, "profile_COMMON") ?? effect;
        XElement? technique = Child(profile, "technique");
        // The parameters of the profile, and then those of the effect around it.
        var parameters = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (XElement parameter in profile.Descendants().Concat(effect.Elements()).Where(e => e.Name.LocalName == "newparam"))
        {
            file.Spend(1);
            if (parameter.Attribute("sid")?.Value is { } sid)
            {
                parameters.TryAdd(sid, parameter);
            }
        }

        XElement? shader = technique?.Elements().FirstOrDefault(e => e.Name.LocalName is "phong" or "blinn" or "lambert" or "constant");
        result.DoubleSided = new[] { effect, profile, technique }.Any(SaysDoubleSided);

        // Some exporters put the bump map beside the technique, others inside it.
        foreach (XElement? holder in new[] { technique, profile, effect })
        {
            if (Extra(holder, "bump") is { } bump && Child(bump, "texture") is { } normal)
            {
                result.NormalPath = TexturePath(file, parameters, normal);
                break;
            }
        }

        if (shader is null)
        {
            return result;
        }

        result.Unlit = shader.Name.LocalName == "constant";
        result.BaseColor = result.Unlit ? new Vector4(0f, 0f, 0f, 1f) : Vector4.One;
        if (Child(shader, "diffuse") is { } diffuse)
        {
            if (Child(diffuse, "texture") is { } texture)
            {
                result.BaseColorPath = TexturePath(file, parameters, texture);
            }
            else if (Color(file, diffuse) is { } color)
            {
                result.BaseColor = color;
            }
        }

        if (Child(shader, "emission") is { } emission)
        {
            string? path = Child(emission, "texture") is { } texture ? TexturePath(file, parameters, texture) : null;
            Vector4? color = Color(file, emission);
            if (result.Unlit)
            {
                // An unlit surface is its emission, which is the base colour of an unlit glTF material.
                result.BaseColorPath = path;
                result.BaseColor = color is { } c ? c with { W = 1f } : path is null ? new Vector4(0f, 0f, 0f, 1f) : Vector4.One;
            }
            else if (path is not null)
            {
                result.EmissivePath = path;
                result.Emissive = Vector3.One;
            }
            else if (color is { } c)
            {
                result.Emissive = Vector3.Clamp(new Vector3(c.X, c.Y, c.Z), Vector3.Zero, Vector3.One);
            }
        }

        if (Number(file, Child(shader, "shininess")) is { } shininess && shader.Name.LocalName is "phong" or "blinn")
        {
            result.Roughness = Math.Clamp(1f - (MathF.Sqrt(Math.Max(shininess, 0f)) * 0.1f), 0.05f, 1f);
        }

        ReadOpacity(file, shader, result);
        return result;
    }

    private static void ReadOpacity(ColladaDocument file, XElement shader, ColladaMaterial result)
    {
        XElement? transparent = Child(shader, "transparent");
        float? transparency = Number(file, Child(shader, "transparency"));
        if (transparent is null && transparency is null)
        {
            return;
        }

        // Whether the alpha or the brightness of the colour says it, and whether it says how much is seen or how much is seen through.
        Vector4 color = (transparent is null ? null : Color(file, transparent)) ?? Vector4.One;
        float amount = transparency ?? 1f;
        float light = (0.212671f * color.X) + (0.715160f * color.Y) + (0.072169f * color.Z);
        float alpha = transparent?.Attribute("opaque")?.Value switch
        {
            "RGB_ZERO" => 1f - (light * amount),
            "RGB_ONE" => light * amount,
            "A_ZERO" => 1f - (color.W * amount),
            _ => color.W * amount,
        };

        // Several exporters write 0 for a solid surface; one that nobody could see is never meant.
        if (alpha <= 0.001f)
        {
            return;
        }

        if (alpha < 0.999f)
        {
            result.BaseColor = result.BaseColor with { W = Math.Clamp(alpha, 0f, 1f) };
            result.Blend = true;
        }

        // The colour's own picture, named again as what is transparent, has the holes in its alpha.
        if (transparent is not null && Child(transparent, "texture") is not null && result.BaseColorPath is not null)
        {
            result.Blend = true;
        }
    }

    private static Vector4? Color(ColladaDocument file, XElement holder)
    {
        if (Child(holder, "color") is not { } element)
        {
            return null;
        }

        float[] v = file.Floats(element);
        return v.Length >= 3 ? new Vector4(v[0], v[1], v[2], v.Length > 3 ? v[3] : 1f) : null;
    }

    private static float? Number(ColladaDocument file, XElement? holder) =>
        Child(holder, "float") is { } element && file.Floats(element) is [float value, ..] ? value : null;

    // The path of the picture behind a <texture>: its name is a sampler's, which names a surface or (1.5) the image; some exporters name the image.
    private static string? TexturePath(ColladaDocument file, Dictionary<string, XElement> parameters, XElement texture)
    {
        string name = texture.Attribute("texture")?.Value ?? "";
        XElement? Parameter(string sid) => parameters.GetValueOrDefault(sid);

        XElement? image = null;
        if (Parameter(name) is { } parameter && Child(parameter, "sampler2D") is { } sampler)
        {
            if (Child(sampler, "instance_image") is { } instance)
            {
                image = file.Find(instance.Attribute("url")?.Value);
            }
            else if (Child(sampler, "source")?.Value.Trim() is { Length: > 0 } source)
            {
                image = Parameter(source) is { } surface && Child(Child(surface, "surface"), "init_from")?.Value.Trim() is { } id ? file.FindId(id) : null;
            }
        }

        image ??= file.FindId(name);
        return image is null ? null : ImagePath(image);
    }

    /// <summary>The paths of the pictures of every <c>&lt;image&gt;</c> of the file.</summary>
    public static IEnumerable<string> ImagePaths(ColladaDocument file) =>
        file.Root.Descendants().Where(e => e.Name.LocalName == "image").Select(ImagePath).OfType<string>().Distinct(StringComparer.Ordinal);

    // <init_from>path</init_from> (1.4) or <init_from><ref>path</ref></init_from> (1.5). The path is a URI.
    private static string? ImagePath(XElement image)
    {
        XElement? from = Child(image, "init_from");
        string path = (Child(from, "ref") ?? from)?.Value.Trim() ?? "";
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = path["file://".Length..];
        }

        if (path.Length > 2 && path[0] == '/' && path[2] == ':')
        {
            path = path[1..]; // file:///C:/...
        }

        return path.Length == 0 ? null : Uri.UnescapeDataString(path);
    }

    private static XElement? Extra(XElement? holder, string name) =>
        Children(holder, "extra").SelectMany(e => e.Descendants()).FirstOrDefault(e => e.Name.LocalName == name);

    private static bool SaysDoubleSided(XElement? holder) => Extra(holder, "double_sided") is { } flag && flag.Value.Trim() == "1";
}
