using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;
using Xunit;

namespace Weft.Ecs.Tests;
/// <summary>What the fuzz tests of prefab instances share: a scene of instances with overrides, random edits of it, and a dump of a world that says what is in it.</summary>
public abstract class PrefabFuzzBase : PrefabTestBase
{
    /// <summary>The seeds of this run (<see cref="FuzzSeeds"/>): 120 of the 600 and those that found a bug, or all of them at night.</summary>
    public static IEnumerable<object[]> Seeds() => FuzzSeeds.OfThisRun().Select(seed => new object[] { seed });

    private static readonly float[] Floats = [0f, -0f, 1f, 1.5f, -2.5f, float.NaN, 1e-45f, 3.4e38f, 1e7f, 0.1f, float.NegativeInfinity];
    private static readonly double[] Doubles = [0, -0.0, 1e7, 1e-300, 123456.789, -3, 0.5, 1e12];
    private int _names;

    /// <summary>Whether the random edits copy entities. A copy of an instance that keeps data aside has the same numbers for it as the original, which a reference that waits for one of them cannot tell apart.</summary>
    protected virtual bool MayClone => true;

    protected string Base() => $"""
        <Scene version="2">
          <Entity id="1" name="Player"><Transform Position="1 2 3" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          <Entity id="2" name="CornerA" prefab="{Corner}">
            <Transform Position="10 0 4"/>
            <Override entity="2/2"><Health Current="1"/><Flicker lamp="1"/></Override>
            <Override entity="2/3"><Entity id="3" name="Sign"><Transform Position="0 0.5 0" Rotation="0 0 0 1" Scale="1 1 1"/><Marks Target="2"/></Entity></Override>
            <Entity id="4" name="Trash can"><Transform Position="5 0 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
          </Entity>
          <Entity id="5" name="CornerB" prefab="{Corner}"><Override entity="4" name="Old bench"><Frozen append="true"/></Override></Entity>
          <Entity id="6" name="Lamp" prefab="{Lamp}"><Override entity="2"><Marks Level="7" Target="1"/></Override></Entity>
          <Entity id="7" name="Switch"><Marks Target="2/2"/></Entity>
        </Scene>
        """;

    // ---- The edits

    private string NewName() => $"n{_names++}";

    protected static T Pick<T>(Random random, IReadOnlyList<T> from) => from[random.Next(from.Count)];

    private static Quaternion OddRotation(Random random) => random.Next(3) switch
    {
        0 => new Quaternion(0.1f, 0.2f, 0.3f, 0.9f),
        1 => new Quaternion(0, 0, 0, 0),
        _ => new Quaternion(Pick(random, Floats), 0, 0, 1),
    };

    private void Edit(World world, Random random, ref WorldSnapshot? held)
    {
        List<Entity> all = world.UserEntities();
        if (all.Count == 0)
        {
            return;
        }

        Entity target = Pick(random, all);
        Entity script = world.FindComponent("Flicker");
        switch (random.Next(15))
        {
            case 0:
                world.Set(target, new Transform(new Double3(Pick(random, Doubles), Pick(random, Doubles), Pick(random, Doubles)), OddRotation(random), new Vector3(Pick(random, Floats), 1, 1)));
                break;
            case 1:
                world.Set(target, new Health { Current = random.Next(-5, 100), Max = random.Next(100), Regen = Pick(random, Floats) });
                break;
            case 2:
                world.Set(target, new Marks { Alive = random.Next(2) == 0, Level = (byte)random.Next(256), Mass = Pick(random, Doubles), Target = world.Has<Marks>(target) ? world.Get<Marks>(target).Target : default });
                break;
            case 3:
                // An entity field: another live entity, or none.
                if (world.Has<Marks>(target))
                {
                    Marks marks = world.Get<Marks>(target);
                    marks.Target = random.Next(4) == 0 ? default : Pick(random, all);
                    world.Set(target, marks);
                }

                break;
            case 4:
                world.Add<Frozen>(target);
                break;
            case 5:
                world.Remove<Frozen>(target);
                break;
            case 6:
                world.Remove<Health>(target);
                break;
            case 7:
                world.Remove<Marks>(target);
                break;
            case 8:
                if (!script.IsNull)
                {
                    if (random.Next(2) == 0)
                    {
                        world.Add(target, script);
                    }
                    else
                    {
                        world.Remove(target, script);
                    }
                }

                break;
            case 9:
                world.SetName(target, NewName());
                break;
            case 10:
                if (all.Count > 3)
                {
                    world.Destroy(target);
                }

                break;
            case 11:
                Entity made = world.CreateEntity(NewName(), random.Next(3) == 0 ? default : target);
                world.Set(made, Transform.At(new Double3(Pick(random, Doubles), 0, 0)));
                if (random.Next(2) == 0)
                {
                    world.Set(made, new Marks { Target = Pick(random, all) });
                }

                break;
            case 12:
                if (MayClone)
                {
                    world.Clone(target);
                }

                break;
            case 13:
                world.Instantiate(random.Next(2) == 0 ? LampPath : CornerPath, random.Next(3) == 0 ? default : target);
                break;
            default:
                switch (random.Next(4))
                {
                    case 0:
                        held = world.Snapshot();
                        break;
                    case 1:
                        if (held is not null)
                        {
                            world.Restore(held);
                        }

                        break;
                    case 2:
                        // Entity ids that were freed come back with another generation: ids stop being in creation order.
                        world.Destroy(world.CreateEntity(NewName()));
                        break;
                    default:
                        // A member moved by code (the editor does not allow it).
                        Entity under = Pick(random, all);
                        if (world.IsPrefabMember(target) && !world.Subtree(target).Contains(under) && under != world.GetParent(target) && world.Children(under).All(c => world.GetName(c) != world.GetName(target)))
                        {
                            world.SetParent(target, under);
                            _memberMoved |= world.IsPrefabMember(target);
                        }

                        break;
                }

                break;
        }
    }

