using System.Collections.Generic;
using Weft.Content.Packages;

namespace Weft.Editor.Settings;

public sealed partial class GameSettingsForm
{
    /// <summary>
    /// Every attribute and child element of the manifest (<c>Packages/game.xsd</c>) as a field; each is editable. Nothing in <c>game.wgam</c> is read-only except what the form cannot tell from the damage in a
    /// file the engine refuses (see <see cref="GameFileState.Invalid"/>).
    /// </summary>
    private static IEnumerable<GameField> Describe()
    {
        GameWindow window = GameWindow.Default;
        const string game = "Game";
        const string engine = "Engine";
        const string export = "Names of an export";
        const string steam = "Steam";
        const string start = "Start and icon";
        const string windowSection = "Window";
        const string importSection = "Import defaults";

        yield return new GameField("name", "Name", game, "The game's name: the window title, the bundle name, the product name of an executable. Required.", GameFieldKind.Text, "", "name", required: true);
        yield return new GameField("organization", "Organization", game, "Who made the game: the folder that holds the player's files of all your games, and the company of an executable. Required.", GameFieldKind.Text, "", "organization", required: true);
        yield return new GameField("version", "Version", game, "major.minor.patch, all three parts (1.4.2): the version of the game that the packages' gameVersion ranges are checked against, and the file and bundle version. Required.", GameFieldKind.Version, "", "version", required: true);
        yield return new GameField("description", "Description", game, "A short description for the executable's properties and for installers.", GameFieldKind.Multiline, "", "description");
        yield return new GameField("copyright", "Copyright", game, "The copyright notice of the game.", GameFieldKind.Text, "", "copyright");

        yield return new GameField("engine", "Engine range", engine, "The versions of the engine the game runs on: >=0.2, ^0.2.1, ~0.2.0 <0.4, or * (or empty) for any. A game whose range does not hold the engine is refused by '--game', a launch and an export.", GameFieldKind.EngineRange, "", "engine");

        yield return new GameField("executable", "Executable", export, "The name of the executable of an export, without extension: letters, digits, '_', '.', '-', up to 64, starting with a letter or digit. Empty follows the name.", GameFieldKind.Text, "", "executable");
        yield return new GameField("identifier", "Identifier", export, "The reverse-DNS name of the game, in lowercase letters, digits and dashes with at least two parts (org.studio.game): the macOS bundle identifier and the Linux application id. Empty follows the organization and the executable.", GameFieldKind.Text, "", "identifier");
        yield return new GameField("userFolder", "User folder", export, "The name of the folder of the player's files, under the organization's. Empty follows the name.", GameFieldKind.Text, "", "userFolder");

        yield return new GameField("steamAppId", "Steam app id", steam, "The game's Steam app id (a number); empty or 0 for a game that is not on Steam.", GameFieldKind.Number, "", "steamAppId");

        yield return new GameField("entryScene", "Entry scene", start, "The scene that is loaded before the packages' scripts run, a path inside the game folder. The editor's Play starts from the scene being edited instead.", GameFieldKind.Scene, "EntryScene", "path");
        yield return new GameField("icon", "Icon", start, "A square PNG inside the game folder, 256 pixels or more (1024 for macOS): an export makes the icon of each platform from it. Only .png files are taken.", GameFieldKind.Image, "Icon", "path");

        yield return new GameField("window.width", "Width", windowSection, "The width in pixels of the window the game opens with: 16 to 16384.", GameFieldKind.Number, "Window", "width", defaultText: Number(window.Width));
        yield return new GameField("window.height", "Height", windowSection, "The height in pixels of the window the game opens with: 16 to 16384.", GameFieldKind.Number, "Window", "height", defaultText: Number(window.Height));
        yield return new GameField("window.fullscreen", "Fullscreen", windowSection, "Whether the window starts fullscreen.", GameFieldKind.Toggle, "Window", "fullscreen", defaultText: Bool(window.Fullscreen));
        yield return new GameField("window.resizable", "Resizable", windowSection, "Whether the player can resize the window.", GameFieldKind.Toggle, "Window", "resizable", defaultText: Bool(window.Resizable));

        yield return new GameField("importDefaults.maxSize", "Texture max size", importSection, "The longest side in pixels that the game's textures keep when they are imported (an image, and each texture of a model): none, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192 or 16384. A texture's own import settings, and a model's for its textures, say otherwise.", GameFieldKind.Text, "ImportDefaults", "maxSize", defaultText: "none");
        yield return new GameField("importDefaults.rdo", "Texture RDO", importSection, "Whether the game's textures are compressed with RDO (rate-distortion optimization) when they are imported: the files are a few percent smaller and the import takes more than twice as long. Off by default. A texture's own import settings, and a model's for its textures, say otherwise. A normal map never uses it.", GameFieldKind.Toggle, "ImportDefaults", "rdo", defaultText: "false");
    }

    private static string Number(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";
}
