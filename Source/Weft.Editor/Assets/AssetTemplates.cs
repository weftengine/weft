using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.Data;
using Weft.Content.FileSystem;
using Weft.Content.Fonts;
using Weft.Content.Graphs;
using Weft.Content.Localization;
using Weft.Content.Materials;
using Weft.Content.PhysicsMaterials;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Reflection;

namespace Weft.Editor.Assets;

/// <summary>One thing a template needs the user to pick: a shader for a material, a font file for a font family, a type for a data record, a language for a string table.</summary>
/// <param name="Value">What the template is given (a virtual path, a type name, a language tag).</param>
/// <param name="Label">What the menu shows.</param>
public sealed record TemplateOption(string Value, string Label);

/// <summary>What a template may look at while it lists its options and writes its document.</summary>
/// <param name="project">The open project: its session makes the editing world that scenes and prefabs are written through, and knows the schemas of data records.</param>
public sealed class TemplateContext(EditorProject project)
{
    /// <summary>The most files <see cref="FindFiles"/> returns.</summary>
    public const int MaxFound = 200;

    private const int MaxFolders = 20_000;
    private const int MaxDepth = 24;

    /// <summary>The project's files.</summary>
    public VirtualFileSystem Files => project.Session.Files ?? throw new InvalidOperationException("The game has no file system.");

    /// <summary>Which file has which UID.</summary>
    public AssetDatabase Assets => project.Session.World.Assets ?? throw new InvalidOperationException("The game has no asset database.");

    /// <summary>The project's session.</summary>
    public Weft.Host.ScriptSession Session => project.Session;

    /// <summary>The files of the given formats in the project's roots (<c>res://</c> and the packages), by path, leaving out the import cache and hidden folders; at most <see cref="MaxFound"/>.</summary>
    public IReadOnlyList<string> FindFiles(params AssetFormat[] formats)
    {
        var found = new List<string>();
        var seen = 0;
        List<string> roots = [.. Assets.Roots.Select(r => r.EndsWith('/') ? r : r + "/").Distinct(StringComparer.Ordinal)];
        foreach (string root in roots)
        {
            var pending = new Stack<(string Folder, int Depth)>();
            pending.Push((root, 0));
            while (pending.Count > 0 && found.Count < MaxFound && seen < MaxFolders)
            {
                (string folder, int depth) = pending.Pop();
                seen++;
                try
                {
                    foreach (string file in Files.EnumerateFiles(folder))
                    {
                        string name = VfsPath.FileName(file);
                        if (!name.StartsWith('.') && formats.Any(f => f.Matches(name)) && found.Count < MaxFound)
                        {
                            found.Add(file);
                        }
                    }

                    if (depth < MaxDepth)
                    {
                        foreach (string directory in Files.EnumerateDirectories(folder))
                        {
                            if (!AssetBrowserModel.IsHiddenFolder(directory) && !IsMountedPackage(directory, roots))
                            {
                                pending.Push((directory, depth + 1));
                            }
                        }
                    }
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // A folder that cannot be listed has no candidates.
                }
            }
        }

        found.Sort(StringComparer.Ordinal);
        return found;
    }

    // A package under res://packages/id that is a root of its own is listed as mod://id, once.
    private static bool IsMountedPackage(string directory, List<string> roots)
    {
        string[] parts = directory.StartsWith("res://", StringComparison.Ordinal) ? directory["res://".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries) : [];
        return parts.Length == 2 && parts[0] is "packages" or "dev_mods" && roots.Contains($"mod://{parts[1]}/");
    }

    /// <summary>Writes <paramref name="xml"/> (an XML document without a declaration) to <paramref name="path"/> with the declaration the engine's own writers put at the top of a document.</summary>
    public void WriteDocument(string path, string xml) => Files.WriteAllText(path, AssetTemplates.Declaration + xml);
}

