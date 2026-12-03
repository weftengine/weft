using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Core.Assets;
using Xunit;

namespace Weft.Content.Tests;

/// <summary>
/// Moving several files in one call gives what moving them one after the other gives: the same text in every document, the same files, the same import data. The games are made from a seed, with documents
/// that spell the files in every way the engine writes them (a path, a path with its UID, a UID alone, a stale path, the path of one file with the UID of another, the files of an import, the two addresses of a package file,
/// capitals, a byte order mark, other line ends), and with documents that move too.
/// </summary>
public sealed class MoveManyEqualityTests
{
    private sealed record Asset(string Path, AssetUid Uid, bool Authored, bool Imported, int SubAssets);

    private sealed record Fixture(List<Asset> Assets, List<(string From, string To)> Pairs, Dictionary<string, byte[]> Documents);

    private static readonly UTF8Encoding s_utf8 = new(false);

    private static List<Asset> Assets() =>
    [
        new("models/m0.dat", MoveGame.UidOfNumber(100), false, true, 2),
        new("models/m1.dat", MoveGame.UidOfNumber(101), false, true, 0),
        new("models/m2.dat", MoveGame.UidOfNumber(102), false, true, 1),
        new("models/m3.dat", MoveGame.UidOfNumber(103), false, false, 0),
        new("scenes/s0.wscn", MoveGame.UidOfNumber(110), true, false, 0),
        new("scenes/s1.wscn", MoveGame.UidOfNumber(111), true, false, 0),
        new("packages/p/x.dat", MoveGame.UidOfNumber(120), false, false, 0),
    ];

    private static string UidText(AssetUid uid, Random random) => random.Next(3) == 0 ? uid.ToString().ToUpperInvariant().Replace("UID://", "uid://", StringComparison.Ordinal) : uid.ToString();

    private static string RandomReference(Random random, List<Asset> assets, List<(string From, string To)> pairs)
    {
        Asset a = assets[random.Next(assets.Count)];
        Asset b = assets[random.Next(assets.Count)];
        string at = "res://" + a.Path;
        string uidA = UidText(a.Uid, random);
        string uidB = UidText(b.Uid, random);
        string artifact(Asset x) => $"res://imported/{x.Path}.wmdl";
        string sub(Asset x) => $"res://imported/{x.Path}/{random.Next(Math.Max(1, x.SubAssets))}.wtex";
        (string From, string To) moved = pairs[random.Next(pairs.Count)];
        return random.Next(14) switch
        {
            0 => at,
            1 => $"{at}|{uidA}",
            2 => uidA,
            3 => $"res://gone/{random.Next(5)}.dat|{uidA}",
            4 => $"res://{b.Path}|{uidA}",
            5 => $"{artifact(a)}|{uidB}",
            6 => a.SubAssets > 0 ? sub(a) : at,
            7 => a.SubAssets > 0 ? $"{sub(a)}|{uidB}" : $"{at}|{uidB}",
            8 => a.Path.StartsWith("packages/", StringComparison.Ordinal) ? "mod://" + a.Path["packages/".Length..] + (random.Next(2) == 0 ? "|" + uidA : "") : at,
            9 => $"{moved.To}|{(random.Next(2) == 0 ? uidA : uidB)}",
            10 => $"res://{a.Path[..a.Path.LastIndexOf('/')]}/./{a.Path[(a.Path.LastIndexOf('/') + 1)..]}",
            11 => $"{at}.wimp|{uidB}",
            12 => $"{moved.From}|{uidB}",
            _ => $"res://{a.Path}|{uidA}",
        };
    }

