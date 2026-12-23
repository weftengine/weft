using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.Effects;
using Weft.Content.FileSystem;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Xunit;

namespace Weft.Content.Tests;

public sealed class EffectAssetTests
{
    private sealed class Sink : ILogSink
    {
        public List<string> Warnings { get; } = [];

        public void Write(in LogEntry entry)
        {
            if (entry.Level == LogLevel.Warning && entry.Category == "Effects")
            {
                lock (Warnings)
                {
                    Warnings.Add(entry.Message);
                }
            }
        }
    }

    // Warnings of the file named origin, while the action parses it (other tests' warnings are told apart by their file's name).
    private static List<string> WarningsOf(string origin, Action action)
    {
        var sink = new Sink();
        Log.AddSink(sink);
        try
        {
            action();
        }
        finally
        {
            Log.RemoveSink(sink);
        }

        return [.. sink.Warnings.Where(w => w.StartsWith(origin, StringComparison.Ordinal))];
    }

    private static string Origin(string name) => $"{name}-{Guid.NewGuid():N}.wfx";

    private static EffectAsset Parse(string text, string origin = "e.wfx") => EffectAsset.Parse(text, origin);

    private static EmitterDesc One(string emitterXml) => Assert.Single(Parse($"<Effect>{emitterXml}</Effect>").Emitters);

    private static string Refusal(string text) => Assert.ThrowsAny<ContentException>(() => Parse(text, "bad.wfx")).Message;

    private static SchemaSet Schema()
    {
        using Stream stream = typeof(AssetFormats).Assembly.GetManifestResourceStream(AssetFormats.Effect.SchemaResource!) ?? throw new InvalidOperationException("The schema is not embedded.");
        using var reader = new StreamReader(stream);
        var set = new SchemaSet();
        set.LoadText(reader.ReadToEnd(), "effect.xsd");
        return set;
    }

    // Every attribute and element of the format, set to something that is not the default.
    private const string Everything = """
        <Effect version="1" uid="uid://4k2m9x7q1w3ze">
          <Emitter name="Sparks" capacity="512" space="local" duration="2.5" loop="false" delay="0.5" prewarm="true" seed="42">
            <Spawn rate="30" rateOverDistance="4">
              <Burst time="0.25" count="40" cycles="3" interval="0.5"/>
              <Burst count="5"/>
            </Spawn>
            <Shape kind="cone" radius="0.75" angle="35" size="2 3 4" surface="true" arc="180"/>
            <Lifetime min="0.5" max="1.5"/>
            <Speed min="2" max="6" inheritVelocity="0.5"/>
            <Size min="0.05" max="0.2"/>
            <Rotation min="-10" max="20" spinMin="-90" spinMax="90"/>
            <Forces gravity="0 -9.8 0" drag="0.25" noise="3" noiseFrequency="2" noiseScroll="0.5"/>
            <Collision kind="depth" bounce="0.6" friction="0.1" lifetimeLoss="0.2" radiusScale="1.5"/>
            <Color value="1 0.5 0.25 0.75" intensity="4"/>
            <ColorOverLife>
              <Stop t="1" color="1 0 0 0"/>
              <Stop t="0" color="1 1 1"/>
              <Stop t="0.5" color="1 1 0 1"/>
            </ColorOverLife>
            <SizeOverLife>
              <Key time="0" value="0.5"/>
              <Key time="1" value="2" in="1" out="-1" interpolation="cubic"/>
            </SizeOverLife>
            <SpeedOverLife curve="res://curves/slow.wcur"/>
            <Render blend="premultiplied" texture="res://fx/spark.png" flipbook="4 2" fps="12" frameOverLife="true" randomFrame="true" facing="velocity" stretch="0.1" softness="0.5" lit="true" sort="depth"/>
          </Emitter>
          <Emitter name="Glow" capacity="8"/>
        </Effect>
        """;

    private static float Rad(float degrees) => (float)(degrees * Math.PI / 180.0);

