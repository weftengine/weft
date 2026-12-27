# Network

The global `net` service provides encrypted UDP messaging over **GameNetworkingSockets**, supporting reliable ordered delivery, unreliable datagrams, automatic fragmentation, and independent message lanes. For automatic ECS entity syncing, RPCs, ownership, and prediction, see [Replication](replication.md) (which runs on top of this transport).

> **Base game only:** `net` and connections are blocked in mods. If the native networking library is unavailable, `net.is_active` is `false` and all calls are safe no-ops.

## Handshake and lifecycle

Network events poll once per frame (after Steam, before input and world update) on the main thread in deterministic order: connection requests/completions → messages → disconnects.

![A sequence diagram between a server and a client: the client connects, the server's connection_requested handler may refuse it, both sides get connected, reliable and unreliable messages cross, and close ends it with disconnected on the other side](../../assets/diagrams/network-handshake.svg){ width="760" }
*Server/client lifecycle: refuse in `connection_requested`, exchange reliable or unreliable messages, and close with a reason/code.*

```lua
local port = net:listen(0) -- 0 picks a free UDP port (IPv4 + IPv6)

net.connection_requested:connect(function(conn, address)
	-- call conn:refuse() here to reject (client receives disconnected code 1001)
end)

net.connected:connect(function(conn)
	if conn.is_incoming then conn:send("welcome") else conn:send("hello") end
end)

net.message:connect(function(conn, text, lane)
	print(conn.address, "lane", lane, ":", text)
	if not conn.is_incoming then conn:close("done") end
end)

net.disconnected:connect(function(conn, reason, code)
	print("disconnected:", reason, code)
end)

local client = net:connect("127.0.0.1:" .. port)
```

## `net` API

| Method / Property / Signal | Description |
| --- | --- |
| `net:listen(port)` | Listens on a UDP port (`0` = ephemeral port `>= 49152`). Returns port, or `0` if busy. One listen port at a time: listening again closes the first, as `stop_listening` does. `0` also while a [replication](replication.md) session hosts, which has the port. |
| `net:stop_listening()` | Stops listening and drops accepted connections immediately (`disconnected` fires for each; the other side finds out by its timeout). Leaves the port of a replication session alone. |
| `net.listening_port`, `net.is_active` | Active listen port and library availability flag. |
| `net:connect(address)` | Connects to `ip:port` or `"[::1]:port"` (hostnames resolve synchronously). Returns a `NetConnection` or `nil`. Times out after 10 s. |
| `net:simulate(lag_ms, loss)` | Adds outbound latency (ms) and packet drop fraction (`0`–`1`) process-wide (`0, 0` disables). |
| `connection_requested(conn, address)` | Server-only. Accepted automatically unless a handler calls `conn:refuse()`. |
| `connected(conn)` | Handshake completed on either side. |
| `message(conn, text, lane)` | UTF-8 text message arrived on `lane`. |
| `disconnected(conn, reason, code)` | Peer closed, refused (`1001`), or timed out (not fired for local `close()` calls). |

Connections owned by [Replication](replication.md) do not emit `net` signals.

## `NetConnection` API

| Member | Description |
| --- | --- |
| `address`, `is_incoming`, `state` | Peer address, direction, and state (`connecting`, `connected`, `closed`). |
| `ping`, `quality`, `bytes_out`, `bytes_in` | Latency in ms (`-1` until known), connection quality (`0`–`1`), and throughput (bytes/s). |
| `send(text, reliable?, lane?)` | Queues a UTF-8 message (`reliable = true`, `lane = 0` by default). Returns `false` if queueing fails. |
| `configure_lanes(count)` | Creates `count` independent ordered lanes (call on both sides before sending). |
| `close(reason?, linger?)` | Closes the connection (`linger = true` flushes queued messages first; app codes start at `1000`). |
| `refuse()` | Rejects an incoming connection inside `connection_requested`. |

**Clean disconnect note:** The close packet is unreliable; if lost, an idle peer waits for keep-alive timeout (10+ s). Send a reliable `"bye"` message before calling `close(reason, true)` when immediate notification matters.

## Limits

- Luau `net` messages are UTF-8 text only (e.g., JSON); raw binary payloads require C\#.
- No built-in P2P/NAT punch-through, Steam Datagram Relay transport, or lobby/server browser—build those over messages or use IP/port hosting.
