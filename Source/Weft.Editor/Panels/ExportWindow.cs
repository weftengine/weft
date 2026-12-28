using System;
using System.Linq;
using System.Numerics;
using System.Text;
using Weft.DevTools;
using Weft.Editor.Editing;
using Weft.Editor.Exporting;
using Weft.Editor.Icons;
using Weft.Export;
using Weft.Interop;
using Weft.Native.CImGui;
using Weft.Native.Sdl;

namespace Weft.Editor.Panels;

/// <summary>
/// <b>Project &gt; Export...</b>: a floating window around <see cref="ExportDialogModel"/>. It shows the settings (target, output folder, cooked, runtime folder, the pack key's state and a masked field to enter one for this
/// session), the checks that come before an export, and, once an export is started, its progress, log and warnings, and at the end its summary with <i>Open folder</i> and <i>Copy log</i>. Everything it decides is in the
/// model, which the tests drive without a window; this class is only the ImGui drawing, and has no test of its own (it is compiled, not run, in CI).
/// <para>
/// The pack key is never drawn: the window shows <see cref="ExportKey.Status"/>, and the field to enter a key is masked, edits a buffer that lives only here and is cleared as soon as the key is taken or the window is closed.
/// Dear ImGui keeps its own copies of the text of a field it edits (its input state: the text, the text to revert to, the text kept for a frame after the field was left, and the undo records), which it never clears
/// after the field is left. <see cref="WipeKeyInputState"/> zeroes those that belong to the key field as soon as the key is taken or the window or the project is closed, and drops the field's active state. What it does not
/// reach: copies in the process memory that were freed before (ImGui reallocates its text vectors when they grow, and a freed block is not zeroed), the managed string the typed text was turned into for <see cref="ExportKey.Enter"/>
/// (it is parsed at once; a managed string cannot be zeroed), and what the operating system's input method or the screen holds. The key is in the memory of the editor for the run anyway (<see cref="ExportKey"/>).
/// </para>
/// </summary>
public sealed unsafe class ExportWindow(ExportDialogModel model, IFileDialogs dialogs, IClipboard clipboard)
{
    private const int KeyBufferSize = 128;
    private static Vector4 Red => EditorTheme.Error.ToVector4();
    private static Vector4 Yellow => EditorTheme.Warning.ToVector4();
    private static Vector4 Grey => EditorTheme.TextMutedColor.ToVector4();

    private readonly byte[] _keyBuffer = new byte[KeyBufferSize];
    private string? _keyProblem;
    private uint _keyFieldId;
    private bool _open;

    /// <summary>The editor's icons for the buttons and the checks; null for text alone.</summary>
    public EditorIcons? Icons { get; init; }

    /// <summary>The model the window draws.</summary>
    public ExportDialogModel Model => model;

    /// <summary>The window is shown.</summary>
    public bool IsOpen => _open;

    /// <summary>An export is running: the editor does not switch project, play or quit meanwhile (it asks to wait).</summary>
    public bool Busy => model.IsRunning;

    /// <summary>Shows the window and looks at the disk again (what it shows is what is there now).</summary>
    public void Show()
    {
        if (!_open)
        {
            model.Refresh();
            model.StartScan();
        }

        _open = true;
    }

