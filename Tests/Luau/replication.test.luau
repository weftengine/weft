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

local function pump(programs: { any }, done: () -> boolean)
	local start = os.clock()
	while not done() and os.clock() - start < 5 do
		for _, p in programs do
			p.net:update()
			p.replication:update(1 / 60)
		end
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
		server.replication:leave()
		test.expect(server.replication.is_server).toBe(false)
		test.expect(pump({ server, client }, function()
			return left_reason ~= nil
		end)).toBe(true)
		test.expect(client.replication.is_client).toBe(false)
	end)
end)
