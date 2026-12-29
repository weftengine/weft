--!nonstrict
-- Modal menu navigation as scripts see it (`show_modal` and `ui.wants_navigation`).
local test = require("@engine/test")

-- Only in hosts that have the UI library (the runtime does; the scripting tests' host does not).
if ui == nil then
	return
end

test.describe("modal menus", function()
	test.it("tracks wants_navigation while a modal document is open", function()
		local doc = ui:load_document_text("<!DOCTYPE html><body><button id='first'>First</button></body>")
		assert(doc ~= nil)
		doc:show_modal()
		test.expect(ui.wants_navigation).toBe(true)

		ui:update(0.016)
		test.expect(ui.wants_navigation).toBe(true)

		doc:hide()
		test.expect(ui.wants_navigation).toBe(true) -- stays true for the rest of the frame

		ui:update(0.016)
		test.expect(ui.wants_navigation).toBe(false)

		doc:close()
		ui:update(0.016)
	end)
end)
