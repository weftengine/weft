using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Weft.Ecs;
using Weft.Editor.Editing;
using Weft.Navigation;
using Weft.Reflection;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws the navigation components, past the generic rows. A <see cref="NavMeshVolume"/> has a <i>Fit to model bounds</i> button under its size (the box of every static collider of the scene, one step to
/// undo), and under its mesh the <i>Bake</i> button, a progress bar and <i>Cancel</i> while it bakes, what the last bake said and a line when the file was baked with other settings than the volume has now. A
/// <see cref="NavArea"/> says what its area number does (0 cuts a hole) and shows its cost only for a walkable area. A <see cref="NavObstacle"/> shows the radius and height of a cylinder or the size of a box, not both.
/// A <see cref="NavLink"/> shows its end only when it leads to no entity, the jump height only of a jump and the cost only of an area of its own, and says why no path goes through it when none does. Each row is
/// a field drawer or a visibility rule of <see cref="DrawerTable"/>, so prefab overrides, <i>Reset to default</i>, tooltips and undo are the generic ones.
/// </summary>
internal static class NavigationRows
{
    private const string VolumeName = nameof(NavMeshVolume);
    private const string AreaName = nameof(NavArea);
    private const string ObstacleName = nameof(NavObstacle);
    private const string LinkName = nameof(NavLink);

    /// <summary>Registers the visibility rules and the drawers of the navigation components in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table)
    {
        table.RegisterField(VolumeName, nameof(NavMeshVolume.Size), DrawVolumeSize);
        table.RegisterField(VolumeName, nameof(NavMeshVolume.NavMesh), DrawMesh);

        table.RegisterField(AreaName, nameof(NavArea.Size), DrawAreaSize);
        table.RegisterField(AreaName, nameof(NavArea.Area), DrawAreaNumber);
        table.RegisterVisibility(AreaName, nameof(NavArea.Cost), (project, entity) => AreaOf(project, entity) != 0);

        table.RegisterVisibility(ObstacleName, nameof(NavObstacle.Radius), (project, entity) => ShapeOf(project, entity) == NavObstacleShape.Cylinder);
        table.RegisterVisibility(ObstacleName, nameof(NavObstacle.Height), (project, entity) => ShapeOf(project, entity) == NavObstacleShape.Cylinder);
        table.RegisterVisibility(ObstacleName, nameof(NavObstacle.Size), (project, entity) => ShapeOf(project, entity) == NavObstacleShape.Box);
        table.RegisterField(ObstacleName, nameof(NavObstacle.Shape), DrawObstacleShape);

        table.RegisterField(LinkName, nameof(NavLink.Target), DrawLinkTarget);
        table.RegisterVisibility(LinkName, nameof(NavLink.End), (project, entity) => LinkOf(project, entity).Target.Id == 0);
        table.RegisterVisibility(LinkName, nameof(NavLink.JumpHeight), (project, entity) => LinkOf(project, entity).Motion == NavLinkMotion.Jump);
        table.RegisterVisibility(LinkName, nameof(NavLink.Cost), (project, entity) => LinkOf(project, entity).Area >= 2);
    }

    private static bool Alive(EditorProject project, Entity entity) => entity.Id != 0 && project.World.IsAlive(entity);

    private static byte AreaOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out NavArea area) ? area.Area : (byte)0;

    private static NavObstacleShape ShapeOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out NavObstacle obstacle) ? obstacle.Shape : NavObstacleShape.Cylinder;

    private static NavLink LinkOf(EditorProject project, Entity entity) =>
        Alive(project, entity) && project.World.TryGet(entity, out NavLink link) ? link : default;

    // ---- NavMeshVolume ------------------------------------------------------------------------------------------------------------

    private static bool DrawVolumeSize(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Numbers(in edit);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity))
        {
            return changed;
        }

        string? whyNot = NavigationFit.WhyNot(edit.Project);
        bool can = whyNot is null;
        edit.Ui.BeginDisabled(!can);
        if (edit.Ui.Button("Fit to model bounds") && can)
        {
            _ = NavigationFit.Fit(edit.Project, edit.Project.Selected.Items);
        }

        edit.Ui.EndDisabled();
        edit.Ui.Tooltip(whyNot
            ?? "Sizes the volume to the box of every static collider of the scene (a Collider that is on no rigidbody, or on a static one), with the agent's height added above, and moves the entity to its centre. One step to undo.");
        Span<float> side = [MemoryMarshal.Read<float>(edit.Bytes), MemoryMarshal.Read<float>(edit.Bytes[4..]), MemoryMarshal.Read<float>(edit.Bytes[8..])];
        if (side[0] == 0 || side[1] == 0 || side[2] == 0)
        {
            edit.Ui.Text("A side of 0 is the usual 20 by 10 by 20 metres.");
        }

        return changed;
    }

    private static bool DrawMesh(in FieldEdit edit)
    {
        var row = new FieldEdit(edit.Component, edit.Field, edit.Bytes, edit.Mixed, edit.Project, edit.Ui, edit.Label, edit.Entity, "none (bake it)");
        bool changed = BuiltInDrawers.AssetReference(in row);
        if (edit.Mixed || !Alive(edit.Project, edit.Entity))
        {
            return changed;
        }

        EditorProject project = edit.Project;
        NavigationBaker baker = project.NavigationBaker;
        List<Entity> volumes = [.. project.Selected.Items.Where(e => project.World.IsAlive(e) && project.World.Has<NavMeshVolume>(e))];
        if (volumes.Count == 0)
        {
            volumes.Add(edit.Entity);
        }

        Entity self = edit.Entity;
        if (baker.IsBaking(self))
        {
            edit.Ui.Progress(baker.Progress(self), $"Baking {(int)(baker.Progress(self) * 100)}%");
            if (edit.Ui.Button("Cancel"))
            {
                baker.Cancel(self);
            }

            edit.Ui.Tooltip("Stops the bake. Nothing is saved and the volume does not change.");
        }
        else
        {
            string? why = volumes.Select(baker.WhyNot).FirstOrDefault(static w => w is not null);
            bool queued = volumes.Any(baker.IsQueued);
            edit.Ui.BeginDisabled(why is not null || queued);
            string label = volumes.Count > 1 ? $"Bake {volumes.Count} volumes" : "Bake";
            if (edit.Ui.Button(label) && why is null && !queued)
            {
                foreach (Entity volume in volumes)
                {
                    _ = baker.Start(volume);
                }
            }

            edit.Ui.EndDisabled();
            edit.Ui.Tooltip(why ?? (queued
                ? "This volume is waiting for its turn to bake."
                : "Bakes the mesh from the static colliders inside the volume (the scene as it is now, unsaved changes included), saves it as a .wnav file next to the scene and sets this field to it. One step to undo; the file stays. The editor goes on while it bakes."));
            if (why is null && edit.Entity == self && baker.FileNameOf(self) is { } name && Alive(project, self) && project.World.TryGet(self, out NavMeshVolume volumeValue) && volumeValue.NavMesh == 0)
            {
                edit.Ui.Text($"No mesh yet: Bake saves it as {name}.");
            }
        }

        if (baker.IsQueued(self) && !baker.IsBaking(self))
        {
            edit.Ui.Text($"Waiting for its turn ({baker.Pending} to bake).");
        }

        if (baker.MessageOf(self) is { } message && !baker.IsQueued(self))
        {
            if (message.StartsWith("Saved ", StringComparison.Ordinal))
            {
                // After an undo the field is empty again: the file stays, but the line would say a mesh is set.
                if (Alive(project, self) && project.World.TryGet(self, out NavMeshVolume saved) && saved.NavMesh != 0)
                {
                    edit.Ui.Text(message);
                }
            }
            else if (message.StartsWith("Cancelled", StringComparison.Ordinal))
            {
                edit.Ui.Text(message);
            }
            else
            {
                edit.Ui.ErrorText(message);
            }
        }

        if (baker.StaleWarning(self) is { } stale)
        {
            edit.Ui.ErrorText(stale);
        }

        return changed;
    }

    // ---- NavArea ------------------------------------------------------------------------------------------------------------------

    private static bool DrawAreaSize(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Numbers(in edit);
        if (!edit.Mixed && edit.Bytes.Length >= 3 * sizeof(float) && (MemoryMarshal.Read<float>(edit.Bytes) == 0 || MemoryMarshal.Read<float>(edit.Bytes[4..]) == 0 || MemoryMarshal.Read<float>(edit.Bytes[8..]) == 0))
        {
            edit.Ui.Text("A side of 0 is 4 metres.");
        }

        return changed;
    }

    private static bool DrawAreaNumber(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Numbers(in edit);
        if (edit.Mixed)
        {
            return changed;
        }

        edit.Ui.Text(edit.Bytes[0] == 0
            ? "Area 0 cuts a hole: nothing inside is walkable, and agents keep their radius away from it."
            : $"Area {edit.Bytes[0].ToString(CultureInfo.InvariantCulture)} marks the ground inside it (plain ground is area 1): queries can give it a cost or leave it out. Re-bake the volume after a change.");
        return changed;
    }

    // ---- NavObstacle --------------------------------------------------------------------------------------------------------------

    private static bool DrawObstacleShape(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Enum(in edit);
        if (!edit.Mixed)
        {
            edit.Ui.Text("An obstacle only cuts a mesh that is baked as Dynamic (a volume's Dynamic box); the mesh follows it as it moves.");
        }

        return changed;
    }

    // ---- NavLink ------------------------------------------------------------------------------------------------------------------

    private static bool DrawLinkTarget(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.EntityReference(in edit);
        EditorProject project = edit.Project;
        if (edit.Mixed || project.InPrefabMode || !Alive(project, edit.Entity))
        {
            return changed;
        }

        // Editing runs nothing: the links are put in the meshes here. While the game plays, its own update has done it.
        if (!project.IsPlaying)
        {
            project.Session.Navigation.Refresh();
        }

        edit.Ui.Text(project.Session.Navigation.WhyNotConnected(edit.Entity) is { } why ? "No path goes through this link. " + why : "Connected: paths go through this link.");
        return changed;
    }
}
