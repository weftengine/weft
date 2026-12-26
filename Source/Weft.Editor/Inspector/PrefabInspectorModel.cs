using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Weft.Content;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Host.Editing;
using Weft.Reflection;

namespace Weft.Editor.Inspector;

/// <summary>
/// What an entity has to do with a prefab, and the overrides its instance holds: computed once per inspection so the inspector banner, overridden field highlights and context menus read one consistent
/// snapshot.
/// </summary>
public sealed record PrefabEntityInfo(
    Entity Entity,
    Entity InstanceRoot,
    Entity OutermostRoot,
    bool IsInstanceRoot,
    bool IsNested,
    string? PrefabPath,
    string DisplayName,
    bool IsMissing,
    bool CanApply,
    IReadOnlyList<PrefabOverride> Overrides,
    IReadOnlyList<PrefabOverride> ApplicableOverrides,
    IReadOnlyList<PrefabOverride> UnappliedOverrides)
{
    /// <summary>The prefab path of <see cref="OutermostRoot"/> when <see cref="IsNested"/> is true; otherwise <see cref="PrefabPath"/>.</summary>
    public string? OutermostPrefabPath { get; init; }

    /// <summary>True when <see cref="Entity"/> is the outermost instance root and contains at least one nested prefab instance.</summary>
    public bool HasNestedInstances { get; init; }

    /// <summary>True when overrides may be applied to <see cref="OutermostRoot"/>'s prefab (<see cref="PrefabApplyTarget.InstancePrefab"/>).</summary>
    public bool CanApplyToInstance { get; init; }

    /// <summary>True when overrides may be applied to <see cref="InstanceRoot"/>'s source prefab (<see cref="PrefabApplyTarget.SourcePrefab"/>).</summary>
    public bool CanApplyToSource { get; init; }

    /// <summary>The overrides that concern <see cref="Entity"/> itself (changed fields, name, components, or if this entity was added).</summary>
    public IReadOnlyList<PrefabOverride> EntityOverrides { get; init; } = [];

    /// <summary>True when <paramref name="field"/> of <paramref name="component"/> on <see cref="Entity"/> differs from the prefab.</summary>
    public bool IsFieldOverridden(string component, string field) =>
        EntityOverrides.Any(o => o.Concerns(Entity, component, field));

    /// <summary>True when <paramref name="component"/> on <see cref="Entity"/> has any changed field or was added/removed.</summary>
    public bool IsComponentOverridden(string component) =>
        EntityOverrides.Any(o => o.Concerns(Entity, component));

    /// <summary>True when <see cref="Entity"/> was renamed relative to the prefab.</summary>
    public bool IsNameOverridden =>
        EntityOverrides.Any(static o => o.Kind == PrefabOverrideKind.Name);

    /// <summary>The override record for <paramref name="field"/> of <paramref name="component"/> on <see cref="Entity"/>, or null when unchanged.</summary>
    public PrefabOverride? FieldOverride(string component, string field) =>
        EntityOverrides.FirstOrDefault(o => o.Concerns(Entity, component, field));

    /// <summary>Every override concerning <paramref name="component"/> on <see cref="Entity"/>.</summary>
    public IReadOnlyList<PrefabOverride> ComponentOverrides(string component) =>
        [.. EntityOverrides.Where(o => o.Concerns(Entity, component))];
}

/// <summary>
/// Reads prefab instance state and carries out undoable reverts, drops and prefab-file applies for the inspector. Pure view-model logic with no ImGui calls so tests drive it directly.
/// </summary>
public sealed class PrefabInspectorModel(EditorProject project)
{
    // What Watch gave last: for which entity of which world, in which state of the history, when, and how long it took to work out.
    private (World World, Entity Entity, long Revision, long At, TimeSpan Took, PrefabEntityInfo? Info)? _watched;

    /// <summary>
    /// What <see cref="Inspect"/> says, for a panel that asks every frame. The whole instance is worked out for it, so the answer is kept: after a change (and while the game runs) it is worked out
    /// again as often as takes a tenth of the time, which is every frame for a small instance and a few times a second for one of thousands of entities. When the history says nothing changed it takes a
    /// hundredth (a file may have become read-only). Another entity, or something this model did, is looked at at once.
    /// </summary>
    public PrefabEntityInfo? Watch(Entity entity)
    {
        World world = project.World;
        long revision = project.History.Revision;
        if (_watched is { } last && ReferenceEquals(last.World, world) && last.Entity == entity && world.IsAlive(entity))
        {
            bool changed = project.IsPlaying || last.Revision != revision;
            if (Stopwatch.GetElapsedTime(last.At) < last.Took * (changed ? 10 : 100))
            {
                return last.Info;
            }
        }

        long start = Stopwatch.GetTimestamp();
        PrefabEntityInfo? info = Inspect(entity);
        _watched = (world, entity, revision, Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(start), info);
        return info;
    }

