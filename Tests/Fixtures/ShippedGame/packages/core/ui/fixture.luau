--!nonstrict
-- The fixture document's script: a function its onclick calls, and a mark that the document's scripts ran (CI checks it).
function clicked(event)
	print("fixture document clicked", event.type)
end

document:on_post("pong", function(payload)
	if payload and payload.ok == true then
		assert(fs.write_text("user://js.txt", "js ran"))
	end
end)
document:post("ping", { ok = true })

assert(fs.write_text("user://document.txt", "document ran"))
