using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content;
using Weft.Content.Packages;
using Weft.Editor.Settings;
using Xunit;

namespace Weft.Editor.Tests;

/// <summary>A temporary game folder for the manifest form: no project, no session.</summary>
internal sealed class ManifestFolder : IDisposable
{
    public ManifestFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "weft-manifest-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string ManifestPath => Path.Combine(Root, "game.wgam");

    /// <summary>A raw-string fixture has the line endings of the source file (CRLF on a checkout that converts them): a test says what it means.</summary>
    public static string Lf(string text) => text.ReplaceLineEndings("\n");

    public string Write(string name, string text)
    {
        string path = Path.Combine(Root, name);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public void WriteBytes(string name, byte[] bytes)
    {
        string path = Path.Combine(Root, name);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    public string Text() => File.ReadAllText(ManifestPath);

    public byte[] Bytes() => File.ReadAllBytes(ManifestPath);

    public GameSettingsForm Open() => GameSettingsForm.Open(Root);

    /// <summary>An opaque square PNG of one colour.</summary>
    public static byte[] Icon(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 200;
            rgba[i + 1] = 40;
            rgba[i + 2] = 40;
            rgba[i + 3] = 255;
        }

        return Png.Encode(width, height, rgba);
    }

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);   // a test that made a file read-only does not keep the folder from going
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary folder is not a failure.
        }
    }
}

/// <summary>
/// The form behind Project > Settings: a hand-written game.wgam is changed as text (comments, order, quotes, line endings and the byte order mark stay), values the engine refuses are refused with the engine's own
/// words, a file that changed under the form is not overwritten, a failed write leaves the original, and a missing manifest is made. No ImGui, no project.
/// </summary>
public sealed class GameSettingsFormTests
{
    private const string Hand = """
        <?xml version="1.0" encoding="utf-8"?>
        <!-- Written by hand: keep this comment. -->
        <Game   organization='Acme &amp; Sons'   name="Space Truckers"
                version="1.4.2"
                description="Haul &quot;stuff&quot;">
          <!-- the first scene -->
          <EntryScene path="scenes/main.wscn"/>

          <Window width="1920" height="1080"/>
          <!-- the end -->
        </Game>
        """;

    private static ManifestFolder WithHandWritten(string text = Hand, string? lineEnding = null)
    {
        var folder = new ManifestFolder();
        string content = ManifestFolder.Lf(text);
        _ = folder.Write("game.wgam", lineEnding is null ? content : content.Replace("\n", lineEnding, StringComparison.Ordinal));
        _ = folder.Write("scenes/main.wscn", "<Scene version=\"2\"/>");
        _ = folder.Write("scenes/other.wscn", "<Scene version=\"2\"/>");
        folder.WriteBytes("icon.png", ManifestFolder.Icon(256, 256));
        return folder;
    }

    // ---- Reading ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void EveryAttributeOfTheManifestIsAFieldAndReadsWhatTheFileHas()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        Assert.Equal(GameFileState.Present, form.State);
        Assert.Equal("Space Truckers", form.Field("name").Value);
        Assert.Equal("Acme & Sons", form.Field("organization").Value);
        Assert.Equal("1.4.2", form.Field("version").Value);
        Assert.Equal("Haul \"stuff\"", form.Field("description").Value);
        Assert.Equal("scenes/main.wscn", form.Field("entryScene").Value);
        Assert.Equal("1920", form.Field("window.width").Value);
        Assert.Equal("1080", form.Field("window.height").Value);
        Assert.Equal("false", form.Field("window.fullscreen").Value);   // not in the file: the manifest's own default
        Assert.Equal("true", form.Field("window.resizable").Value);
        Assert.Equal("", form.Field("executable").Value);
        Assert.False(form.IsDirty);
        Assert.Empty(form.Problems);

