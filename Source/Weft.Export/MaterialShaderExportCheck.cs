using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Content.Materials;
using Weft.Graphics.Shaders;

namespace Weft.Export;

/// <summary>A material that has a custom shader whose compiled artifact is not up to date, as <see cref="MaterialShaderExportCheck.Uses"/> found it.</summary>
/// <param name="Material">The material's file, a virtual path.</param>
/// <param name="Shader">Its shader's file, a virtual path.</param>
/// <param name="Status">Where the shader's import stands (never <see cref="AssetStatus.UpToDate"/>).</param>
public sealed record MaterialShaderUse(string Material, string Shader, AssetStatus Status);

/// <summary>
/// The check an export makes of the materials that have a custom shader (a <c>.slang</c> file or a <c>.vshd</c> visual shader, see <c>Docs/manual/graphics/custom-material-shaders.md</c>), before anything is written. A game
/// shipped without the shader compiler draws such a material only from the compiled artifact the import made (the shader importer of <c>Weft.Rendering</c>), so a shader that has none (or one that is out of date) is a material that
/// would be drawn with the standard shading. A cooked export imports the game in a copy, which makes the artifact, but only where the compiler is: the check says where it is not. An export that is not cooked packs the
/// project as it is, so its artifacts have to be there and current already. <see cref="GameExporter.Export"/> makes the check itself, before it writes anything, so that every way of exporting (the editor's Export window,
/// <c>Weft.Runtime --export</c>, a program of your own) gets the same answer and none can skip it; the Export window also shows it early.
/// </summary>
public static class MaterialShaderExportCheck
{
    /// <summary>The problems with the materials of the game folder <paramref name="gameFolder"/>, one line each (empty when there are none). It only reads.</summary>
    /// <param name="gameFolder">The game folder.</param>
    /// <param name="importers">The importers that import the game (<see cref="ScriptSession.Importers"/>).</param>
    /// <param name="cooked">The export is cooked: it imports in a copy first.</param>
    /// <param name="canCompile">Whether the export runs where the shader compiler is; by default whether it loads.</param>
    /// <param name="cancellation">Stops the look between two materials (it throws <see cref="OperationCanceledException"/>).</param>
    public static IReadOnlyList<string> Problems(string gameFolder, IReadOnlyList<IAssetImporter>? importers, bool cooked, bool? canCompile = null, CancellationToken cancellation = default)
    {
        var files = new VirtualFileSystem();
        files.Mount("res://", new DirectorySource(gameFolder, writable: false));
        return Problems(Uses(files, importers, cancellation), cooked, canCompile);
    }

    /// <summary>The problems with <paramref name="uses"/> (<see cref="Uses"/>) for an export that is <paramref name="cooked"/> or not, one line each: a shader that is not up to date matters when the export does not import the game, or imports it where there is no compiler.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyList<MaterialShaderUse> uses, bool cooked, bool? canCompile = null)
    {
        ArgumentNullException.ThrowIfNull(uses);
        bool compiler = canCompile ?? ShaderCompiler.IsAvailable;
        return [.. uses.Where(u => !cooked || !compiler || u.Status == AssetStatus.NotImportable).Select(u => Describe(u.Material, u.Shader, u.Status, cooked))];
    }

    /// <summary>
    /// The materials of the game (<c>res://</c> is the game folder) whose custom shader is not imported, is out of date, or is not one that can be. It only reads, and does not depend on how the export is made. It looks at
    /// the materials and their shaders only (not at every asset of the project), and stops between two of them when <paramref name="cancellation"/> is cancelled.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellation"/> was cancelled.</exception>
    public static IReadOnlyList<MaterialShaderUse> Uses(VirtualFileSystem files, IReadOnlyList<IAssetImporter>? importers, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var content = new ContentLoader(files);
        var importer = new AssetImporter(files, importers);
        IReadOnlyDictionary<string, ImportEntry> index = AssetImporter.LoadIndexBySource(files);
        var shaders = new Dictionary<string, AssetStatus>(StringComparer.Ordinal);
        var uses = new List<MaterialShaderUse>();
        foreach (string path in files.EnumerateFiles("res://", "*" + AssetFormats.Material.Extension, recursive: true).Order(StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            string relative = path["res://".Length..];
            if (relative.StartsWith(AssetImporter.CacheFolder + "/", StringComparison.Ordinal) || relative.Split('/').Any(s => s.StartsWith('.')) || GameExporter.NeverPacked.Any(p => relative.StartsWith(p, StringComparison.Ordinal)))
            {
                continue;
            }

            MaterialShader? shader;
            try
            {
                shader = MaterialShader.Resolve(files, content.Assets, MaterialAsset.Load(files, path).Resolve(content.Assets, path));
            }
            catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
            {
                continue; // a material that does not read is loading's to report, and it has no shader to check
            }

            if (shader?.Source is null || !shader.Path.StartsWith("res://", StringComparison.Ordinal))
            {
                continue; // none, or one that cannot be used at all (the library says so when the material loads)
            }

            if (!shaders.TryGetValue(shader.Path, out AssetStatus status))
            {
                shaders[shader.Path] = status = importer.StatusOf(shader.Path["res://".Length..], index);
            }

            if (status != AssetStatus.UpToDate)
            {
                uses.Add(new MaterialShaderUse(path, shader.Path, status));
            }
        }

        return uses;
    }

    private static string Describe(string material, string shader, AssetStatus status, bool cooked)
    {
        string state = status switch
        {
            AssetStatus.NotImportable => "is not a shader the engine can compile ahead of time (a .slang file that defines evaluateMaterialGraph, or a visual shader)",
            AssetStatus.Stale => "has a compiled artifact that is out of date",
            _ => "has no compiled artifact",
        };
        string what = $"{material}: its custom shader {shader} {state}, and the game shipped with it has no shader compiler, so the material would be drawn with the standard shading.";
        if (status == AssetStatus.NotImportable)
        {
            return what;
        }

        return what + (cooked
            ? " The export imports the game in a copy, which needs the shader compiler, and this program does not have it: import the game where it is (the editor, or Weft.Runtime --import), then export again."
            : " An export that is not cooked packs the files as they are: import the game first (the editor's asset browser, or Weft.Runtime --import), or export it cooked.");
    }
}
