--!strict
-- Replication as scripts see it: a script hosts, another joins (two programs of one process, over the loopback interface), the server's marked entities appear in the client's world, and the signals say so.
-- Only in hosts that have the network library (the runtime does; the scripting tests' host does not).
local test = require("@engine/test")

if ReplicationSystem == nil or NetSystem == nil or not NetSystem.is_installed() then
	return
end

local function program()
	local world = World.new()
	local net = NetSystem.create()
	local replication = ReplicationSystem.create(world, net)
	return { world = world, net = net, replication = replication }
end

-- Stepped with the time that really passes: what the sessions time (a port that stays open for the goodbyes, the ticks) goes by the same clock as the network.
local function pump(programs: { any }, done: () -> boolean)
	local start = os.clock()
	local last = start
	while not done() and os.clock() - start < 5 do
		local now = os.clock()
		for _, p in programs do
			p.net:update()
			p.replication:update(now - last)
		end
		last = now
	end
	return done()
end

test.describe("replication", function()
	test.it("is a service of its own that is idle until it hosts or joins", function()
		local p = program()
		test.expect(p.replication.is_server).toBe(false)
		test.expect(p.replication.is_client).toBe(false)
		test.expect(#p.replication.connections).toBe(0)
		test.expect(p.replication.tick_rate).toBe(30)
		test.expect(math.abs(p.replication.interpolation_delay - 0.1) < 1e-6).toBe(true)
		test.expect(p.replication:join("not an address")).toBe(false)
		p.replication:leave()
	end)

	test.it("has a port while it hosts, takes the input of the ticks, and replays nothing when idle", function()
		local p = program()
		test.expect(p.replication.port).toBe(0)
		local port = p.replication:host(0)
		test.expect(p.replication.port).toBe(port)
		test.expect(p.replication.is_replaying).toBe(false)
		p.replication:on_input(function()
			return { move = Vector3(1, 0, 0), jump = true, weapon = "hook" }
		end)
		p.replication:leave()
		test.expect(p.replication.port).toBe(0)
		test.expect(game.host_port()).toBe(nil)
		test.expect(game.join_address()).toBe(nil)
	end)

	test.it("shows an entity the server marks in the client's world, and says so with signals", function()
		local server = program()
		local client = program()
		local port = server.replication:host(0)
		test.expect(port > 0).toBe(true)
		test.expect(server.replication.is_server).toBe(true)
		test.expect(server.replication:host(0)).toBe(0) -- one session at a time

		local joined: { any } = {}
		server.replication.joined:connect(function(peer)
			table.insert(joined, peer.number)
		end)
		local joined_client = false
		client.replication.joined:connect(function(peer)
			joined_client = true
		end)
		test.expect(client.replication:join("127.0.0.1:" .. tostring(port))).toBe(true)
		test.expect(client.replication.is_client).toBe(true)
		test.expect(pump({ server, client }, function()
			return #server.replication.connections == 1 and #client.replication.connections == 1
		end)).toBe(true)
		test.expect(joined).toEqual({ 1 })
		test.expect(joined_client).toBe(true)
		test.expect(client.replication.local_number).toBe(1)

		local Score = server.world:component("Score", { points = "i32" })
		client.world:component("Score", { points = "i32" })
		local Replicated = server.world:component("Replicated")
		local Transform = server.world:component("Transform")

		local spawned = {}
		client.replication.spawned:connect(function(entity)
			table.insert(spawned, entity)
		end)
		local despawned = {}
		client.replication.despawned:connect(function(entity)
			table.insert(despawned, entity)
		end)

		local coin = server.world:create_entity("Coin")
		server.world:set(coin, Transform, { Position = Vector3(1, 2, 3), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
		server.world:set(coin, Score, { points = 5 })
		server.world:set(coin, Replicated, {})
		local net_id = server.world:get(coin, Replicated).NetId
		test.expect(net_id > 0).toBe(true)

		local ClientScore = client.world:component("Score")
		local function copy()
			return client.world:find_child(nil, "Coin")
		end
		test.expect(pump({ server, client }, function()
			local c = copy()
			return c ~= nil and client.world:has(c, ClientScore) and client.world:has(c, client.world:component("Transform"))
		end)).toBe(true)
		local c = copy() :: number
		test.expect(client.world:get(c, ClientScore).points).toBe(5)
		test.expect(client.world:get(c, client.world:component("Transform")).Position).toBe(Vector3(1, 2, 3))
		test.expect(client.world:get(c, client.world:component("Replicated")).NetId).toBe(net_id)
		test.expect(#spawned).toBe(1)

		-- A change goes over; a despawn removes the copy.
		server.world:set(coin, Score, { points = 9 })
		test.expect(pump({ server, client }, function()
			return client.world:get(c, ClientScore).points == 9
		end)).toBe(true)

		server.world:destroy(coin)
		test.expect(pump({ server, client }, function()
			return copy() == nil
		end)).toBe(true)
		test.expect(#despawned).toBe(1)

		local left_reason: string? = nil
		client.replication.left:connect(function(peer, reason)
			left_reason = reason
		end)
		local to_server = client.replication.connections[1].connection
		server.replication:leave()
		test.expect(server.replication.is_server).toBe(false)
		-- What the client saw while it waited, for a run where the goodbye does not come.
		local start = os.clock()
		local frames = 0
		local port_closed_after: number? = nil
		local told = pump({ server, client }, function()
			frames += 1
			if port_closed_after == nil and server.net.listening_port == 0 then
				port_closed_after = os.clock() - start
			end
			return left_reason ~= nil
		end)
		if not told then
			local function state_of(connection: any): string
				local ok, state = pcall(function()
					return tostring(connection.state)
				end)
				return if ok then state else "gone"
			end
			local seen = string.format(
				"no word after %.2f s, %d frames; the server's port closed after %s s; the connection is %s",
				os.clock() - start,
				frames,
				tostring(port_closed_after),
				state_of(to_server)
			)
			test.expect(seen).toBe("told")
		end
		test.expect(client.replication.is_client).toBe(false)
	end)

	local function session()
		local server = program()
		local client = program()
		local port = server.replication:host(0)
		client.replication:join("127.0.0.1:" .. tostring(port))
		test.expect(pump({ server, client }, function()
			return #server.replication.connections == 1 and #client.replication.connections == 1
		end)).toBe(true)
		return server, client
	end

	test.it("calls functions on the other side, with any values, and only the clients' calls that are open", function()
		local server, client = session()
		local asked: { any } = {}
		server.replication:on("ask", function(peer, ...)
			table.insert(asked, { peer.number, ... })
			server.replication:call_client(peer, "answer", "yes", 42)
			server.replication:call_all("news", { open = true, list = { 1, 2, 3 } }, Vector3(1, 2, 3), Quat.identity)
		end, { from_clients = true })
		local refused = 0
		server.replication:on("secret", function()
			refused += 1
		end)
		local answers: { any } = {}
		client.replication:on("answer", function(word, number)
			table.insert(answers, { word, number })
		end)
		local news: any = nil
		client.replication:on("news", function(state, at, turn)
			news = { state = state, at = at, turn = turn }
		end)

		client.replication:call_server("secret")
		client.replication:call_server("ask", "may I", true, buffer.fromstring("abc"))
		test.expect(pump({ server, client }, function()
			return #answers == 1 and news ~= nil
		end)).toBe(true)
		test.expect(refused).toBe(0)
		test.expect(asked[1][1]).toBe(1)
		test.expect(asked[1][2]).toBe("may I")
		test.expect(asked[1][3]).toBe(true)
		test.expect(buffer.tostring(asked[1][4])).toBe("abc")
		test.expect(answers[1]).toEqual({ "yes", 42 })
		test.expect(news.state).toEqual({ open = true, list = { 1, 2, 3 } })
		test.expect(news.at).toBe(Vector3(1, 2, 3))
		test.expect(news.turn).toBe(Quat.identity)

		-- Mistakes are errors where the call is made.
		local nested: any = {}
		for _ = 1, 9 do
			nested = { nested }
		end
		for _, bad in { nested, { 1, a = 2 }, function() end, { [2] = 1 }, string.rep("x", 70000) } :: { any } do
			test.expect((pcall(function()
				client.replication:call_server("ask", bad)
			end))).toBe(false)
		end
		test.expect((pcall(function()
			client.replication:call_all("news")
		end))).toBe(false)
		test.expect((pcall(function()
			server.replication:on("x", function() end, { nonsense = true })
		end))).toBe(false)
		client.replication:leave()
		server.replication:leave()
	end)

	test.it("lets the owner of an entity move it, under the server's judgement", function()
		local server, client = session()
		local Replicated = server.world:component("Replicated")
		local Transform = server.world:component("Transform")
		local player = server.world:create_entity("Player")
		server.world:set(player, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
		server.world:set(player, Replicated, {})
		server.replication:set_owner(player, server.replication.connections[1])
		test.expect(server.world:get(player, Replicated).Owner).toBe(1)
		local net_id = server.replication:net_id_of(player)
		test.expect(server.replication:entity_of_net_id(net_id)).toBe(player)
		test.expect(server.replication.owner_components).toEqual({ "Transform" })

		local ClientTransform = client.world:component("Transform")
		local ClientReplicated = client.world:component("Replicated")
		local function copy()
			return client.replication:entity_of_net_id(net_id)
		end
		test.expect(pump({ server, client }, function()
			local c = copy()
			return c ~= nil and client.world:has(c, ClientTransform) and client.world:get(c, ClientReplicated).Owner == 1
		end)).toBe(true)
		local c = copy() :: number

		-- The owner is called by the entity; a call for all but it reaches nobody here.
		local heard: { string } = {}
		for _, name in { "mine", "others", "all" } do
			client.replication:on(name, function()
				table.insert(heard, name)
			end)
		end
		server.replication:call_owner(player, "mine")
		server.replication:call_all_except(server.replication.connections[1], "others")
		server.replication:call_all_except_unreliable(server.replication.connections[1], "others")
		server.replication:call_owner_unreliable(player, "all")
		server.replication:call_client_unreliable(server.replication.connections[1], "all")
		server.replication:call_all("all")
		test.expect(pump({ server, client }, function()
			return table.find(heard, "mine") ~= nil and table.find(heard, "all") ~= nil
		end)).toBe(true)
		test.expect(table.find(heard, "others")).toBe(nil)
		local from_client = 0
		server.replication:on("ping", function()
			from_client += 1
		end, { from_clients = true })
		client.replication:call_server_unreliable("ping")
		client.replication:call_server("ping")
		client.replication:set_focus(Vector3(1, 0, 0))
		test.expect(pump({ server, client }, function()
			return from_client >= 1
		end)).toBe(true)

		local judged = 0
		server.replication:on_owner_change(function(peer, entity, component, values)
			judged += 1
			return component == "Transform" and values.Position.x < 100
		end)
		client.world:set(c, ClientTransform, { Position = Vector3(4, 0, 0) })
		test.expect(pump({ server, client }, function()
			return server.world:get(player, Transform).Position.x == 4
		end)).toBe(true)
		client.world:set(c, ClientTransform, { Position = Vector3(400, 0, 0) })
		test.expect(pump({ server, client }, function()
			return client.world:get(c, ClientTransform).Position.x == 4
		end)).toBe(true)
		test.expect(server.world:get(player, Transform).Position.x).toBe(4)
		test.expect(judged >= 2).toBe(true)

		server.replication:set_owner(player, 0)
		test.expect(server.world:get(player, Replicated).Owner).toBe(0)
		client.replication:leave()
		server.replication:leave()
	end)
end)
