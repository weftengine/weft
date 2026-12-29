using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Editor.Editing;
using Weft.Host.Editing;
using Weft.Navigation;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// What the inspector does to the selected entities, with no drawing: which components it shows, whether the entities disagree on a field, and the edits (a field written on every selected entity, a
/// component added, removed or reset to its default) as commands on the history. With several entities selected the inspector shows the active entity's components that <b>all</b> of them have, and
/// an edit writes only what was edited (a field, one axis of a vector, one flag), so each entity keeps its own values for the others. The panel and <see cref="InspectorView"/> call it; tests call it directly.
/// </summary>
public sealed unsafe class InspectorEditor(EditorProject project)
{
    /// <summary>The selected entities that are alive, in the order they were picked (the active one is among them).</summary>
    public IReadOnlyList<Entity> Targets => project.Selected.Items;

    /// <summary>
    /// The components of <paramref name="active"/> that every one of <paramref name="targets"/> has: what the inspector lists. With one target that is all of the active entity's components that the
    /// registry describes.
    /// </summary>
    public List<(Entity Id, ComponentInfo Info)> SharedComponents(Entity active, IReadOnlyList<Entity> targets)
    {
        World world = project.World;
        List<(Entity Id, ComponentInfo Info)> shown = world.ComponentsOf(active);
        shown.RemoveAll(static component => component.Info.Name is nameof(PrefabInstance) or nameof(PrefabMember) or nameof(SiblingOrder));
        if (targets.Count > 1)
        {
            shown.RemoveAll(component => targets.Any(other => other != active && !world.Has(other, component.Id)));
        }

        return shown;
    }

    /// <summary>
    /// Reads <paramref name="component"/> of <paramref name="active"/> into <paramref name="bytes"/> (a copy) and tells for each of its fields whether some of <paramref name="targets"/> has other bytes
    /// there (<paramref name="mixed"/>, one entry per field in order). False when the active entity no longer has the component.
    /// </summary>
    public bool Read(Entity active, IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, out byte[] bytes, out bool[] mixed)
    {
        World world = project.World;
        byte* current = world.GetPointer(active, component);
        mixed = new bool[info.Fields.Count];
        if (current is null)
        {
            bytes = [];
            return false;
        }

        bytes = new ReadOnlySpan<byte>(current, info.Size).ToArray();
        foreach (Entity other in targets)
        {
            if (other == active)
            {
                continue;
            }

            byte* theirs = world.GetPointer(other, component);
            if (theirs is null)
            {
                continue;
            }

            for (int i = 0; i < mixed.Length; i++)
            {
                FieldDef field = info.Fields[i];
                int size = field.Kind.SizeOf();
                mixed[i] |= !new ReadOnlySpan<byte>(theirs + field.Offset, size).SequenceEqual(bytes.AsSpan(field.Offset, size));
            }
        }

        return true;
    }

    /// <summary>Writes <paramref name="value"/> as the bytes of <paramref name="field"/> on every target, as one step (the next edit of the same field, before <see cref="Seal"/>, joins it). False when nothing changed. <paramref name="stepName"/> is what the history calls the step (null: <c>Edit Component.Field</c>).</summary>
    public bool WriteField(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, FieldDef field, ReadOnlySpan<byte> value, string? stepName = null)
    {
        string name = stepName ?? $"Edit {info.Name}.{field.Name}";
        return ExecuteForgetting(FieldEditCommands.SetBytes(project.WorldRef, targets, component, field.Offset, value, name), targets, component, info, [field], name);
    }

    /// <summary>Writes several fields of the component (each by its offset) on every target as one step: what a drawer of a whole component changed. False when nothing changed.</summary>
    public bool WriteRegions(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, IReadOnlyList<(int Offset, byte[] Value)> regions)
    {
        string name = $"Edit {info.Name}";
        return ExecuteForgetting(FieldEditCommands.SetRegions(project.WorldRef, targets, component, regions, name), targets, component, info, [.. info.Fields.Where(field => regions.Any(region => region.Offset == field.Offset))], name);
    }