        // Every attribute and element of the schema has a field: nothing is left to edit by hand.
        string[] expected = ["name", "organization", "version", "engine", "executable", "identifier", "userFolder", "steamAppId", "description", "copyright", "entryScene", "icon", "window.width", "window.height", "window.fullscreen", "window.resizable", "importDefaults.maxSize", "importDefaults.rdo"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), form.Fields.Select(f => f.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheDefaultsThatFollowOtherFieldsAreShownAndNeverWritten()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        Assert.Equal("SpaceTruckers", form.Field("executable").Placeholder);
        Assert.Equal("com.acmesons.spacetruckers", form.Field("identifier").Placeholder);
        Assert.Equal("Space Truckers", form.Field("userFolder").Placeholder);
        Assert.EndsWith(Path.Combine("Acme & Sons", "Space Truckers"), form.PlayerFolder, StringComparison.Ordinal);

        // The placeholder follows the name, and it is still not in the file after a save.
        Assert.True(form.Set("name", "Moon Haulers"));
        Assert.Equal("MoonHaulers", form.Field("executable").Placeholder);
        Assert.True(form.Apply().Success);
        Assert.DoesNotContain("executable", folder.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("identifier", folder.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("userFolder", folder.Text(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheImportDefaultIsAFieldThatIsWrittenAsItsOwnElementAndCheckedByTheEngine()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        Assert.Equal("none", form.Field("importDefaults.maxSize").Value);   // not in the file: the default
        Assert.False(form.IsDirty);

        Assert.True(form.Set("importDefaults.maxSize", "300"));
        Assert.Contains("none, 32, 64, 128, 256", form.Field("importDefaults.maxSize").Problem, StringComparison.Ordinal);
        Assert.False(form.Apply().Success);

        Assert.True(form.Set("importDefaults.maxSize", "2048"));
        Assert.True(form.Apply().Success);
        Assert.Contains("<ImportDefaults maxSize=\"2048\"/>", folder.Text(), StringComparison.Ordinal);
        Assert.Equal(2048, GameManifest.Load(folder.Root, out _)!.ImportMaxSize);

        GameSettingsForm again = folder.Open();
        Assert.Equal("2048", again.Field("importDefaults.maxSize").Value);
        Assert.True(again.Set("importDefaults.maxSize", "none"));
        Assert.True(again.Apply().Success);
        Assert.Equal(0, GameManifest.Load(folder.Root, out _)!.ImportMaxSize);
    }

    [Fact]
    public void TheRdoDefaultIsAToggleOfTheImportDefaultsThatIsOffUntilItIsSet()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        Assert.Equal("false", form.Field("importDefaults.rdo").Value);
        Assert.False(form.IsDirty);

        Assert.True(form.SetBool("importDefaults.rdo", true));
        Assert.True(form.Apply().Success);
        Assert.Contains("rdo=\"true\"", folder.Text(), StringComparison.Ordinal);
        Assert.True(GameManifest.Load(folder.Root, out _)!.ImportRdo);
        Assert.Equal("true", folder.Open().Field("importDefaults.rdo").Value);

        GameSettingsForm again = folder.Open();
        Assert.True(again.SetBool("importDefaults.rdo", false));
        Assert.True(again.Apply().Success);
        Assert.False(GameManifest.Load(folder.Root, out _)!.ImportRdo);
    }

    // ---- Text edits that keep what was written -------------------------------------------------------------------------------------

    [Fact]
    public void AnEditChangesOnlyTheCharactersOfTheAttributesThatChanged()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        _ = form.Set("name", "Space Truckers 2");
        _ = form.Set("organization", "Acme & Sons Ltd");   // single quotes in the file, an ampersand in the value
        _ = form.Set("window.height", "900");
        _ = form.SetBool("window.fullscreen", true);       // not in the file: added after the last attribute of its element
        _ = form.Set("steamAppId", "480");                  // not in the file: added after the last attribute of <Game>
        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.Written, result.Outcome);
        string expected = ManifestFolder.Lf(Hand)
            .Replace("organization='Acme &amp; Sons'", "organization='Acme &amp; Sons Ltd'", StringComparison.Ordinal)
            .Replace("name=\"Space Truckers\"", "name=\"Space Truckers 2\"", StringComparison.Ordinal)
            .Replace("quot;stuff&quot;\">", "quot;stuff&quot;\" steamAppId=\"480\">", StringComparison.Ordinal)
            .Replace("height=\"1080\"/>", "height=\"900\" fullscreen=\"true\"/>", StringComparison.Ordinal);
        Assert.Equal(expected, folder.Text());

        // What was written is what the engine reads, and the form now shows it as the file.
        GameManifest game = GameManifest.Load(folder.Root, out _)!;
        Assert.Equal(("Space Truckers 2", "Acme & Sons Ltd", 480u), (game.Name, game.Organization, game.SteamAppId));
        Assert.Equal(new GameWindow(1920, 900, true, true), game.Window);
        Assert.False(form.IsDirty);
        Assert.Equal("Saved game.wgam.", form.LastResult!.Message);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void LineEndingsAndAByteOrderMarkStayAsTheyWere(string lineEnding)
    {
        using ManifestFolder folder = WithHandWritten(lineEnding: lineEnding);
        byte[] original = folder.Bytes();
        byte[] withMark = [0xEF, 0xBB, 0xBF, .. original];
        File.WriteAllBytes(folder.ManifestPath, withMark);
        GameSettingsForm form = folder.Open();
        Assert.Equal(GameFileState.Present, form.State);

        _ = form.Set("version", "2.0.0");
        _ = form.Set("copyright", "(c) Acme");                         // a new attribute
        _ = form.SetPath("icon", "res://icon.png");                    // a new element, on a line of its own with the line ending of the file
        Assert.True(form.Apply().Success, form.LastResult?.Message);

        byte[] written = folder.Bytes();
        Assert.Equal([0xEF, 0xBB, 0xBF], written[..3]);
        string text = Encoding.UTF8.GetString(written[3..]);
        Assert.Equal(lineEnding == "\r\n", text.Contains("\r\n", StringComparison.Ordinal));
        Assert.Equal(lineEnding == "\r\n" ? text.Count(c => c == '\n') : 0, text.Count(c => c == '\r'));   // no lone \n in a CRLF file, no \r in a LF one
        Assert.Contains("version=\"2.0.0\"", text, StringComparison.Ordinal);
        Assert.Contains("copyright=\"(c) Acme\"", text, StringComparison.Ordinal);
        Assert.Contains($"  <Icon path=\"icon.png\"/>{lineEnding}</Game>", text, StringComparison.Ordinal);
        Assert.Contains("<!-- Written by hand: keep this comment. -->", text, StringComparison.Ordinal);
        Assert.True(GameManifest.TryParse(text, "game.wgam", out GameManifest? game, out IReadOnlyList<string> problems), string.Join("\n", problems));
        Assert.Equal("icon.png", game!.Icon);
    }

    [Fact]
    public void EmptyingAnOptionalValueTakesItsAttributeOrElementOut()
    {
        using ManifestFolder folder = WithHandWritten(ManifestFolder.Lf(Hand).Replace("version=\"1.4.2\"", "version=\"1.4.2\" steamAppId=\"480\" engine=\">=0.1\"", StringComparison.Ordinal));
        GameSettingsForm form = folder.Open();

        _ = form.Set("description", "");
        _ = form.Set("steamAppId", "");
        _ = form.Set("engine", "*");
        _ = form.Set("entryScene", "");
        Assert.True(form.Apply().Success, form.LastResult?.Message);

        Assert.DoesNotContain("steamAppId", folder.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("engine=", folder.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("description", folder.Text(), StringComparison.Ordinal);
        Assert.DoesNotContain("EntryScene", folder.Text(), StringComparison.Ordinal);
        Assert.Contains("<!-- Written by hand: keep this comment. -->", folder.Text(), StringComparison.Ordinal);
        Assert.Contains("<!-- the first scene -->", folder.Text(), StringComparison.Ordinal);
        Assert.Contains("<Window width=\"1920\" height=\"1080\"/>", folder.Text(), StringComparison.Ordinal);
        Assert.Null(GameManifest.Load(folder.Root, out _)!.EntryScene);
    }

    [Fact]
    public void ANewWindowElementHoldsOnlyWhatWasChangedAndALongerAttributeSurvivesAnExistingOne()
    {
        using ManifestFolder folder = WithHandWritten("""<Game name="G" organization="O" version="1.0.0"/>""");
        GameSettingsForm form = folder.Open();

        _ = form.Set("window.width", "800");
        _ = form.SetBool("window.resizable", false);
        Assert.True(form.Apply().Success, form.LastResult?.Message);

        Assert.Equal("<Game name=\"G\" organization=\"O\" version=\"1.0.0\">\n  <Window width=\"800\" resizable=\"false\"/>\n</Game>\n".TrimEnd('\n'), folder.Text().TrimEnd('\n'));
        Assert.Equal(new GameWindow(800, 720, false, false), GameManifest.Load(folder.Root, out _)!.Window);
    }

    [Fact]
    public void ControlCharactersInTextAreWrittenAsCharacterReferences()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        _ = form.Set("description", "line one\nline two\t<tag> & 'q'");
        Assert.True(form.Apply().Success, form.LastResult?.Message);

        Assert.Contains("description=\"line one&#10;line two&#9;&lt;tag> &amp; 'q'\"", folder.Text(), StringComparison.Ordinal);
        Assert.Equal("line one\nline two\t<tag> & 'q'", GameManifest.Load(folder.Root, out _)!.Description);
    }

    // ---- Refused values --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("version", "1.0", "version")]
    [InlineData("version", "", "version")]
    [InlineData("name", "", "name of the game is empty")]
    [InlineData("organization", "  ", "organization is empty")]
    [InlineData("executable", "not allowed!", "executable")]
    [InlineData("identifier", "NoDots", "identifier")]
    [InlineData("steamAppId", "abc", "steamAppId")]
    [InlineData("steamAppId", "-1", "steamAppId")]
    [InlineData("window.width", "10", "width")]
    [InlineData("window.height", "99999", "height")]
    [InlineData("window.width", "wide", "width")]
    [InlineData("engine", ">=banana", "engine range")]
    public void AValueTheEngineRefusesIsRefusedWithTheEnginesOwnProblemAndNothingIsWritten(string id, string value, string fragment)
    {
        using ManifestFolder folder = WithHandWritten();
        byte[] before = folder.Bytes();
        GameSettingsForm form = folder.Open();

        _ = form.Set(id, value);

        GameField field = form.Field(id);
        Assert.NotNull(field.Problem);
        Assert.Contains(fragment, field.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("game.wgam:", field.Problem, StringComparison.Ordinal);   // the position in the probe is not the person's business
        Assert.False(form.CanApply);
        Assert.Equal(field.Problem, form.Problems.Single(p => p.FieldId == id).Text);
        GameSettingsResult result = form.Apply();
        Assert.Equal(GameSettingsOutcome.Invalid, result.Outcome);
        Assert.Contains(field.Problem, result.Message, StringComparison.Ordinal);
        Assert.Equal(before, folder.Bytes());

        // The problem is the manifest parser's own: the same text the engine gives for the same value in a file.
        var attributes = new Dictionary<string, string> { ["name"] = "a", ["organization"] = "a", ["version"] = "1.0.0" };
        string window = "";
        if (id.StartsWith("window.", StringComparison.Ordinal))
        {
            window = $"<Window {id["window.".Length..]}=\"{value}\"/>";
        }
        else
        {
            attributes[id] = value;
        }

        string probe = $"<Game {string.Join(" ", attributes.Select(a => $"{a.Key}=\"{a.Value}\""))}>{window}</Game>";
        Assert.False(GameManifest.TryParse(probe, "game.wgam", out _, out IReadOnlyList<string> problems));
        Assert.Contains(field.Problem, string.Join(" ", problems), StringComparison.Ordinal);
    }

    [Fact]
    public void AProblemGoesAwayWhenTheValueIsFixedAndTheFormCanBeAppliedAgain()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        _ = form.Set("version", "1.0");
        Assert.False(form.CanApply);
        _ = form.Set("version", "1.0.1");

        Assert.Null(form.Field("version").Problem);
        Assert.Empty(form.Problems);
        Assert.True(form.CanApply);
        Assert.True(form.Apply().Success);
        Assert.Contains("version=\"1.0.1\"", folder.Text(), StringComparison.Ordinal);
    }

