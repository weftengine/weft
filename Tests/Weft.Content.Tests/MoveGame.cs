using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;

namespace Weft.Content.Tests;

/// <summary>A folder source whose moves and writes fail when a test says so (a file that is locked, a disk that is full); everything else is the folder.</summary>
internal sealed class MoveFlakySource(DirectorySource inner) : IFileSource
{
    /// <summary>Called with the paths (relative to the folder) of each move; true makes it throw.</summary>
    public Func<string, string, bool>? FailMove { get; set; }

    /// <summary>Called with the path of each write; true makes it throw.</summary>
    public Func<string, bool>? FailWrite { get; set; }

    /// <summary>Every move that was made, in order, as "from to".</summary>
    public List<string> Moves { get; } = [];

    public string Description => inner.Description;

    public bool CanWrite => true;

    public FileKind Kind(string path) => inner.Kind(path);

    public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

    public Stream OpenRead(string path) => inner.OpenRead(path);

    public void List(string directory, List<(string Name, FileKind Kind)> into) => inner.List(directory, into);

    public string? PhysicalPath(string path) => inner.PhysicalPath(path);

    public void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        if (FailWrite?.Invoke(path) == true)
        {
            throw new IOException("the disk is full");
        }

        inner.WriteAllBytes(path, bytes);
    }

    public void Delete(string path) => inner.Delete(path);

    public void CreateDirectory(string path) => inner.CreateDirectory(path);

    public void Move(string source, string target)
    {
        if (FailMove?.Invoke(source, target) == true)
        {
            throw new IOException($"'{source}' is locked");
        }

        inner.Move(source, target);
        Moves.Add($"{source} {target}");
    }
}

/// <summary>A game folder for the tests of moving several assets: files written by name, imported models with their import data, and a snapshot of everything.</summary>
internal sealed class MoveGame : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly List<(string Source, string Artifact, string[] Subs)> _models = [];
    private readonly List<(string Path, AssetUid Uid)> _listed = [];

    public MoveGame(bool flaky = false)
    {
        Files = new VirtualFileSystem();
        if (flaky)
        {
            Flaky = new MoveFlakySource(new DirectorySource(_folder.Root, writable: true));
            Files.Mount("res://", Flaky);
        }
        else
        {
            Files.Mount("res://", new DirectorySource(_folder.Root, writable: true));
        }

        Assets = new AssetDatabase(Files);
    }

    public VirtualFileSystem Files { get; }

    public AssetDatabase Assets { get; }

    public MoveFlakySource? Flaky { get; }

    public string Root => _folder.Root;

    public void Write(string path, string text) => _folder.Write(path, text);

    public string Read(string path) => Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(_folder.Root, path)));

    public bool Has(string path) => File.Exists(Path.Combine(_folder.Root, path));

    public bool HasFolder(string path) => Directory.Exists(Path.Combine(_folder.Root, path));

    public void Dispose() => _folder.Dispose();

    /// <summary>The UID that a text spells.</summary>
    public static AssetUid Uid(string text) => AssetUid.TryParse(text, out AssetUid uid) ? uid : throw new FormatException(text);

    /// <summary>The UID that tests give to the asset of number <paramref name="number"/>.</summary>
    public static AssetUid UidOfNumber(int number) => new(0x1_0000UL + (ulong)number);

    /// <summary>A scene with a UID of its own and the given elements, as the editor writes one (lines end with <c>\n</c>).</summary>
    public static string SceneOf(AssetUid uid, params string[] entities) =>
        $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Scene version=\"1\" uid=\"{uid}\">\n{string.Join("", entities.Select(e => "  " + e + "\n"))}</Scene>\n";

    public static string Model(string reference) => $"<ModelRenderer Model=\"{reference}\"/>";

    /// <summary>An asset with its settings file, as an import leaves it (no import data).</summary>
    public void AddAsset(string path, AssetUid uid, string content = "data")
    {
        Write(path, content);
        Write(path + ".wimp", $"<Import uid=\"{uid}\"/>");
        _listed.Add(("res://" + path, uid));
    }

    /// <summary>An imported model: the file, its settings, its artifact, <paramref name="subAssets"/> files in its folder of the cache, and the entries of the index and of the list of UIDs (written by <see cref="Commit"/>).</summary>
    public void AddModel(string path, AssetUid uid, int subAssets = 0)
    {
        AddAsset(path, uid, "model");
        string artifact = $"imported/{path}.wmdl";
        Write(artifact, "artifact");
        string[] subs = [.. Enumerable.Range(0, subAssets).Select(i => $"imported/{path}/{i}.wtex")];
        foreach (string sub in subs)
        {
            Write(sub, "texture");
        }

        _models.Add((path, artifact, subs));
    }

    /// <summary>Writes <c>imported/index.xml</c> and <c>imported/assets.xml</c> for what was added.</summary>
    public void Commit(Dictionary<string, string[]>? dependencies = null)
    {
        var index = new StringBuilder("<Imports version=\"6\">");
        foreach ((string source, string artifact, string[] subs) in _models)
        {
            _ = index.Append(System.Globalization.CultureInfo.InvariantCulture, $"<Import source=\"{source}\" artifact=\"{artifact}\" key=\"k\">");
            foreach (string dependency in dependencies is not null && dependencies.TryGetValue(source, out string[]? deps) ? deps : [])
            {
                _ = index.Append(System.Globalization.CultureInfo.InvariantCulture, $"<Dependency path=\"{dependency}\"/>");
            }

            for (int i = 0; i < subs.Length; i++)
            {
                _ = index.Append(System.Globalization.CultureInfo.InvariantCulture, $"<SubAsset name=\"texture/{i}\" path=\"{subs[i]}\"/>");
            }

            _ = index.Append("</Import>");
        }

        Write("imported/index.xml", index.Append("</Imports>").ToString());
        Write("imported/assets.xml", "<Assets version=\"1\">" + string.Concat(_listed.Select(l => $"<Asset uid=\"{l.Uid}\" path=\"{l.Path}\"/>")) + "</Assets>");
    }

    /// <summary>Every file of the game folder by its path, with its bytes: what a test compares.</summary>
    public SortedDictionary<string, byte[]> Snapshot()
    {
        var all = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(_folder.Root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(_folder.Root, file).Replace('\\', '/');
            if (!Path.GetFileName(file).EndsWith(".tmp", StringComparison.Ordinal))
            {
                all[relative] = File.ReadAllBytes(file);
            }
        }

        return all;
    }

    /// <summary>The folders of the game folder, by their paths.</summary>
    public List<string> Folders() =>
        [.. Directory.EnumerateDirectories(_folder.Root, "*", SearchOption.AllDirectories).Select(d => Path.GetRelativePath(_folder.Root, d).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    /// <summary>Moves a file on disk, behind the database's back: what a process that died half way would have done.</summary>
    public void MoveOnDisk(string from, string to)
    {
        string target = Path.Combine(_folder.Root, to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Path.Combine(_folder.Root, from), target);
    }
}
