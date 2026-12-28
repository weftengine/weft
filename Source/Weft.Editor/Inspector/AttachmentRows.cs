using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Animation;

namespace Weft.Editor.Inspector;

/// <summary>
/// How the inspector draws a field that names a joint or a socket (the asset type <c>joint</c>: <see cref="Attachment.Joint"/>, and what a game's own components have of it): the name on a button that lists the sockets and the joints
/// of the model, the joints as the tree they are, and a line that says why nothing is attached when the parent has no model.
/// </summary>
internal static class AttachmentRows
{
    /// <summary>The asset type of a field that names a joint.</summary>
    public const string JointType = "joint";

    /// <summary>Registers the drawer in <paramref name="table"/>.</summary>
    public static void RegisterIn(DrawerTable table) => table.RegisterAssetType(JointType, Draw);

    /// <summary>The sockets, then the joints as a tree: the names that the popup lists for <paramref name="model"/>.</summary>
    public static List<ListedName> NamesOf(ModelLibrary models, uint model, bool withSockets = true)
    {
        IReadOnlyList<ModelJoint> joints = models.JointsOf(model);
        List<ListedName> names = [.. joints.Where(j => withSockets && j.IsSocket).Select(j => new ListedName(j.Name, 0, "socket"))];
        HashSet<string> sockets = [.. names.Select(n => n.Name)];
        ILookup<int, int> below = Enumerable.Range(0, joints.Count).Where(i => !joints[i].IsSocket).ToLookup(i => joints[i].Parent);
        var next = new Stack<(int Joint, int Depth)>(below[-1].Reverse().Select(i => (i, 0)));
        while (next.TryPop(out (int Joint, int Depth) at))
        {
            // A joint that has the name of a socket cannot be named: the socket goes before it.
            if (!sockets.Contains(joints[at.Joint].Name))
            {
                names.Add(new ListedName(joints[at.Joint].Name, at.Depth));
            }

            foreach (int child in below[at.Joint].Reverse())
            {
                next.Push((child, at.Depth + 1));
            }
        }

        return names;
    }

    private static bool Draw(in FieldEdit edit)
    {
        if (edit.Bytes.Length < sizeof(uint))
        {
            return false;
        }

        // What is attached hangs from its parent's model. A component of a game that names a joint means its own entity's, when that has a model.
        World world = edit.Project.World;
        Entity entity = edit.Entity;
        Entity parent = entity.Id == 0 ? default : world.GetParent(entity);
        bool attachment = edit.Component.Name == nameof(Attachment);
        bool carries = edit.Component.Name == nameof(RootMotion);
        Entity character = !attachment && entity.Id != 0 && world.Has<ModelRenderer>(entity) ? entity : parent;
        ModelLibrary models = edit.Project.Session.Models;
        uint model = !character.IsNull && world.TryGet(character, out ModelRenderer renderer) ? renderer.Model : 0;
        List<ListedName> names = NamesOf(models, model, withSockets: !carries);

        uint handle = MemoryMarshal.Read<uint>(edit.Bytes);
        AssetFieldResult result = edit.Ui.NameReference(edit.Label, ViewOf(in edit, handle, models, model, names, carries), carries ? "Pick a joint" : "Pick a joint or a socket", names);
        if (attachment && !edit.Mixed && entity.Id != 0 && model == 0)
        {
            edit.Ui.ErrorText(parent.IsNull ? "Nothing to hang from: put it under a character in the Hierarchy." : $"{world.GetName(parent) ?? "Its parent"} has no model, so it has no joints.");
        }

        uint next;
        switch (result.Action)
        {
            case AssetFieldAction.Clear:
                next = 0;
                break;

            case AssetFieldAction.Pick:
                next = models.Joints.IdOf(result.Path!);
                break;

            default:
                return false;
        }

        if (next == handle && !edit.Mixed)
        {
            return false;
        }

        MemoryMarshal.Write(edit.Bytes, in next);
        return true;
    }

    private static AssetFieldView ViewOf(in FieldEdit edit, uint handle, ModelLibrary models, uint model, List<ListedName> names, bool carries)
    {
        if (edit.Mixed)
        {
            return new AssetFieldView("---", "The selected entities have different values.", false, true, false);
        }

        if (handle == 0 || models.Joints.NameOf(handle) is not { } name)
        {
            return new AssetFieldView(AssetFieldView.NoneText, null, false, false, false, Placeholder: carries ? "The first joint" : "The model itself");
        }

        bool missing = model != 0 && names.Count > 0 && !names.Exists(n => n.Name == name);
        return new AssetFieldView(name, !missing ? null : carries ? $"The model has no joint named {name}: its animation does not move it." : $"The model has no joint and no socket named {name}: it hangs from the model itself.", missing, false, false);
    }
}
