using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.DevTools;
using Weft.Editor.Assets;
using Weft.Interop;
using Weft.Native.CImGui;

namespace Weft.Editor.Panels;

public sealed unsafe partial class AssetBrowserPanel
{
    // ---- Questions -----------------------------------------------------------------------------------------------------------------------

    private void DrawDialogs(EditorContext ctx, AssetBrowserModel model)
    {
        DrawPrompt(model);
        DrawDeleteDialog(ctx, model);
        DrawMoveDialog(model);
    }

    private void DrawPrompt(AssetBrowserModel model)
    {
        // A rename is a field on the tile of the file (DrawRenameField); only a new name asked for in a dialog, or a rename that changes the extension, is a dialog.
        NamePrompt? dialogPrompt = InlinePrompt(model) is not null ? null : model.Prompt;
        if (dialogPrompt is { } asked && !ReferenceEquals(asked, _shownPrompt))
        {
            _shownPrompt = asked;
            _promptNeedsFocus = true;
            Gui.OpenPopup(PromptPopup);
        }

        if (!Modal((_shownPrompt?.Title ?? "") + PromptPopup))
        {
            if (_shownPrompt is not null && ReferenceEquals(model.Prompt, _shownPrompt))
            {
                model.CancelPrompt();    // closed with Escape or a click outside
            }

            _shownPrompt = null;
            return;
        }

        if (model.Prompt is not { } current)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        Ui.Text(current.Question);
        string text = current.Text;
        if (_promptNeedsFocus)
        {
            ImGui.SetKeyboardFocusHere(0);
            _promptNeedsFocus = false;
        }

        ImGui.SetNextItemWidth(Gui.Scaled(260));
        bool enter = Gui.InputText("##newname", ref text, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
        current.Text = text;
        if (current.Suffix.Length > 0)
        {
            Gui.SameLine();
            Ui.Text(current.Suffix);
        }

        if (current.Kind == PromptKind.Rename && current.FileName.Length > 0 && current.Source is { } renamed && Path.GetExtension(renamed).Length > 0)
        {
            bool change = current.ChangeExtension;
            if (Gui.Checkbox("Change the extension too", ref change))
            {
                current.ChangeExtension = change;
            }
        }

        if (current.Warning is { } warning)
        {
            Ui.TextColored(EditorTheme.Warning.ToVector4(), warning);
        }

        string? problem = current.Problem;
        if (problem is not null)
        {
            Ui.TextColored(EditorTheme.Error.ToVector4(), problem);
        }

        Gui.Disabled(problem is not null, () =>
        {
            if (Gui.Button(current.AcceptLabel) || (enter && problem is null))
            {
                _ = model.AcceptPrompt();
                Gui.ClosePopup();
            }
        });
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelPrompt();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private void DrawDeleteDialog(EditorContext ctx, AssetBrowserModel model)
    {
        if (_openDelete)
        {
            _openDelete = false;
            Gui.OpenPopup(DeletePopup);
        }

        if (!Modal(DeletePopup))
        {
            if (model.PendingDelete is not null)
            {
                model.CancelDelete();    // closed with Escape or a click outside
            }

            return;
        }

        if (model.PendingDelete is not { } plan)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        if (plan.Refused.Count > 0)
        {
            Ui.Text("This cannot be deleted:");
            foreach (DeleteRefusal refusal in plan.Refused)
            {
                Ui.TextColored(EditorTheme.ErrorSoft.ToVector4(), (refusal.Path.Length > 0 ? refusal.Path + ": " : "") + refusal.Reason);
            }

            if (Gui.Button("Close"))
            {
                model.CancelDelete();
                Gui.ClosePopup();
            }

            Gui.EndPopup();
            return;
        }

        Ui.Text(plan.Folders.Count == 0
            ? $"Delete {Plural.Of(plan.Files.Count, "file")} from the game?"
            : $"Delete {Plural.Of(plan.Files.Count, "file")} and {Plural.Of(plan.Folders.Count, "folder")} from the game?");
        if (Gui.BeginChild("##deletelist", Gui.Scaled(560, 120)))
        {
            foreach (string target in plan.Targets.Take(40))
            {
                Ui.Text(target);
            }

            if (plan.Targets.Count > 40)
            {
                Ui.Text($"... and {plan.Targets.Count - 40} more");
            }
        }

        Gui.EndChild();
        if (plan.Sidecars.Count > 0)
        {
            Ui.Text($"Their import settings go too ({plan.Sidecars.Count} {AssetFormats.Sidecar.Extension} file(s)).");
        }

        if (plan.Artifacts.Count > 0)
        {
            Ui.Text($"The importer removes {plan.Artifacts.Count} imported file(s) made from them.");
        }

        foreach (string warning in plan.Warnings)
        {
            Ui.TextColored(EditorTheme.Warning.ToVector4(), warning);
        }

        DrawReferences(plan);
        Ui.TextColored(EditorTheme.Warning.ToVector4(), "This cannot be undone.");
        if (Gui.Button(plan.References.Count > 0 ? "Delete anyway" : "Delete"))
        {
            _ = model.ConfirmDelete();
            Gui.ClosePopup();
        }

        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelDelete();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private static void DrawReferences(DeletePlan plan)
    {
        if (plan.References.Count == 0 && plan.NotChecked.Count == 0)
        {
            Ui.Text("Nothing in the game refers to them.");
            return;
        }

        if (plan.References.Count > 0)
        {
            Ui.TextColored(EditorTheme.ErrorSoft.ToVector4(), $"{Plural.Of(plan.References.Count, "place")} {(plan.References.Count == 1 ? "refers" : "refer")} to them and will break:");
            if (Gui.BeginChild("##deleterefs", Gui.Scaled(560, 160)))
            {
                foreach (DeleteReference reference in plan.References.Take(200))
                {
                    string where = reference.Kind switch
                    {
                        ReferenceKind.Script => $"{reference.Document}, line {reference.Line}: the text mentions it (scripts and UI documents are never rewritten)",
                        ReferenceKind.Manifest => $"{reference.Document}, line {reference.Line}: <{reference.Element} path=\"…\"> in a manifest",
                        ReferenceKind.Text => $"{reference.Document}, line {reference.Line}: text in <{reference.Element}>",
                        _ => $"{reference.Document}, line {reference.Line}: {reference.Element}.{reference.Attribute}",
                    };
                    Ui.Text(where + (plan.Targets.Count > 1 || plan.Files.Count > 1 ? "  -> " + VfsPath.FileName(reference.Target) : ""));
                }

                if (plan.References.Count > 200)
                {
                    Ui.Text($"... and {plan.References.Count - 200} more");
                }
            }

            Gui.EndChild();
        }

        foreach (string note in plan.NotChecked.Take(6))
        {
            Ui.TextColored(EditorTheme.Warning.ToVector4(), note);
        }
    }

    // ---- The move dialog -------------------------------------------------------------------------------------------------------------

    private const int MoveRowsShown = 200;

    private void DrawMoveDialog(AssetBrowserModel model)
    {
        if (model.PendingMove is { } asked && !ReferenceEquals(asked, _shownMove))
        {
            _shownMove = asked;
            Gui.OpenPopup(MovePopup);
        }

        if (!Modal(MovePopup))
        {
            if (_shownMove is not null && ReferenceEquals(model.PendingMove, _shownMove))
            {
                model.CancelMove();    // closed with Escape or a click outside
            }

            _shownMove = null;
            return;
        }

        if (model.PendingMove is not { } dialog)
        {
            Gui.ClosePopup();
            Gui.EndPopup();
            return;
        }

        if (!dialog.IsPrepared)
        {
            // Looking at every document of the game takes a while and blocks this thread: the dialog says so on this frame, and does it on the next.
            Ui.Text("Looking at every document of the game for what names these files...");
            if (_moveWorked)
            {
                _moveWorked = false;
                dialog.EnsurePrepared();
            }
            else
            {
                _moveWorked = true;
            }

            Gui.EndPopup();
            return;
        }

        MovePreview preview = dialog.Preview;
        var red = EditorTheme.ErrorSoft.ToVector4();
        var yellow = EditorTheme.Warning.ToVector4();
        if (preview.Refused.Count > 0)
        {
            Ui.Text("This cannot be moved:");
            foreach (MoveRefusal refusal in preview.Refused.Take(MoveRowsShown))
            {
                Ui.TextColored(red, (refusal.Path.Length > 0 ? refusal.Path + ": " : "") + refusal.Reason);
            }

            if (Gui.Button("Close"))
            {
                model.CancelMove();
                Gui.ClosePopup();
            }

            Gui.EndPopup();
            return;
        }

        Ui.Text(preview.Requested.Count == 1
            ? $"Move {preview.Requested[0].From}\nto {preview.Requested[0].To}?"
            : $"Move {preview.Requested.Count} items?");
        Ui.Text($"{Plural.Of(preview.FileCount, "file")} {(preview.FileCount == 1 ? "moves" : "move")}, with their import settings and imported files.");
        if (dialog.SavesOpenScene)
        {
            Ui.TextColored(yellow, "The open scene has unsaved changes. A move needs its file saved first, and clears its undo history afterwards; there is no way to discard the changes here.");
            bool save = dialog.SaveSceneConsent;
            if (Gui.Checkbox("Save the open scene first", ref save))
            {
                dialog.SaveSceneConsent = save;
            }
        }

        if (dialog.ReloadsOpenScene)
        {
            Ui.TextColored(yellow, "The open scene names these files: it is read again from its file afterwards, and its undo history is cleared.");
        }

        DrawMoveSection($"Changes ({preview.Changes.Count})", preview.Changes.Count > 0, () =>
        {
            foreach (MoveChange change in preview.Changes.Take(MoveRowsShown))
            {
                Ui.Text($"{change.Document}, line {change.Line}: {change.Element}.{change.Attribute}\n    {change.Old}\n -> {change.New}");
            }

            MoveMore(preview.Changes.Count);
        });
        DrawMoveSection($"Named by UID alone ({preview.UnchangedDocuments.Count})", preview.UnchangedDocuments.Count > 0, () =>
        {
            Ui.Text("These name a moved file by its UID only: nothing to rewrite, they follow it.");
            foreach (string document in preview.UnchangedDocuments.Take(MoveRowsShown))
            {
                Ui.Text(document);
            }

            MoveMore(preview.UnchangedDocuments.Count);
        });
        DrawMoveSection($"Scripts and UI documents to check ({preview.ScriptMentions.Count})", preview.ScriptMentions.Count > 0, () =>
        {
            Ui.TextColored(yellow, "Scripts and UI documents are never rewritten. These name a file by a path that will be wrong afterwards:");
            foreach (MoveMention mention in preview.ScriptMentions.Take(MoveRowsShown))
            {
                Ui.Text($"{mention.Document}, line {mention.Line}: {mention.Text}");
            }

            MoveMore(preview.ScriptMentions.Count);
        });
        DrawMoveSection($"Cannot be rewritten ({preview.BlockingUnrewritable.Count})", preview.BlockingUnrewritable.Count > 0, () =>
        {
            Ui.TextColored(yellow, "These name a file that moves and will be wrong afterwards; edit them by hand:");
            foreach (MoveMention mention in preview.BlockingUnrewritable.Take(MoveRowsShown))
            {
                string where = mention.Attribute.Length > 0 ? $"<{mention.Element} {mention.Attribute}>" : $"the text of <{mention.Element}>";
                Ui.Text($"{mention.Document}, line {mention.Line}: {where} says {mention.Text}");
            }

            MoveMore(preview.BlockingUnrewritable.Count);
        });
        DrawMoveSection($"Offered in the project settings ({preview.ManifestOffers.Count})", preview.ManifestOffers.Count > 0, () =>
        {
            Ui.Text("The project settings will offer to update these after the move:");
            foreach (MoveMention mention in preview.ManifestOffers.Take(MoveRowsShown))
            {
                Ui.Text($"{mention.Document}, line {mention.Line}: <{mention.Element} {mention.Attribute}> says {mention.Text}");
            }

            MoveMore(preview.ManifestOffers.Count);
        });
        DrawMoveSection($"Skipped ({preview.Skipped.Count})", preview.Skipped.Count > 0, () =>
        {
            foreach (SkippedDocument skipped in preview.Skipped.Take(MoveRowsShown))
            {
                Ui.TextColored(skipped.Blocking ? red : yellow, $"{skipped.Document}: {skipped.Reason}{(skipped.Blocking ? " (its references will break)" : "")}");
            }

            MoveMore(preview.Skipped.Count);
        });
        DrawMoveSection($"Warnings ({preview.Warnings.Count})", preview.Warnings.Count > 0, () =>
        {
            foreach (string warning in preview.Warnings.Take(MoveRowsShown))
            {
                Ui.TextColored(yellow, warning);
            }

            MoveMore(preview.Warnings.Count);
        });

        if (dialog.Blocker is { } blocker)
        {
            Ui.TextColored(red, blocker);
        }

        if (preview.NeedsConsent)
        {
            bool consent = dialog.Consent;
            if (Gui.Checkbox("I understand these references will break", ref consent))
            {
                dialog.Consent = consent;
            }
        }

        Gui.Disabled(!dialog.CanApply, () =>
        {
            if (Gui.Button("Move"))
            {
                _ = model.ConfirmMove();
                if (model.PendingMove is null)
                {
                    Gui.ClosePopup();
                }
            }
        });
        Gui.SameLine();
        if (Gui.Button("Cancel"))
        {
            model.CancelMove();
            Gui.ClosePopup();
        }

        Gui.EndPopup();
    }

    private static void DrawMoveSection(string title, bool any, Action rows)
    {
        if (!any)
        {
            Ui.TextColored(EditorTheme.TextMutedColor.ToVector4(), title);
            return;
        }

        if (Gui.TreeNode(title + "##move" + title, ImGuiTreeNodeFlags.DefaultOpen))
        {
            if (Gui.BeginChild("##moverows" + title, Gui.Scaled(620, 130)))
            {
                rows();
            }

            Gui.EndChild();
            Gui.TreePop();
        }
    }

    private static void MoveMore(int count)
    {
        if (count > MoveRowsShown)
        {
            Ui.Text($"... and {count - MoveRowsShown} more");
        }
    }

    private static bool Modal(string title)
    {
        fixed (byte* name = Utf8.ToZeroTerminated(title))
        {
            return ImGui.BeginPopupModal(name, null, ImGuiWindowFlags.AlwaysAutoResize);
        }
    }
}
