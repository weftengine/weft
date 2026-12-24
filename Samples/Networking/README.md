# Arena: networking sample

Two to four players push balls into goals. It shows prediction (`on_net_tick` in `player.luau`, `replication:on_input` in `main.luau`), balls that only the server simulates, a chat made of remote calls and a score in replicated behaviour
properties. All of it is in `game/packages/arena/`; the manual page is `Docs/manual/network/replication.md`.

Controls: WASD, the arrows or the left stick to move, Space to jump, 1 to 4 to send a short message, or type one in the field and press Enter.

## In the editor

```sh
dotnet run --project Source/Weft.Editor -- Samples/Networking/game
```

Press the **...** button beside Play, choose the number of clients, the lag and the loss, and press **Play as server**. The editor's player is the red one in the server's view; each client has its own window.

## With the runtime

From the repository's root, after `./build.sh`:

```sh
runtime=Bin/Weft.Runtime/Debug/net10.0/Weft.Runtime.dll

# a server with a player of its own, on port 27020
dotnet $runtime --game Samples/Networking/game --user /tmp/arena-host

# or a server without a window
dotnet $runtime --game Samples/Networking/game --user /tmp/arena-server --server

# then up to three clients (four if the server has no player), each with its own user folder
dotnet $runtime --game Samples/Networking/game --user /tmp/arena-1 --connect 127.0.0.1:27020
```

`--host <port>` changes the port. `--net-lag 100 --net-loss 0.05` on each program shows the prediction and its corrections.

## A player that plays itself

To try a session alone, put this in `settings.xml` in a program's user folder. That program then runs at the nearest ball and says a line.

```xml
<?xml version="1.0" encoding="utf-8"?>
<settings version="1">
  <value key="arena.bot">true</value>
</settings>
```
