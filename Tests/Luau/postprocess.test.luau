--!strict
-- The PostProcess component as scripts use it: exposure and tone mapping fields set from a script, read back, and zero for what a script leaves out.
local test = require("@engine/test")

-- Only in hosts that have the rendering components (the runtime does; the scripting tests' host does not).
local function hasPostProcess(): boolean
	return (pcall(function()
		test.world():component("PostProcess")
	end))
end

test.describe("the PostProcess component", function()
	test.it("holds the exposure and the tone mapper a script sets, as numbers", function()
		if not hasPostProcess() then
			return
		end
		local world = test.world()
		local PostProcess = world:component("PostProcess")
		local post = world:create_entity("post")
		world:set(post, PostProcess, {
			ExposureMode = 1, -- 0 auto, 1 fixed, 2 camera
			Ev100 = 14,
			ExposureCompensation = -1.5,
			Tonemapper = 1, -- 0 gt7, 1 pbr_neutral
			MinEv100 = -3,
		})
		local value = world:get(post, PostProcess)
		test.expect(value.ExposureMode).toBe(1)
		test.expect(value.Ev100).toBe(14)
		test.expect(value.ExposureCompensation).toBe(-1.5)
		test.expect(value.Tonemapper).toBe(1)
		test.expect(value.MinEv100).toBe(-3)
		test.expect(value.Aperture).toBe(0) -- left out: 0, which the camera mode reads as f/8
	end)

	test.it("is automatic exposure and GT7 when a script says nothing about them", function()
		if not hasPostProcess() then
			return
		end
		local world = test.world()
		local PostProcess = world:component("PostProcess")
		local post = world:create_entity("post")
		world:set(post, PostProcess, { Bloom = true })
		local value = world:get(post, PostProcess)
		test.expect(value.Bloom).toBe(true)
		test.expect(value.ExposureMode).toBe(0)
		test.expect(value.Tonemapper).toBe(0)
		test.expect(value.ExposureCompensation).toBe(0)
	end)
end)