    protected void Edits(World world, Random random, int count)
    {
        WorldSnapshot? held = null;
        for (int i = 0; i < count; i++)
        {
            Edit(world, random, ref held);
        }
    }

    // ---- What a world is

    protected static string PathOf(World world, Entity entity)
    {
        var names = new Stack<string>();
        for (Entity current = entity; !current.IsNull; current = world.GetParent(current))
        {
            names.Push(world.GetName(current) ?? "?");
        }

        return string.Join('/', names);
    }

    // Code moved a member to where the prefab of another instance has one: it is that one from then on, and loading the scene puts it in the prefab's order, not last (see World.IsOrderAllowed). The one case
    // in which the order of the siblings is not compared.
    private bool _memberMoved;

    // Every entity by its place in the hierarchy (siblings in their order), with its components and every field as text; an entity field is the path of what it names.
    protected string Dump(World world)
    {
        var text = new StringBuilder();
        foreach (Entity root in world.Roots())
        {
            WriteTree(world, text, root, 0, byName: _memberMoved);
        }

        return text.ToString();
    }

    /// <summary>The same for one entity and what is below it; with <paramref name="byName"/>, siblings by name.</summary>
    public static string DumpTree(World world, Entity root, bool byName = false)
    {
        var text = new StringBuilder();
        WriteTree(world, text, root, 0, relative: true, byName);
        return text.ToString();
    }

    // The place of an entity below `top`, as names; "outside" when it is not below it.
    private static string PathBelow(World world, Entity top, Entity target)
    {
        var names = new Stack<string>();
        for (Entity current = target; !current.IsNull; current = world.GetParent(current))
        {
            names.Push(world.GetName(current) ?? "?");
            if (current == top)
            {
                return string.Join('/', names);
            }
        }

        return "outside";
    }

    private static unsafe void WriteTree(World world, StringBuilder text, Entity top, int topDepth, bool relative = false, bool byName = false)
    {
        void Write(Entity entity, int depth)
        {
            string indent = new(' ', depth * 2);
            text.Append(indent).Append(world.GetName(entity) ?? "-").Append(world.IsPrefabInstance(entity) ? " [instance]" : "").Append('\n');
            foreach ((Entity id, ComponentInfo info) in world.ComponentsOf(entity).OrderBy(c => c.Info.Name, StringComparer.Ordinal))
            {
                if (world.IsSceneSkipped(info.Name))
                {
                    continue;
                }

                text.Append(indent).Append("  ").Append(info.Name);
                if (!info.IsTag)
                {
                    byte* data = world.GetPointer(entity, id);
                    foreach (FieldDef field in info.Fields)
                    {
                        string value = field.Kind switch
                        {
                            FieldKind.Entity => *(ulong*)(data + field.Offset) is var target && target != 0 && world.IsAlive(new Entity(target)) ? (relative ? PathBelow(world, top, new Entity(target)) : PathOf(world, new Entity(target))) : "-",
                            FieldKind.AssetRef => (*(uint*)(data + field.Offset)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            _ => FieldText.Format(field, data + field.Offset),
                        };
                        text.Append(' ').Append(field.Name).Append('=').Append(value);
                    }
                }

                text.Append('\n');
            }

            foreach (Entity child in byName ? world.Children(entity).OrderBy(c => world.GetName(c), StringComparer.Ordinal) : world.Children(entity).AsEnumerable())
            {
                Write(child, depth + 1);
            }
        }

        Write(top, topDepth);
    }

    // How many edits a seed makes: from one to a few dozen, and the last seeds many more (a sequence that is long enough shows what a short one does not).
    protected static int EditCount(int seed) => 1 + (seed % 24) + (seed / 50 * 20);

    // Two entities with one parent never have one name, and each is found by its name where it is (a scene cannot say two of one name, and Flecs loses one of them).
    protected static void AssertNamesAreUnique(World world)
    {
        foreach (Entity entity in world.UserEntities())
        {
            if (world.GetName(entity) is { } name)
            {
                Entity parent = world.GetParent(entity);
                Assert.Equal(1, (parent.IsNull ? world.Roots() : world.Children(parent)).Count(c => world.GetName(c) == name));
                Assert.Equal(name, world.UniqueName(name, parent, entity));
            }
        }
    }

}
