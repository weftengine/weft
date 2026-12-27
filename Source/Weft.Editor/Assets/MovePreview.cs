using System;
using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;

namespace Weft.Editor.Assets;

/// <summary>One file of a move: where it goes and everything that goes with it.</summary>
/// <param name="From">The file's path.</param>
/// <param name="To">The path it moves to (for a case-only rename, a temporary name: see <see cref="MovePreview.CaseSteps"/>).</param>
/// <param name="Files">The files that move (the file, its <c>.wimp</c> settings, the imported files made from it), each by its new path.</param>
public sealed record FileMove(string From, string To, IReadOnlyList<string> Files);

/// <summary>One attribute that a move rewrites: where it is and what it says before and after.</summary>
/// <param name="Document">The document, as a virtual path.</param>
/// <param name="Line">The line of the element.</param>
/// <param name="Element">The element's name.</param>
/// <param name="Attribute">The attribute's name.</param>
/// <param name="Old">The path the attribute names now.</param>
/// <param name="New">The path it will name (its UID stays).</param>
public sealed record MoveChange(string Document, int Line, string Element, string Attribute, string Old, string New);

/// <summary>A place that names a moved file and that nothing rewrites: a string in a script, or a path in a manifest, or text inside an element.</summary>
/// <param name="Document">The script or document, as a virtual path.</param>
/// <param name="Line">The line.</param>
/// <param name="Element">The element (empty for a script).</param>
/// <param name="Attribute">The attribute (empty for a script and for text).</param>
/// <param name="Text">What it says: a path, or a UID.</param>
public sealed record MoveMention(string Document, int Line, string Element, string Attribute, string Text);

/// <summary>Something in the request that cannot be moved, and why.</summary>
/// <param name="Path">What was refused.</param>
/// <param name="Reason">A sentence for the person.</param>
public sealed record MoveRefusal(string Path, string Reason);