    /// <summary>Inspects <paramref name="entity"/> in <see cref="EditorProject.World"/>; returns null when it is not part of a prefab instance.</summary>
    public PrefabEntityInfo? Inspect(Entity entity)
    {
        World world = project.World;
        if (!world.IsAlive(entity))
        {
            return null;
        }

        Entity instanceRoot = world.InstanceOf(entity);
        if (instanceRoot.IsNull || !world.TryGet(instanceRoot, out PrefabInstance instance))
        {
            return null;
        }

        Entity outermost = instanceRoot;
        while (world.IsPrefabMember(outermost) && world.InstanceOf(world.GetParent(outermost)) is { IsNull: false } above)
        {
            outermost = above;
        }

        PrefabLibrary library = world.Prefabs;
        string? prefabPath = library.PathOf(instance.Prefab);
        string? refText = world.PrefabOf(instanceRoot);
        string displayName = prefabPath is not null
            ? VfsPath.FileName(prefabPath)
            : refText ?? "Missing prefab";

        bool isMissing = prefabPath is null || !HasLoadedDocument(library, instance.Prefab);
        string? outermostPath = outermost == instanceRoot ? prefabPath : library.PathOf(world.Get<PrefabInstance>(outermost).Prefab);
        bool hasNestedInstances = entity == outermost && world.Subtree(entity).Any(e => e != entity && world.IsPrefabInstance(e));
        bool canApplyToInstance = !isMissing && world.CanWritePrefab(world.Get<PrefabInstance>(outermost).Prefab);
        bool canApplyToSource = !isMissing && world.CanWritePrefab(instance.Prefab);
        bool canApply = canApplyToInstance || canApplyToSource;

        IReadOnlyList<PrefabOverride> all;
        try
        {
            all = world.PrefabOverrides(outermost);
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or ContentException)
        {
            all = [];
            isMissing = true;
            canApplyToInstance = false;
            canApplyToSource = false;
            canApply = false;
        }

        IReadOnlyList<PrefabOverride> entityOverrides = [.. all.Where(o => o.Entity == entity)];
        IReadOnlyList<PrefabOverride> applicable = [.. all.Where(static o => o.Kind != PrefabOverrideKind.Unapplied)];
        IReadOnlyList<PrefabOverride> unapplied = [.. all.Where(static o => o.Kind == PrefabOverrideKind.Unapplied)];

        return new PrefabEntityInfo(
            Entity: entity,
            InstanceRoot: instanceRoot,
            OutermostRoot: outermost,
            IsInstanceRoot: entity == instanceRoot,
            IsNested: outermost != instanceRoot,
            PrefabPath: prefabPath,
            DisplayName: displayName,
            IsMissing: isMissing,
            CanApply: canApply,
            Overrides: all,
            ApplicableOverrides: applicable,
            UnappliedOverrides: unapplied)
        {
            OutermostPrefabPath = outermostPath,
            HasNestedInstances = hasNestedInstances,
            CanApplyToInstance = canApplyToInstance,
            CanApplyToSource = canApplyToSource,
            EntityOverrides = entityOverrides,
        };
    }

    /// <summary>Reverts the selected overrides on <paramref name="info"/>.<see cref="PrefabEntityInfo.OutermostRoot"/> as one undoable step.</summary>
    public bool TryRevert(PrefabEntityInfo info, IEnumerable<PrefabOverride> overrides, out string? error)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(overrides);
        if (project.IsPlaying)
        {
            error = "Stop the game before reverting prefab overrides.";
            return false;
        }

        PrefabOverride[] chosen = [.. overrides];
        if (chosen.Length == 0)
        {
            error = null;
            return false;
        }

