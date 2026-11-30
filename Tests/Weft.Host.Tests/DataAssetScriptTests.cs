using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Weft.Native.Tests;
using Weft.Reflection;
using Xunit;
using Flecs = Weft.Native.Flecs.Ecs;
using Lua = Weft.Native.Luau.Lua;

namespace Weft.Host.Tests;

/// <summary>Typed data assets (<c>.wdat</c>) as a game's scripts load them: the schemas are the packages', the table is typed by them, and an edit of a schema is seen by the next load.</summary>
public sealed class DataAssetScriptTests : IDisposable
{
    private const string Goblin = "mod://core/data/goblin.wdat";

    private const string EnemySchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="Enemy">
            <xs:complexType>
              <xs:sequence>
                <xs:element name="Drop" minOccurs="0" maxOccurs="unbounded">
                  <xs:complexType>
                    <xs:attribute name="item" type="xs:string" use="required"/>
                  </xs:complexType>
                </xs:element>
              </xs:sequence>
              <xs:attribute name="name" type="xs:string" use="required"/>
              <xs:attribute name="health" type="xs:int" default="10"/>
              <xs:attribute name="portrait" type="xs:assetref"/>
            </xs:complexType>
          </xs:element>
        </xs:schema>
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "weft-data-asset-" + Guid.NewGuid().ToString("N")).Replace('\\', '/');

    public DataAssetScriptTests()
    {
        NativeRequirements.Require(typeof(Lua).Assembly, "luau");
        NativeRequirements.Require(typeof(Flecs).Assembly, "flecs");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // a scratch folder: the next run's names differ
        }
    }

    private string Write(string relative, string text)
    {
        string path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Game(string script)
    {
        Write("game/packages/core/mod.wmod", "<Mod id=\"core\" version=\"1.0.0\"><Schema path=\"schemas\"/><Script path=\"main.luau\"/></Mod>");
        Write("game/packages/core/schemas/enemy.xsd", EnemySchema);
        Write("game/packages/core/data/goblin.wdat", "<Enemy version=\"1\" uid=\"uid://4k2m9x7q1w3ze\" name=\"Goblin\" health=\"30\" portrait=\"res://ui/goblin.png\"><Drop item=\"coin\"/><Drop item=\"sword\"/></Enemy>");
        Write("game/packages/core/main.luau", script);
        return Path.Combine(_root, "game").Replace('\\', '/');
    }

    [Fact]
    public void AScriptOfTheGameLoadsADataAssetOfAPackageTypedByThePackagesSchema()
    {
        string game = Game($"""
            local goblin = assets:load_data("{Goblin}")
            local byUid = assets:load_data("uid://4k2m9x7q1w3ze")
            fs.write_text("user://report.txt", goblin.name .. " " .. goblin.health .. " " .. #goblin.Drop .. " " .. goblin.Drop[2].item .. " " .. goblin.portrait .. " " .. tostring(byUid.health == goblin.health))
            """);
        string user = Path.Combine(_root, "user").Replace('\\', '/');

        using ScriptSession session = ScriptSession.StartGame(game, user);

        Assert.Equal("Goblin 30 2 sword res://ui/goblin.png true", File.ReadAllText(Path.Combine(user, "report.txt")));
    }

    [Fact]
    public void LoadDataGivesAScriptTableOfTheRecordAndRefusesWhatIsNotOne()
    {
        string game = Game("local x = 1");

        using ScriptSession session = ScriptSession.StartGame(game, Path.Combine(_root, "user").Replace('\\', '/'));
        ScriptTable table = session.Assets.LoadData(Goblin);

        Assert.Equal(["Drop", "health", "name", "portrait"], table.KeysAt([]));
        Assert.Equal(30, table.GetAt([DataPathSegment.Field("health")]).ToDouble());
        Assert.Equal(ScriptDataKind.Array, table.KindAt([DataPathSegment.Field("Drop")]));
        Assert.Equal(2, table.LengthAt([DataPathSegment.Field("Drop")]));

        Write("game/packages/core/data/dragon.wdat", "<Dragon name=\"Smaug\"/>");
        Write("game/packages/core/data/bad.wdat", "<Enemy name=\"Bad\" health=\"lots\"/>");
        Assert.Contains("<Dragon> is not a type", Assert.Throws<ValueException>(() => session.Assets.LoadData("mod://core/data/dragon.wdat")).Message, StringComparison.Ordinal);
        Assert.Contains("lots", Assert.Throws<ValueException>(() => session.Assets.LoadData("mod://core/data/bad.wdat")).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", Assert.Throws<ValueException>(() => session.Assets.LoadData("mod://core/data/gone.wdat")).Message, StringComparison.Ordinal);
        Assert.Contains("is not a data asset", Assert.Throws<ValueException>(() => session.Assets.LoadData("mod://core/mod.wmod")).Message, StringComparison.Ordinal);
        Assert.Throws<ValueException>(() => session.Assets.LoadData("a|b|c"));
    }

    [Fact]
    public void AWatchedSessionSeesAnEditedSchemaAtTheNextLoad()
    {
        string game = Game("local x = 1");
        string schema = Path.Combine(_root, "game", "packages", "core", "schemas", "enemy.xsd");

        using ScriptSession session = ScriptSession.StartGame(game, Path.Combine(_root, "user").Replace('\\', '/'), watch: true);
        Assert.Equal(2, session.Assets.LoadData(Goblin).LengthAt([DataPathSegment.Field("Drop")]));

        File.WriteAllText(schema, EnemySchema.Replace("name=\"Enemy\"", "name=\"Foe\"", StringComparison.Ordinal));
        string? refusal = null;
        var timeout = Stopwatch.StartNew();
        while (refusal is null && timeout.Elapsed < TimeSpan.FromSeconds(15))
        {
            session.Reload(); // the watcher waits until the file has been quiet for a moment
            Thread.Sleep(20);
            try
            {
                _ = session.Assets.LoadData(Goblin);
            }
            catch (ValueException e)
            {
                refusal = e.Message;
            }
        }

        Assert.NotNull(refusal);
        Assert.Contains("<Enemy> is not a type", refusal, StringComparison.Ordinal);
    }
}
