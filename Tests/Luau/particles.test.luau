--!strict
-- The ParticleEmitter component as scripts use it: set from a script, read back, zero for what a script leaves out.
-- The effects global (play, restart, stop, is_playing) needs a running game: Weft.Host.Tests plays an effect from a script.
local test = require("@engine/test")

-- Only in hosts that have the rendering components (the runtime does; the scripting tests' host does not).
local function hasParticleEmitter(): boolean
	return (pcall(function()
		test.world():component("ParticleEmitter")
	end))
end

test.describe("the ParticleEmitter component", function()
	test.it("holds what a script sets, and zero for what it leaves out", function()
		if not hasParticleEmitter() then
			return
		end
		local world = test.world()
		local ParticleEmitter = world:component("ParticleEmitter")
		local torch = world:create_entity("torch")
		world:set(torch, ParticleEmitter, { Paused = true, DestroyWhenDone = true, SpawnScale = 0.5, Seed = 7 })
		local value = world:get(torch, ParticleEmitter)
		test.expect(value.Effect).toBe(0) -- no effect: nothing plays
		test.expect(value.Paused).toBe(true)
		test.expect(value.DestroyWhenDone).toBe(true)
		test.expect(value.SpawnScale).toBe(0.5)
		test.expect(value.Seed).toBe(7)
	end)
end)
