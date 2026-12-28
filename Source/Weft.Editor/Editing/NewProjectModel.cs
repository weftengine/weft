using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Packages;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Editor.Assets;
using Weft.Reflection;

namespace Weft.Editor.Editing;

/// <summary>
/// <b>New project</b>: a name and a place for a game that does not exist yet, and the folder made from them (<see cref="TryCreate"/>), which has what a game starts with: its <c>game.wgam</c>, a package for its scripts
/// and a scene with a sun, a sky and a camera, which the game opens with. No ImGui here.
/// </summary>
public sealed class NewProjectModel
{
    /// <summary>The scene a new game opens with, as a path in its folder.</summary>
    public const string ScenePath = "scenes/main.wscn";

    /// <summary>The name of the game: what players see, and the name of its folder.</summary>
    public string Name { get; set; } = "My Game";

    /// <summary>Who makes the game; the files of its players are in a folder of this name.</summary>
    public string Organization { get; set; } = "My Studio";

    /// <summary>The folder the game's own folder is made in.</summary>
    public string Place { get; set; } = "";

    /// <summary>The game's folder: <see cref="Name"/> in <see cref="Place"/>. Empty while one of them is.</summary>
    public string Folder => Name.Trim().Length == 0 || Place.Trim().Length == 0 ? "" : Path.Combine(Place.Trim(), Name.Trim());

    /// <summary>The id of the package of the game's scripts, made from its name: lowercase letters, digits and underscores.</summary>
    public string PackageId
    {
        get
        {
            var id = new StringBuilder();
            foreach (char c in Name.Trim().ToLowerInvariant())
            {
                if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                {
                    _ = id.Append(c);
                }
                else if (id.Length > 0 && id[^1] != '_')
                {
                    _ = id.Append('_');
                }
            }

            string made = id.ToString().Trim('_');
            made = made.Length > 48 ? made[..48].Trim('_') : made;
            return Takes(made) ? made : made.Length > 0 && Takes(made + "_game") ? made + "_game" : "my_game";
        }
    }

    /// <summary>Why the project cannot be made with what is typed, or null.</summary>
    public string? Problem
    {
        get
        {
            string name = Name.Trim();
            if (name.Length == 0)
            {
                return "Give the game a name.";
            }

            if (name.IndexOfAny(['/', '\\']) >= 0 || !VfsPath.TryParse("res://" + name, out _, out _))
            {
                return "The name is the name of a folder too: it cannot have / \\ : * ? \" < > | or end in a dot.";
            }

            if (Organization.Trim().Length == 0)
            {
                return "Say who makes the game: the files of its players are in a folder of that name.";
            }

            if (!GameManifest.TryParse(ManifestText(), GameManifest.FileName, out _, out IReadOnlyList<string> problems))
            {
                return problems.Count > 0 ? problems[0] : "The engine does not take this name.";
            }

            if (!Path.IsPathFullyQualified(Place.Trim()))
            {
                return "Choose the folder to make it in.";
            }

            return File.Exists(Folder) || (Directory.Exists(Folder) && Directory.EnumerateFileSystemEntries(Folder).Any()) ? $"{Folder} is there already, with something in it." : null;
        }
    }

    /// <summary>Makes the folder and the files in it. False, with the reason, when <see cref="Problem"/> says so or the disk does not take it; what was written until then stays.</summary>
    public bool TryCreate(out string? error)
    {
        error = Problem;
        if (error is not null)
        {
            return false;
        }

        try
        {
            string package = Path.Combine(Folder, "packages", PackageId);
            string scene = Path.Combine(Folder, ScenePath.Replace('/', Path.DirectorySeparatorChar));
            _ = Directory.CreateDirectory(package);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(scene)!);
            File.WriteAllText(Path.Combine(package, PackageManifest.FileName), PackagePrompt.ManifestText(PackageId));
            File.WriteAllText(scene, SceneText());
            File.WriteAllText(Path.Combine(Folder, GameManifest.FileName), ManifestText()); // last: with it the folder is a game
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = $"The project could not be made in {Folder}: {e.Message}";
            return false;
        }
    }

    private static bool Takes(string id) => id.Length > 0 && PackageManifest.TryParse(PackagePrompt.ManifestText(id), PackageManifest.FileName, out _, out _);

    private string ManifestText() =>
        $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Game name="{SecurityElement.Escape(Name.Trim())}" organization="{SecurityElement.Escape(Organization.Trim())}" version="0.1.0">
          <EntryScene path="{ScenePath}"/>
        </Game>

        """;

    // The sun, the sky and the camera of the Create menu.
    private static string SceneText()
    {
        using var world = new World();
        ScenePresets.Sun(world, world.CreateEntity("Sun"));
        ScenePresets.Sky(world, world.CreateEntity("Sky"));
        Entity camera = world.CreateEntity("Camera");
        world.Set(camera, Transform.At(new Double3(0, 2, 6)));
        ScenePresets.Camera(world, camera);
        return world.SaveScene();
    }
}
