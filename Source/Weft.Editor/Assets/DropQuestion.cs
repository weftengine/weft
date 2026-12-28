using System.Linq;
using Weft.DevTools;

namespace Weft.Editor.Assets;

/// <summary>The dialog that asks what to do with dropped files whose names the project already has (see <see cref="DropFlow.Pending"/>).</summary>
public static class DropQuestion
{
    /// <summary>The title of the dialog.</summary>
    public const string Title = "Files already in the project";

    /// <summary>
    /// Draws the question while <paramref name="drops"/> has one. Called every frame outside any window, after what opens the other dialogs: opening one closes the one that is open, so the question waits for them, and is asked
    /// again when one (a message, say) opened over it. The drop waits until it is answered.
    /// </summary>
    public static void Draw(DropFlow drops)
    {
        if (drops.Pending is not null && !Gui.AnyPopupOpen())
        {
            Gui.OpenPopup(Title);
        }

        if (!Gui.Modal(Title, () => drops.Resolve(null)))
        {
            return;
        }

        if (drops.Pending is not { } pending)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        Ui.Text($"{pending.Clashes.Count} of the files you dropped have the name of a file the project has:");
        foreach (string clash in pending.Clashes.Take(8))
        {
            Ui.Text("  " + clash);
        }

        if (pending.Clashes.Count > 8)
        {
            Ui.Text($"  ... and {pending.Clashes.Count - 8} more");
        }

        void Answer(ClashPolicy? choice)
        {
            drops.Resolve(choice);
            Gui.ClosePopup();
        }

        if (Gui.Button("Keep both"))
        {
            Answer(ClashPolicy.KeepBoth);
        }

        Gui.Tooltip("The dropped files get a free name (name 2). Nothing in the project changes.");
        Gui.SameLine();
        if (Gui.Button("Skip them"))
        {
            Answer(ClashPolicy.Skip);
        }

        Gui.SameLine();
        if (Gui.Button("Replace"))
        {
            Answer(ClashPolicy.Replace);
        }

        Gui.Tooltip("Overwrites the project's files with the dropped ones. This cannot be undone. The assets keep their UID and import settings.");
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            Answer(null);
        }

        Gui.EndPopup();
    }
}
