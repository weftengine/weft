--!nonstrict
-- The score and the chat, as an RmlUi document made from text.
local hud = {}

local document = ui:load_document_text([[
<!DOCTYPE html>
<head>
  <style>
    body { background-color: transparent; pointer-events: none; }
    #score { position: absolute; top: 12dp; left: 0; width: 100%; text-align: center; font-size: 28dp; font-weight: bold; color: #fff; }
    #chat { position: absolute; left: 12dp; bottom: 48dp; width: 340dp; font-size: 14dp; color: #fff; }
    #say { position: absolute; left: 12dp; bottom: 12dp; width: 340dp; pointer-events: auto; }
    #status { position: absolute; right: 12dp; bottom: 12dp; font-size: 14dp; color: #ddd; }
  </style>
</head>
<body>
  <div id="score">Red 0 - 0 Blue</div>
  <div id="chat"></div>
  <input id="say" type="text" maxlength="80" placeholder="Enter a message (1 to 4 send a short one)"/>
  <div id="status">connecting...</div>
</body>

]])
document:show()

local lines = {}
local shown = ""

-- Replaces what is in an element with text, which is never read as markup.
local function write(element, text)
	element.inner_html = ""
	element:append(element:create_text(text))
end

function hud.score(red, blue)
	local text = `Red {math.floor(red)} - {math.floor(blue)} Blue`
	if text ~= shown then
		shown = text
		write(document:by_id("score"), text)
	end
end

-- Text a player typed: it is shown as text, never read as markup.
function hud.chat(line)
	table.insert(lines, line)
	if #lines > 6 then
		table.remove(lines, 1)
	end
	local box = document:by_id("chat")
	box.inner_html = ""
	for _, each in lines do
		local row = box:create_element("div")
		write(row, each)
		box:append(row)
	end
end

function hud.status(text)
	write(document:by_id("status"), text)
end

function hud.on_say(send)
	local input = document:by_id("say")
	input:listen("change", function(event)
		if event:has("linebreak") and event:get_number("linebreak") ~= 0 then
			local text = input:get_attribute("value") or ""
			if text ~= "" then
				send(text)
				input:set_attribute("value", "")
			end
			input:blur()
		end
	end)
end

return hud
