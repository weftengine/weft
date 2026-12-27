using System;
using System.Collections.Generic;
using System.IO;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Materials;

/// <summary>A texture a custom material shader samples that the material does not name itself: a default of a <c>texture.sample</c> node.</summary>
/// <param name="Slot">The slot of the shader's <c>Material</c> the texture is bound to (a name of <see cref="MaterialMapper.TextureSlots"/>).</param>
/// <param name="Path">The texture's file, a canonical virtual path.</param>
/// <param name="Srgb">Whether the image is authored in sRGB (<see cref="MaterialMapper.IsSrgb"/>).</param>
public sealed record MaterialShaderTexture(string Slot, string Path, bool Srgb);

/// <summary>
/// The custom shader of a material, resolved: which file it is, the Slang source that gives its <c>evaluateMaterialGraph</c> (a <c>.slang</c> file as it is, a <c>.vshd</c> visual shader compiled by
/// <see cref="MaterialGraphCompiler"/>), the textures its graph names, and every file all that was made from. This is the one place that reads a material's shader: the material library of the
/// renderer and the editor's thumbnails both use it, so they agree on what a material's shader is and on what is wrong with it.
/// </summary>
/// <param name="Path">The shader file, a canonical virtual path.</param>
/// <param name="Source">The Slang source, or null when the shader cannot be used (<see cref="Problems"/> says why): the material is then shaded as a material without a shader.</param>
/// <param name="Textures">The default textures of the shader's <c>texture.sample</c> nodes, for the slots the material has no texture in itself (the first node of a slot wins); empty without <see cref="Source"/>.</param>
/// <param name="Files">Every file the shader depends on: <see cref="Path"/> first, then <see cref="Textures"/>' files. A change to one of them changes what the material looks like.</param>
/// <param name="Problems">What is wrong with the shader (it does not read, the graph does not compile, a texture cannot be found), one message each; empty when all is well.</param>
public sealed record MaterialShader(string Path, string? Source, IReadOnlyList<MaterialShaderTexture> Textures, IReadOnlyList<string> Files, IReadOnlyList<string> Problems)
{
    /// <summary>
    /// The shader is only its compiled artifact: a cooked game does not have the <c>.slang</c> file, the import replaced it (<see cref="Source"/> is null and there are no <see cref="Problems"/>). The renderer
    /// takes the code from the artifact, and there is nothing to compile it from.
    /// </summary>
    public bool Precompiled { get; init; }

    /// <summary>The references that no file answers to: the shader itself, or textures of its graph. The shader is worth another look when one of them has a file.</summary>
    public IReadOnlyList<AssetRef> Missing { get; init; } = [];

    /// <summary>
    /// The shader of <paramref name="material"/> (<see cref="ResolvedMaterial.Shader"/>, inherited from its parents), or null when it names none. A shader that is named but cannot be used is returned
    /// with <see cref="Source"/> null and the reason in <see cref="Problems"/>; this never throws for a file that is missing, damaged or does not compile.
    /// </summary>
    /// <param name="files">Where the shader file is read from.</param>
    /// <param name="assets">Resolves the references of the material and of the graph.</param>
    /// <param name="material">The material, with its parents laid under it.</param>
    /// <param name="hasArtifact">Says whether a file has a compiled artifact (<see cref="ContentLoader.ArtifactPathFor"/>): a <c>.slang</c> shader that is not there but has one is <see cref="Precompiled"/>.</param>
    public static MaterialShader? Resolve(VirtualFileSystem files, AssetDatabase assets, ResolvedMaterial material, Func<string, bool>? hasArtifact = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(material);
        if (material.Shader.IsEmpty)
        {
            return null;
        }

        if (assets.Resolve(material.Shader) is not { } resolved)
        {
            return Broken(material.Shader.ToString(), $"The shader {material.Shader} cannot be found.") with { Missing = [material.Shader] };
        }

        string path = VfsPath.Normalize(resolved);
        if (!files.FileExists(path))
        {
            return AssetFormats.Slang.Matches(path) && hasArtifact?.Invoke(path) == true
                ? new MaterialShader(path, null, [], [path], []) { Precompiled = true }
                : Broken(path, $"The shader {path} does not exist.");
        }

        try
        {
            if (AssetFormats.VisualShader.Matches(path))
            {
                MaterialGraphCompileResult compiled = MaterialGraphCompiler.Compile(GraphDocument.Load(files, path));
                if (!compiled.Success)
                {
                    return Broken(path, $"The visual shader {path} does not compile: {string.Join("; ", compiled.Diagnostics)}");
                }

                var problems = new List<string>();
                var missing = new List<AssetRef>();
                var textures = new List<MaterialShaderTexture>();
                foreach (MaterialGraphTexture node in compiled.Textures)
                {
                    // The material's own texture in a slot wins over the graph's, and the first node of a slot over the next.
                    if (material.Texture(node.Slot) is not null || textures.Exists(t => t.Slot == node.Slot))
                    {
                        continue;
                    }

                    if (assets.Resolve(node.Texture) is { } texture)
                    {
                        textures.Add(new MaterialShaderTexture(node.Slot, VfsPath.Normalize(texture), MaterialMapper.IsSrgb(node.Slot)));
                    }
                    else
                    {
                        missing.Add(node.Texture);
                        problems.Add($"{path}: the texture {node.Texture} of the node '{node.NodeId}' cannot be found.");
                    }
                }

                return new MaterialShader(path, compiled.SlangSource, textures, [path, .. textures.ConvertAll(t => t.Path)], problems) { Missing = missing };
            }

            if (AssetFormats.Slang.Matches(path))
            {
                string slang = files.ReadAllText(path);
                return MaterialShaderSyntax.HasEntryPoint(slang)
                    ? Broken(path, $"The shader {path} is not a material shader: it has an entry point ([shader(...)]), and the engine adds the entry points of its passes to a material shader, which only defines evaluateMaterialGraph.")
                    : new MaterialShader(path, slang, [], [path], []);
            }

            return Broken(path, $"The shader {path} is neither a visual shader ({AssetFormats.VisualShader.Extension}) nor a Slang file ({AssetFormats.Slang.Extension}).");
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            return Broken(path, $"The shader {path} cannot be read: {e.Message}");
        }
    }

    private static MaterialShader Broken(string path, string problem) => new(path, null, [], [path], [problem]);
}