    /// <summary>
    /// Writes what an edit of the active entity's value changed in <paramref name="fields"/> on every target, as one step: from <paramref name="before"/> to <paramref name="after"/> (the bytes of the whole component). Of a field
    /// that holds several things only what was edited is written, and each entity keeps its own rest: one axis of a vector, one angle of a rotation, one flag (<see cref="FieldMerges"/>). False when nothing changed.
    /// </summary>
    public bool WriteChange(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, IReadOnlyList<FieldDef> fields, byte[] before, byte[] after, DrawerTable drawers)
    {
        string name = fields.Count == 1 ? $"Edit {info.Name}.{fields[0].Name}" : $"Edit {info.Name}";
        IEditCommand? set = FieldEditCommands.SetEach(project.WorldRef, targets, component, bytes =>
        {
            foreach (FieldDef field in fields)
            {
                int size = field.Kind.SizeOf();
                FieldMerge merge = drawers.FindMerge(info, field);
                merge(before.AsSpan(field.Offset, size), after.AsSpan(field.Offset, size), bytes.AsSpan(field.Offset, size));
            }
        }, name);
        return ExecuteForgetting(set, targets, component, info, fields, name);
    }

    // An asset or entity field that a loaded scene could not fill is 0 and still has what the scene named, which a save writes again. Whoever edits the field replaces that, so it goes in the same step
    // (and comes back with undo): clearing a broken reference has to survive a save.
    private bool ExecuteForgetting(IEditCommand? set, IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, IReadOnlyList<FieldDef> fields, string name)
    {
        World world = project.World;
        List<IEditCommand> parts = set is null ? [] : [set];
        foreach (FieldDef field in fields)
        {
            if (field.Kind is not (FieldKind.AssetRef or FieldKind.Entity))
            {
                continue;
            }

            foreach (Entity target in targets)
            {
                if (world.IsAlive(target) && world.Has(target, component) && UnresolvedAssetCommand.Forget(project.WorldRef, target, info.Name, field.Name, name) is { } forget)
                {
                    parts.Add(forget);
                }
            }
        }

        return parts.Count switch
        {
            0 => false,
            1 => Execute(parts[0]),
            _ => Execute(new CompositeCommand(name, parts)),
        };
    }

    /// <summary>Ends the gesture: the next edit is a step of its own.</summary>
    public void Seal() => project.History.Seal();

