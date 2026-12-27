using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;

namespace Weft.Content.Effects;

/// <summary>
/// A particle effect document (<c>.wfx</c>): one to <see cref="MaxEmitters"/> emitters (<see cref="EmitterDesc"/>), each with every value resolved to the default of the format or brought into its range, in the units
/// the renderer wants (radians, metres, seconds, linear colours). Its format is the row <see cref="AssetFormats.Effect"/>; the <c>uid</c> in its root is its identity, and a cooked pack holds it as cooked XML, which
/// <see cref="Load"/> and <see cref="Parse(ReadOnlySpan{byte}, string)"/> read as they read text.
/// <para>
/// Reading checks the document against the embedded <c>Effects/effect.xsd</c>: a structural error (an unknown element or attribute, a number that is not one, more than 16 emitters, more than 16 bursts or stops, a
/// curve whose times do not increase) throws a <see cref="ContentException"/> that says where. A value that is only out of its range (a capacity of 100000, a lifetime whose minimum is above its maximum) is brought
/// into it, with one warning through <see cref="Log"/> for each file and attribute.
/// </para>
/// <para>
/// A curve that a <c>curve</c> attribute names is not read here (<see cref="EmitterDesc.SizeOverLifeCurve"/> keeps the reference and the curve stays constant 1): <see cref="Resolve"/> makes the asset that has them, which
/// is what <c>EffectLibrary</c> does when it loads an effect.
/// </para>
/// </summary>
public sealed class EffectAsset
{
    /// <summary>File extension for effect assets.</summary>
    public const string Extension = ".wfx";

    /// <summary>The largest document read, in bytes. A bigger one is refused rather than parsed, also when each of its emitters and curves is within its own limit: an effect is a few KB.</summary>
    public const int MaxBytes = 1 << 20;

    /// <summary>The most emitters an effect may have.</summary>
    public const int MaxEmitters = 16;

