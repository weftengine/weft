--!strict
-- The orders the bakery fills.
export type Order = { customer: string, item: string, count: number }

local ledger = {}

ledger.orders = {
	{ customer = "Ada", item = "bread", count = 4 },
	{ customer = "Grace", item = "cake", count = 1 },
	{ customer = "Linus", item = "cookie", count = 12 },
	{ customer = "Margaret", item = "bread", count = 10 },
} :: { Order }

return ledger
