using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Ecs;
using Weft.Editor.Inspector;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// What is typed above the hierarchy: words that must all be in the name of an entity, and with <c>t:</c> before a word a component that it must have (<c>t:light lamp</c> finds the lights with <i>lamp</i> in their names).
/// </summary>
public sealed class HierarchyFilter
{
    private const string TypePrefix = "t:";
    private readonly string[] _names;
    private readonly string[] _components;

    private HierarchyFilter(string[] names, string[] components) => (_names, _components) = (names, components);

    /// <summary>Reads what was typed; null when there is nothing to filter by.</summary>
    public static HierarchyFilter? Parse(string text)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] names = [.. words.Where(w => !w.StartsWith(TypePrefix, StringComparison.OrdinalIgnoreCase))];
        string[] components = [.. words.Where(w => w.StartsWith(TypePrefix, StringComparison.OrdinalIgnoreCase) && w.Length > TypePrefix.Length).Select(w => w[TypePrefix.Length..])];
        return names.Length + components.Length == 0 ? null : new HierarchyFilter(names, components);
    }

    /// <summary>The entity is one that is looked for.</summary>
    public bool Matches(World world, Entity entity)
    {
        string name = world.GetName(entity) ?? $"#{entity.Id & 0xFFFFFFFF}";
        if (!_names.All(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (_components.Length == 0)
        {
            return true;
        }

        List<(Entity Id, ComponentInfo Info)> has = world.ComponentsOf(entity);
        return _components.All(word => has.Any(c => c.Info.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || FieldLabels.Humanize(c.Info.Name).Replace(" ", "", StringComparison.Ordinal).Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The entities that are looked for, and in <paramref name="shown"/> those with all that is above them, which the tree needs to show them.</summary>
    public HashSet<Entity> Find(World world, out HashSet<Entity> shown)
    {
        var found = new HashSet<Entity>();
        var keep = new HashSet<Entity>();
        bool Visit(Entity entity)
        {
            bool hit = Matches(world, entity);
            if (hit)
            {
                _ = found.Add(entity);
            }

            foreach (Entity child in world.Children(entity))
            {
                hit |= Visit(child);
            }

            if (hit)
            {
                _ = keep.Add(entity);
            }

            return hit;
        }

        foreach (Entity root in world.Roots())
        {
            _ = Visit(root);
        }

        shown = keep;
        return found;
    }
}
