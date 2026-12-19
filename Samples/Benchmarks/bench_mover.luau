--!strict
-- The behaviour of behaviours.luau: moves its entity along x. The top level only defines the table: the editor reads it without a world.

return {
	properties = { speed = 1 },
	on_update = function(self: any, dt: number)
		local Transform = world:component("Transform")
		local transform = world:get(self.entity, Transform)
		world:set(self.entity, Transform, { Position = transform.Position + Vector3(self.speed * dt, 0, 0) })
	end,
}