    // ---- The format ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ItIsAnAuthoredFormatInTheTableWithItsSchemaEmbedded()
    {
        AssetFormat format = AssetFormats.Effect;

        Assert.Same(format, AssetFormats.FindExtension(EffectAsset.Extension));
        Assert.Same(format, AssetFormats.Find("res://fx/fire.WFX"));
        Assert.Equal(AssetFormKind.Authored, format.Kind);
        Assert.Equal("Effect", format.RootElement);
        Assert.Equal(1, format.Version);
        Assert.Equal("effect", format.AssetType);
        Assert.Equal("Particle effect", format.Label);
        Assert.Equal(CookRule.Xml, format.Cook);
        Assert.True(AuthoredAssets.IsAuthored("res://fx/fire.wfx"));
        Assert.NotNull(typeof(AssetFormats).Assembly.GetManifestResourceStream(format.SchemaResource!));
        Assert.True(Schema().HasElement("Effect"));
    }

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AnEmitterWithNothingInItHasTheDefaultsOfTheFormat()
    {
        EffectAsset asset = Parse("<Effect><Emitter/></Effect>");
        EmitterDesc e = Assert.Single(asset.Emitters);

        Assert.Equal(AssetUid.None, asset.Uid);
        Assert.Equal(1, asset.Version);
        Assert.Equal("", e.Name);
        Assert.Equal(256, e.Capacity);
        Assert.Equal(EmitterSpace.World, e.Space);
        Assert.Equal(1f, e.Duration);
        Assert.True(e.Loop);
        Assert.Equal(0f, e.Delay);
        Assert.False(e.Prewarm);
        Assert.Equal(0u, e.Seed);
        Assert.Equal(10f, e.Rate);
        Assert.Equal(0f, e.RateOverDistance);
        Assert.Empty(e.Bursts);
        Assert.Equal(EmitterShapeKind.Point, e.ShapeKind);
        Assert.Equal(0.5f, e.ShapeRadius);
        Assert.Equal(Rad(25), e.ShapeAngle);
        Assert.Equal(Vector3.One, e.ShapeSize);
        Assert.False(e.ShapeSurface);
        Assert.Equal(Rad(360), e.ShapeArc);
        Assert.Equal((1f, 1f), (e.LifetimeMin, e.LifetimeMax));
        Assert.Equal((1f, 1f), (e.SpeedMin, e.SpeedMax));
        Assert.Equal((0.1f, 0.1f), (e.SizeMin, e.SizeMax));
        Assert.Equal((0f, 0f, 0f, 0f), (e.RotationMin, e.RotationMax, e.SpinMin, e.SpinMax));
        Assert.Equal(0f, e.InheritVelocity);
        Assert.Equal(Vector3.Zero, e.Gravity);
        Assert.Equal(0f, e.Drag);
        Assert.Equal(0f, e.Noise);
        Assert.Equal(1f, e.NoiseFrequency);
        Assert.Equal(0f, e.NoiseScroll);
        Assert.Equal(ParticleCollisionKind.None, e.Collision);
        Assert.Equal(0.5f, e.Bounce);
        Assert.Equal(0f, e.Friction);
        Assert.Equal(0f, e.LifetimeLoss);
        Assert.Equal(1f, e.RadiusScale);
        Assert.Equal(Vector4.One, e.Color);
        Assert.Equal(1f, e.Intensity);
        Assert.Empty(e.ColorOverLife);
        Assert.Equal(1f, e.SizeOverLife.Evaluate(0.3f));
        Assert.Equal(1f, e.SpeedOverLife.Evaluate(0.9f));
        Assert.True(e.SizeOverLifeCurve.IsEmpty);
        Assert.True(e.SpeedOverLifeCurve.IsEmpty);
        Assert.Equal(ParticleBlend.Additive, e.Blend);
        Assert.True(e.Texture.IsEmpty);
        Assert.Equal((1, 1), (e.FlipbookColumns, e.FlipbookRows));
        Assert.Equal(0f, e.FramesPerSecond);
        Assert.False(e.FrameOverLife);
        Assert.False(e.RandomFrame);
        Assert.Equal(ParticleFacing.Camera, e.Facing);
        Assert.Equal(0f, e.Stretch);
        Assert.Equal(0.1f, e.Softness);
        Assert.False(e.Lit);
        Assert.Equal(ParticleSort.None, e.Sort);
        Assert.Equal(1f, e.LongestLifetime);
        Assert.Equal(0f, e.PrewarmSpan);
    }

