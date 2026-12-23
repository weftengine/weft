using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;

namespace Weft.Network.Tests.Replication;

/// <summary>The wire format on its own: numbers, every kind of field, rotations, and what happens to a packet that is cut or damaged.</summary>
public sealed unsafe class WireTests
{
    private sealed class FakeContext : IWireContext
    {
        public Dictionary<ulong, uint> NetIds { get; } = [];

        public Dictionary<uint, Entity> Entities { get; } = [];

        public uint NetIdOf(Entity entity) => NetIds.GetValueOrDefault(entity.Id);

        public Entity EntityOf(uint netId) => Entities.GetValueOrDefault(netId);

        public void WriteAsset(WireWriter writer, FieldDef field, uint handle)
        {
            writer.WriteByte(handle == 0 ? (byte)0 : (byte)1);
            if (handle != 0)
            {
                writer.WriteUInt64(1000 + handle);
            }
        }

        public uint ReadAsset(ref WireReader reader, FieldDef field) => reader.ReadByte() == 0 ? 0 : (uint)(reader.ReadUInt64() - 1000);
    }

    private static void DecodeInto(ComponentInfo info, byte[] bytes, ref Everything target, IWireContext context)
    {
        fixed (Everything* p = &target)
        {
            ComponentCodec.Decode(info, bytes, (byte*)p, context);
        }
    }

    private static ComponentInfo Info<T>()
        where T : unmanaged =>
        TypeRegistry.GetComponent<T>();

    [Fact]
    public void NumbersRoundTripAndVariableLengthOnesAreShort()
    {
        var writer = new WireWriter(4);
        ulong[] values = [0, 1, 127, 128, 300, 16383, 16384, uint.MaxValue, ulong.MaxValue];
        foreach (ulong value in values)
        {
            writer.WriteVarUInt(value);
        }

        writer.WriteString("héllo ✓");
        writer.WriteString("");
        writer.WriteDouble(Math.PI);
        writer.WriteInt16(-5);

        var reader = new WireReader(writer.Span);
        foreach (ulong value in values)
        {
            Assert.Equal(value, reader.ReadVarUInt());
        }

        Assert.Equal("héllo ✓", reader.ReadString());
        Assert.Equal("", reader.ReadString());
        Assert.Equal(Math.PI, reader.ReadDouble());
        Assert.Equal(-5, reader.ReadInt16());
        Assert.True(reader.AtEnd);

        var small = new WireWriter();
        small.WriteVarUInt(127);
        Assert.Equal(1, small.Length);
        small.WriteVarUInt(128);
        Assert.Equal(3, small.Length);
    }

    [Fact]
    public void ANumberIsLittleEndian()
    {
        var writer = new WireWriter();
        writer.WriteUInt32(0x01020304);
        Assert.Equal(new byte[] { 4, 3, 2, 1 }, writer.ToArray());
    }

