using System;
using System.Collections.Generic;
using Weft.Native.Flecs;
using Weft.Reflection;
using Flecs = Weft.Native.Flecs.Ecs;

namespace Weft.Ecs;

public sealed unsafe partial class World
{
    /// <summary>
    /// How many entities may be inside each other, the top one included: what goes through a hierarchy (transforms, copies, saving, and Flecs itself) does it by recursion. A scene file takes fewer
    /// (<see cref="Weft.Content.Xml.XmlNode.MaxDepth"/> elements).
    /// </summary>
    public const int MaxDepth = 1024;

    private static readonly string s_tooDeep = $"That would put more than {MaxDepth} entities inside each other.";

    private void RequireDepth(Entity parent, int levels)
    {
        if (!FitsUnder(parent, levels))
        {
            throw new InvalidOperationException(s_tooDeep);
        }
    }

    // Whether `levels` levels of entities may be put under the parent (none: at the top).
    private bool FitsUnder(Entity parent, int levels)
    {
        for (Entity current = parent; !current.IsNull; current = ParentToBe(current))
        {
            if (++levels > MaxDepth)
            {
                return false;
            }
        }

        return levels <= MaxDepth;
    }

    // The levels of a branch: 1 for an entity with nothing below it. It counts no further than one too many.
    private int Levels(Entity root)
    {
        HashSet<Entity> level = [root];
        int levels = 0;
        while (level.Count > 0 && levels <= MaxDepth)
        {
            levels++;
            var below = new HashSet<Entity>();
            foreach (Entity entity in level)
            {
                Iter it = Flecs.Children(Native, entity.Id);
                while (Flecs.ChildrenNext(&it))
                {
                    for (int i = 0; i < it.Count; i++)
                    {
                        AddIfBelow(new Entity(it.Entities[i]), entity);
                    }
                }

                if (HoldsChangesBack() && _heldChildren.TryGetValue(entity, out HashSet<Entity>? held))
                {
                    foreach (Entity child in held)
                    {
                        AddIfBelow(child, entity);
                    }
                }
            }

            level = below;

            void AddIfBelow(Entity child, Entity parent)
            {
                if (ParentToBe(child) == parent)
                {
                    below.Add(child);
                }
            }
        }

        return levels;
    }
}
