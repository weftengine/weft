using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws a <see cref="Ragdoll"/>, past the generic rows: under the mode, what the model on the entity was imported with (<i>Model ragdoll: 15 parts</i>), or where to ask for one when it has none
/// or there is no model. Each row is a field drawer of <see cref="DrawerTable"/>, so prefab overrides, <i>Reset to default</i>, tooltips and undo are the generic ones.
/// </summary>
internal static class RagdollRows
{
    private const string Name = nameof(Ragdoll);

    /// <summary>Registers the drawers of <see cref="Ragdoll"/> in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table) => table.RegisterField(Name, nameof(Ragdoll.Mode), DrawMode);

    private static bool DrawMode(in FieldEdit edit)
    {
        bool changed = BuiltInDrawers.Enum(in edit);
        World world = edit.Project.World;
        if (edit.Mixed || edit.Entity.Id == 0 || !world.IsAlive(edit.Entity))
        {
            return changed;
        }

        if (!world.TryGet(edit.Entity, out ModelRenderer renderer) || renderer.Model == 0)
        {
            edit.Ui.ErrorText("Needs a Model renderer with a skinned model on this entity.");
            return changed;
        }

        if (edit.Project.Session.Models.PathOf(renderer.Model) is not { } path)
        {
            edit.Ui.Text("The model has no file, so it has no ragdoll.");
            return changed;
        }

        int parts = edit.Project.ModelRagdolls.PartCountOf(path);
        if (parts > 0)
        {
            edit.Ui.Text($"Model ragdoll: {parts} parts");
        }
        else if (edit.Project.ModelRagdolls.ProblemOf(path) is null)
        {
            edit.Ui.ErrorText("The model has no ragdoll: turn on Make a ragdoll in the model's import settings (Assets panel: select the model).");
        }

        return changed;
    }
}
