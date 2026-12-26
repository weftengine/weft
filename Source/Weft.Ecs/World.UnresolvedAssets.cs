using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Reflection;

namespace Weft.Ecs;

// What a loaded scene said about an asset field that could not be loaded (the field is 0, and saving writes the reference text again, see KeptData.Assets), made visible to an editor: it shows the text
// of a broken reference, and an edit that replaces the field has to drop the text too, or saving would bring the old reference back. The same for an entity field that names an entity which is not there
// (KeptData.Refs): until something forgets it, the field is tied to that entity again as soon as a prefab makes it.
public sealed unsafe partial class World
{
    /// <summary>
    /// The reference text that a loaded document held for an asset field that could not be loaded (<c>res://models/gone.glb|uid://…</c>), or null when the field named nothing, or loaded. Such a field is 0
    /// in memory, and saving the scene writes this text back so that the reference comes back when the file does.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="component">The component's name.</param>
    /// <param name="field">The field's name.</param>
    public string? UnresolvedAssetOf(Entity entity, string component, string field) => UnresolvedAsset(entity, component, field);

    /// <summary>
    /// Replaces what <see cref="UnresolvedAssetOf"/> returns, or with null forgets it: an editor that clears or replaces a broken reference calls it so that the old text is not written by the next save, and
    /// calls it again with the old text to undo. Returns whether anything changed.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="component">The component's name.</param>
    /// <param name="field">The field's name.</param>
    /// <param name="text">The reference text to keep for the field, or null for none.</param>
    public bool SetUnresolvedAsset(Entity entity, string component, string field, string? text)
    {
        string? current = UnresolvedAsset(entity, component, field);
        if (current == text)
        {
            return false;
        }

        KeptData kept = KeptOf(entity);
        Dictionary<(string Component, string Field), string> assets = kept.Assets is { } existing ? new(existing) : [];
        if (text is null)
        {
            assets.Remove((component, field));
        }
        else
        {
            assets[(component, field)] = text;
        }

        // KeptData is never changed once made (a snapshot or a clone shares it), so the entity gets a new one that holds everything else as it was.
        SetKept(entity, kept with { Assets = assets.Count == 0 ? null : assets });
        return true;
    }

    /// <summary>
    /// What an entity field that is empty waits for: the entity it named when its document was loaded, or that a change of a prefab took away. Null when it waits for nothing. Saving writes that reference
    /// again, and the field is tied to the entity when a prefab makes it. The text is the world's own way to name the entity, for <see cref="SetUnresolvedEntity"/>.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="component">The component's name.</param>
    /// <param name="field">The field's name.</param>
    public string? UnresolvedEntityOf(Entity entity, string component, string field) =>
        KeptOf(entity).Refs is { } refs && refs.TryGetValue((component, field), out DanglingRef? waiting) ? $"{waiting.Root.ToString(CultureInfo.InvariantCulture)}:{waiting.Text}" : null;

    /// <summary>
    /// Replaces what <see cref="UnresolvedEntityOf"/> returns, or with null forgets it: an editor that clears or replaces the field calls it so that the old reference is not written by the next save, and
    /// calls it again with the old text to undo. Returns whether anything changed.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <param name="component">The component's name.</param>
    /// <param name="field">The field's name.</param>
    /// <param name="text">What <see cref="UnresolvedEntityOf"/> returned, or null for nothing.</param>
    /// <exception cref="FormatException">The text is not one that <see cref="UnresolvedEntityOf"/> gives.</exception>
    public bool SetUnresolvedEntity(Entity entity, string component, string field, string? text)
    {
        if (UnresolvedEntityOf(entity, component, field) == text)
        {
            return false;
        }

        KeptData kept = KeptOf(entity);
        Dictionary<(string Component, string Field), DanglingRef> refs = kept.Refs is { } existing ? new(existing) : [];
        if (text is null)
        {
            refs.Remove((component, field));
        }
        else
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || !ulong.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out ulong root))
            {
                throw new FormatException($"'{text}' does not say what an entity field waits for");
            }

            refs[(component, field)] = new DanglingRef(root, text[(colon + 1)..]);
        }

        SetKept(entity, kept with { Refs = refs.Count == 0 ? null : refs });
        return true;
    }
}