    [Fact]
    public void EveryAttributeAndElementIsRead()
    {
        EffectAsset asset = Parse(Everything);

        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), asset.Uid);
        Assert.Equal(2, asset.Emitters.Count);
        EmitterDesc e = asset.Emitters[0];
        Assert.Equal("Sparks", e.Name);
        Assert.Equal(512, e.Capacity);
        Assert.Equal(EmitterSpace.Local, e.Space);
        Assert.Equal(2.5f, e.Duration);
        Assert.False(e.Loop);
        Assert.Equal(0.5f, e.Delay);
        Assert.True(e.Prewarm);
        Assert.Equal(42u, e.Seed);
        Assert.Equal(30f, e.Rate);
        Assert.Equal(4f, e.RateOverDistance);
        Assert.Equal([new BurstDesc(0.25f, 40, 3, 0.5f), new BurstDesc(0f, 5, 1, 0.1f)], e.Bursts);
        Assert.Equal(EmitterShapeKind.Cone, e.ShapeKind);
        Assert.Equal(0.75f, e.ShapeRadius);
        Assert.Equal(Rad(35), e.ShapeAngle);
        Assert.Equal(new Vector3(2, 3, 4), e.ShapeSize);
        Assert.True(e.ShapeSurface);
        Assert.Equal(Rad(180), e.ShapeArc);
        Assert.Equal((0.5f, 1.5f), (e.LifetimeMin, e.LifetimeMax));
        Assert.Equal((2f, 6f), (e.SpeedMin, e.SpeedMax));
        Assert.Equal(0.5f, e.InheritVelocity);
        Assert.Equal((0.05f, 0.2f), (e.SizeMin, e.SizeMax));
        Assert.Equal((Rad(-10), Rad(20), Rad(-90), Rad(90)), (e.RotationMin, e.RotationMax, e.SpinMin, e.SpinMax));
        Assert.Equal(new Vector3(0, -9.8f, 0), e.Gravity);
        Assert.Equal((0.25f, 3f, 2f, 0.5f), (e.Drag, e.Noise, e.NoiseFrequency, e.NoiseScroll));
        Assert.Equal(ParticleCollisionKind.Depth, e.Collision);
        Assert.Equal((0.6f, 0.1f, 0.2f, 1.5f), (e.Bounce, e.Friction, e.LifetimeLoss, e.RadiusScale));
        Assert.Equal(new Vector4(1, 0.5f, 0.25f, 0.75f), e.Color);
        Assert.Equal(4f, e.Intensity);
        Assert.Equal([new ColorStop(0, Vector4.One), new ColorStop(0.5f, new Vector4(1, 1, 0, 1)), new ColorStop(1, new Vector4(1, 0, 0, 0))], e.ColorOverLife); // sorted, and a colour without alpha is opaque
        Assert.Equal([new CurveKey(0, 0.5f), new CurveKey(1, 2, 1, -1, CurveInterpolation.Cubic)], e.SizeOverLife.Keys);
        Assert.True(e.SizeOverLifeCurve.IsEmpty);
        Assert.Equal("res://curves/slow.wcur", e.SpeedOverLifeCurve.Path);
        Assert.Equal(1f, e.SpeedOverLife.Evaluate(0.5f)); // not read here: the library resolves it
        Assert.Equal(ParticleBlend.Premultiplied, e.Blend);
        Assert.Equal("res://fx/spark.png", e.Texture.Path);
        Assert.Equal((4, 2), (e.FlipbookColumns, e.FlipbookRows));
        Assert.Equal(12f, e.FramesPerSecond);
        Assert.True(e.FrameOverLife);
        Assert.True(e.RandomFrame);
        Assert.Equal(ParticleFacing.Velocity, e.Facing);
        Assert.Equal(0.1f, e.Stretch);
        Assert.Equal(0.5f, e.Softness);
        Assert.True(e.Lit);
        Assert.Equal(ParticleSort.Depth, e.Sort);
        Assert.Equal(1.5f, e.LongestLifetime);
        Assert.Equal(0f, e.PrewarmSpan);                                              // a prewarm needs a loop: this one does not

        Assert.Equal("Glow", asset.Emitters[1].Name);
        Assert.Equal(8, asset.Emitters[1].Capacity);
        Assert.Equal(1.5f, asset.LongestLifetime);
    }

    [Fact]
    public void ALoopingEmitterThatPrewarmsHasASpanOfItsDurationOrItsLongestLifeIfShorter()
    {
        Assert.Equal(1f, One("<Emitter prewarm=\"true\"/>").PrewarmSpan);
        Assert.Equal(0.5f, One("<Emitter prewarm=\"true\"><Lifetime max=\"0.5\" min=\"0.2\"/></Emitter>").PrewarmSpan);
        Assert.Equal(2f, One("<Emitter prewarm=\"true\" duration=\"2\"><Lifetime min=\"3\" max=\"4\"/></Emitter>").PrewarmSpan);
        Assert.Equal(0f, One("<Emitter prewarm=\"true\" loop=\"false\"/>").PrewarmSpan);
    }

    [Fact]
    public void TheListsOfWhatAnEffectNamesAreEachOnceInOrder()
    {
        EffectAsset asset = Parse("""
            <Effect>
              <Emitter><SizeOverLife curve="res://c/a.wcur"/><Render texture="res://t/x.png"/></Emitter>
              <Emitter><SpeedOverLife curve="res://c/a.wcur"/><SizeOverLife curve="res://c/b.wcur"/><Render texture="res://t/x.png|uid://4k2m9x7q1w3ze"/></Emitter>
              <Emitter><Render texture="uid://4k2m9x7q1w3zf"/></Emitter>
            </Effect>
            """);

        Assert.Equal(["res://c/a.wcur", "res://c/b.wcur"], asset.CurveRefs.Select(r => r.Path));
        Assert.Equal(["res://t/x.png", "res://t/x.png|uid://4k2m9x7q1w3ze", "uid://4k2m9x7q1w3zf"], asset.TextureRefs.Select(r => r.ToString()));
        Assert.Empty(Parse("<Effect><Emitter/></Effect>").TextureRefs);
        Assert.Empty(Parse("<Effect><Emitter/></Effect>").CurveRefs);
    }

    [Fact]
    public void CurvesAreReadLikeACurveFilesAre()
    {
        const string Keys = "<Key time=\"0\" value=\"0\" out=\"2\" interpolation=\"cubic\"/><Key time=\"0.5\" value=\"1\" interpolation=\"cubic\"/><Key time=\"1\" value=\"0\"/>";
        EmitterDesc e = One($"<Emitter><SizeOverLife>{Keys}</SizeOverLife></Emitter>");
        CurveAsset file = CurveAsset.Parse($"<Curve>{Keys}</Curve>", "c.wcur");

        Assert.Equal(file.Curve.Keys, e.SizeOverLife.Keys);
        Assert.Equal(file.Curve.Evaluate(0.25), e.SizeOverLife.Evaluate(0.25));

        Assert.Contains("not after the key before it", Refusal($"<Effect><Emitter><SizeOverLife><Key time=\"0.5\" value=\"1\"/><Key time=\"0.5\" value=\"2\"/></SizeOverLife></Emitter></Effect>"));
        Assert.Contains("takes one or the other", Refusal("<Effect><Emitter><SpeedOverLife curve=\"res://a.wcur\"><Key time=\"0\" value=\"1\"/></SpeedOverLife></Emitter></Effect>"));
    }

    [Fact]
    public void ResolveGivesTheEmittersTheCurvesOfTheFilesTheyName()
    {
        EffectAsset asset = Parse("<Effect><Emitter><SizeOverLife curve=\"res://c/a.wcur\"/><SpeedOverLife curve=\"res://c/missing.wcur\"/></Emitter><Emitter/></Effect>");
        var loaded = new List<string>();

        EffectAsset resolved = asset.Resolve(reference =>
        {
            loaded.Add(reference.Path);
            return reference.Path.EndsWith("a.wcur", StringComparison.Ordinal) ? Curve.Line(0, 2) : null;
        });

        Assert.Equal(["res://c/a.wcur", "res://c/missing.wcur"], loaded);
        Assert.Equal(1f, resolved.Emitters[0].SizeOverLife.Evaluate(0.5f));
        Assert.Equal(1f, resolved.Emitters[0].SpeedOverLife.Evaluate(0.5f)); // a curve that did not load stays constant 1
        Assert.Equal("res://c/a.wcur", resolved.Emitters[0].SizeOverLifeCurve.Path);      // and the reference stays
        Assert.Equal(asset.Uid, resolved.Uid);
        Assert.Equal(2, resolved.Emitters.Count);
        Assert.Same(asset.Emitters[1], resolved.Emitters[1]);                              // an emitter with nothing to resolve is the same one
        EffectAsset plain = Parse("<Effect><Emitter/></Effect>");
        Assert.Same(plain, plain.Resolve(_ => throw new InvalidOperationException()));                 // nothing to resolve: nothing is read
    }

    // ---- Out of range values ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void AValueOutOfItsRangeIsBroughtIntoItWithOneWarningForTheFileAndAttribute()
    {
        string origin = Origin("clamps");
        const string Emitter = """
            <Emitter capacity="100000" duration="0" delay="-3">
              <Spawn rate="-1" rateOverDistance="1e9"><Burst time="-1" count="1000000" cycles="-2" interval="0"/></Spawn>
              <Shape radius="-1" angle="120" size="-1 2 -3" arc="500"/>
              <Lifetime min="0" max="9000"/>
              <Speed min="-5000" max="5000" inheritVelocity="2"/>
              <Size min="-1" max="5000"/>
              <Forces drag="-1" noise="5000" noiseFrequency="0"/>
              <Collision bounce="2" friction="-1" lifetimeLoss="3" radiusScale="20"/>
              <Color value="-1 2 3 7" intensity="-2"/>
              <ColorOverLife><Stop t="-1" color="1 1 1 1"/><Stop t="3" color="1 1 1 -1"/></ColorOverLife>
              <Render flipbook="0 100" fps="-1" stretch="500" softness="-1"/>
            </Emitter>
            """;
        EffectAsset asset = null!;
        List<string> warnings = WarningsOf(origin, () => asset = EffectAsset.Parse($"<Effect>{Emitter}{Emitter}</Effect>", origin));

        foreach (EmitterDesc e in asset.Emitters)
        {
            Assert.Equal(65536, e.Capacity);
            Assert.Equal(0.01f, e.Duration);
            Assert.Equal(0f, e.Delay);
            Assert.Equal(0f, e.Rate);
            Assert.Equal(100000f, e.RateOverDistance);
            BurstDesc burst = Assert.Single(e.Bursts);
            Assert.Equal((0f, 65536, 0, 0.01f), (burst.Time, burst.Count, burst.Cycles, burst.Interval));
            Assert.Equal(0f, e.ShapeRadius);
            Assert.Equal(Rad(90), e.ShapeAngle);
            Assert.Equal(new Vector3(0, 2, 0), e.ShapeSize);
            Assert.Equal(Rad(360), e.ShapeArc);
            Assert.Equal((0.01f, 600f), (e.LifetimeMin, e.LifetimeMax));
            Assert.Equal((-1000f, 1000f), (e.SpeedMin, e.SpeedMax));
            Assert.Equal(1f, e.InheritVelocity);
            Assert.Equal((0f, 1000f), (e.SizeMin, e.SizeMax));
            Assert.Equal((0f, 1000f, 0.001f), (e.Drag, e.Noise, e.NoiseFrequency));
            Assert.Equal((1f, 0f, 1f, 10f), (e.Bounce, e.Friction, e.LifetimeLoss, e.RadiusScale));
            Assert.Equal(new Vector4(0, 2, 3, 1), e.Color);
            Assert.Equal(0f, e.Intensity);
            Assert.Equal([new ColorStop(0, Vector4.One), new ColorStop(1, new Vector4(1, 1, 1, 0))], e.ColorOverLife);
            Assert.Equal((1, 64), (e.FlipbookColumns, e.FlipbookRows));
            Assert.Equal((0f, 100f, 0f), (e.FramesPerSecond, e.Stretch, e.Softness));
        }

        // One warning for each attribute of the file, though two emitters say the same wrong thing.
        string[] expected =
        [
            "Emitter capacity", "Emitter duration", "Emitter delay", "Spawn rate", "Spawn rateOverDistance", "Burst time", "Burst count", "Burst cycles", "Burst interval", "Shape radius", "Shape angle",
            "Shape size", "Shape arc", "Lifetime min", "Lifetime max", "Speed min", "Speed max", "Speed inheritVelocity", "Size min", "Size max", "Forces drag", "Forces noise", "Forces noiseFrequency",
            "Collision bounce", "Collision friction", "Collision lifetimeLoss", "Collision radiusScale", "Color value", "Color intensity", "Stop t", "Stop color", "Render flipbook", "Render fps",
            "Render stretch", "Render softness",
        ];
        Assert.Equal(expected.Length, warnings.Count);
        foreach (string text in expected)
        {
            Assert.Single(warnings, w => w.Contains(text + " is ", StringComparison.Ordinal));
        }

        Assert.All(warnings, w => Assert.Contains("(line ", w, StringComparison.Ordinal));
    }

    [Fact]
    public void AReversedRangeIsSwappedWithOneWarning()
    {
        string origin = Origin("swap");
        EffectAsset asset = null!;
        List<string> warnings = WarningsOf(origin, () => asset = EffectAsset.Parse("""
            <Effect>
              <Emitter>
                <Lifetime min="3" max="1"/>
                <Speed min="5" max="2"/>
                <Size min="0.5" max="0.1"/>
                <Rotation min="90" max="10" spinMin="30" spinMax="-30"/>
              </Emitter>
              <Emitter><Lifetime min="3" max="1"/></Emitter>
            </Effect>
            """, origin));

        EmitterDesc e = asset.Emitters[0];
        Assert.Equal((1f, 3f), (e.LifetimeMin, e.LifetimeMax));
        Assert.Equal((2f, 5f), (e.SpeedMin, e.SpeedMax));
        Assert.Equal((0.1f, 0.5f), (e.SizeMin, e.SizeMax));
        Assert.Equal((Rad(10), Rad(90)), (e.RotationMin, e.RotationMax));
        Assert.Equal((Rad(-30), Rad(30)), (e.SpinMin, e.SpinMax));
        Assert.Equal((1f, 3f), (asset.Emitters[1].LifetimeMin, asset.Emitters[1].LifetimeMax));
        Assert.Equal(5, warnings.Count);                                             // the lifetime of the second emitter says nothing more
        Assert.All(warnings, w => Assert.Contains("swapped", w, StringComparison.Ordinal));
    }

    [Fact]
    public void AValueInItsRangeGivesNoWarning()
    {
        string origin = Origin("quiet");
        List<string> warnings = WarningsOf(origin, () => EffectAsset.Parse(Everything, origin));

        Assert.Empty(warnings);
    }

    // ---- Refusals -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AStructuralErrorThrowsWithTheOriginAndTheLine()
    {
        Assert.Contains("bad.wfx", Refusal("<Other/>"));
        Assert.Contains("not a particle effect", Refusal("<Other/>"));
        Assert.Contains("bad.wfx", Refusal("<Effect/>"));                                                    // no emitter
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter capacity=\"many\"/></Effect>"));                  // not a number
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Lifetime min=\"NaN\"/></Emitter></Effect>"));
        Assert.Contains("too large", Refusal("<Effect><Emitter><Lifetime min=\"1e39\"/></Emitter></Effect>"));
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter space=\"orbit\"/></Effect>"));                    // not a choice
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Shape kind=\"torus\"/></Emitter></Effect>"));
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter wobble=\"1\"/></Effect>"));                       // not an attribute
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Wobble/></Emitter></Effect>"));                  // not an element
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Shape size=\"1 2\"/></Emitter></Effect>"));      // two numbers for three
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Color value=\"1 1\"/></Emitter></Effect>"));
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter><Render flipbook=\"2\"/></Emitter></Effect>"));
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter loop=\"maybe\"/></Effect>"));
        Assert.Contains("not an asset reference", Refusal("<Effect><Emitter><Render texture=\"a|b\"/></Emitter></Effect>"));
        Assert.Contains("version 2", Refusal("<Effect version=\"2\"><Emitter/></Effect>"));
        Assert.Contains("bad.wfx", Refusal("<Effect><Emitter"));                                              // not well-formed
    }

    [Fact]
    public void MoreThanTheMostEmittersBurstsStopsOrKeysThrow()
    {
        string emitters(int n) => $"<Effect>{string.Concat(Enumerable.Repeat("<Emitter/>", n))}</Effect>";
        Assert.Equal(16, Parse(emitters(16)).Emitters.Count);
        Assert.Contains("bad.wfx", Refusal(emitters(17)));

        string bursts(int n) => $"<Effect><Emitter><Spawn>{string.Concat(Enumerable.Repeat("<Burst/>", n))}</Spawn></Emitter></Effect>";
        Assert.Equal(16, One($"<Emitter><Spawn>{string.Concat(Enumerable.Repeat("<Burst/>", 16))}</Spawn></Emitter>").Bursts.Count);
        Assert.Contains("bad.wfx", Refusal(bursts(17)));

        string stops(int n) => $"<Effect><Emitter><ColorOverLife>{string.Concat(Enumerable.Repeat("<Stop t=\"0\" color=\"1 1 1\"/>", n))}</ColorOverLife></Emitter></Effect>";
        Assert.Equal(16, Parse(stops(16)).Emitters[0].ColorOverLife.Count);
        Assert.Contains("bad.wfx", Refusal(stops(17)));

        string keys(int n) => $"<Effect><Emitter><SizeOverLife>{string.Concat(Enumerable.Range(0, n).Select(i => $"<Key time=\"{i}\" value=\"1\"/>"))}</SizeOverLife></Emitter></Effect>";
        Assert.Equal(Curve.MaxKeys, Parse(keys(Curve.MaxKeys)).Emitters[0].SizeOverLife.Keys.Count);
        Assert.Contains("bad.wfx", Refusal(keys(Curve.MaxKeys + 1)));
    }

    [Fact]
    public void ADocumentOverTheLimitOfBytesIsRefused()
    {
        string big = "<Effect><Emitter/>" + new string(' ', EffectAsset.MaxBytes) + "</Effect>";

        Assert.Contains("larger than", Refusal(big));
        Assert.Contains("larger than", Assert.Throws<ContentException>(() => EffectAsset.Parse(Encoding.UTF8.GetBytes(big), "big.wfx")).Message);
    }

    // ---- Reading and writing the bytes ---------------------------------------------------------------------------------------------

    [Fact]
    public void WhatIsWrittenReadsBackAsTheSameEffect()
    {
        EffectAsset original = Parse(Everything);
        string text = original.ToXml();
        EffectAsset again = Parse(text);

        Assert.Equal(text, again.ToXml());
        Assert.Equal(original.Uid, again.Uid);
        Assert.Equal(original.Emitters.Count, again.Emitters.Count);
        for (int i = 0; i < original.Emitters.Count; i++)
        {
            EmitterDesc a = original.Emitters[i];
            EmitterDesc b = again.Emitters[i];
            Assert.Equal(a with { SizeOverLife = b.SizeOverLife, SpeedOverLife = b.SpeedOverLife, Bursts = b.Bursts, ColorOverLife = b.ColorOverLife }, b);
            Assert.Equal(a.Bursts, b.Bursts);
            Assert.Equal(a.ColorOverLife, b.ColorOverLife);
            Assert.Equal(a.SizeOverLife.Keys, b.SizeOverLife.Keys);
        }

        // What is left out is the default.
        Assert.Equal("<Effect version=\"1\">\n  <Emitter/>\n</Effect>\n", Parse("<Effect><Emitter/></Effect>").ToXml());
        Assert.DoesNotContain("<Shape", Parse("<Effect><Emitter><Shape radius=\"0.5\"/></Emitter></Effect>").ToXml(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAngleInDegreesSurvivesBeingWrittenAndReadAgain()
    {
        foreach (float degrees in new[] { 1f, 7.3f, 12.34567f, 33.3333f, 45f, 89.99f, 123.456f, 179.9f, 359f })
        {
            string text = $"<Effect><Emitter><Shape angle=\"{Math.Min(degrees, 90f).ToString(System.Globalization.CultureInfo.InvariantCulture)}\" arc=\"{degrees.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"/><Rotation min=\"{degrees.ToString(System.Globalization.CultureInfo.InvariantCulture)}\" max=\"400\"/></Emitter></Effect>";
            EmitterDesc first = Parse(text).Emitters[0];
            EmitterDesc second = Parse(Parse(text).ToXml()).Emitters[0];

            Assert.Equal((first.ShapeAngle, first.ShapeArc, first.RotationMin, first.RotationMax), (second.ShapeAngle, second.ShapeArc, second.RotationMin, second.RotationMax));
        }
    }

    [Fact]
    public void TextACookedFileAndATextWithAByteOrderMarkAllRead()
    {
        byte[] text = Encoding.UTF8.GetBytes(Everything);
        byte[] withMark = [.. Encoding.UTF8.GetPreamble(), .. text];
        byte[] cooked = XmlBinary.Write(XmlFile.Read(text, "e.wfx"));

        string expected = Parse(Everything).ToXml();
        Assert.Equal(expected, EffectAsset.Parse(text, "e.wfx").ToXml());
        Assert.Equal(expected, EffectAsset.Parse(withMark, "e.wfx").ToXml());
        Assert.Equal(expected, EffectAsset.Parse(cooked, "e.wfx").ToXml());
        Assert.Equal(AssetUid.Parse("uid://4k2m9x7q1w3ze"), EffectAsset.Parse(cooked, "e.wfx").Uid);
    }

    [Fact]
    public void ItLoadsFromTheFileSystem()
    {
        string folder = Directory.CreateTempSubdirectory("weft-effect").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "fire.wfx"), Everything);
            var files = new VirtualFileSystem();
            files.Mount("res://", new DirectorySource(folder, writable: false));
            EffectAsset asset = EffectAsset.Load(files, "res://fire.wfx");
            Assert.Equal("Sparks", asset.Emitters[0].Name);
            Assert.Throws<FileNotFoundException>(() => EffectAsset.Load(files, "res://nothing.wfx"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- The schema ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSchemaAcceptsWhatTheEngineWritesAndTheDocumentsOfTheManual()
    {
        SchemaSet schema = Schema();
        string[] documents =
        [
            Everything,
            "<Effect><Emitter/></Effect>",
            EffectAsset.Starter(AssetUid.New()).ToXml(),
            Parse(Everything).ToXml(),
            "<Effect version=\"1\"><Emitter><Color value=\"1 1 1\"/><Shape size=\"1 2 3\"/></Emitter></Effect>",
        ];
        foreach (string document in documents)
        {
            AuthoredDocument read = AuthoredDocument.Read(Encoding.UTF8.GetBytes(document), AssetFormats.Effect, "e.wfx", schema);
            Assert.True(read.Version is 0 or 1);
        }

        Assert.NotNull(schema.DocumentationOf("Effect"));
    }

    [Fact]
    public void TheSchemaRefusesWhatTheReaderRefuses()
    {
        SchemaSet schema = Schema();
        foreach (string document in new[] { "<Effect/>", "<Effect><Emitter wobble=\"1\"/></Effect>", "<Effect><Emitter space=\"x\"/></Effect>", "<Effect><Emitter><Shape size=\"1 2\"/></Emitter></Effect>", "<Effect><Emitter capacity=\"1.5\"/></Effect>" })
        {
            Assert.Throws<FormatException>(() => AuthoredDocument.Read(Encoding.UTF8.GetBytes(document), AssetFormats.Effect, "e.wfx", schema));
        }
    }

    [Fact]
    public void TheStarterIsAPleasantLoopingPuffThatReadsBack()
    {
        AssetUid uid = AssetUid.New();
        EffectAsset starter = EffectAsset.Starter(uid);
        EffectAsset read = Parse(starter.ToXml());

        Assert.Equal(uid, read.Uid);
        EmitterDesc e = Assert.Single(read.Emitters);
        Assert.True(e.Loop);
        Assert.Equal(ParticleBlend.Additive, e.Blend);
        Assert.True(e.Gravity.Y > 0);                                 // it rises
        Assert.True(e.ColorOverLife[^1].Color.W == 0);                // and fades to nothing
        Assert.True(e.Color.X > e.Color.Z);                           // orange
        Assert.Equal(starter.ToXml(), read.ToXml());
    }
}