    private static Fixture Generate(int seed)
    {
        var random = new Random(seed);
        List<Asset> assets = Assets();
        int count = 2 + random.Next(4);
        var pairs = new List<(string From, string To)>();
        foreach (Asset asset in assets.OrderBy(_ => random.Next()).Take(count))
        {
            string name = $"n{pairs.Count}";
            string target = asset.Path switch
            {
                var p when p.StartsWith("packages/", StringComparison.Ordinal) => $"packages/p/{name}.dat",
                var p when p.StartsWith("scenes/", StringComparison.Ordinal) => $"{(random.Next(2) == 0 ? "levels" : "scenes")}/{name}.wscn",
                _ => $"{(random.Next(2) == 0 ? "props" : "models")}/{name}.dat",
            };
            pairs.Add(("res://" + asset.Path, "res://" + target));
        }

        var documents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int d = 0; d < 5; d++)
        {
            string path = d < 2 ? $"scenes/s{d}.wscn" : $"data/d{d}.wscn";
            Asset? own = assets.Find(a => a.Path == path);
            var text = new StringBuilder();
            string newline = random.Next(4) == 0 ? "\r\n" : "\n";
            _ = text.Append(CultureInfo.InvariantCulture, $"<?xml version=\"1.0\" encoding=\"utf-8\"?>{newline}<Scene version=\"1\"{(own is null ? "" : $" uid=\"{own.Uid}\"")}>{newline}");
            int references = 4 + random.Next(8);
            for (int r = 0; r < references; r++)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $"  <Entity name=\"e{r}\"><Thing Ref=\"{RandomReference(random, assets, pairs)}\" Other=\"plain text\"/></Entity>{newline}");
            }

            _ = text.Append("</Scene>").Append(random.Next(3) == 0 ? "" : newline);
            documents[path] = s_utf8.GetBytes((random.Next(5) == 0 ? "\uFEFF" : "") + text);
        }

        return new Fixture(assets, pairs, documents);
    }

    private static void Build(MoveGame game, Fixture fixture)
    {
        foreach (Asset asset in fixture.Assets)
        {
            if (asset.Authored)
            {
                continue; // a scene is written with the documents
            }

            if (asset.Imported)
            {
                game.AddModel(asset.Path, asset.Uid, asset.SubAssets);
            }
            else
            {
                game.AddAsset(asset.Path, asset.Uid);
            }
        }

        game.Commit();
        foreach ((string path, byte[] bytes) in fixture.Documents)
        {
            string full = Path.Combine(game.Root, path);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
    }

    private static void AssertSameGame(MoveGame expected, MoveGame actual, string context)
    {
        SortedDictionary<string, byte[]> want = expected.Snapshot();
        SortedDictionary<string, byte[]> got = actual.Snapshot();
        Assert.True(want.Keys.SequenceEqual(got.Keys), $"{context}: the files differ: {string.Join(", ", want.Keys.Except(got.Keys))} / {string.Join(", ", got.Keys.Except(want.Keys))}");
        foreach ((string path, byte[] bytes) in want)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(got[path]), $"{context}: {path} differs:\n--- one after the other\n{Encoding.UTF8.GetString(bytes)}\n--- together\n{Encoding.UTF8.GetString(got[path])}");
        }
    }

    [Fact]
    public void ManyMovesGiveWhatTheSameMovesOneAfterTheOtherGiveOverTwoHundredGames()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            Fixture fixture = Generate(seed);
            using var together = new MoveGame();
            using var oneByOne = new MoveGame();
            Build(together, fixture);
            Build(oneByOne, fixture);

            MoveBatchReport preview = together.Assets.MoveMany(fixture.Pairs, dryRun: true);
            Assert.False(preview.Applied);
            _ = together.Assets.MoveMany(fixture.Pairs);
            foreach ((string from, string to) in fixture.Pairs)
            {
                _ = oneByOne.Assets.Move(from, to);
            }

            AssertSameGame(oneByOne, together, $"seed {seed}: {string.Join(", ", fixture.Pairs.Select(p => p.From + " to " + p.To))}");
        }
    }

    [Fact]
    public void TheDryRunOfABatchNamesTheSameChangesAsTheRun()
    {
        for (int seed = 1000; seed < 1030; seed++)
        {
            Fixture fixture = Generate(seed);
            using var game = new MoveGame();
            Build(game, fixture);
            Dictionary<string, byte[]> before = game.Snapshot().ToDictionary(p => p.Key, p => p.Value);

            MoveBatchReport preview = game.Assets.MoveMany(fixture.Pairs, dryRun: true);

            Assert.True(game.Snapshot().All(p => before[p.Key].AsSpan().SequenceEqual(p.Value)), $"seed {seed}: a preview changed a file");
            MoveBatchReport run = game.Assets.MoveMany(fixture.Pairs);
            Assert.Equal(preview.References.Changes.Count, run.References.Changes.Count);
            Assert.Equal(preview.References.Documents, run.References.Documents);
        }
    }
}
