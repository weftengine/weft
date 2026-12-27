using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.DevTools;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Editor.Icons;
using Weft.Editor.Inspector;
using Weft.Native.CImGui;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Panels;

/// <summary>
/// The components of the selected entities, drawn from the registry's descriptions through <see cref="InspectorView"/> and the <see cref="InspectorDrawers"/> table. With several entities selected it
/// shows the active entity's components that all of them have, and an edit changes every selected entity. This is the window around it: the name, the component headings with their menus, and the
/// <i>Add component</i> popup; every change is a command on the history, and the changes of one drag are one step.
/// </summary>
public sealed unsafe class InspectorPanel
{
    private readonly ImGuiInspectorUi _ui = new();
    private string _filter = "";
    private string _nameText = "";
    private Entity? _nameFor;
    private World? _nameWorld;
    private bool _nameActive; // the name is being typed
    private EditorProject? _viewFor;
    private InspectorView? _view;
    private InspectorEditor? _editor;
    private PrefabInspectorModel? _prefabModel;
    private readonly AssetInspectorPanel _asset = new();
    private InspectorFocus? _focus;
    private EditorProject? _focusFor;

    public void Draw(EditorContext ctx)
    {
        if (!Ui.Begin("Inspector"))
        {
            Ui.End();
            return;
        }

        EditorProject project = ctx.Project;
        if (!ReferenceEquals(_focusFor, project))
        {
            _focus?.Detach();
            _focus = new InspectorFocus(project);
            _focusFor = project;
        }

        // The inspector follows the selection that changed last: an asset of the asset browser shows its import settings and a preview.
        if (_focus!.AssetPath is { } assetPath)
        {
            _asset.Draw(ctx, assetPath);
            Ui.End();
            return;
        }

        World world = project.World;
        if (project.Selection is not { } entity)
        {
            Ui.Text("Nothing selected.");
            Ui.End();
            return;
        }

        if (_viewFor != project || _view is null || _editor is null || _prefabModel is null)
        {
            _viewFor = project;
            _view = new InspectorView(project);
            _editor = new InspectorEditor(project);
            _prefabModel = new PrefabInspectorModel(project);
        }

        IReadOnlyList<Entity> targets = _editor.Targets;
        bool locked = project.IsPlaying;
        if (!_nameActive || _nameFor != entity || !ReferenceEquals(_nameWorld, world))
        {
            _nameFor = entity;
            _nameWorld = world;
            _nameText = world.GetName(entity) ?? ""; // what it is called now: it can be renamed elsewhere, and what was typed and not confirmed is not its name
        }

        PrefabEntityInfo? prefab = targets.Count == 1 ? _prefabModel.Watch(entity) : null;
        if (prefab is not null)
        {
            if (DrawPrefabBanner(ctx, project, prefab, locked))
            {
                Ui.End();
                return;
            }

            Ui.Separator();
        }

        _ui.Icons = ctx.Icons;
        IconUi.Inline(ctx.Icons, IconCatalog.ForEntity(world, entity), field: true);
        bool nameOverridden = prefab?.IsNameOverridden == true;
        _ui.BeginOverridden(nameOverridden);
        ImGui.BeginDisabled(locked);

        // The name on the row of the picture, and the entity's number after it in grey (it is a detail, not a field): no "Name" label, the field is the name.
        string idText = $"#{entity.Id & 0xFFFFFFFF}";
        ImGui.SetNextItemWidth(Math.Max(Gui.Scaled(60f), Gui.Available.X - IconUi.TextWidth(idText) - Gui.ItemSpacing));
        if (Gui.InputText("##entity_name", ref _nameText, ImGuiInputTextFlags.EnterReturnsTrue, hint: "Name"))
        {
            _ = project.Rename(entity, _nameText);
        }

        _nameActive = ImGui.IsItemActive();

        ImGui.EndDisabled();
        _ui.EndOverridden(nameOverridden);
        if (!locked && nameOverridden && prefab is not null && Gui.BeginContextMenu("name_menu"))
        {
            PrefabOverride nameOverride = prefab.EntityOverrides.First(static o => o.Kind == PrefabOverrideKind.Name);
            if (IconUi.MenuItem(ctx.Icons, IconId.Undo, "Revert name to prefab"))
            {
                if (!_prefabModel.TryRevert(prefab, [nameOverride], out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            }

            if (IconUi.MenuItem(ctx.Icons, IconId.Save, "Apply name to prefab", null, prefab.CanApplyToSource))
            {
                if (!_prefabModel.TryApply(prefab, [nameOverride], prefab.IsNested ? PrefabApplyTarget.SourcePrefab : PrefabApplyTarget.InstancePrefab, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            }

            Gui.EndPopup();
        }

        Gui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColorVec4(ImGuiCol.Text, EditorTheme.TextMutedVec);
        Ui.Text(idText);
        ImGui.PopStyleColor(1);
        Gui.Tooltip($"Entity {entity.Id & 0xFFFFFFFF}");
        if (locked)
        {
            Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), "Playing: the values are the game's, stop to edit.");
        }


        if (targets.Count > 1)
        {
            Ui.Text($"{targets.Count} entities selected: the active one's values, and the components all of them have. An edit changes every one.");
        }

        Ui.Separator();

        foreach ((Entity id, ComponentInfo info) in _editor.SharedComponents(entity, targets))
        {
            if (info.Name is nameof(EditorOnly) or nameof(ParentAnchor))
            {
                continue;
            }

            Gui.PushId((int)(id.Id & 0x7FFFFFFF));
            bool compOverridden = prefab is not null && prefab.IsComponentOverridden(info.Name);
            if (compOverridden)
            {
                ImGui.PushStyleColorVec4(ImGuiCol.Text, PrefabBreadcrumb.PrefabColor);
            }

            // The computed world transform is read-only and says the same as Transform with the parents applied: it starts closed, so the inspector is not doubled (a click opens it, and it stays open).
            ImGuiTreeNodeFlags headerFlags = ImGuiTreeNodeFlags.Framed | ImGuiTreeNodeFlags.SpanAvailWidth | (info.Name == nameof(WorldTransform) ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen);
            EditorTheme.PushPanelHeader();
            bool open = IconUi.TreeNode(ctx.Icons, IconCatalog.ForComponent(info.Name), FieldLabels.Humanize(info.Name) + "##" + info.Name, headerFlags);
            EditorTheme.PopRow();
            if (compOverridden)
            {
                ImGui.PopStyleColor(1);
            }

            if (info.IsBehaviour)
            {
                Gui.Tooltip($"{info.Name}: the behaviour of {Weft.Scripting.BehaviourModules.PathOf(world, info)}");
            }
            else if (FieldLabels.Humanize(info.Name) != info.Name)
            {
                Gui.Tooltip(info.Name);
            }

            if (!locked && Gui.BeginContextMenu())
            {
                if (compOverridden && prefab is not null)
                {
                    if (IconUi.MenuItem(ctx.Icons, IconId.Undo, "Revert component to prefab"))
                    {
                        if (!_prefabModel.TryRevert(prefab, prefab.ComponentOverrides(info.Name), out string? error) && error is not null)
                        {
                            ctx.Message = error;
                        }
                    }

                    if (IconUi.MenuItem(ctx.Icons, IconId.Save, "Apply component to prefab", null, prefab.CanApplyToSource))
                    {
                        PrefabApplyTarget target = prefab.IsNested ? PrefabApplyTarget.SourcePrefab : PrefabApplyTarget.InstancePrefab;
                        if (!_prefabModel.TryApply(prefab, prefab.ComponentOverrides(info.Name), target, out string? error) && error is not null)
                        {
                            ctx.Message = error;
                        }
                    }

                    Ui.Separator();
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Undo, "Reset to default", null, !info.IsTag))
                {
                    _editor.ResetComponent(targets, id, info);
                }

                if (IconUi.MenuItem(ctx.Icons, IconId.Delete, "Remove component", null, info.Name != nameof(Transform)))
                {
                    _editor.RemoveComponent(targets, id, info);
                }

                Gui.EndPopup();
            }

            if (open)
            {
                if (info.IsTag)
                {
                    Ui.Text("(a tag: it has no fields)");
                }
                else
                {
                    _view.DrawComponent(
                        _ui,
                        targets,
                        entity,
                        id,
                        info,
                        locked,
                        prefab,
                        o =>
                        {
                            if (!_prefabModel.TryRevert(prefab!, [o], out string? error) && error is not null)
                            {
                                ctx.Message = error;
                            }
                        },
                        o =>
                        {
                            PrefabApplyTarget target = prefab!.IsNested ? PrefabApplyTarget.SourcePrefab : PrefabApplyTarget.InstancePrefab;
                            if (!_prefabModel.TryApply(prefab, [o], target, out string? error) && error is not null)
                            {
                                ctx.Message = error;
                            }
                        });
                }

                Gui.TreePop();
            }

            Gui.PopId();
        }

        Ui.Separator();
        ImGui.BeginDisabled(locked);
        if (IconUi.Button(ctx.Icons, IconId.New, "Add component", new System.Numerics.Vector2(-1, 0)))
        {
            Gui.OpenPopup("add_component");
        }

        ImGui.EndDisabled();
        DrawAddPopup(ctx, targets, _editor);
        if (!locked)
        {
            AcceptScriptDrop(ctx, targets);
        }

        Ui.End();
    }

    private bool DrawPrefabBanner(EditorContext ctx, EditorProject project, PrefabEntityInfo prefab, bool locked)
    {
        uint tint = prefab.IsMissing ? EditorTheme.Error.ToAbgr() : EditorTheme.PrefabText.ToAbgr();
        IconUi.Inline(ctx.Icons, IconId.Prefab, tint: tint);
        if (prefab.IsMissing)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), prefab.DisplayName + " (missing)");
        }
        else
        {
            ImGui.PushStyleColorVec4(ImGuiCol.Text, PrefabBreadcrumb.PrefabColor);
            Ui.Text(prefab.DisplayName);
            ImGui.PopStyleColor(1);
        }

        if (prefab.PrefabPath is { } path)
        {
            Gui.Tooltip(path);
        }

        bool switchedStage = false;
        ImGui.BeginDisabled(locked || prefab.IsMissing || prefab.PrefabPath is null);
        if (IconUi.SmallButton(ctx.Icons, IconId.OpenExternal, "Open"))
        {
            if (project.TryOpenPrefab(prefab.PrefabPath!, out string? error))
            {
                switchedStage = true;
            }
            else if (error is not null)
            {
                ctx.Message = error;
            }
        }

        ImGui.EndDisabled();
        if (switchedStage)
        {
            return true;
        }

        Gui.SameLine();
        int count = prefab.Overrides.Count;
        ImGui.BeginDisabled(count == 0);
        if (Gui.SmallButton($"Overrides ({count})"))
        {
            Gui.OpenPopup("prefab_overrides");
        }

        ImGui.EndDisabled();
        DrawOverridesPopup(ctx, project.World, prefab, locked);

        if (prefab.IsInstanceRoot && !prefab.IsNested)
        {
            Gui.SameLine();
            ImGui.BeginDisabled(locked);
            if (Gui.SmallButton("Unpack"))
            {
                if (prefab.HasNestedInstances)
                {
                    Gui.OpenPopup("unpack_menu");
                }
                else if (!project.TryUnpackPrefab(prefab.InstanceRoot, completely: false, out _, out string? error) && error is not null)
                {
                    ctx.Message = error;
                }
            }

            ImGui.EndDisabled();
            if (Gui.BeginPopup("unpack_menu"))
            {
                if (Gui.MenuItem("Unpack"))
                {
                    if (!project.TryUnpackPrefab(prefab.InstanceRoot, completely: false, out _, out string? error) && error is not null)
                    {
                        ctx.Message = error;
                    }
                }

                if (Gui.MenuItem("Unpack completely"))
                {
                    if (!project.TryUnpackPrefab(prefab.InstanceRoot, completely: true, out _, out string? error) && error is not null)
                    {
                        ctx.Message = error;
                    }
                }

                Gui.EndPopup();
            }
        }

        return false;
    }

    private void DrawOverridesPopup(EditorContext ctx, World world, PrefabEntityInfo prefab, bool locked)
    {
        if (!Gui.BeginPopup("prefab_overrides"))
        {
            return;
        }

        if (prefab.Overrides.Count == 0)
        {
            Ui.Text("No overrides.");
            Gui.EndPopup();
            return;
        }

        for (int i = 0; i < prefab.Overrides.Count; i++)
        {
            PrefabOverride o = prefab.Overrides[i];
            Gui.PushId(i);
            Ui.Text(PrefabInspectorModel.Describe(world, o));
            if (!locked)
            {
                Gui.SameLine(12f);
                if (o.Kind == PrefabOverrideKind.Unapplied)
                {
                    if (Gui.SmallButton("Drop"))
                    {
                        if (!_prefabModel!.TryRevert(prefab, [o], out string? error) && error is not null)
                        {
                            ctx.Message = error;
                        }

                        Gui.ClosePopup();
                    }
                }
                else
                {
                    if (Gui.SmallButton("Revert"))
                    {
                        if (!_prefabModel!.TryRevert(prefab, [o], out string? error) && error is not null)
                        {
                            ctx.Message = error;
                        }

                        Gui.ClosePopup();
                    }

                    if (prefab.CanApply)
                    {
                        Gui.SameLine();
                        if (!prefab.IsNested)
                        {
                            if (Gui.SmallButton("Apply"))
                            {
                                if (!_prefabModel!.TryApply(prefab, [o], PrefabApplyTarget.InstancePrefab, out string? error) && error is not null)
                                {
                                    ctx.Message = error;
                                }

                                Gui.ClosePopup();
                            }
                        }
                        else
                        {
                            if (Gui.SmallButton("Apply..."))
                            {
                                Gui.OpenPopup("apply_target");
                            }

                            if (Gui.BeginPopup("apply_target"))
                            {
                                string innerName = prefab.DisplayName;
                                string outerName = prefab.OutermostPrefabPath is { } op ? Weft.Content.FileSystem.VfsPath.FileName(op) : "outer prefab";
                                if (Gui.MenuItem($"To {innerName}", enabled: prefab.CanApplyToSource))
                                {
                                    if (!_prefabModel!.TryApply(prefab, [o], PrefabApplyTarget.SourcePrefab, out string? error) && error is not null)
                                    {
                                        ctx.Message = error;
                                    }

                                    Gui.ClosePopup();
                                }

                                if (Gui.MenuItem($"To {outerName}", enabled: prefab.CanApplyToInstance))
                                {
                                    if (!_prefabModel!.TryApply(prefab, [o], PrefabApplyTarget.InstancePrefab, out string? error) && error is not null)
                                    {
                                        ctx.Message = error;
                                    }

                                    Gui.ClosePopup();
                                }

                                Gui.EndPopup();
                            }
                        }
                    }
                }
            }

            Gui.PopId();
        }

        if (!locked)
        {
            Ui.Separator();
            if (prefab.ApplicableOverrides.Count > 0)
            {
                if (Gui.Button("Revert all"))
                {
                    if (!_prefabModel!.TryRevertAll(prefab, out string? error) && error is not null)
                    {
                        ctx.Message = error;
                    }

                    Gui.ClosePopup();
                }

                if (prefab.CanApply)
                {
                    Gui.SameLine();
                    if (!prefab.IsNested)
                    {
                        if (Gui.Button("Apply all"))
                        {
                            if (!_prefabModel!.TryApplyAll(prefab, PrefabApplyTarget.InstancePrefab, out string? error) && error is not null)
                            {
                                ctx.Message = error;
                            }

                            Gui.ClosePopup();
                        }
                    }
                    else
                    {
                        if (Gui.Button("Apply all..."))
                        {
                            Gui.OpenPopup("apply_all_target");
                        }

                        if (Gui.BeginPopup("apply_all_target"))
                        {
                            string innerName = prefab.DisplayName;
                            string outerName = prefab.OutermostPrefabPath is { } op ? Weft.Content.FileSystem.VfsPath.FileName(op) : "outer prefab";
                            if (Gui.MenuItem($"To {innerName}", enabled: prefab.CanApplyToSource))
                            {
                                if (!_prefabModel!.TryApplyAll(prefab, PrefabApplyTarget.SourcePrefab, out string? error) && error is not null)
                                {
                                    ctx.Message = error;
                                }

                                Gui.ClosePopup();
                            }

                            if (Gui.MenuItem($"To {outerName}", enabled: prefab.CanApplyToInstance))
                            {
                                if (!_prefabModel!.TryApplyAll(prefab, PrefabApplyTarget.InstancePrefab, out string? error) && error is not null)
                                {
                                    ctx.Message = error;
                                }

                                Gui.ClosePopup();
                            }

                            Gui.EndPopup();
                        }
                    }
                }
            }

            if (prefab.UnappliedOverrides.Count > 0)
            {
                if (prefab.ApplicableOverrides.Count > 0)
                {
                    Gui.SameLine();
                }

                if (Gui.Button("Drop unapplied"))
                {
                    if (!_prefabModel!.TryDropUnapplied(prefab, out string? error) && error is not null)
                    {
                        ctx.Message = error;
                    }

                    Gui.ClosePopup();
                }
            }
        }

        Gui.EndPopup();
    }

    /// <summary>A script dragged from the Assets panel onto the inspector (anywhere in the window) becomes a behaviour of the selected entities.</summary>
    private void AcceptScriptDrop(EditorContext ctx, IReadOnlyList<Entity> targets)
    {
        ImVec2 position = ImGui.GetWindowPos();
        ImVec2 size = ImGui.GetWindowSize();
        var area = new ImRect { Min = position, Max = new ImVec2 { X = position.X + size.X, Y = position.Y + size.Y } };
        uint dropId;
        fixed (byte* name = Weft.Interop.Utf8.ToZeroTerminated("##behaviour_drop"))
        {
            dropId = ImGui.GetIDStr(name);
        }

        if (!ImGui.BeginDragDropTargetCustom(area, dropId))
        {
            return;
        }

        if (Gui.AcceptText("ASSET") is { } path && AssetFormats.Luau.Matches(path))
        {
            if (!_editor!.AddBehaviour(targets, path, out string? error) && error is not null)
            {
                ctx.Message = error;
            }
        }

        Gui.EndDropTarget();
    }

    private void DrawAddPopup(EditorContext ctx, IReadOnlyList<Entity> targets, InspectorEditor editor)
    {
        if (!Gui.BeginPopup("add_component"))
        {
            return;
        }

        EditorIcons? icons = ctx.Icons;
        Gui.InputText("##filter", ref _filter);
        foreach (ComponentInfo info in editor.AddCandidates(targets, _filter).Where(info => _filter.Length > 0 || !InspectorEditor.IsPhysicsComponent(info.Name) && !InspectorEditor.IsNavigationComponent(info.Name)))
        {
            if (IconUi.MenuItem(icons, IconCatalog.ForComponent(info.Name), FieldLabels.Humanize(info.Name) + "##" + info.Name))
            {
                editor.AddComponent(targets, info);
                Gui.ClosePopup();
            }
        }

        // The physics components, with a shortcut for the usual body.
        if (_filter.Length == 0 && IconUi.BeginMenu(icons, IconId.Body, "Physics"))
        {
            foreach (InspectorEditor.PhysicsEntry entry in editor.PhysicsMenu(targets))
            {
                if (IconUi.MenuItem(icons, IconId.Body, entry.Label, null, entry.Enabled))
                {
                    _ = entry.Add();
                    Gui.ClosePopup();
                }
            }

            Gui.EndMenu();
        }

        // The navigation components.
        if (_filter.Length == 0 && IconUi.BeginMenu(icons, IconId.Forward, "Navigation"))
        {
            foreach (InspectorEditor.NavigationEntry entry in editor.NavigationMenu(targets))
            {
                if (IconUi.MenuItem(icons, IconId.Forward, entry.Label, null, entry.Enabled))
                {
                    _ = entry.Add();
                    Gui.ClosePopup();
                }
            }

            Gui.EndMenu();
        }

        // The scripts of the game: each is a behaviour (the module's own callbacks and properties) the entity gets.
        Ui.Separator();
        if (Gui.BeginMenu("Behaviour"))
        {
            foreach (string path in editor.BehaviourFiles(_filter))
            {
                if (Gui.MenuItem(path))
                {
                    if (!editor.AddBehaviour(targets, path, out string? error) && error is not null)
                    {
                        ctx.Message = error;
                    }

                    Gui.ClosePopup();
                }
            }

            Gui.EndMenu();
        }

        Gui.EndPopup();
    }
}
