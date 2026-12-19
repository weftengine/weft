--!strict
-- A behaviour: the logic of one entity. It turns the entity about the up axis and counts the turns it has made.
-- Any entity can have it (world:add_behaviour, or the editor's Add component > Behaviour); each gets its own copy of the properties and of the fields set on `self`.

local Spinner = {}

Spinner.properties = {
	speed = { type = "number", default = 90, min = 0, max = 720 }, -- degrees per second
}

function Spinner.on_start(self)
	self.turns = 0
	self.angle = 0
end

function Spinner.on_update(self, dt: number)
	local Transform = world:component("Transform")
	local turn = self.speed * dt
	world:set(self.entity, Transform, { Rotation = Quat.axisAngle(Vector3(0, 1, 0), math.rad(turn)) * world:get(self.entity, Transform).Rotation })

	self.angle += turn
	if self.angle >= 360 then
		self.angle -= 360
		self.turns += 1
	end
end

return Spinner