        try
        {
            _watched = null;
            project.History.Execute(PrefabCommands.Revert(project.WorldRef, info.OutermostRoot, chosen));
            project.History.Seal();
            error = null;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not revert override: {e.Message}");
            error = e.Message;
            return false;
        }
    }

    /// <summary>Reverts all overrides of <paramref name="info"/>.<see cref="PrefabEntityInfo.OutermostRoot"/> (preserving root placement and name) as one undoable step.</summary>
    public bool TryRevertAll(PrefabEntityInfo info, out string? error)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (project.IsPlaying)
        {
            error = "Stop the game before reverting prefab overrides.";
            return false;
        }

        try
        {
            _watched = null;
            project.History.Execute(PrefabCommands.RevertAll(project.WorldRef, info.OutermostRoot));
            project.History.Seal();
            error = null;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not revert overrides: {e.Message}");
            error = e.Message;
            return false;
        }
    }

    /// <summary>Drops all unapplied overrides kept aside on <paramref name="info"/>.<see cref="PrefabEntityInfo.OutermostRoot"/> as one undoable step.</summary>
    public bool TryDropUnapplied(PrefabEntityInfo info, out string? error)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (project.IsPlaying)
        {
            error = "Stop the game before dropping unapplied overrides.";
            return false;
        }

        if (info.UnappliedOverrides.Count == 0)
        {
            error = null;
            return false;
        }

        return TryRevert(info, info.UnappliedOverrides, out error);
    }

    /// <summary>Writes the given overrides to the target prefab file and updates all instances. Note: applying writes a file and clears the active history when instances refresh.</summary>
    public bool TryApply(PrefabEntityInfo info, IEnumerable<PrefabOverride> overrides, PrefabApplyTarget target, out string? error)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(overrides);
        if (project.IsPlaying)
        {
            error = "Stop the game before applying overrides to a prefab.";
            return false;
        }

        PrefabOverride[] chosen = [.. overrides];
        if (chosen.Length == 0)
        {
            error = null;
            return false;
        }

        try
        {
            _watched = null;
            _ = project.World.ApplyOverrides(info.OutermostRoot, chosen, target);
            project.ApplyPrefabUpdatesToAllWorlds();
            project.NotifyAssetsChanged();
            error = null;
            return true;
        }
        catch (Exception e) when (EditorProject.IsFileProblem(e) || e is ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not apply override to prefab: {e.Message}");
            error = e.Message;
            return false;
        }
    }

    /// <summary>Applies all non-placement, non-unapplied overrides of <paramref name="info"/>.<see cref="PrefabEntityInfo.OutermostRoot"/> to the prefab file.</summary>
    public bool TryApplyAll(PrefabEntityInfo info, PrefabApplyTarget target, out string? error)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (project.IsPlaying)
        {
            error = "Stop the game before applying overrides to a prefab.";
            return false;
        }

        try
        {
            _watched = null;
            _ = project.World.ApplyAllOverrides(info.OutermostRoot, target);
            project.ApplyPrefabUpdatesToAllWorlds();
            project.NotifyAssetsChanged();
            error = null;
            return true;
        }
        catch (Exception e) when (EditorProject.IsFileProblem(e) || e is ArgumentException or InvalidOperationException)
        {
            Log.Error("Editor", $"Could not apply overrides to prefab: {e.Message}");
            error = e.Message;
            return false;
        }
    }

    /// <summary>A short, human-readable label for an override row in the inspector's overrides list.</summary>
    public static string Describe(World world, PrefabOverride o)
    {
        string entityLabel = !o.Entity.IsNull && world.IsAlive(o.Entity)
            ? world.GetName(o.Entity) ?? (o.Target.Length == 0 ? "Root" : $"#{o.Target}")
            : o.Target.Length == 0 ? "Root" : $"#{o.Target}";

        return o.Kind switch
        {
            PrefabOverrideKind.Field => $"{entityLabel}: {o.Component}.{o.Field}",
            PrefabOverrideKind.Name => $"{entityLabel}: Name",
            PrefabOverrideKind.AddedComponent => $"{entityLabel}: +{o.Component}",
            PrefabOverrideKind.RemovedComponent => $"{entityLabel}: -{o.Component}",
            PrefabOverrideKind.AddedEntity => $"+Entity {entityLabel}",
            PrefabOverrideKind.RemovedEntity => $"-Entity {entityLabel}",
            PrefabOverrideKind.Unapplied => $"Unapplied ({o.Component ?? o.Element.Name} @ {o.Target})",
            _ => o.Kind.ToString(),
        };
    }

    private static bool HasLoadedDocument(PrefabLibrary library, uint prefab)
    {
        try
        {
            return library.Document(prefab) is not null;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