    /// <summary>
    /// The components that can still be added: every registered one (the registry's and the world's own), left out when all targets have it, and the ones that are not for a person to add
    /// (<see cref="WorldTransform"/>, <see cref="ParentAnchor"/>, <see cref="EditorOnly"/>), matching <paramref name="filter"/> as a part of the name, in name order.
    /// </summary>
    public List<ComponentInfo> AddCandidates(IReadOnlyList<Entity> targets, string filter)
    {
        World world = project.World;
        HashSet<string>? everyoneHas = null;
        foreach (Entity target in targets)
        {
            HashSet<string> names = [.. world.ComponentsOf(target).Select(c => c.Info.Name)];
            if (everyoneHas is null)
            {
                everyoneHas = names;
            }
            else
            {
                everyoneHas.IntersectWith(names);
            }
        }

        var candidates = new SortedDictionary<string, ComponentInfo>(StringComparer.Ordinal);
        foreach (ComponentInfo info in TypeRegistry.Components.Concat(world.Components))
        {
            if (everyoneHas?.Contains(info.Name) != true && !info.IsBehaviour && info.Name is not (nameof(WorldTransform) or nameof(ParentAnchor) or nameof(EditorOnly) or nameof(PrefabInstance) or nameof(PrefabMember) or nameof(SiblingOrder)) && (info.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || FieldLabels.Humanize(info.Name).Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                candidates[info.Name] = info;
            }
        }

        return [.. candidates.Values];
    }

    /// <summary>
    /// Adds the component to every target that does not have it, starting from <see cref="ComponentDefaults"/>, as one step. False when every target already has it.
    /// </summary>
    public bool AddComponent(IReadOnlyList<Entity> targets, ComponentInfo info)
    {
        World world = project.World;
        Entity id = world.RegisterComponent(info);
        byte[]? initial = ComponentDefaults.ValueFor(info);
        List<IEditCommand> parts = [.. targets.Where(t => !world.Has(t, id)).Select(t => (IEditCommand)new AddComponentCommand(project.WorldRef, t, id, initial))];
        return Finish(parts, $"Add {info.Name}");
    }

    /// <summary>One entry of the <i>Physics</i> menu of Add Component: what it is called, whether it would add anything, and what it does.</summary>
    /// <param name="Label">The text of the menu item.</param>
    /// <param name="Enabled">Some target still lacks what it adds.</param>
    /// <param name="Add">Adds it to every target that lacks it, as one step; false when nothing was added.</param>
    public sealed record PhysicsEntry(string Label, bool Enabled, Func<bool> Add);

    /// <summary>The components the <i>Physics</i> menu adds by itself, so that the flat list of every component does not show them twice (it still does when the person searches).</summary>
    public static bool IsPhysicsComponent(string name) => name is nameof(Rigidbody) or nameof(Collider) or nameof(Joint) or nameof(Ragdoll) or nameof(ForceZone);

    /// <summary>
    /// The entries of the <i>Physics</i> menu of Add Component for <paramref name="targets"/>: <i>Rigidbody</i>, <i>Collider</i>, <i>Rigidbody and box collider</i>, which also fits the box to the model on the entity (so that its
    /// size is numbers to tune, as <i>Fit to model bounds</i> writes them), <i>Joint</i>, <i>Ragdoll</i> and <i>Force zone</i>.
    /// </summary>
    public IReadOnlyList<PhysicsEntry> PhysicsMenu(IReadOnlyList<Entity> targets)
    {
        World world = project.World;
        bool Lacks<T>()
            where T : unmanaged =>
            targets.Any(t => world.IsAlive(t) && !world.Has<T>(t));

        return
        [
            new("Rigidbody", Lacks<Rigidbody>(), () => AddComponent(targets, TypeRegistry.GetComponent<Rigidbody>())),
            new("Collider", Lacks<Collider>(), () => AddComponent(targets, TypeRegistry.GetComponent<Collider>())),
            new("Rigidbody and box collider", Lacks<Rigidbody>() || Lacks<Collider>(), () => AddBody(targets)),
            new("Joint", Lacks<Joint>(), () => AddComponent(targets, TypeRegistry.GetComponent<Joint>())),
            new("Ragdoll", Lacks<Ragdoll>(), () => AddComponent(targets, TypeRegistry.GetComponent<Ragdoll>())),
            new("Force zone", Lacks<ForceZone>(), () => AddComponent(targets, TypeRegistry.GetComponent<ForceZone>())),
        ];
    }

    /// <summary>One entry of the <i>Navigation</i> menu of Add Component: what it is called, whether it would add anything, and what it does.</summary>
    /// <param name="Label">The text of the menu item.</param>
    /// <param name="Enabled">Some target still lacks what it adds.</param>
    /// <param name="Add">Adds it to every target that lacks it, as one step; false when nothing was added.</param>
    public sealed record NavigationEntry(string Label, bool Enabled, Func<bool> Add);

    /// <summary>The components the <i>Navigation</i> menu adds by itself, so that the flat list of every component does not show them twice (it still does when the person searches).</summary>
    public static bool IsNavigationComponent(string name) => name is nameof(NavMeshVolume) or nameof(NavArea) or nameof(NavObstacle) or nameof(NavLink) or nameof(NavAgent);

    /// <summary>The entries of the <i>Navigation</i> menu of Add Component for <paramref name="targets"/>: a volume (which is baked into a mesh), an area, an obstacle, a link and an agent.</summary>
    public IReadOnlyList<NavigationEntry> NavigationMenu(IReadOnlyList<Entity> targets)
    {
        World world = project.World;
        NavigationEntry Entry<T>(string label)
            where T : unmanaged =>
            new(label, targets.Any(t => world.IsAlive(t) && !world.Has<T>(t)), () => AddComponent(targets, TypeRegistry.GetComponent<T>()));

        return
        [
            Entry<NavMeshVolume>("Navigation volume"),
            Entry<NavArea>("Navigation area"),
            Entry<NavObstacle>("Navigation obstacle"),
            Entry<NavLink>("Navigation link"),
            Entry<NavAgent>("Navigation agent"),
        ];
    }

    /// <summary>
    /// Gives every target that lacks them a <see cref="Rigidbody"/> (its default: dynamic, the usual damping) and a box <see cref="Collider"/> fitted to the model the entity draws (the collider's size and center are written
    /// from the model's bounds; with no model the box is 1 by 1 by 1), as one step. False when every target had both.
    /// </summary>
    public bool AddBody(IReadOnlyList<Entity> targets)
    {
        World world = project.World;
        ComponentInfo bodyInfo = TypeRegistry.GetComponent<Rigidbody>();
        ComponentInfo colliderInfo = TypeRegistry.GetComponent<Collider>();
        Entity body = world.RegisterComponent(bodyInfo);
        Entity collider = world.RegisterComponent(colliderInfo);
        byte[]? bodyBytes = ComponentDefaults.ValueFor(bodyInfo);
        var parts = new List<IEditCommand>();
        foreach (Entity target in targets.Where(world.IsAlive))
        {
            if (!world.Has(target, body))
            {
                parts.Add(new AddComponentCommand(project.WorldRef, target, body, bodyBytes));
            }

            if (!world.Has(target, collider))
            {
                Collider box = default;
                if (ColliderFit.TryGetBounds(project, target, out System.Numerics.Vector3 min, out System.Numerics.Vector3 max))
                {
                    box = ColliderFit.Fitted(in box, min, max);
                }

                parts.Add(new AddComponentCommand(project.WorldRef, target, collider, System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<Collider>(in box)).ToArray()));
            }
        }

        return Finish(parts, "Add Rigidbody and Collider");
    }