    [Fact]
    public void EveryReadChecksWhatIsLeft()
    {
        var writer = new WireWriter();
        writer.WriteUInt32(7);
        byte[] full = writer.ToArray();
        for (int cut = 0; cut < full.Length; cut++)
        {
            byte[] shorter = full[..cut];
            Assert.Throws<WireFormatException>(() =>
            {
                var reader = new WireReader(shorter);
                _ = reader.ReadUInt32();
            });
        }

        Assert.Throws<WireFormatException>(() => new WireReader(new byte[] { 0x80, 0x80, 0x80 }).ReadVarUInt());                         // ends in the middle of a number
        Assert.Throws<WireFormatException>(() => new WireReader(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F }).ReadVarUInt()); // does not fit
        Assert.Throws<WireFormatException>(() => new WireReader(new byte[] { 200, 1 }).ReadString(64));                                  // a string longer than allowed
        Assert.Throws<WireFormatException>(() => new WireReader(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x0F }).ReadCount());               // a count larger than the packet
    }

    [Fact]
    public void EveryFieldKindRoundTrips()
    {
        ComponentInfo info = Info<Everything>();
        var kinds = new HashSet<FieldKind>();
        foreach (FieldDef field in info.Fields)
        {
            _ = kinds.Add(field.Kind);
        }

        Assert.Equal(Enum.GetValues<FieldKind>().Length, kinds.Count); // the test has a field of every kind there is

        var context = new FakeContext();
        context.NetIds[0xABCDEF] = 77;
        var other = new Entity(0x1234567);
        context.Entities[77] = other;
        Quaternion rotation = Quaternion.Normalize(new Quaternion(0.3f, -0.5f, 0.2f, 0.8f));
        var value = new Everything
        {
            Flag = true,
            Int8 = -100,
            UInt8 = 250,
            Int16 = -30000,
            UInt16 = 65000,
            Int32 = -2_000_000_000,
            UInt32 = 4_000_000_000,
            Int64 = long.MinValue + 5,
            UInt64 = ulong.MaxValue - 9,
            Float32 = 1.5e-3f,
            Float64 = Math.E * 1e12,
            Vector = new Vector3(1, -2, 3.5f),
            Position = new Double3(1.0e9 + 0.125, -3.0e-7, 123456789.987654321),
            Rotation = rotation,
            Target = new Entity(0xABCDEF),
            Thing = 5,
        };

        var writer = new WireWriter();
        ComponentCodec.Encode(info, (byte*)&value, writer, context);

        Everything back = default;
        ComponentCodec.Decode(info, writer.Span, (byte*)&back, context);

        Assert.Equal(value.Flag, back.Flag);
        Assert.Equal(value.Int8, back.Int8);
        Assert.Equal(value.UInt8, back.UInt8);
        Assert.Equal(value.Int16, back.Int16);
        Assert.Equal(value.UInt16, back.UInt16);
        Assert.Equal(value.Int32, back.Int32);
        Assert.Equal(value.UInt32, back.UInt32);
        Assert.Equal(value.Int64, back.Int64);
        Assert.Equal(value.UInt64, back.UInt64);
        Assert.Equal(value.Float32, back.Float32);
        Assert.Equal(value.Float64, back.Float64);
        Assert.Equal(value.Vector, back.Vector);
        Assert.Equal(value.Position, back.Position);                  // doubles go as doubles: not a bit is lost
        Assert.True(Math.Abs(Quaternion.Dot(rotation, back.Rotation)) > 0.999999f);
        Assert.Equal(other, back.Target);                             // an entity goes as a net id, and comes back as this program's entity
        Assert.Equal(5u, back.Thing);                                 // an asset goes as its UID
    }

    [Fact]
    public void ARotationIsSevenBytesAndCloseToWhatWasSent()
    {
        var random = new Random(1234);
        float worst = 0;
        for (int i = 0; i < 20000; i++)
        {
            var q = Quaternion.Normalize(new Quaternion((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f));
            var writer = new WireWriter();
            ComponentCodec.WriteQuaternion(writer, q);
            Assert.Equal(ComponentCodec.QuaternionBytes, writer.Length);
            var reader = new WireReader(writer.Span);
            Quaternion back = ComponentCodec.ReadQuaternion(ref reader);
            if (Quaternion.Dot(q, back) < 0)
            {
                back = new Quaternion(-back.X, -back.Y, -back.Z, -back.W); // q and -q are one rotation
            }

            worst = Math.Max(worst, Math.Max(Math.Max(Math.Abs(q.X - back.X), Math.Abs(q.Y - back.Y)), Math.Max(Math.Abs(q.Z - back.Z), Math.Abs(q.W - back.W))));
            Assert.True(Math.Abs(back.Length() - 1f) < 1e-4f);
        }

        Assert.True(worst < 5e-5f, $"the largest error of a component was {worst}");
    }

    [Fact]
    public void ARotationThatIsNotAUnitOneIsSentAsItIs()
    {
        foreach (Quaternion q in new[] { default, new Quaternion(0, 0, 0, 2), new Quaternion(float.NaN, 0, 0, 1) })
        {
            var writer = new WireWriter();
            ComponentCodec.WriteQuaternion(writer, q);
            var reader = new WireReader(writer.Span);
            Quaternion back = ComponentCodec.ReadQuaternion(ref reader);
            Assert.Equal(BitConverter.SingleToInt32Bits(q.X), BitConverter.SingleToInt32Bits(back.X));
            Assert.Equal(BitConverter.SingleToInt32Bits(q.W), BitConverter.SingleToInt32Bits(back.W));
        }
    }

    [Fact]
    public void AComponentThatIsCutShortOrLongerThanItsOwnIsRefusedAndWritesNothing()
    {
        ComponentInfo info = Info<Everything>();
        var context = new FakeContext();
        var value = new Everything { Int32 = 5, Rotation = Quaternion.Identity };
        var writer = new WireWriter();
        ComponentCodec.Encode(info, (byte*)&value, writer, context);
        byte[] bytes = writer.ToArray();

        var untouched = new Everything { Int32 = 99 };
        for (int cut = 0; cut < bytes.Length; cut++)
        {
            byte[] shorter = bytes[..cut];
            Everything target = untouched;
            Assert.Throws<WireFormatException>(() => DecodeInto(info, shorter, ref target, context));
            Assert.Equal(99, target.Int32);
        }

        byte[] longer = [.. bytes, 0];
        Everything extra = untouched;
        Assert.Throws<WireFormatException>(() => DecodeInto(info, longer, ref extra, context));
        Assert.Equal(99, extra.Int32);

        // Bytes of no meaning at all: nothing but a WireFormatException may come of them.
        var random = new Random(7);
        for (int i = 0; i < 2000; i++)
        {
            byte[] noise = new byte[random.Next(0, bytes.Length + 8)];
            random.NextBytes(noise);
            Everything target = untouched;
            try
            {
                DecodeInto(info, noise, ref target, context);
            }
            catch (WireFormatException)
            {
            }
        }
    }

    [Fact]
    public void ALayoutHashFollowsTheFieldsAndTheName()
    {
        uint everything = ComponentCodec.LayoutHash(Info<Everything>());
        uint health = ComponentCodec.LayoutHash(Info<Health>());
        Assert.NotEqual(everything, health);
        Assert.Equal(health, ComponentCodec.LayoutHash(Info<Health>()));
    }
}
