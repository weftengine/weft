--!strict
-- A sample to practise the debugger on: a bakery fills one order every half second, over and over.
-- Start it with the debugger (see README.md), set a breakpoint on the line marked below, and look at `order`, `total` and `prices`.
local ledger = require("./ledger")

local prices: { [string]: number } = { bread = 2.5, cake = 12, cookie = 0.75 }

local function price_of(order: ledger.Order): number
	local unit = prices[order.item]
	local subtotal = unit * order.count
	local discount = if order.count >= 10 then 0.1 else 0 -- ten or more get a tenth off
	return subtotal * (1 - discount)
end

task.spawn(function()
	local revenue = 0
	local served = 0
	while true do
		for _, order in ledger.orders do
			local total = price_of(order)
			revenue += total -- a good line for a breakpoint: `order` and `total` are in scope
			served += 1
			print(`{order.customer} gets {order.count} {order.item} for {total}`)
			task.wait(0.5)
		end
		print(`{served} orders served, {revenue} taken`)
	end
end)