/// <summary>
/// A kind of document the editor can make from nothing: what the <b>New</b> menu lists. Each template names the format it makes (<see cref="Format"/>, a row of <see cref="AssetFormats"/>) and writes a minimal
/// document that its own reader accepts, through the writer of the document's class (<c>MaterialAsset.ToXml</c>, <c>World.SaveSceneFile</c>), never from a string typed here. A template that needs a choice (the
/// shader of a material) lists <see cref="Options"/>; when there are none it is <see cref="Unavailable"/> and says what is missing.
/// </summary>
/// <param name="Id">A stable name (<c>scene</c>, <c>material</c>).</param>
/// <param name="Label">What the menu says (<c>Material</c>).</param>
/// <param name="Format">The format of the file made.</param>
/// <param name="DefaultName">The name a new file starts with, without its extension (<c>New Material</c>).</param>
/// <param name="OptionTitle">What the choice is (<c>Shader</c>), or null when the template needs none.</param>
/// <param name="MissingOption">What to tell the user when the choice has no candidates (<c>The project has no .ttf or .otf font: a font family needs one. Add a font file first.</c>).</param>
/// <param name="Options">Lists the candidates for the choice; null when the template needs none.</param>
/// <param name="Write">Writes the document at the path (which does not exist) with the option chosen (null when the template has none).</param>
public sealed record AssetTemplate(
    string Id,
    string Label,
    AssetFormat Format,
    string DefaultName,
    string? OptionTitle,
    string? MissingOption,
    Func<TemplateContext, IReadOnlyList<TemplateOption>>? Options,
    Action<TemplateContext, string, TemplateOption?> Write)
{
    /// <summary>The template asks for a choice (<see cref="OptionTitle"/>) before it writes.</summary>
    public bool NeedsOption => Options is not null;
}

/// <summary>The templates of the <b>New</b> menu (scene, prefab, material, data record, curve, string table, font family, physics material, node graph), and the one place that says which formats the editor can start from nothing.</summary>
public static class AssetTemplates
{
    /// <summary>What a document starts with, as <see cref="World.SaveScene()"/> writes it.</summary>
    public const string Declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n";

    // What a node graph is for. The format keeps any identifier; these are the kinds its documentation names, and what reads a kind owns its node types.
    private static readonly string[] s_graphKinds = ["material", "animation", "logic"];

    private static readonly string[] s_languages = ["en", "fr", "de", "es", "it", "pt-BR", "ja", "ko", "zh-Hans", "ru"];

    /// <summary>The templates, in the order the menu lists them.</summary>
    public static IReadOnlyList<AssetTemplate> All { get; } =
    [
        new("scene", "Scene", AssetFormats.Scene, "New Scene", null, null, null, WriteScene),
        new("prefab", "Prefab", AssetFormats.Prefab, "New Prefab", null, null, null, WritePrefab),
        new("material", "Material", AssetFormats.Material, "New Material", null, null, null, WriteMaterial),
        new("data", "Data record", AssetFormats.Data, "New Data", "Type", "No package declares a type of data record that can start empty.", DataTypeOptions, WriteData),
        new("curve", "Curve", AssetFormats.Curve, "New Curve", null, null, null, WriteCurve),
        new("strings", "String table", AssetFormats.Strings, "New Strings", "Language", null, LanguageOptions, WriteStrings),
        new("font", "Font family", AssetFormats.FontFamily, "New Font", "Font file", $"The project has no {AssetFormats.Ttf.Extension} or {AssetFormats.Otf.Extension} font: a font family needs one. Add a font file first.", FontOptions, WriteFont),
        new("physics_material", "Physics material", AssetFormats.PhysicsMaterial, "New Physics Material", null, null, null, WritePhysicsMaterial),
        new("graph", "Node graph", AssetFormats.Graph, "New Graph", "Kind", null, KindOptions, WriteGraph),
    ];

    /// <summary>The template with this id, or null.</summary>
    public static AssetTemplate? Find(string id) => All.FirstOrDefault(t => t.Id == id);

    // ---- Options ---------------------------------------------------------------------------------------------------------------------

    private static IReadOnlyList<TemplateOption> FontOptions(TemplateContext c) =>
        [.. c.FindFiles(AssetFormats.Ttf, AssetFormats.Otf).Select(p => new TemplateOption(p, p))];

    private static IReadOnlyList<TemplateOption> KindOptions(TemplateContext c) =>
        [.. s_graphKinds.Select(k => new TemplateOption(k, k))];

    private static IReadOnlyList<TemplateOption> LanguageOptions(TemplateContext c) =>
        [.. s_languages.Where(StringTable.IsValidLanguage).Select(l => new TemplateOption(l, l))];

    // The types the packages declare that an empty record is valid for: a type with a required field cannot start empty, and is not offered.
    private static List<TemplateOption> DataTypeOptions(TemplateContext c)
    {
        if (c.Session.Schemas is not { } schemas)
        {
            return [];
        }

        var options = new List<TemplateOption>();
        foreach (string type in schemas.ElementNames)
        {
            if (options.Count >= TemplateContext.MaxFound)
            {
                break;
            }

            try
            {
                _ = DataAsset.From(new XmlNode(type), schemas);
                options.Add(new TemplateOption(type, type));
            }
            catch (ContentException)
            {
                // Not a record, or one that needs fields.
            }
        }

        return options;
    }

