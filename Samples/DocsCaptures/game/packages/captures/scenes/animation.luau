--!strict
-- Five copies of a skinned beam playing the same clip at speeds from 0.5 to 2.5 times. The clip is 2 s long, so every copy is where it started after 4 s.
local stage = require("../stage")
local ModelRenderer = world:component("ModelRenderer")

stage.set(Vector3(0, 3.0, 12.5), Vector3(0, 1.4, 0), 44)
local wave = models:load("res://models/wave.glb")
local colors = { "orange", "blue", "green", "white", "orange" }
local speeds = { 0.5, 1, 1.5, 2, 2.5 }
for i = -2, 2 do
	local e = stage.place("wave " .. i, Vector3(i * 3.0, 0, 0))
	world:set(e, ModelRenderer, { Model = wave, Material = materials:load("res://materials/" .. colors[i + 3] .. ".wmat") })
	animation:play(e, "wave", true, speeds[i + 3])
end
return true
