--!nonstrict
-- A player's capsule. on_net_tick is the whole of its movement: the server runs it with the owner's input, and the owner runs it at once as prediction. So everything it depends on is in the entity's
-- replicated components: the Transform and the `vy` property, written with world:set.
local field = require("./field")

local GRAVITY = 18
local JUMP = 6

local Player = {}

Player.properties = {
	speed = 7,
	team = { type = "number", default = 1, replicated = true },
	vy = { type = "number", default = 0, replicated = true },
}

function Player.on_net_tick(self, input, dt)
	local Transform = world:component("Transform")
	local transform = world:get(self.entity, Transform)
	local position = transform.Position

	local move = input.move or Vector3(0, 0, 0)
	if vector.magnitude(move) > 1 then
		move = vector.normalize(move) -- never trust what a client sends
	end

	local vy = self.vy
	if input.jump and position.y <= field.ground + 0.01 then
		vy = JUMP
	end
	vy -= GRAVITY * dt

	local x = math.clamp(position.x + move.x * self.speed * dt, -field.half_length, field.half_length)
	local z = math.clamp(position.z + move.z * self.speed * dt, -field.half_width, field.half_width)
	local y = position.y + vy * dt
	if y <= field.ground then
		y, vy = field.ground, 0
	end

	transform.Position = Vector3(x, y, z)
	world:set(self.entity, Transform, transform)
	world:set(self.entity, world:component("ArenaPlayer"), { vy = vy })
end

return Player
