--!strict
-- What the picture shows, chosen by a script (debug_draw.set_view and the switches next to it). Here there is nothing to draw into, so a choice changes nothing; the runtime's and the rendering tests look at pictures.
local test = require("@engine/test")

-- Only in hosts that have the renderer's libraries (the runtime does; the scripting tests' host does not).
if debug_draw == nil then
	return
end

test.describe("the views", function()
	test.it("are all listed, and set_view takes each", function()
		local views = debug_draw.views()
		test.expect(#views > 20).toBe(true)
		test.expect(views[1]).toBe("final")
		for _, name in views do
			debug_draw.set_view(name)
		end

		debug_draw.set_view("final")
		test.expect(debug_draw.get_view()).toBe("final")
	end)

	test.it("says which there are when there is none by a name", function()
		local ok, message = pcall(debug_draw.set_view, "wirefame")
		test.expect(ok).toBe(false)
		test.expect(string.find(tostring(message), "wirefame", 1, true) ~= nil).toBe(true)
		test.expect(string.find(tostring(message), "shaded_wireframe", 1, true) ~= nil).toBe(true)
	end)

	test.it("have the bounds and the held culling as switches", function()
		debug_draw.show_bounds(true)
		debug_draw.freeze_culling(true)
		debug_draw.show_bounds(false)
		debug_draw.freeze_culling(false)
	end)
end)