/// <summary>
/// What a move would do, worked out before anything is touched (see <see cref="MoveDialogModel.Prepare"/>): the files that move, every attribute that is rewritten (document, line, old path and new path), what names
/// the files and is not rewritten (scripts, manifests), the documents that could not be searched, and what stops the move. A preview with <see cref="Refused"/> entries is never carried out.
/// </summary>
/// <param name="Requested">What was asked for: each pair is a file or a folder and the path it should have.</param>
/// <param name="Moves">Every file that moves, a folder being its files, in the order they move.</param>
/// <param name="Folders">The folders of the request and the folders inside them, each with the path it will have (the shallow ones first).</param>
/// <param name="Changes">The attributes that are rewritten, also the ones that name a file an import made from a moved asset (a model's texture).</param>
/// <param name="UnchangedDocuments">The documents that name a moved file in a way that needs no rewrite (by its UID alone), without duplicates.</param>
/// <param name="ScriptMentions">Places in scripts and UI documents that name a moved file, or that name a file relative to themselves and move. They are never rewritten: these are the ones to check.</param>
/// <param name="Unrewritable">Other places that name a moved file and are not rewritten: the paths in <c>game.wgam</c> and <c>mod.wmod</c>, and text inside an element.</param>
/// <param name="Skipped">The documents that could not be searched or rewritten, each with the reason; a blocking one could have been written, and its references to the moved files will break.</param>
/// <param name="Warnings">Other things worth a sentence: an asset that reads a moved one by a relative path, a file that changes format, a move from one package into another, what stays behind in an old folder.</param>
/// <param name="Refused">What cannot be moved. One entry stops the whole move: nothing is moved.</param>
/// <param name="CaseSteps">The renames that differ only in case (<c>Car.glb</c> to <c>car.glb</c>): a file system that ignores case sees one file there, so each goes through a temporary name (the preview shows the final one). Each entry is the temporary path and the final one, for a file or a folder.</param>
public sealed record MovePreview(
    IReadOnlyList<(string From, string To)> Requested,
    IReadOnlyList<FileMove> Moves,
    IReadOnlyList<(string From, string To)> Folders,
    IReadOnlyList<MoveChange> Changes,
    IReadOnlyList<string> UnchangedDocuments,
    IReadOnlyList<MoveMention> ScriptMentions,
    IReadOnlyList<MoveMention> Unrewritable,
    IReadOnlyList<SkippedDocument> Skipped,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<MoveRefusal> Refused,
    IReadOnlyList<(string Temporary, string Final)> CaseSteps)
{
    /// <summary>Documents that could have been written and were not searched (not well-formed, too big...): references to the moved files in them will break unless they are fixed. Moving anyway needs consent.</summary>
    public IReadOnlyList<SkippedDocument> BlockingSkips => [.. Skipped.Where(s => s.Blocking)];

    /// <summary>The move cannot go ahead: something was refused, or there is nothing to move.</summary>
    public bool CanApply => Refused.Count == 0 && Moves.Count + Folders.Count > 0;

    /// <summary>
    /// What a person has to agree to before the move: a document that could have been rewritten was skipped, or a script, a manifest or a piece of text names a moved file and will go stale. The dialog asks for a tick,
    /// and without it nothing moves. (A rewrite that works is not something to agree to: it is listed, and it is what the move is for.)
    /// </summary>
    public bool NeedsConsent => Skipped.Any(s => s.Blocking) || BlockingUnrewritable.Count > 0 || ScriptMentions.Count > 0;

    /// <summary>
    /// The places in <see cref="Unrewritable"/> that stay wrong after the move: all but the manifest's entry scene and icon, which the project settings offer to update when the move is done (see <see cref="IsManifestOffer"/>).
    /// </summary>
    public IReadOnlyList<MoveMention> BlockingUnrewritable => [.. Unrewritable.Where(m => !IsManifestOffer(m))];

    /// <summary>The places in <see cref="Unrewritable"/> that the project settings offer to fix after the move: they are listed, but they are not something to agree to.</summary>
    public IReadOnlyList<MoveMention> ManifestOffers => [.. Unrewritable.Where(IsManifestOffer)];

    /// <summary>Whether <paramref name="mention"/> is the <c>path</c> of the <c>EntryScene</c> or the <c>Icon</c> of <c>game.wgam</c>: what the editor puts the new path of into the project settings after a move (it is never rewritten behind the person's back).</summary>
    /// <param name="mention">A member of <see cref="Unrewritable"/>.</param>
    public static bool IsManifestOffer(MoveMention mention)
    {
        ArgumentNullException.ThrowIfNull(mention);
        return string.Equals(mention.Document, "res://game.wgam", StringComparison.Ordinal)
            && mention.Attribute == "path"
            && mention.Element is "EntryScene" or "Icon";
    }

    /// <summary>Nothing but the files themselves moves: no reference is rewritten or goes stale, no document names them, none was skipped, nothing is worth a warning, and it is one file. The browser then does it without a dialog.</summary>
    public bool IsTrivial => Refused.Count == 0 && Moves.Count == 1 && Folders.Count == 0 && Changes.Count == 0 && UnchangedDocuments.Count == 0 && ScriptMentions.Count == 0 && Unrewritable.Count == 0 && Skipped.Count == 0 && Warnings.Count == 0;

    /// <summary>The number of files that move, counting what goes with each (settings, imported files).</summary>
    public int FileCount => Moves.Sum(m => m.Files.Count);

    /// <summary>The documents that name a moved file, rewritten or not.</summary>
    public IReadOnlySet<string> Documents { get; } = new HashSet<string>(Changes.Select(c => c.Document).Concat(UnchangedDocuments), StringComparer.Ordinal);

    /// <summary>
    /// A text that is the same for two previews that would do the same: the moves, the rewrites (not their line numbers, which shift when a document is saved again), the skipped documents, the warnings and the
    /// refusals. The dialog compares it before it moves, so the person never agrees to one thing and gets another.
    /// </summary>
    public string Fingerprint => string.Join('\n',
        Moves.Select(m => $"M {m.From} > {m.To}")
            .Concat(Folders.Select(f => $"F {f.From} > {f.To}"))
            .Concat(Changes.Select(c => $"C {c.Document}|{c.Element}|{c.Attribute}|{c.Old}|{c.New}"))
            .Concat(UnchangedDocuments.Select(d => $"U {d}"))
            .Concat(ScriptMentions.Select(m => $"S {m.Document}|{m.Text}"))
            .Concat(Unrewritable.Select(m => $"X {m.Document}|{m.Element}|{m.Attribute}|{m.Text}"))
            .Concat(Skipped.Select(s => $"K {s.Document}|{s.Blocking}|{s.Reason}"))
            .Concat(Warnings.Select(w => $"W {w}"))
            .Concat(Refused.Select(r => $"R {r.Path}|{r.Reason}"))
            .Order(StringComparer.Ordinal));
}