    [Fact]
    public void ACharacterXmlCannotHoldIsRefused()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        _ = form.Set("copyright", "bad \u0001 char");

        Assert.Contains("U+0001", form.Field("copyright").Problem, StringComparison.Ordinal);
        Assert.False(form.CanApply);
    }

    [Fact]
    public void WhatTheSchemaAcceptsIsNotRefused()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        _ = form.Set("version", "0.0.0");
        _ = form.Set("steamAppId", "4294967295");
        _ = form.Set("window.width", "16384");
        _ = form.Set("executable", "My_Game.v2-x");
        _ = form.Set("identifier", "org.weft.game-x");
        _ = form.Set("engine", "^0.2.1 <0.4");

        Assert.Empty(form.Problems);
        Assert.True(form.Apply().Success, form.LastResult?.Message);
        GameManifest game = GameManifest.Load(folder.Root, out _)!;
        Assert.Equal((4294967295u, "My_Game.v2-x", "org.weft.game-x", 16384), (game.SteamAppId, game.Executable, game.Identifier, game.Window.Width));
    }

    // ---- The engine range -----------------------------------------------------------------------------------------------------

    [Fact]
    public void TheEngineRangeSaysWhetherTheRunningEngineSatisfiesIt()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        form.RunningEngine = new PackageVersion(0, 2, 0);
        form.RunningEngineText = "0.2.0-alpha";
        _ = form.Set("engine", "");   // the form checks again when a field changes
        _ = form.Set("engine", "*");

        Assert.True(form.Engine!.Holds);
        Assert.Contains("any engine", form.Engine.Message, StringComparison.Ordinal);

        _ = form.Set("engine", ">=0.2");
        Assert.True(form.Engine!.Holds);
        Assert.Equal("Weft 0.2.0-alpha, the engine that runs now, satisfies >=0.2.", form.Engine.Message);

        _ = form.Set("engine", "^0.3");
        Assert.False(form.Engine!.Holds);
        Assert.Contains("does not satisfy ^0.3", form.Engine.Message, StringComparison.Ordinal);
        Assert.Contains("Weft 0.2.0-alpha", form.Engine.Message, StringComparison.Ordinal);
        Assert.Empty(form.Problems);   // a range the engine does not hold is allowed (the game may be made for another engine): the form says so, and does not refuse it

        _ = form.Set("engine", ">=nope");
        Assert.Null(form.Engine);
        Assert.NotNull(form.Field("engine").Problem);
    }

    [Fact]
    public void TheRangeTheFormWritesIsTheOneTheManifestChecks()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = form.Set("engine", ">=999.0");
        Assert.True(form.Apply().Success);

        GameManifest game = GameManifest.Load(folder.Root, out _)!;
        Assert.Equal(">=999.0", game.Engine.Text);
        Assert.NotNull(game.CheckEngine());
        Assert.False(form.Engine!.Holds);   // the form agrees with CheckEngine
    }

    // ---- The files the manifest names ----------------------------------------------------------------------------------------------

    [Fact]
    public void ASceneThatIsNotThereIsAProblemWhenChosenAndAWarningWhenItWasAlreadyThat()
    {
        using ManifestFolder folder = WithHandWritten(ManifestFolder.Lf(Hand).Replace("scenes/main.wscn", "scenes/gone.wscn", StringComparison.Ordinal));
        GameSettingsForm form = folder.Open();

        Assert.Empty(form.Problems);                       // it was like this: the rest of the manifest can still be edited
        Assert.Contains("there is no file scenes/gone.wscn", form.Field("entryScene").Warning, StringComparison.Ordinal);
        _ = form.Set("version", "1.4.3");
        Assert.True(form.CanApply);

        _ = form.Set("entryScene", "scenes/missing.wscn");
        Assert.Contains("there is no file scenes/missing.wscn", form.Field("entryScene").Problem, StringComparison.Ordinal);
        Assert.False(form.CanApply);

        Assert.Null(form.SetPath("entryScene", "res://scenes/other.wscn"));
        Assert.Null(form.Field("entryScene").Problem);
        Assert.True(form.CanApply);
    }

    [Fact]
    public void ThePathsTheFormTakesAreInsideTheGameAndOfTheRightKind()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();

        Assert.Contains("not in the game folder", form.SetPath("entryScene", "mod://base/main.wscn"), StringComparison.Ordinal);
        Assert.Contains("not a scene", form.SetPath("entryScene", "res://icon.png"), StringComparison.Ordinal);
        Assert.Contains("not a PNG", form.SetPath("icon", "res://scenes/main.wscn"), StringComparison.Ordinal);
        Assert.Equal("scenes/main.wscn", form.Field("entryScene").Value);   // refused: unchanged
        Assert.Throws<ArgumentException>(() => form.SetPath("name", "res://x.png"));

        // A path the manifest parser refuses is its problem, not a crash.
        _ = form.Set("icon", "../outside.png");
        Assert.Contains("plain relative path", form.Field("icon").Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void TheIconMustBeWhatTheExporterTakes()
    {
        using ManifestFolder folder = WithHandWritten();
        folder.WriteBytes("wide.png", ManifestFolder.Icon(64, 32));
        folder.WriteBytes("small.png", ManifestFolder.Icon(64, 64));
        folder.WriteBytes("big.png", ManifestFolder.Icon(512, 512));
        folder.WriteBytes("broken.png", [1, 2, 3, 4]);
        GameSettingsForm form = folder.Open();

        Assert.Null(form.SetPath("icon", "res://wide.png"));
        Assert.Equal("The icon must be square, not 64x32.", form.Field("icon").Problem);
        Assert.False(form.CanApply);

        Assert.Null(form.SetPath("icon", "res://broken.png"));
        Assert.StartsWith("The icon is not an image:", form.Field("icon").Problem, StringComparison.Ordinal);

        Assert.Null(form.SetPath("icon", "res://small.png"));
        Assert.Null(form.Field("icon").Problem);                         // small is allowed, with a warning (the exporter scales it up)
        Assert.Equal("The icon is 64x64; 256x256 or more is advised (1024x1024 for macOS).", form.Field("icon").Warning);
        Assert.True(form.CanApply);

        Assert.Null(form.SetPath("icon", "res://big.png"));
        Assert.Null(form.Field("icon").Problem);
        Assert.Null(form.Field("icon").Warning);

        // A file that was replaced since is looked at again.
        folder.WriteBytes("big.png", ManifestFolder.Icon(512, 256));
        form.RecheckFiles();
        Assert.Equal("The icon must be square, not 512x256.", form.Field("icon").Problem);
    }

    [Fact]
    public void AnIconThatClaimsTooManyPixelsIsRefusedFromItsHeader()
    {
        using ManifestFolder folder = WithHandWritten();
        byte[] hostile = ManifestFolder.Icon(8, 8);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hostile.AsSpan(16), 16000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hostile.AsSpan(20), 16000);
        folder.WriteBytes("hostile.png", hostile);
        GameSettingsForm form = folder.Open();

        Assert.Null(form.SetPath("icon", "res://hostile.png"));

        Assert.Contains("16000x16000", form.Field("icon").Problem, StringComparison.Ordinal);
        Assert.False(form.CanApply);
    }

    // ---- Not overwriting what changed, and atomic writes -----------------------------------------------------------------------------------

    [Fact]
    public void AFileThatChangedSinceItWasReadIsNotOverwrittenAndReloadingCanKeepTheEdits()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");
        string theirs = ManifestFolder.Lf(Hand).Replace("version=\"1.4.2\"", "version=\"9.9.9\"", StringComparison.Ordinal);
        _ = folder.Write("game.wgam", theirs);   // somebody else, meanwhile

        Assert.True(form.ChangedOnDisk());
        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.Stale, result.Outcome);
        Assert.Contains("changed on disk", result.Message, StringComparison.Ordinal);
        Assert.Equal(theirs, folder.Text());                // untouched
        Assert.True(form.DiskChanged);
        Assert.Equal("Mine", form.Field("name").Value);     // and the edit is still there

        form.Reload(keepEdits: true);
        Assert.False(form.DiskChanged);
        Assert.Equal("9.9.9", form.Field("version").Value);  // what the file has now
        Assert.Equal("Mine", form.Field("name").Value);       // what the person typed
        Assert.True(form.Field("name").IsDirty);
        Assert.False(form.Field("version").IsDirty);
        Assert.True(form.Apply().Success);
        Assert.Equal(theirs.Replace("name=\"Space Truckers\"", "name=\"Mine\"", StringComparison.Ordinal), folder.Text());   // theirs, plus the one change
    }

    [Fact]
    public void ReloadingWithoutKeepingEditsTakesTheFileAsItIs()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");
        _ = folder.Write("game.wgam", ManifestFolder.Lf(Hand).Replace("Space Truckers", "Theirs", StringComparison.Ordinal));

        form.Reload();

        Assert.Equal("Theirs", form.Field("name").Value);
        Assert.False(form.IsDirty);
        Assert.False(form.DiskChanged);
    }

    [Fact]
    public void ReloadingIfCleanTakesTheFileUnlessThereAreEdits()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = folder.Write("game.wgam", ManifestFolder.Lf(Hand).Replace("Space Truckers", "Theirs", StringComparison.Ordinal));

        form.ReloadIfClean();
        Assert.Equal("Theirs", form.Field("name").Value);

        _ = form.Set("version", "2.0.0");
        _ = folder.Write("game.wgam", ManifestFolder.Lf(Hand).Replace("Space Truckers", "Again", StringComparison.Ordinal));
        form.ReloadIfClean();
        Assert.Equal("Theirs", form.Field("name").Value);   // there are edits: the form is left alone, and says the file changed
        Assert.True(form.ChangedOnDisk());
    }

    [Fact]
    public void AFileThatIsGoneIsStaleToo()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");
        File.Delete(folder.ManifestPath);

        Assert.Equal(GameSettingsOutcome.Stale, form.Apply().Outcome);
        Assert.False(File.Exists(folder.ManifestPath));   // not made again behind the person's back
        form.Reload();
        Assert.Equal(GameFileState.Missing, form.State);
    }

    [Fact]
    public void AFailureBeforeTheReplaceLeavesTheOriginalAndNoTemporaryFile()
    {
        using ManifestFolder folder = WithHandWritten();
        byte[] before = folder.Bytes();
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");
        form.BeforeReplace = () =>
        {
            Assert.Single(Directory.GetFiles(folder.Root, ".game.wgam.*.tmp"));   // the new text is complete in a file of its own by now
            throw new IOException("the disk went away");
        };

        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.Failed, result.Outcome);
        Assert.Contains("the disk went away", result.Message, StringComparison.Ordinal);
        Assert.Contains("as it was", result.Message, StringComparison.Ordinal);
        Assert.Equal(before, folder.Bytes());
        Assert.Empty(Directory.GetFiles(folder.Root, "*.tmp"));
        Assert.True(form.Field("name").IsDirty);   // the edit is not lost: apply again

        form.BeforeReplace = null;
        Assert.True(form.Apply().Success);
        Assert.Contains("name=\"Mine\"", folder.Text(), StringComparison.Ordinal);
    }

    [Fact]
    public void AFileThatChangesWhileTheTemporaryFileIsBeingWrittenIsNotOverwritten()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");
        form.BeforeReplace = () => folder.Write("game.wgam", "<Game name=\"X\" organization=\"Y\" version=\"1.0.0\"/>");

        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.Stale, result.Outcome);
        Assert.Equal("<Game name=\"X\" organization=\"Y\" version=\"1.0.0\"/>", folder.Text());
        Assert.Empty(Directory.GetFiles(folder.Root, "*.tmp"));
    }

    /// <summary>Moves game.wgam into <c>real/</c> and links to it from the game folder, with an absolute or a relative link; false when this machine does not let the test make links (Windows without developer mode).</summary>
    private static bool TryLinkManifest(ManifestFolder folder, bool relative)
    {
        string target = Path.Combine(folder.Root, "real", "game-real.wgam");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(folder.ManifestPath, target);
        try
        {
            File.CreateSymbolicLink(folder.ManifestPath, relative ? Path.Combine("real", "game-real.wgam") : target);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASymbolicLinkToTheManifestIsWrittenThroughAndStaysALink(bool relative)
    {
        using ManifestFolder folder = WithHandWritten();
        if (!TryLinkManifest(folder, relative))
        {
            return;   // no links here: nothing to test
        }

        string target = Path.Combine(folder.Root, "real", "game-real.wgam");
        GameSettingsForm form = folder.Open();
        _ = form.Set("name", "Mine");

        GameSettingsResult result = form.Apply();

        Assert.True(result.Success, result.Message);
        Assert.NotNull(new FileInfo(folder.ManifestPath).LinkTarget);                       // still a link
        Assert.Contains("name=\"Mine\"", File.ReadAllText(target), StringComparison.Ordinal);   // and the file it points to has the change
        Assert.Contains("<!-- Written by hand: keep this comment. -->", File.ReadAllText(target), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(folder.Root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void AReadOnlyFileIsDetectedAndNeverWrittenOrMadeWritable()
    {
        using ManifestFolder folder = WithHandWritten();
        byte[] before = folder.Bytes();
        File.SetAttributes(folder.ManifestPath, FileAttributes.ReadOnly);
        GameSettingsForm form = folder.Open();

        Assert.True(form.IsReadOnly);
        _ = form.Set("name", "Mine");
        Assert.False(form.CanApply);
        Assert.Contains("read-only", form.WhyNotApply, StringComparison.Ordinal);
        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.ReadOnly, result.Outcome);
        Assert.Equal(before, folder.Bytes());
        Assert.True(new FileInfo(folder.ManifestPath).IsReadOnly);   // the mark is the person's
    }

    [Fact]
    public void NothingToWriteIsSaidAndWritesNothing()
    {
        using ManifestFolder folder = WithHandWritten();
        GameSettingsForm form = folder.Open();
        DateTime stamp = File.GetLastWriteTimeUtc(folder.ManifestPath);

        Assert.False(form.CanApply);
        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.NothingToDo, result.Outcome);
        Assert.True(result.Success);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(folder.ManifestPath));

        // A value typed and then put back is not a change either.
        _ = form.Set("name", "Other");
        _ = form.Set("name", "Space Truckers");
        Assert.False(form.IsDirty);
        _ = form.SetBool("window.resizable", false);
        form.Revert();
        Assert.False(form.IsDirty);
        Assert.Equal("true", form.Field("window.resizable").Value);
    }

    // ---- A file the engine refuses -------------------------------------------------------------------------------------------------

    [Fact]
    public void AFileTheEngineRefusesIsNotEditedAndItsProblemsAreListedWithTheirLines()
    {
        using ManifestFolder folder = WithHandWritten("<Game name=\"G\" organization=\"O\" version=\"nope\"/>\n");
        byte[] before = folder.Bytes();
        GameSettingsForm form = folder.Open();

        Assert.Equal(GameFileState.Invalid, form.State);
        Assert.NotEmpty(form.FileProblems);
        Assert.Contains("game.wgam:1:", form.FileProblems[0], StringComparison.Ordinal);
        Assert.False(form.Set("name", "x"));
        Assert.False(form.CanApply);
        Assert.Equal(GameSettingsOutcome.Invalid, form.Apply().Outcome);
        Assert.Equal(before, folder.Bytes());

        // Fixed by hand, then reloaded.
        _ = folder.Write("game.wgam", "<Game name=\"G\" organization=\"O\" version=\"1.0.0\"/>\n");
        form.Reload();
        Assert.Equal(GameFileState.Present, form.State);
        Assert.Equal("G", form.Field("name").Value);
    }

    [Fact]
    public void AFileThatIsNotTextIsInvalidToo()
    {
        using ManifestFolder folder = new();
        folder.WriteBytes("game.wgam", [0xFF, 0xFE, 0x00, 0x80, 0x81]);
        GameSettingsForm form = folder.Open();

        Assert.Equal(GameFileState.Invalid, form.State);
        Assert.Contains("UTF-8", form.FileProblems[0], StringComparison.Ordinal);
    }

    // ---- No manifest ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void AMissingManifestStartsFromAMinimalOneNamedAfterTheFolderAndIsMadeWhenItIsValid()
    {
        using ManifestFolder folder = new();
        GameSettingsForm form = folder.Open();

        Assert.Equal(GameFileState.Missing, form.State);
        Assert.Equal(Path.GetFileName(folder.Root), form.Field("name").Value);
        Assert.Equal("0.1.0", form.Field("version").Value);
        Assert.True(form.IsDirty);
        Assert.False(form.CanApply);                       // who made the game is for the person to say
        Assert.Contains("organization is empty", form.Field("organization").Problem, StringComparison.Ordinal);
        GameSettingsResult refused = form.Apply();
        Assert.Equal(GameSettingsOutcome.Invalid, refused.Outcome);
        Assert.False(File.Exists(folder.ManifestPath));

        _ = form.Set("organization", "Acme");
        _ = form.Set("window.width", "800");
        Assert.True(form.CanApply);
        GameSettingsResult made = form.Apply();

        Assert.Equal(GameSettingsOutcome.Created, made.Outcome);
        Assert.Equal("Made game.wgam.", made.Message);
        string name = Path.GetFileName(folder.Root);
        Assert.Equal($"<Game name=\"{name}\" organization=\"Acme\" version=\"0.1.0\">\n  <Window width=\"800\"/>\n</Game>\n", folder.Text());
        GameManifest game = GameManifest.Load(folder.Root, out IReadOnlyList<string> problems)!;
        Assert.Empty(problems);
        Assert.Equal(("Acme", 800), (game.Organization, game.Window.Width));
        Assert.Equal(GameFileState.Present, form.State);
        Assert.False(form.IsDirty);
        Assert.Empty(Directory.GetFiles(folder.Root, "*.tmp"));
    }

    [Fact]
    public void ANewManifestCanBeJustTheRequiredAttributes()
    {
        using ManifestFolder folder = new();
        GameSettingsForm form = folder.Open();
        _ = form.Set("organization", "Acme");

        Assert.True(form.Apply().Success);

        Assert.Equal($"<Game name=\"{Path.GetFileName(folder.Root)}\" organization=\"Acme\" version=\"0.1.0\"/>\n", folder.Text());
    }

    [Fact]
    public void ANewManifestIsNotMadeOverOneThatAppearedMeanwhile()
    {
        using ManifestFolder folder = new();
        GameSettingsForm form = folder.Open();
        _ = form.Set("organization", "Acme");
        _ = folder.Write("game.wgam", "<Game name=\"Theirs\" organization=\"O\" version=\"1.0.0\"/>");

        GameSettingsResult result = form.Apply();

        Assert.Equal(GameSettingsOutcome.Stale, result.Outcome);
        Assert.Contains("made by something else", result.Message, StringComparison.Ordinal);
        Assert.Contains("Theirs", folder.Text(), StringComparison.Ordinal);
        form.Reload();
        Assert.Equal(GameFileState.Present, form.State);
        Assert.Equal("Theirs", form.Field("name").Value);
    }

    [Fact]
    public void AMissingManifestIsMadeFromAFolderNameThatXmlNeedsEscapedAndTheEngineAccepts()
    {
        string root = Path.Combine(Path.GetTempPath(), "weft-m&'x-" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            _ = Directory.CreateDirectory(root);
            GameSettingsForm form = GameSettingsForm.Open(root);
            _ = form.Set("organization", "Acme");

            Assert.True(form.Apply().Success, form.LastResult?.Message);
            Assert.Equal(Path.GetFileName(root), GameManifest.Load(root, out _)!.Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