    // ---- Writers ---------------------------------------------------------------------------------------------------------------------

    // The scene writer of an editing world with no entities: its <Scene> element gets its UID as any scene file does.
    private static void WriteScene(TemplateContext c, string path, TemplateOption? option)
    {
        using World world = c.Session.CreateEditingWorld();
        world.SaveSceneFile(path);
    }

    // A prefab has one root entity: a plain entity at the origin, named after the file.
    private static void WritePrefab(TemplateContext c, string path, TemplateOption? option)
    {
        using World world = c.Session.CreateEditingWorld();
        Entity root = world.CreateEntity(name: null);
        world.SetName(root, NameOf(path));
        world.Set(root, Transform.At(default));
        world.SavePrefabFile(path, root);
    }

    private static void WriteMaterial(TemplateContext c, string path, TemplateOption? option)
    {
        AssetRef shader = option is { Value.Length: > 0 } ? c.Assets.RefOf(option.Value) : default;
        var material = new MaterialAsset { Uid = AssetUid.New(), Shader = shader };
        c.WriteDocument(path, material.ToXml());
    }

    private static void WriteData(TemplateContext c, string path, TemplateOption? option)
    {
        SchemaSet schemas = c.Session.Schemas ?? throw new ContentException("The game's schemas are not loaded, so no type of data record can be made.");
        c.WriteDocument(path, DataAsset.From(new XmlNode(Need(option).Value), schemas, AssetUid.New()).ToXml());
    }

    private static void WriteCurve(TemplateContext c, string path, TemplateOption? option) =>
        c.WriteDocument(path, new CurveAsset { Uid = AssetUid.New(), Curve = Curve.Line(0f, 1f) }.ToXml());

    private static void WriteStrings(TemplateContext c, string path, TemplateOption? option) =>
        c.WriteDocument(path, new StringTable(Need(option).Value, []) { Uid = AssetUid.New() }.ToXml());

    private static void WriteFont(TemplateContext c, string path, TemplateOption? option)
    {
        string file = Need(option).Value;
        var family = new FontFamilyAsset(FontName(file), [new FontFace(FontWeight.Regular, FontStyle.Normal, c.Assets.RefOf(file))]) { Uid = AssetUid.New() };
        c.WriteDocument(path, family.ToXml());
    }

    private static void WritePhysicsMaterial(TemplateContext c, string path, TemplateOption? option) =>
        c.WriteDocument(path, new PhysicsMaterialAsset
        {
            Uid = AssetUid.New(),
            Friction = PhysicsMaterialAsset.DefaultFriction,
            Restitution = PhysicsMaterialAsset.DefaultRestitution,
            Density = PhysicsMaterialAsset.DefaultDensity,
        }.ToXml());

    private static void WriteGraph(TemplateContext c, string path, TemplateOption? option)
    {
        string kind = Need(option).Value;
        AssetUid uid = AssetUid.New();
        GraphDocument doc;
        if (kind == MaterialGraphRegistry.Kind)
        {
            doc = MaterialGraphRegistry.CreateDefaultGraph(uid);
        }
        else if (kind == AnimationGraphRegistry.Kind)
        {
            GraphDocument anim = AnimationGraphRegistry.CreateDefaultGraph();
            doc = new GraphDocument
            {
                Uid = uid,
                Version = AssetFormats.Graph.Version,
                Kind = anim.Kind,
                Nodes = anim.Nodes,
                Links = anim.Links,
            };
        }
        else
        {
            doc = new GraphDocument { Uid = uid, Kind = kind };
        }

        c.WriteDocument(path, doc.ToXml());
    }

    private static TemplateOption Need(TemplateOption? option) => option ?? throw new ArgumentException("This template needs its choice made first.");

    private static string NameOf(string path)
    {
        string name = VfsPath.FileName(path);
        int dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? name[..dot] : name;
    }

    // The family name a document uses in RCSS: the font file's name where it is allowed, otherwise a plain one.
    private static string FontName(string fontPath)
    {
        var name = new StringBuilder();
        foreach (char c in NameOf(fontPath))
        {
            name.Append(char.IsLetterOrDigit(c) || c is ' ' or '_' or '.' or '+' or '-' ? c : ' ');
        }

        string text = name.ToString().Trim(' ', '.', '-', '_', '+');
        text = text.Length > FontFamilyAsset.MaxNameLength ? text[..FontFamilyAsset.MaxNameLength].Trim() : text;
        return FontFamilyAsset.IsValidName(text) ? text : "Font";
    }
}