    /// <summary>
    /// The script files that can be added as behaviours (the packages' scripts, at their <c>mod://</c> addresses, except the entry scripts that run once), matching <paramref name="filter"/> as a part of the path,
    /// in path order. Whether a file is a behaviour module (it returns a table) is known when it is added (<see cref="AddBehaviour"/>), as a module's callbacks can only be read by running it.
    /// </summary>
    public List<string> BehaviourFiles(string filter)
    {
        Weft.Host.ScriptSession session = project.Session;
        return [.. session.Files!.EnumerateFiles("mod://", "*" + Weft.Content.Assets.AssetFormats.Luau.Extension, recursive: true)
            .Where(path => path.Contains(filter, StringComparison.OrdinalIgnoreCase) && !session.EntryScripts.Contains(path))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Adds the behaviour of the script at <paramref name="modulePath"/> to every target that does not have it, with the properties at the module's defaults, as one step. The module is run to read what it
    /// declares; <paramref name="error"/> says why it cannot be one (it fails, or returns no table). False when nothing was added.
    /// </summary>
    public bool AddBehaviour(IReadOnlyList<Entity> targets, string modulePath, out string? error)
    {
        error = null;
        World world = project.World;
        modulePath = project.Session.ModulePathOf(modulePath);
        if (project.Session.EntryScripts.Contains(modulePath))
        {
            error = $"{modulePath} is a script the package runs once when the game starts, not a behaviour: it would run again, in the editor.";
            return false;
        }

        ComponentInfo info;
        Entity id;
        byte[] initial;
        try
        {
            Weft.Scripting.BehaviourModule module = project.Session.BehaviourModules.Load(modulePath);
            id = Weft.Scripting.BehaviourModules.Define(world, module);
            info = world.GetComponentInfo(id)!;
            initial = module.DefaultsFor(info);
        }
        catch (Exception e) when (e is Weft.Scripting.ScriptException or Weft.Reflection.ValueException)
        {
            error = $"{modulePath} cannot be added as a behaviour: {e.Message}";
            return false;
        }

        List<IEditCommand> parts = [.. targets.Where(t => !world.Has(t, id)).Select(t => (IEditCommand)new AddComponentCommand(project.WorldRef, t, id, initial))];
        return Finish(parts, $"Add {info.Name}");
    }

    /// <summary>
    /// Makes every target that draws a model play what <paramref name="asset"/> names, as one step: a clip (<c>res://anims/walk.glb#Walk</c>), from its start and instead of the graph they had, or an animation graph (<c>.wagh</c>). Those
    /// without an <see cref="Animator"/> get one. False when nothing changed; <paramref name="error"/> says why, when the asset or the targets cannot be used.
    /// </summary>
    public bool SetAnimation(IReadOnlyList<Entity> targets, string asset, out string? error)
    {
        error = null;
        bool isGraph = AssetFormats.AnimationGraph.Matches(asset);
        string kind = isGraph ? "graph" : "clip";
        World world = project.World;
        List<Entity> models = [.. targets.Where(t => world.IsAlive(t) && world.Has<ModelRenderer>(t))];
        if (models.Count == 0)
        {
            error = $"An animation {kind} goes on an entity with a Model renderer.";
            return false;
        }

        uint handle = world.AssetHandleOf(isGraph ? AssetFormats.AnimationGraph.AssetType! : AssetCatalog.ClipType, project.Catalog.RefOf(asset));
        if (handle == 0)
        {
            error = $"{asset} could not be used as an animation {kind}: it is not there or does not load (the console says why).";
            return false;
        }

        ComponentInfo info = TypeRegistry.GetComponent<Animator>();
        Entity id = world.RegisterComponent(info);
        Animator fresh = isGraph ? Animator.Play() with { Graph = handle } : Animator.Play() with { Animation = handle };
        byte[] initial = System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<Animator>(in fresh)).ToArray();
        string name = $"Animate with {AssetCatalog.NameOf(asset)}";
        List<IEditCommand> parts = [.. models.Where(t => !world.Has(t, id)).Select(t => (IEditCommand)new AddComponentCommand(project.WorldRef, t, id, initial))];
        (int, byte[]) Region(string field, byte[] value) => (info.FindField(field)!.Offset, value);
        (int, byte[])[] regions = isGraph
            ? [Region(nameof(Animator.Graph), BitConverter.GetBytes(handle))]
            : [Region(nameof(Animator.Animation), BitConverter.GetBytes(handle)), Region(nameof(Animator.Graph), BitConverter.GetBytes(0u)), Region(nameof(Animator.Time), BitConverter.GetBytes(0f))];
        if (FieldEditCommands.SetRegions(project.WorldRef, [.. models.Where(t => world.Has(t, id))], id, regions, name) is { } change)
        {
            parts.Add(change);
        }

        if (parts.Count == 0)
        {
            return false;
        }

        project.History.Execute(new CompositeCommand(name, parts));
        project.History.Seal();
        return true;
    }

    /// <summary>Removes the component from every target that has it (an entity's <see cref="Transform"/> is never removed here), as one step.</summary>
    public bool RemoveComponent(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info)
    {
        World world = project.World;
        if (info.Name == nameof(Transform))
        {
            return false;
        }

        List<IEditCommand> parts = [.. targets.Where(t => world.Has(t, component)).Select(t => (IEditCommand)new RemoveComponentCommand(project.WorldRef, t, component))];
        return Finish(parts, $"Remove {info.Name}");
    }

    /// <summary>Puts the default of the component (what a behaviour's script declares, <see cref="ComponentDefaults"/>, or zeros) on every target that has it, as one step. False for a tag, or when they already have it.</summary>
    public bool ResetComponent(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info)
    {
        byte[]? value = DefaultsOf(info);
        if (value is null)
        {
            return false;
        }

        return Reset(targets, component, info, info.Fields, 0, value, $"Reset {info.Name}");
    }

    /// <summary>Puts the default of one field back on every target that has the component, as one step; the other fields keep their values.</summary>
    public bool ResetField(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, FieldDef field)
    {
        byte[]? value = DefaultsOf(info);
        if (value is null)
        {
            return false;
        }

        return Reset(targets, component, info, [field], field.Offset, value.AsSpan(field.Offset, field.Kind.SizeOf()), $"Reset {info.Name}.{field.Name}");
    }

    /// <summary>True when <paramref name="value"/>, the bytes of a field, are its default, or the component has none.</summary>
    public bool IsDefault(ComponentInfo info, FieldDef field, ReadOnlySpan<byte> value) =>
        DefaultsOf(info) is not { } defaults || value.SequenceEqual(defaults.AsSpan(field.Offset, field.Kind.SizeOf()));

    // What a new one starts as: what its script declares for a behaviour, else what is registered for the component, else zeros. Null for a tag.
    private byte[]? DefaultsOf(ComponentInfo info) => project.World.BehaviourDefaults(info) ?? ComponentDefaults.ValueFor(info);

    private bool Reset(IReadOnlyList<Entity> targets, Entity component, ComponentInfo info, IReadOnlyList<FieldDef> fields, int offset, ReadOnlySpan<byte> value, string name)
    {
        bool done = ExecuteForgetting(FieldEditCommands.SetBytes(project.WorldRef, targets, component, offset, value, name), targets, component, info, fields, name);
        Seal();
        return done;
    }

    private bool Finish(List<IEditCommand> parts, string name)
    {
        if (parts.Count == 0)
        {
            return false;
        }

        project.History.Execute(parts.Count == 1 ? parts[0] : new CompositeCommand(name, parts));
        project.History.Seal();
        return true;
    }

    private bool Execute(IEditCommand? command)
    {
        if (command is null)
        {
            return false;
        }

        project.History.Execute(command);
        return true;
    }
}
