using System;
using System.IO;
using System.Linq;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Core.Assets;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Network.Replication;
using Weft.Reflection;
using Xunit;
using static Weft.Network.Tests.Replication.ReplicationKit;

namespace Weft.Network.Tests.Replication;

/// <summary>Entities that come from files: a prefab is made again on the client, and an entity both worlds load from the same scene is named, not made twice.</summary>
public sealed class SceneReplicationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("weft-replication").FullName;
    private readonly VirtualFileSystem _files = new();
    private readonly AssetDatabase _assets;
    private readonly AssetUid _lampUid = AssetUid.New();
    private Program? _server;
    private Program? _client;

    public SceneReplicationTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "prefabs"));
        File.WriteAllText(Path.Combine(_folder, "prefabs", "lamp.wprf"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Prefab version="1" uid="{_lampUid}" nextId="4">
              <Entity id="1" name="Lamp">
                <Transform Position="0 0 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                <Health Current="5" Max="9"/>
                <Replicated/>
                <Entity id="2" name="Bulb">
                  <Transform Position="0 1.8 0" Rotation="0 0 0 1" Scale="1 1 1"/>
                  <Health Current="3" Max="9"/>
                </Entity>
              </Entity>
            </Prefab>
            """);
        _files.Mount("res://", new DirectorySource(_folder, writable: true));
        _assets = new AssetDatabase(_files);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _server?.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private (Program Server, Program Client) Pair()
    {
        _server = new Program(files: _files, assets: _assets);
        _client = new Program(files: _files, assets: _assets);
        Connect(_server, _client);
        return (_server, _client);
    }

    [Fact]
    public void APrefabInstanceIsMadeFromTheSamePrefabOnTheClientAndTheValuesGoOverIt()
    {
        (Program server, Program client) = Pair();

        Entity lamp = server.World.Instantiate("res://prefabs/lamp.wprf");
        Entity bulb = server.World.FindChild(lamp, "Bulb")!.Value;
        server.World.Set(lamp, Transform.At(new Double3(3, 0, 4)));
        server.World.Set(bulb, new Replicated());                    // only the root was marked in the file
        server.World.Set(lamp, new Health { Current = 77, Max = 9 });
        uint lampId = server.NetIdOf(lamp);
        uint bulbId = server.NetIdOf(bulb);

        Pump(() => !client.Find(lampId).IsNull && !client.Find(bulbId).IsNull && client.World.Get<Health>(client.Find(lampId)).Current == 77 && client.World.TryGet(client.Find(bulbId), out Transform _), With(server, client));

        Entity copy = client.Find(lampId);
        Assert.True(client.World.IsPrefabInstance(copy));                                     // made from the prefab, not bare
        Assert.Equal(server.World.PrefabOf(lamp), client.World.PrefabOf(copy));
        Assert.Equal(new Double3(3, 0, 4), client.World.Get<Transform>(copy).Position);
        Entity bulbCopy = client.Find(bulbId);
        Assert.Equal(client.World.FindChild(copy, "Bulb"), bulbCopy);                         // the prefab's own child, named by the spawn: there is only one
        Assert.Single(client.World.Children(copy));
        Assert.Equal(3, client.World.Get<Health>(bulbCopy).Current);
        Assert.Equal(2, client.World.UserEntities().Count);
    }

    [Fact]
    public void AnEntityBothWorldsLoadFromTheSameSceneIsNamedNotMadeTwice()
    {
        (Program server, Program client) = Pair();
        const string scene = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="1">
              <Entity name="Door"><Transform Position="1 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><Replicated/><Health Current="1" Max="2"/></Entity>
              <Entity name="Wall"><Transform Position="5 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><Health Current="1" Max="2"/></Entity>
            </Scene>
            """;
        _ = client.World.LoadScene(scene);                  // the client has the scene already, before the server says anything
        Entity clientDoor = client.World.Lookup("Door");
        Entity clientWall = client.World.Lookup("Wall");
        _ = server.World.LoadScene(scene);
        Entity door = server.World.Lookup("Door");

        Pump(() => client.World.Get<Replicated>(clientDoor).NetId != 0, With(server, client));
        server.World.Set(door, new Health { Current = 50, Max = 2 });
        Pump(() => client.World.Get<Health>(clientDoor).Current == 50, With(server, client));

        Assert.Equal(server.NetIdOf(door), client.World.Get<Replicated>(clientDoor).NetId);
        Assert.Equal(clientDoor, client.Find(server.NetIdOf(door)));
        Assert.Equal(2, client.World.UserEntities().Count);                                   // the same two entities: nothing was made
        Assert.False(client.World.Has<Replicated>(clientWall));                               // the wall was not marked: it is each world's own

        // When the server drops it the client's own copy goes too.
        server.World.Destroy(door);
        Pump(() => !client.World.IsAlive(clientDoor), With(server, client));
        Assert.True(client.World.IsAlive(clientWall));
    }

    [Fact]
    public void AnEntityOfTheSceneThatWasOutOfReachComesBackWhole()
    {
        (Program server, Program client) = Pair();
        const string scene = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="1">
              <Entity name="Door">
                <Transform Position="1 0 0" Rotation="0 0 0 1" Scale="1 1 1"/><Replicated Relevance="50"/><Health Current="1" Max="2"/><LocalNote Value="7"/>
                <Entity name="Handle"><Transform Position="0 1 0" Rotation="0 0 0 1" Scale="1 1 1"/></Entity>
              </Entity>
            </Scene>
            """;
        _ = client.World.LoadScene(scene);
        _ = server.World.LoadScene(scene);
        uint id = server.NetIdOf(server.World.Lookup("Door"));
        client.Replication.SetFocus(Double3.Zero);
        Program[] all = With(server, client);
        Pump(() => !client.Find(id).IsNull, all);

        for (int round = 0; round < 2; round++)
        {
            client.Replication.SetFocus(new Double3(500, 0, 0));
            Pump(() => client.Find(id).IsNull, all);
            Assert.Empty(client.World.Roots());

            client.Replication.SetFocus(Double3.Zero);
            Pump(() => !client.Find(id).IsNull, all);
            Entity door = client.Find(id);
            Assert.Equal("Door", client.World.GetName(door));
            Assert.Equal(7, client.World.Get<LocalNote>(door).Value); // what does not go over the network is there too
            Assert.NotNull(client.World.FindChild(door, "Handle"));
        }

        client.Replication.Leave();
        Assert.Single(client.World.Roots()); // it is still the scene's, not the session's
    }

    [Fact]
    public void APrefabInstanceBothWorldsLoadFromTheSameSceneIsNotMadeTwice()
    {
        (Program server, Program client) = Pair();
        const string scene = """
            <?xml version="1.0" encoding="utf-8"?>
            <Scene version="1"><Entity name="Lamp" prefab="res://prefabs/lamp.wprf"/></Scene>
            """;
        _ = client.World.LoadScene(scene);
        Entity own = client.World.Lookup("Lamp");
        Assert.True(client.World.IsPrefabInstance(own));
        _ = server.World.LoadScene(scene);
        uint id = server.NetIdOf(server.World.Lookup("Lamp"));

        Pump(() => !client.Find(id).IsNull, With(server, client));

        Assert.Equal(own, client.Find(id));
        Assert.Single(client.World.Roots());
    }
}