    private static readonly Lazy<SchemaSet> s_schema = new(() =>
    {
        using Stream stream = typeof(EffectAsset).Assembly.GetManifestResourceStream(AssetFormats.Effect.SchemaResource!) ?? throw new InvalidOperationException("The embedded schema of effects is missing.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "effect.xsd");
        return set;
    });

    private static readonly EmitterDesc s_default = new();

    /// <summary>The <c>uid</c> of the document, or <see cref="AssetUid.None"/> when it has none yet (the importer gives it one).</summary>
    public AssetUid Uid { get; init; }

    /// <summary>The version of the format the document is written in, 1 when it does not say. This engine reads 1.</summary>
    public int Version { get; init; } = AssetFormats.Effect.Version;

    /// <summary>The emitters, 1 to <see cref="MaxEmitters"/>.</summary>
    public required IReadOnlyList<EmitterDesc> Emitters { get; init; }

    /// <summary>The longest a particle of any emitter lives, in seconds.</summary>
    public float LongestLifetime
    {
        get
        {
            float longest = 0f; // asked for each instance in each frame: no enumerator, no closure
            for (int i = 0; i < Emitters.Count; i++)
            {
                longest = MathF.Max(longest, Emitters[i].LongestLifetime);
            }

            return longest;
        }
    }

    /// <summary>The textures the emitters name, each once, in order: what a pack has to hold for the effect and what reloads it when one changes.</summary>
    public IReadOnlyList<AssetRef> TextureRefs => [.. Emitters.Select(e => e.Texture).Where(r => !r.IsEmpty).Distinct()];

    /// <summary>The <c>.wcur</c> files the emitters take their curves from, each once, in order.</summary>
    public IReadOnlyList<AssetRef> CurveRefs => [.. Emitters.SelectMany(e => new[] { e.SizeOverLifeCurve, e.SpeedOverLifeCurve }).Where(r => !r.IsEmpty).Distinct()];

    /// <summary>
    /// The effect a new <c>.wfx</c> file starts as: one looping emitter, a small puff of orange that rises, spreads, and fades to nothing, drawn additively. It is what the editor's New menu writes.
    /// </summary>
    /// <param name="uid">The identity the document gets.</param>
    public static EffectAsset Starter(AssetUid uid) => new()
    {
        Uid = uid,
        Emitters =
        [
            new EmitterDesc
            {
                Name = "Puff",
                Duration = 2f,
                Rate = 24f,
                ShapeKind = EmitterShapeKind.Cone,
                ShapeRadius = 0.1f,
                ShapeAngle = Radians(18f),
                LifetimeMin = 0.8f,
                LifetimeMax = 1.4f,
                SpeedMin = 0.8f,
                SpeedMax = 1.6f,
                SizeMin = 0.25f,
                SizeMax = 0.4f,
                RotationMax = Radians(360f),
                SpinMin = Radians(-45f),
                SpinMax = Radians(45f),
                Gravity = new Vector3(0f, 0.6f, 0f),
                Drag = 0.8f,
                Color = new Vector4(1f, 0.45f, 0.1f, 1f),
                Intensity = 1000f,   // cd/m2, like an emissive material: a flame is about this bright, so the puff shows in a lit interior (see the manual's table)
                ColorOverLife = [new ColorStop(0f, new Vector4(1f, 1f, 1f, 0f)), new ColorStop(0.15f, Vector4.One), new ColorStop(1f, new Vector4(1f, 0.3f, 0.1f, 0f))],
                SizeOverLife = new Curve([new CurveKey(0f, 0.4f), new CurveKey(1f, 1.4f)]),
            },
        ],
    };

    // ---- Reading --------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads the effect at <paramref name="path"/>, text or cooked, never reading more than <see cref="MaxBytes"/> of it.</summary>
    /// <exception cref="ContentException">The file is too big, not an effect, or breaks a rule of the format.</exception>
    /// <exception cref="FileNotFoundException">No source has the file.</exception>
    public static EffectAsset Load(VirtualFileSystem files, string path)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(path);
        using Stream stream = files.OpenRead(path);
        if (stream.CanSeek && stream.Length > MaxBytes)
        {
            throw TooBig(path);
        }

        using var copy = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(chunk)) > 0)
        {
            if (copy.Length + read > MaxBytes)
            {
                throw TooBig(path);
            }

            copy.Write(chunk, 0, read);
        }

        return Parse(copy.GetBuffer().AsSpan(0, (int)copy.Length), path);
    }

    /// <summary>Reads the effect in <paramref name="text"/>; <paramref name="origin"/> names it in errors and warnings.</summary>
    /// <exception cref="ContentException">The text is too long, not an effect, or breaks a rule of the format.</exception>
    public static EffectAsset Parse(string text, string origin)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(origin);
        if (text.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        return Parse(Encoding.UTF8.GetBytes(text), origin);
    }

    /// <summary>Reads the effect in <paramref name="bytes"/>: UTF-8 text (with or without a byte order mark), or cooked XML as a shipped pack holds it.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="origin">The path to name in errors and warnings.</param>
    /// <exception cref="ContentException">The bytes are too many, not well-formed or damaged, not an effect, or break a rule of the format (the message says which and where).</exception>
    public static EffectAsset Parse(ReadOnlySpan<byte> bytes, string origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (bytes.Length > MaxBytes)
        {
            throw TooBig(origin);
        }

        AuthoredDocument document;
        try
        {
            document = AuthoredDocument.Read(bytes, AssetFormats.Effect, origin, s_schema.Value);
        }
        catch (FormatException e)
        {
            throw new ContentException(e.Message, e);
        }

        var reader = new Reader(origin);
        var emitters = new List<EmitterDesc>();
        foreach (XmlNode node in document.Root.Children)
        {
            if (node.Name == "Emitter")
            {
                emitters.Add(reader.ReadEmitter(node, emitters.Count));
            }
        }

        if (emitters.Count == 0)
        {
            throw new ContentException($"{origin}: an effect has at least one <Emitter>.");
        }

        return new EffectAsset { Uid = document.Uid, Version = document.Version == 0 ? AssetFormats.Effect.Version : document.Version, Emitters = emitters };
    }

    private static ContentException TooBig(string origin) => new($"{origin}: the effect is larger than the {MaxBytes / 1024} KB allowed.");

    /// <summary>The radians of an angle in degrees: the one conversion the format uses, so that a value read, written and read again is the same number.</summary>
    internal static float Radians(float degrees) => (float)(degrees * Math.PI / 180.0);

    private static float Degrees(float radians) => (float)(radians * 180.0 / Math.PI);

    /// <summary>
    /// Makes the effect whose curves are all there: each emitter that names a <c>.wcur</c> (<see cref="EmitterDesc.SizeOverLifeCurve"/>, <see cref="EmitterDesc.SpeedOverLifeCurve"/>) gets the curve <paramref name="load"/>
    /// returns for it; one it returns null for stays constant 1. Returns this effect when no emitter names a curve.
    /// </summary>
    /// <param name="load">Reads the curve of a reference, or returns null when there is none (the caller says why).</param>
    public EffectAsset Resolve(Func<AssetRef, Curve?> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (CurveRefs.Count == 0)
        {
            return this;
        }

        var emitters = new List<EmitterDesc>(Emitters.Count);
        foreach (EmitterDesc emitter in Emitters)
        {
            if (emitter.SizeOverLifeCurve.IsEmpty && emitter.SpeedOverLifeCurve.IsEmpty)
            {
                emitters.Add(emitter);
                continue;
            }

            Curve size = emitter.SizeOverLifeCurve.IsEmpty ? emitter.SizeOverLife : load(emitter.SizeOverLifeCurve) ?? emitter.SizeOverLife;
            Curve speed = emitter.SpeedOverLifeCurve.IsEmpty ? emitter.SpeedOverLife : load(emitter.SpeedOverLifeCurve) ?? emitter.SpeedOverLife;
            emitters.Add(emitter with { SizeOverLife = size, SpeedOverLife = speed });
        }

        return new EffectAsset { Uid = Uid, Version = Version, Emitters = emitters };
    }

    // What reads one document: its origin and the warnings it has given (one for each element and attribute).
    private sealed class Reader(string origin)
    {
        private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

        private void Warn(XmlNode node, string key, string message)
        {
            if (_warned.Add(key))
            {
                Log.Warn("Effects", $"{origin} (line {node.Line}): {message}");
            }
        }

        // The schema checked the text is a number; one that is too large for a float is not one the renderer can use.
        private float Number(XmlNode node, string name, string text)
        {
            float number = (float)double.Parse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
            return float.IsFinite(number) ? number : throw new ContentException($"{origin} (line {node.Line}): '{text.Trim()}' in {name} is too large for a number.");
        }

        private float[] Numbers(XmlNode node, string name, string text) =>
            [.. text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(part => Number(node, name, part))];

        private float Float(XmlNode? node, string name, float fallback, float min, float max)
        {
            if (node?.Attribute(name) is not { } text)
            {
                return fallback;
            }

            float value = Number(node, name, text);
            return Clamp(node, name, value, min, max);
        }

        private float Clamp(XmlNode node, string name, float value, float min, float max)
        {
            if (value < min || value > max)
            {
                float held = Math.Clamp(value, min, max);
                Warn(node, $"{node.Name}.{name}", $"{node.Name} {name} is {Text(value)}, which is outside {Text(min)} to {Text(max)}: it is {Text(held)}.");
                return held;
            }

            return value;
        }

        private int Int(XmlNode? node, string name, int fallback, int min, int max)
        {
            if (node?.Attribute(name) is not { } text)
            {
                return fallback;
            }

            long value = long.Parse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (value < min || value > max)
            {
                int held = (int)Math.Clamp(value, min, max);
                Warn(node, $"{node.Name}.{name}", $"{node.Name} {name} is {value}, which is outside {min} to {max}: it is {held}.");
                return held;
            }

            return (int)value;
        }

        private static bool Flag(XmlNode? node, string name, bool fallback) => node?.Attribute(name) is { } text ? text.Trim() is "true" or "1" : fallback;

        // A pair that is a range (min, max): each in [lo, hi], and min is not above max (the two are swapped, with a warning).
        private (float Min, float Max) Range(XmlNode? node, string minName, string maxName, float fallback, float lo, float hi)
        {
            float min = Float(node, minName, fallback, lo, hi);
            float max = Float(node, maxName, fallback, lo, hi);
            if (min > max)
            {
                Warn(node!, $"{node!.Name}.{minName}/{maxName}", $"{node.Name} {minName} ({Text(min)}) is above {maxName} ({Text(max)}): the two are swapped.");
                (min, max) = (max, min);
            }

            return (min, max);
        }

        private Vector3 Vector(XmlNode? node, string name, Vector3 fallback, float min, float max)
        {
            if (node?.Attribute(name) is not { } text)
            {
                return fallback;
            }

            float[] n = Numbers(node, name, text);
            return new Vector3(Clamp(node, name, n[0], min, max), Clamp(node, name, n[1], min, max), Clamp(node, name, n[2], min, max));
        }

        private Vector4 Colour(XmlNode node, string name, string text)
        {
            float[] n = Numbers(node, name, text);
            return new Vector4(Clamp(node, name, n[0], 0f, float.MaxValue), Clamp(node, name, n[1], 0f, float.MaxValue), Clamp(node, name, n[2], 0f, float.MaxValue), Clamp(node, name, n.Length > 3 ? n[3] : 1f, 0f, 1f));
        }

        private AssetRef Reference(XmlNode node, string name)
        {
            if (node.Attribute(name) is not { } text)
            {
                return default;
            }

            return AssetRef.TryParse(text.Trim(), out AssetRef reference) && !reference.IsEmpty
                ? reference
                : throw new ContentException($"{origin} (line {node.Line}): {name} is '{text}', which is not an asset reference (a path, a uid://, or path|uid://).");
        }

        public EmitterDesc ReadEmitter(XmlNode node, int index)
        {
            XmlNode? spawn = node.Child("Spawn");
            XmlNode? shape = node.Child("Shape");
            XmlNode? lifetime = node.Child("Lifetime");
            XmlNode? speed = node.Child("Speed");
            XmlNode? size = node.Child("Size");
            XmlNode? rotation = node.Child("Rotation");
            XmlNode? forces = node.Child("Forces");
            XmlNode? collision = node.Child("Collision");
            XmlNode? colour = node.Child("Color");
            XmlNode? render = node.Child("Render");
            EmitterDesc d = s_default;

            var bursts = new List<BurstDesc>();
            foreach (XmlNode burst in spawn?.Children.Where(c => c.Name == "Burst") ?? [])
            {
                var b = new BurstDesc();
                bursts.Add(new BurstDesc(
                    Float(burst, "time", b.Time, 0f, float.MaxValue),
                    Int(burst, "count", b.Count, 0, EmitterDesc.MaxCapacity),
                    Int(burst, "cycles", b.Cycles, 0, 65535),
                    Float(burst, "interval", b.Interval, 0.01f, float.MaxValue)));
            }

            (float lifeMin, float lifeMax) = Range(lifetime, "min", "max", d.LifetimeMin, EmitterDesc.MinLifetime, EmitterDesc.MaxLifetime);
            (float speedMin, float speedMax) = Range(speed, "min", "max", d.SpeedMin, -1000f, 1000f);
            (float sizeMin, float sizeMax) = Range(size, "min", "max", d.SizeMin, 0f, 1000f);
            (float rotMin, float rotMax) = Range(rotation, "min", "max", 0f, float.MinValue, float.MaxValue);
            (float spinMin, float spinMax) = Range(rotation, "spinMin", "spinMax", 0f, float.MinValue, float.MaxValue);

            Vector4 start = colour?.Attribute("value") is { } colourText ? Colour(colour, "value", colourText) : d.Color;
            var stops = new List<ColorStop>();
            foreach (XmlNode stop in node.Child("ColorOverLife")?.Children.Where(c => c.Name == "Stop") ?? [])
            {
                float t = Float(stop, "t", 0f, 0f, 1f);
                stops.Add(new ColorStop(t, Colour(stop, "color", stop.Attribute("color") ?? "1 1 1")));
            }

            string facingText = render?.Attribute("facing") ?? "camera";
            float[] flipbook = render?.Attribute("flipbook") is { } flipbookText ? Numbers(render, "flipbook", flipbookText) : [1f, 1f];
            (Curve sizeCurve, AssetRef sizeRef) = ReadCurve(node.Child("SizeOverLife"));
            (Curve speedCurve, AssetRef speedRef) = ReadCurve(node.Child("SpeedOverLife"));

            return new EmitterDesc
            {
                Name = node.Attribute("name") ?? "",
                Capacity = Int(node, "capacity", d.Capacity, 1, EmitterDesc.MaxCapacity),
                Space = node.Attribute("space") == "local" ? EmitterSpace.Local : EmitterSpace.World,
                Duration = Float(node, "duration", d.Duration, 0.01f, float.MaxValue),
                Loop = Flag(node, "loop", d.Loop),
                Delay = Float(node, "delay", d.Delay, 0f, float.MaxValue),
                Prewarm = Flag(node, "prewarm", d.Prewarm),
                Seed = node.Attribute("seed") is { } seed ? uint.Parse(seed.Trim(), NumberStyles.None, CultureInfo.InvariantCulture) : d.Seed,
                Rate = Float(spawn, "rate", d.Rate, 0f, 100000f),
                RateOverDistance = Float(spawn, "rateOverDistance", d.RateOverDistance, 0f, 100000f),
                Bursts = bursts,
                ShapeKind = shape?.Attribute("kind") switch { "sphere" => EmitterShapeKind.Sphere, "hemisphere" => EmitterShapeKind.Hemisphere, "box" => EmitterShapeKind.Box, "cone" => EmitterShapeKind.Cone, "circle" => EmitterShapeKind.Circle, _ => EmitterShapeKind.Point },
                ShapeRadius = Float(shape, "radius", d.ShapeRadius, 0f, 100000f),
                ShapeAngle = shape?.Attribute("angle") is not null ? Radians(Float(shape, "angle", 25f, 0f, 90f)) : d.ShapeAngle,
                ShapeSize = Vector(shape, "size", d.ShapeSize, 0f, 100000f),
                ShapeSurface = Flag(shape, "surface", d.ShapeSurface),
                ShapeArc = shape?.Attribute("arc") is not null ? Radians(Float(shape, "arc", 360f, 0f, 360f)) : d.ShapeArc,
                LifetimeMin = lifeMin,
                LifetimeMax = lifeMax,
                SpeedMin = speedMin,
                SpeedMax = speedMax,
                InheritVelocity = Float(speed, "inheritVelocity", d.InheritVelocity, 0f, 1f),
                SizeMin = sizeMin,
                SizeMax = sizeMax,
                RotationMin = Radians(rotMin),
                RotationMax = Radians(rotMax),
                SpinMin = Radians(spinMin),
                SpinMax = Radians(spinMax),
                Gravity = Vector(forces, "gravity", d.Gravity, -1000000f, 1000000f),
                Drag = Float(forces, "drag", d.Drag, 0f, 1000f),
                Noise = Float(forces, "noise", d.Noise, 0f, 1000f),
                NoiseFrequency = Float(forces, "noiseFrequency", d.NoiseFrequency, 0.001f, 1000f),
                NoiseScroll = Float(forces, "noiseScroll", d.NoiseScroll, -1000000f, 1000000f),
                Collision = collision?.Attribute("kind") == "depth" ? ParticleCollisionKind.Depth : ParticleCollisionKind.None,
                Bounce = Float(collision, "bounce", d.Bounce, 0f, 1f),
                Friction = Float(collision, "friction", d.Friction, 0f, 1f),
                LifetimeLoss = Float(collision, "lifetimeLoss", d.LifetimeLoss, 0f, 1f),
                RadiusScale = Float(collision, "radiusScale", d.RadiusScale, 0f, 10f),
                Color = start,
                Intensity = Float(colour, "intensity", d.Intensity, 0f, float.MaxValue),
                ColorOverLife = [.. stops.OrderBy(s => s.T)],
                SizeOverLife = sizeCurve,
                SizeOverLifeCurve = sizeRef,
                SpeedOverLife = speedCurve,
                SpeedOverLifeCurve = speedRef,
                Blend = render?.Attribute("blend") switch { "alpha" => ParticleBlend.Alpha, "premultiplied" => ParticleBlend.Premultiplied, _ => ParticleBlend.Additive },
                Texture = render is null ? default : Reference(render, "texture"),
                FlipbookColumns = (int)Clamp(render ?? node, "flipbook", flipbook[0], 1f, 64f),
                FlipbookRows = (int)Clamp(render ?? node, "flipbook", flipbook[1], 1f, 64f),
                FramesPerSecond = Float(render, "fps", d.FramesPerSecond, 0f, 100000f),
                FrameOverLife = Flag(render, "frameOverLife", d.FrameOverLife),
                RandomFrame = Flag(render, "randomFrame", d.RandomFrame),
                Facing = facingText switch { "velocity" => ParticleFacing.Velocity, "horizontal" => ParticleFacing.Horizontal, _ => ParticleFacing.Camera },
                Stretch = Float(render, "stretch", d.Stretch, 0f, 100f),
                Softness = Float(render, "softness", d.Softness, 0f, 100f),
                Lit = Flag(render, "lit", d.Lit),
                Sort = render?.Attribute("sort") == "depth" ? ParticleSort.Depth : ParticleSort.None,
            };
        }

        private (Curve Curve, AssetRef Reference) ReadCurve(XmlNode? node)
        {
            if (node is null)
            {
                return (Curve.Constant(1f), default);
            }

            AssetRef reference = Reference(node, "curve");
            bool keys = node.Children.Any(c => c.Name == "Key");
            if (!reference.IsEmpty && keys)
            {
                throw new ContentException($"{origin} (line {node.Line}): <{node.Name}> names a curve file and has keys of its own: it takes one or the other.");
            }

            return (keys ? CurveAsset.ReadCurve(node, origin) : Curve.Constant(1f), reference);
        }
    }

    // ---- Writing --------------------------------------------------------------------------------------------------------------------

    /// <summary>The document as XML elements, the form <see cref="ToXml"/> writes and <see cref="Parse(string, string)"/> reads back: an attribute that has its default is left out, and so is an element that has nothing else.</summary>
    public XmlNode ToNode()
    {
        var root = new XmlNode(AssetFormats.Effect.RootElement!);
        root.SetAttribute("version", Version.ToString(CultureInfo.InvariantCulture));
        if (!Uid.IsNone)
        {
            root.SetAttribute("uid", Uid.ToString());
        }

        foreach (EmitterDesc emitter in Emitters)
        {
            root.Children.Add(EmitterNode(emitter));
        }

        return root;
    }

    /// <summary>The document as text, ready to be saved as a <c>.wfx</c> file. It reads back as the same effect.</summary>
    public string ToXml() => ToNode().ToXml();

    private static XmlNode EmitterNode(EmitterDesc e)
    {
        EmitterDesc d = s_default;
        var node = new XmlNode("Emitter");
        if (e.Name.Length > 0)
        {
            node.SetAttribute("name", e.Name);
        }

        Put(node, "capacity", e.Capacity, d.Capacity);
        if (e.Space != d.Space)
        {
            node.SetAttribute("space", "local");
        }

        Put(node, "duration", e.Duration, d.Duration);
        Put(node, "loop", e.Loop, d.Loop);
        Put(node, "delay", e.Delay, d.Delay);
        Put(node, "prewarm", e.Prewarm, d.Prewarm);
        if (e.Seed != d.Seed)
        {
            node.SetAttribute("seed", e.Seed.ToString(CultureInfo.InvariantCulture));
        }

        Child(node, "Spawn", spawn =>
        {
            Put(spawn, "rate", e.Rate, d.Rate);
            Put(spawn, "rateOverDistance", e.RateOverDistance, d.RateOverDistance);
            foreach (BurstDesc burst in e.Bursts)
            {
                var b = new XmlNode("Burst");
                var bd = new BurstDesc();
                Put(b, "time", burst.Time, bd.Time);
                Put(b, "count", burst.Count, bd.Count);
                Put(b, "cycles", burst.Cycles, bd.Cycles);
                Put(b, "interval", burst.Interval, bd.Interval);
                spawn.Children.Add(b);
            }
        });
        Child(node, "Shape", shape =>
        {
            if (e.ShapeKind != d.ShapeKind)
            {
                shape.SetAttribute("kind", e.ShapeKind.ToString().ToLowerInvariant());
            }

            Put(shape, "radius", e.ShapeRadius, d.ShapeRadius);
            PutAngle(shape, "angle", e.ShapeAngle, d.ShapeAngle);
            PutVector(shape, "size", e.ShapeSize, d.ShapeSize);
            Put(shape, "surface", e.ShapeSurface, d.ShapeSurface);
            PutAngle(shape, "arc", e.ShapeArc, d.ShapeArc);
        });
        Child(node, "Lifetime", n =>
        {
            Put(n, "min", e.LifetimeMin, d.LifetimeMin);
            Put(n, "max", e.LifetimeMax, d.LifetimeMax);
        });
        Child(node, "Speed", n =>
        {
            Put(n, "min", e.SpeedMin, d.SpeedMin);
            Put(n, "max", e.SpeedMax, d.SpeedMax);
            Put(n, "inheritVelocity", e.InheritVelocity, d.InheritVelocity);
        });
        Child(node, "Size", n =>
        {
            Put(n, "min", e.SizeMin, d.SizeMin);
            Put(n, "max", e.SizeMax, d.SizeMax);
        });
        Child(node, "Rotation", n =>
        {
            PutAngle(n, "min", e.RotationMin, d.RotationMin);
            PutAngle(n, "max", e.RotationMax, d.RotationMax);
            PutAngle(n, "spinMin", e.SpinMin, d.SpinMin);
            PutAngle(n, "spinMax", e.SpinMax, d.SpinMax);
        });
        Child(node, "Forces", n =>
        {
            PutVector(n, "gravity", e.Gravity, d.Gravity);
            Put(n, "drag", e.Drag, d.Drag);
            Put(n, "noise", e.Noise, d.Noise);
            Put(n, "noiseFrequency", e.NoiseFrequency, d.NoiseFrequency);
            Put(n, "noiseScroll", e.NoiseScroll, d.NoiseScroll);
        });
        Child(node, "Collision", n =>
        {
            if (e.Collision != d.Collision)
            {
                n.SetAttribute("kind", "depth");
            }

            Put(n, "bounce", e.Bounce, d.Bounce);
            Put(n, "friction", e.Friction, d.Friction);
            Put(n, "lifetimeLoss", e.LifetimeLoss, d.LifetimeLoss);
            Put(n, "radiusScale", e.RadiusScale, d.RadiusScale);
        });
        Child(node, "Color", n =>
        {
            if (e.Color != d.Color)
            {
                n.SetAttribute("value", $"{Text(e.Color.X)} {Text(e.Color.Y)} {Text(e.Color.Z)} {Text(e.Color.W)}");
            }

            Put(n, "intensity", e.Intensity, d.Intensity);
        });
        if (e.ColorOverLife.Count > 0)
        {
            var gradient = new XmlNode("ColorOverLife");
            foreach (ColorStop stop in e.ColorOverLife)
            {
                var s = new XmlNode("Stop");
                s.SetAttribute("t", Text(stop.T));
                s.SetAttribute("color", $"{Text(stop.Color.X)} {Text(stop.Color.Y)} {Text(stop.Color.Z)} {Text(stop.Color.W)}");
                gradient.Children.Add(s);
            }

            node.Children.Add(gradient);
        }

        PutCurve(node, "SizeOverLife", e.SizeOverLife, e.SizeOverLifeCurve);
        PutCurve(node, "SpeedOverLife", e.SpeedOverLife, e.SpeedOverLifeCurve);
        Child(node, "Render", n =>
        {
            if (e.Blend != d.Blend)
            {
                n.SetAttribute("blend", e.Blend.ToString().ToLowerInvariant());
            }

            if (!e.Texture.IsEmpty)
            {
                n.SetAttribute("texture", e.Texture.ToString());
            }

            if (e.FlipbookColumns != d.FlipbookColumns || e.FlipbookRows != d.FlipbookRows)
            {
                n.SetAttribute("flipbook", $"{e.FlipbookColumns.ToString(CultureInfo.InvariantCulture)} {e.FlipbookRows.ToString(CultureInfo.InvariantCulture)}");
            }

            Put(n, "fps", e.FramesPerSecond, d.FramesPerSecond);
            Put(n, "frameOverLife", e.FrameOverLife, d.FrameOverLife);
            Put(n, "randomFrame", e.RandomFrame, d.RandomFrame);
            if (e.Facing != d.Facing)
            {
                n.SetAttribute("facing", e.Facing.ToString().ToLowerInvariant());
            }

            Put(n, "stretch", e.Stretch, d.Stretch);
            Put(n, "softness", e.Softness, d.Softness);
            Put(n, "lit", e.Lit, d.Lit);
            if (e.Sort != d.Sort)
            {
                n.SetAttribute("sort", "depth");
            }
        });
        return node;
    }

    // An element is written when one of its attributes differs from the default, or it has children.
    private static void Child(XmlNode parent, string name, Action<XmlNode> fill)
    {
        var child = new XmlNode(name);
        fill(child);
        if (child.Attributes.Count > 0 || child.Children.Count > 0)
        {
            parent.Children.Add(child);
        }
    }

    private static void PutCurve(XmlNode parent, string name, Curve curve, AssetRef reference)
    {
        var node = new XmlNode(name);
        if (!reference.IsEmpty)
        {
            node.SetAttribute("curve", reference.ToString());
        }
        else if (!(curve.Keys.Count == 1 && curve.Keys[0] == new CurveKey(0f, 1f) && curve.PreWrap == CurveWrap.Clamp && curve.PostWrap == CurveWrap.Clamp))
        {
            CurveAsset.WriteKeys(curve, node);
        }
        else
        {
            return;
        }

        parent.Children.Add(node);
    }

    private static void Put(XmlNode node, string name, float value, float fallback)
    {
        if (value != fallback)
        {
            node.SetAttribute(name, Text(value));
        }
    }

    private static void Put(XmlNode node, string name, int value, int fallback)
    {
        if (value != fallback)
        {
            node.SetAttribute(name, value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void Put(XmlNode node, string name, bool value, bool fallback)
    {
        if (value != fallback)
        {
            node.SetAttribute(name, value ? "true" : "false");
        }
    }

    private static void PutVector(XmlNode node, string name, Vector3 value, Vector3 fallback)
    {
        if (value != fallback)
        {
            node.SetAttribute(name, $"{Text(value.X)} {Text(value.Y)} {Text(value.Z)}");
        }
    }

    // An angle is held in radians and written in degrees: the shortest text that reads back as the same number of radians.
    private static void PutAngle(XmlNode node, string name, float radians, float fallback)
    {
        if (radians == fallback)
        {
            return;
        }

        float degrees = Degrees(radians);
        string text = Text(degrees);
        if (Radians(float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)) != radians)
        {
            text = ((double)radians * 180.0 / Math.PI).ToString("G9", CultureInfo.InvariantCulture);
        }

        node.SetAttribute(name, text);
    }

    private static string Text(float value) => value.ToString("R", CultureInfo.InvariantCulture);
}