    /// <summary>Draws the window if it is open; call it every frame while a project is open.</summary>
    public void Draw()
    {
        if (!_open)
        {
            ClearKey();
            WipeKeyInputState();
            return;
        }

        EditorUi.PlaceDialog(0f, 0f);
        if (Ui.Begin("Export game", ref _open, ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (model.Job is not null)
            {
                DrawJob();
            }
            else
            {
                DrawForm();
            }
        }

        EditorUi.EscapeCloses(ref _open);
        Ui.End();
        if (!_open && model.IsRunning)
        {
            _open = true;   // an export on its way is not hidden: its window stays until it has ended
        }
    }

    private void DrawForm()
    {
        Wrapped("Exports the game as a folder that runs on its own: the NativeAOT runtime of the target, the game's pack and its manifest. The game's own folder is not changed (a cooked export may add to imported/.cooked, a cache).", Grey);
        Ui.Separator();

        int target = Array.IndexOf([.. ExportDialogModel.Targets], model.Target);
        if (Ui.Combo(Gui.Field("Platform"), ref target, [.. ExportDialogModel.Targets.Select(t => t.Rid)]) && target >= 0)
        {
            model.Target = ExportDialogModel.Targets[target];
        }

        string output = model.OutputFolder;
        if (Gui.InputText(Gui.Field("Output folder", ButtonRoom("Browse...##output", IconId.FolderOpen)), ref output))
        {
            model.OutputFolder = output;
        }

        Gui.SameLine();
        if (IconUi.Button(Icons, IconId.FolderOpen, "Browse...##output") && !model.BrowseOutput(dialogs))
        {
            Wrapped("A file dialog is open already.", Yellow);
        }

        bool cooked = model.Cooked;
        if (Gui.FieldCheckbox("Cooked", ref cooked))
        {
            model.Cooked = cooked;
        }

        Gui.Tooltip("Pack the imported form of the assets. The game is imported in a copy first, and the pack holds what the game loads fastest: textures in the target's format, documents in binary. Off, the pack holds the files as they are.");
        if (model.Target.Os == "win")
        {
            bool console = model.Console;
            if (Gui.FieldCheckbox("Console window", ref console))
            {
                model.Console = console;
            }
        }

        DrawRuntime();
        DrawKey();
        Ui.Separator();
        DrawChecks();

        if (model.NeedsConfirmation)
        {
            bool confirm = model.ConfirmOverwrite;
            if (Ui.Checkbox("Replace the earlier export in the output folder", ref confirm))
            {
                model.ConfirmOverwrite = confirm;
            }
        }

        Ui.Spacing();
        string? whyNot = model.WhyNot;
        Gui.Disabled(whyNot is not null, () =>
        {
            EditorTheme.PushAccentButton();
            bool expBold = EditorFonts.PushBold();
            if (IconUi.Button(Icons, IconId.Export, "Export") && !model.Start(out string? problem) && problem is not null)
            {
                Wrapped(problem, Red);
            }

            EditorFonts.Pop(expBold);
            EditorTheme.PopAccentButton();
        });
        if (whyNot is not null)
        {
            Gui.Tooltip(whyNot);
        }

        Gui.SameLine();
        if (IconUi.Button(Icons, IconId.Refresh, "Check again"))
        {
            model.Refresh();
            model.StartScan();
        }

        Gui.SameLine();
        if (IconUi.Button(Icons, IconId.Close, "Close"))
        {
            _open = false;
        }
    }

    // The room a button after a field takes: its width and the space before it.
    private float ButtonRoom(string label, IconId icon) => IconUi.ButtonWidth(Icons, icon, label) + ImGui.GetStyle()->ItemSpacing.X;

    private void DrawRuntime()
    {
        Ui.Text("Runtime: " + (model.ResolvedRuntime is { } runtime ? Shown(runtime) : "none found"));
        string folder = model.RuntimeOverride;
        if (Gui.InputText(Gui.Field("Runtime folder", ButtonRoom("Browse...##runtime", IconId.FolderOpen)), ref folder))
        {
            model.RuntimeOverride = folder;
        }

        Gui.Tooltip("Empty: the runtime that came with the editor, or in a checkout of the engine the published one (./build.sh aot, Bin/publish/runtime). For another platform, the runtime folder of the engine's release for it (weft-<version>-<rid>).");
        Gui.SameLine();
        if (IconUi.Button(Icons, IconId.FolderOpen, "Browse...##runtime"))
        {
            _ = model.BrowseRuntime(dialogs);
        }
    }

    private void DrawKey()
    {
        ExportKey key = model.Key;
        Ui.TextColored(key.Available ? Grey : Yellow, "Pack encryption: " + key.Status);
        bool encrypt = model.Encrypt;
        Gui.Disabled(!key.Available, () =>
        {
            if (Gui.FieldCheckbox("Encrypt the packs", ref encrypt))
            {
                model.Encrypt = encrypt;
            }
        });

        fixed (byte* label = Utf8.ToZeroTerminated(Gui.Field("Key for this session", ButtonRoom("Use key", IconId.Key))))
        fixed (byte* buffer = _keyBuffer)
        {
            _ = ImGui.InputText(label, buffer, KeyBufferSize, ImGuiInputTextFlags.Password, null, null);
            _keyFieldId = ImGui.GetItemID();
        }

        Gui.Tooltip("64 hexadecimal digits, kept in memory for this run of the editor only: never written to the preferences or the disk. It replaces WEFT_PACK_KEY.");
        Gui.SameLine();
        if (IconUi.Button(Icons, IconId.Key, "Use key"))
        {
            int length = Array.IndexOf(_keyBuffer, (byte)0);
            string typed = Encoding.UTF8.GetString(_keyBuffer, 0, length < 0 ? KeyBufferSize : length);
            _keyProblem = key.Enter(typed);
            ClearKey();
            WipeKeyInputState();
            model.Refresh();
        }

        if (key.Source == ExportKeySource.Entered)
        {
            Gui.SameLine();
            if (IconUi.Button(Icons, IconId.Delete, "Forget the key"))
            {
                key.ForgetEntered();
                model.Refresh();
            }
        }

        if (_keyProblem is not null)
        {
            Wrapped(_keyProblem, Red);
        }
    }

    private void DrawChecks()
    {
        foreach (ExportCheck check in model.Checks)
        {
            Vector4 colour = check.Level switch
            {
                ExportCheckLevel.Error => Red,
                ExportCheckLevel.Warning => Yellow,
                _ => Grey,
            };
            IconId icon = check.Level switch
            {
                ExportCheckLevel.Error => IconId.Error,
                ExportCheckLevel.Warning => IconId.Warning,
                _ => IconId.Info,
            };
            IconUi.Inline(Icons, icon, tint: ImGui.GetColorU32Vec4(Vector(colour)));
            Wrapped((check.Level == ExportCheckLevel.Error ? "Cannot export: " : check.Level == ExportCheckLevel.Warning ? "Note: " : "") + Shown(check.Text), colour);
            if (check.Action == ExportCheckAction.SaveScene)
            {
                Gui.PushId(check.Text);
                if (IconUi.SmallButton(Icons, IconId.Save, "Save the scene"))
                {
                    model.Act(ExportCheckAction.SaveScene);
                }

                Gui.PopId();
            }
            else if (check.Action == ExportCheckAction.ChooseRuntime)
            {
                Gui.PushId(check.Text);
                if (IconUi.SmallButton(Icons, IconId.FolderOpen, "Choose runtime folder..."))
                {
                    _ = model.BrowseRuntime(dialogs);
                }

                Gui.PopId();
            }
        }

        if (model.IsScanning)
        {
            Ui.TextColored(Grey, "Checking which assets are imported...");
        }
    }

    private void DrawJob()
    {
        ExportJob job = model.Job!;
        if (job.Report is null)
        {
            Ui.Text($"Exporting for {model.Target.Rid}: {Describe(job.Phase)}");
            Ui.ProgressBar(job.Fraction, Gui.Scaled(420, 0), job.Phase.ToString());
            Wrapped(Shown(job.Current), Grey);
            if (IconUi.Button(Icons, IconId.Close, "Cancel"))
            {
                model.Cancel();
            }

            Gui.Tooltip("Stops at the next step: a step that has begun (importing, packing) runs to its end. What was written stays in the output folder, marked as unfinished.");
            Wrapped("The importer is paused meanwhile, and the game cannot be played. Quitting waits for the export.", Grey);
        }
        else
        {
            ExportJobReport report = job.Report;
            Wrapped(Shown(model.Summary ?? ""), report.Success ? Grey : report.Cancelled ? Yellow : Red);
            foreach (string warning in report.Warnings)
            {
                Wrapped("Warning: " + Shown(warning), Yellow);
            }

            if (IconUi.Button(Icons, IconId.OpenExternal, "Open folder"))
            {
                OpenFolder(report.Output);
            }

            Gui.SameLine();
            if (IconUi.Button(Icons, IconId.Copy, "Copy log"))
            {
                clipboard.SetText(string.Join('\n', report.Log));
            }

            Gui.SameLine();
            if (IconUi.Button(Icons, report.Success ? IconId.Export : IconId.Undo, report.Success ? "Export again" : "Back"))
            {
                model.Dismiss();
            }

            Gui.SameLine();
            if (IconUi.Button(Icons, IconId.Close, "Close##job"))
            {
                model.Dismiss();
                _open = false;
            }
        }

        Ui.Separator();
        if (Gui.BeginChild("##exportlog", Gui.Scaled(520, 160)))
        {
            int count = job.LogCount;
            foreach (string line in job.LogFrom(Math.Max(0, count - 200)))
            {
                Ui.Text(Shown(line));
            }

            if (job.IsRunning)
            {
                ImGui.SetScrollHereY(1f);
            }
        }

        Gui.EndChild();
    }

    private static string Describe(ExportPhase phase) => phase switch
    {
        ExportPhase.Starting => "preparing the output folder",
        ExportPhase.CopyingRuntime => "copying the runtime",
        ExportPhase.PackingGame => "importing and packing the game",
        ExportPhase.Finishing => "writing the key, the icon and the manifest",
        _ => "done",
    };

    // What the window writes of a folder of this machine: the project's as <project>, the home folder as ~ (see DisplayPath), so that a picture of it is the same on every machine.
    private string Shown(string text) => DisplayPath.Of(text, model.GameFolder);

    private static ImVec4 Vector(Vector4 colour) => new() { X = colour.X, Y = colour.Y, Z = colour.Z, W = colour.W };

    private static void Wrapped(string text, Vector4 colour)
    {
        ImGui.PushTextWrapPos(520f);
        Ui.TextColored(colour, text);
        ImGui.PopTextWrapPos();
    }

    /// <summary>Ends the window with its project: what was typed as a key is wiped (see <see cref="WipeKeyInputState"/>). Call it on the thread that draws, between frames.</summary>
    public void Close()
    {
        _open = false;
        ClearKey();
        WipeKeyInputState();
    }

    private void ClearKey() => Array.Clear(_keyBuffer);

    /// <summary>
    /// Zeroes the copies of the typed key that ImGui holds for the key field (see the class remarks), and drops the field's active state so that it does not go on editing. Only the field's own state is touched: the
    /// input state is shared by every text field, and another field that is being edited keeps its text. Does nothing until the field was drawn, and after it has been wiped, until it is drawn again.
    /// </summary>
    private void WipeKeyInputState()
    {
        if (_keyFieldId == 0)
        {
            return;
        }

        ImGuiContext* context = ImGui.GetCurrentContext();
        if (context is not null)
        {
            if (context->ActiveId == _keyFieldId)
            {
                ImGui.ClearActiveID();
            }

            if (context->InputTextState.Id == _keyFieldId)
            {
                Zero(&context->InputTextState.TextA);
                Zero(&context->InputTextState.TextToRevertTo);
                Zero(&context->InputTextState.CallbackTextBackup);
                if (context->InputTextState.Stb is not null)
                {
                    System.Runtime.CompilerServices.Unsafe.InitBlockUnaligned(context->InputTextState.Stb, 0, (uint)sizeof(StbTexteditState));   // the cursor, the selection, the undo records
                }
            }

            if (context->InputTextDeactivatedState.Id == _keyFieldId)
            {
                Zero(&context->InputTextDeactivatedState.TextA);
            }
        }

        _keyFieldId = 0;
    }

    private static void Zero(ImVectorChar* text)
    {
        if (text->Data is not null && text->Capacity > 0)
        {
            new Span<byte>(text->Data, text->Capacity).Clear();
        }
    }

    private static void OpenFolder(string folder) => _ = SystemOpen.Open(folder);
}
