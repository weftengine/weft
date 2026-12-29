using System.Collections.Generic;
using System.Linq;
using Weft.Content.Assets;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>What a move does with the names that are no reference of a document: the materials in the settings of a model, and the paths a script or a UI document writes from where it is.</summary>
public class MoveRelativeNamesTests
{
    private static List<string> Mentions(MoveGame game, params (string From, string To)[] moves) =>
        [.. game.Assets.MoveMany(moves, dryRun: true).References.ScriptMentions.Select(m => $"{m.Document}:{m.Line} {m.Value.Path}").Order(System.StringComparer.Ordinal)];

    [Fact]
    public void TheMaterialsInTheSettingsOfAModelFollowAMove()
    {
        using var game = new MoveGame();
        AssetUid paint = MoveGame.UidOfNumber(1);
        game.Write("materials/red.wmat", $"<Material version=\"1\" uid=\"{paint}\"/>");
        game.AddAsset("models/car.glb", MoveGame.UidOfNumber(2));
        string Settings(string red) =>
            $"<Import uid=\"{MoveGame.UidOfNumber(2)}\">\n  <!-- by hand -->\n  <MaterialRemap slot=\"body\" ref=\"{red}\"/>\n  <MaterialRemap slot=\"doors\" ref=\"res://{red}\"/>\n  <MaterialRemap slot=\"roof\" ref=\"{paint}\"/>\n  <MaterialRemap slot=\"red.wmat\" ref=\"materials/blue.wmat\"/>\n</Import>";
        game.Write("models/car.glb.wimp", Settings("materials/red.wmat"));
        game.Commit();

        _ = game.Assets.Move("res://materials/red.wmat", "res://paint/crimson.wmat");
        Assert.Equal(Settings("paint/crimson.wmat"), game.Read("models/car.glb.wimp"));

        // Together with the model itself, whose settings move too.
        _ = game.Assets.MoveMany([("res://paint/crimson.wmat", "res://red.wmat"), ("res://models/car.glb", "res://props/van.glb")]);
        Assert.Equal(Settings("red.wmat"), game.Read("props/van.glb.wimp"));
    }

    [Fact]
    public void TheSkeletonThatAModelNamesFollowsAMove()
    {
        using var game = new MoveGame();
        AssetUid hero = MoveGame.UidOfNumber(1);
        game.Write("people/hero.wskl", $"<Skeleton version=\"1\" uid=\"{hero}\"><Joint name=\"Hips\"/></Skeleton>");
        string[] models = ["a", "b", "c", "d"];
        string Settings(int model, string skeleton) => $"<Import uid=\"{MoveGame.UidOfNumber(model + 2)}\" skeleton=\"{(model switch { 0 => skeleton, 1 => "res://" + skeleton, 2 => $"res://{skeleton}|{hero}", _ => hero.ToString() })}\"/>";
        for (int i = 0; i < models.Length; i++)
        {
            game.AddAsset($"models/{models[i]}.glb", MoveGame.UidOfNumber(i + 2));
            game.Write($"models/{models[i]}.glb.wimp", Settings(i, "people/hero.wskl"));
        }

        game.Commit();
        _ = game.Assets.Move("res://people/hero.wskl", "res://skeletons/person.wskl");
        Assert.Equal(models.Select((_, i) => Settings(i, "skeletons/person.wskl")), models.Select(m => game.Read($"models/{m}.glb.wimp")));
    }

    [Fact]
    public void AUiDocumentThatNamesAMovedFileIsReported()
    {
        using var game = new MoveGame();
        game.AddAsset("ui/icons/coin.png", MoveGame.UidOfNumber(1));
        game.AddAsset("ui/frame.png", MoveGame.UidOfNumber(2));
        game.Write("ui/hud.html", "<!DOCTYPE html>\n<head><link rel=\"stylesheet\" href=\"hud.css\"></head>\n<body>\n<img src=\"icons/coin.png\"/><img src=\"res://ui/icons/coin.png\"/>\n<img src='../ui/icons/coin.png'/>\n<p>icons/coin.pngx</p></body>");
        game.Write("ui/hud.css", "body {\n  decorator: image( frame.png stretch );\n}\n");
        game.Commit();

        Assert.Equal(["res://ui/hud.html:4 res://ui/icons/coin.png", "res://ui/hud.html:4 res://ui/icons/coin.png", "res://ui/hud.html:5 res://ui/icons/coin.png"], Mentions(game, ("res://ui/icons/coin.png", "res://art/coin.png")));
        Assert.Equal(["res://ui/hud.css:2 res://ui/frame.png"], Mentions(game, ("res://ui/frame.png", "res://ui/border.png")));
        Assert.Equal(["res://ui/hud.html:2 res://ui/hud.css"], Mentions(game, ("res://ui/hud.css", "res://ui/style.css")));
    }

    [Fact]
    public void ADocumentThatMovesAwayFromTheFilesItNamesIsReported()
    {
        using var game = new MoveGame();
        game.AddAsset("ui/coin.png", MoveGame.UidOfNumber(1));
        game.AddAsset("shared/font.png", MoveGame.UidOfNumber(2));
        game.Write("ui/hud.html", "<!DOCTYPE html><img src=\"coin.png\"/>\n<img src=\"/shared/font.png\"/><img src=\"missing.png\"/>");
        game.Commit();

        Assert.Equal(["res://ui/hud.html:1 res://ui/coin.png"], Mentions(game, ("res://ui/hud.html", "res://screens/hud.html")));
        Assert.Empty(Mentions(game, ("res://ui/hud.html", "res://ui/main.html")));                                                          // the same folder
        Assert.Empty(Mentions(game, ("res://ui/hud.html", "res://screens/hud.html"), ("res://ui/coin.png", "res://screens/coin.png")));     // together
        Assert.Equal(["res://ui/hud.html:1 res://ui/coin.png"], Mentions(game, ("res://ui/hud.html", "res://screens/hud.html"), ("res://ui/coin.png", "res://art/coin.png")));
    }

    [Fact]
    public void AScriptThatRequiresAMovedModuleOrMovesAwayFromItIsReported()
    {
        using var game = new MoveGame();
        game.Assets.Roots.Add("mod://core/");
        game.Files.Mount("mod://core/", new Weft.Content.FileSystem.VfsSubtreeSource(game.Files, "res://packages/core"));
        game.Write("packages/core/main.luau", "local u = require(\"./lib/util\")\nlocal s = require('./lib/set')\nlocal c = require(\"@core/lib/util\")\nprint(\"./not/a/file\")\n");
        game.Write("packages/core/lib/util.luau", "return require(\"./set\")");
        game.Write("packages/core/lib/set/init.luau", "return {}");
        game.Commit();

        const string Lib = "res://packages/core/lib/";
        Assert.Equal(["mod://core/main.luau:1 mod://core/lib/util.luau", "mod://core/main.luau:3 mod://core/lib/util.luau"], Mentions(game, (Lib + "util.luau", Lib + "tools.luau")));
        Assert.Equal(["mod://core/lib/util.luau:1 mod://core/lib/set/init.luau", "mod://core/main.luau:2 mod://core/lib/set/init.luau"], Mentions(game, (Lib + "set/init.luau", Lib + "bag/init.luau")));
        Assert.Empty(Mentions(game, (Lib + "set/init.luau", Lib + "set.luau")));                                                          // the same name finds it there
        Assert.Contains("res://packages/core/lib/util.luau:1 res://packages/core/lib/set/init.luau", Mentions(game, (Lib + "util.luau", "res://packages/core/util.luau")));
    }
}
