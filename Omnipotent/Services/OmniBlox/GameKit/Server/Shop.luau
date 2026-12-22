-- OmniKit · Shop
-- Game passes (permanent perks) and developer products (repeatable purchases). Every product has a
-- "grant" such as "currency:500", "currency:Gems:50", "multiplier:2", "speed:24", "item:GravityCoil",
-- "skipstage" or "flag:vip"; handlers for each kind are registered here, by the template or by the game
-- (Shop.RegisterGrant). A handler that cannot deliver returns false, and the purchase is then not confirmed.
-- Receipts are recorded in the player's profile and saved before a purchase is confirmed, so nothing is
-- granted twice or lost.
-- In a playtest build (Config.Playtest) nothing is ever charged: buying grants the product at once.

local HttpService = game:GetService("HttpService")
local MarketplaceService = game:GetService("MarketplaceService")
local Players = game:GetService("Players")
local ReplicatedStorage = game:GetService("ReplicatedStorage")
local ServerStorage = game:GetService("ServerStorage")

local Config = require(script.Parent.Config)
local Data = require(script.Parent.Data)
local Currency = require(script.Parent.Currency)
local Analytics = require(script.Parent.Analytics)
local Effects = require(script.Parent.Effects)
local Kit = ReplicatedStorage:WaitForChild("OmniKit")
local Net = require(Kit:WaitForChild("Net"))
local Util = require(Kit:WaitForChild("Util"))

local Shop = {}

local playtest = Config.Playtest ~= nil
local grants: { [string]: (any, string, any) -> ...any } = {}
local available: { [string]: ((any, string, any) -> boolean)? } = {}
-- Passes bought in this server: Roblox's ownership answer is cached per server and can still say no.
local boughtHere: { [number]: { [string]: boolean } } = {}
local promptReady = Util.Debouncer(1)
local byKey: { [string]: any } = {}
local byPassId: { [number]: any } = {}
local byProductId: { [number]: any } = {}

for _, product in ipairs(Config.Products or {}) do
	byKey[product.Key] = product
	if (product.Id or 0) > 0 then
		if product.Kind == "GamePass" then
			byPassId[product.Id] = product
		else
			byProductId[product.Id] = product
		end
	end
end

-- Fired (player, product) after any purchase is granted (games use it for celebrations or quest steps).
Shop.Purchased = Util.Signal()

function Shop.Product(key: string): any
	return byKey[key]
end

function Shop.Products(): { any }
	return Config.Products or {}
end

-- handler returns false when it could not deliver. canBuy (optional) says whether the player may buy it now
-- (a skip-stage on the last stage cannot do anything); the shop does not prompt when it says no.
function Shop.RegisterGrant(kind: string, handler: (player: any, argument: string, product: any) -> ...any, canBuy: ((player: any, argument: string, product: any) -> boolean)?)
	grants[kind] = handler
	available[kind] = canBuy
end

function Shop.HasGrant(kind: string): boolean
	return grants[kind] ~= nil
end

function Shop.Owns(player: any, key: string): boolean
	local profile = Data.Get(player)
	return profile ~= nil and profile.Owned[key] == true
end

local function notify(player: any, text: string, kind: string?)
	Effects.Toast(player, text, kind)
end
Shop.Notify = notify

local function applyGrant(player: any, product: any): boolean
	local grant = product.Grant or ""
	local kind, argument = string.match(grant, "^([%w_]+):?(.*)$")
	local handler = if kind then grants[kind] else nil
	if not handler then
		warn("[OmniKit] no handler for grant", grant)
		return false
	end
	local ok, result = pcall(handler, player, argument or "", product)
	if not ok then
		warn("[OmniKit] grant failed", grant, result)
		return false
	end
	if result == false then
		warn("[OmniKit] grant could not be delivered", grant)
		return false
	end
	return true
end

-- Whether the product can do anything for the player right now (its grant's canBuy check).
local function canBuy(player: any, product: any): boolean
	local kind, argument = string.match(product.Grant or "", "^([%w_]+):?(.*)$")
	local check = if kind then available[kind] else nil
	if not check then
		return true
	end
	local ok, result = pcall(check, player, argument or "", product)
	return not ok or result ~= false
end

-- Built-in grants. Templates and games add their own (e.g. the obby's "skipstage").
-- "currency:500" gives the main currency; "currency:Gems:50" gives 50 of the extra currency Gems.
Shop.RegisterGrant("currency", function(player, argument)
	local name, amount = string.match(argument, "^([%a_][%w_]*):(%d+)$")
	if name then
		Currency.Add(player, tonumber(amount) or 0, "Purchase", false, name)
	else
		Currency.Add(player, tonumber(argument) or 0, "Purchase", false)
	end
end)

-- One multiplier source per product, so owning two multiplier passes stacks them.
Shop.RegisterGrant("multiplier", function(player, argument, product)
	Currency.SetMultiplier(player, "pass:" .. tostring(if product then product.Key else argument), tonumber(argument) or 2)
end)

Shop.RegisterGrant("flag", function(player, argument)
	local profile = Data.Get(player)
	if profile and argument ~= "" then
		profile.Owned[argument] = true
		Data.MarkDirty(player)
	end
end)

Shop.RegisterGrant("speed", function(player, argument)
	local speed = tonumber(argument) or 24
	if not Util.IsRealPlayer(player) then
		return
	end
	local function apply(character: Model)
		local humanoid = character:WaitForChild("Humanoid", 10)
		if humanoid and humanoid:IsA("Humanoid") then
			humanoid.WalkSpeed = math.max(humanoid.WalkSpeed, speed)
		end
	end
	if player.Character then
		task.spawn(apply, player.Character)
	end
	player.CharacterAdded:Connect(apply)
end)

-- "item:Name" gives a copy of ServerStorage.OmniItems.Name, now and on every respawn.
Shop.RegisterGrant("item", function(player, argument)
	if not Util.IsRealPlayer(player) then
		return
	end
	local items = ServerStorage:FindFirstChild("OmniItems")
	local item = items and items:FindFirstChild(argument)
	if not item then
		warn("[OmniKit] missing item", argument)
		return false
	end
	item:Clone().Parent = player:WaitForChild("Backpack")
	item:Clone().Parent = player:WaitForChild("StarterGear")
end)

local function boughtInThisServer(player: any, key: string): boolean
	local bought = boughtHere[player.UserId]
	return bought ~= nil and bought[key] == true
end

-- Pass perks re-apply on every join. Ownership is checked with Roblox each time (a refunded or revoked pass
-- loses its perk); the profile's cached answer is used only when Roblox cannot be asked.
local function applyOwnedPasses(player: any)
	local owned: { [string]: boolean } = {}
	local revoked = {}
	for _, product in ipairs(Config.Products or {}) do
		if product.Kind == "GamePass" then
			local cached = Shop.Owns(player, product.Key)
			local owns = cached
			if not playtest and (product.Id or 0) > 0 and Util.IsRealPlayer(player) then
				local ok, result = pcall(function()
					return MarketplaceService:UserOwnsGamePassAsync(player.UserId, product.Id)
				end)
				if ok and (result == true or not boughtInThisServer(player, product.Key)) then
					owns = result == true
				end
			end
			if owns then
				owned[product.Key] = true
				local profile = Data.Get(player)
				if profile and not cached then
					profile.Owned[product.Key] = true
					Data.MarkDirty(player)
				end
				applyGrant(player, product)
			elseif cached then
				table.insert(revoked, product)
			end
		end
	end
	local profile = Data.Get(player)
	if not profile or #revoked == 0 then
		return
	end
	-- Whether something else the player has, or may have bought, still gives this Owned entry.
	local function stillHeld(name: string): boolean
		for _, product in ipairs(Config.Products or {}) do
			local grantsIt = product.Grant == "flag:" .. name
			if product.Kind ~= "GamePass" then
				if grantsIt then
					return true
				end
			elseif (grantsIt or product.Key == name) and (owned[product.Key] or boughtInThisServer(player, product.Key)) then
				return true
			end
		end
		return false
	end
	-- Only now that every pass is checked: a pass and its "flag:NAME" perk go together, in any product order.
	for _, product in ipairs(revoked) do
		local flag = string.match(product.Grant or "", "^flag:(.+)$")
		local names = { product.Key }
		if flag then
			table.insert(names, flag)
		end
		for _, name in ipairs(names) do
			if not stillHeld(name) then
				profile.Owned[name] = nil
			end
		end
	end
	Data.MarkDirty(player)
end

-- Grants a developer product once per purchase id. Exposed for tests (fake players, fake receipts).
function Shop.GrantPurchase(player: any, product: any, purchaseId: string): boolean
	local profile = Data.Get(player)
	if not profile then
		return false
	end
	if profile.Receipts[purchaseId] then
		return true
	end
	if not applyGrant(player, product) then
		return false
	end
	profile.Receipts[purchaseId] = true
	table.insert(profile.ReceiptOrder, purchaseId)
	while #profile.ReceiptOrder > 100 do
		profile.Receipts[table.remove(profile.ReceiptOrder, 1)] = nil
	end
	Data.MarkDirty(player)
	Shop.Purchased:Fire(player, product)
	return true
end

-- Grants a game pass (tests and playtests call this; real passes come through Roblox).
function Shop.GrantPass(player: any, product: any): boolean
	local profile = Data.Get(player)
	if not profile then
		return false
	end
	if profile.Owned[product.Key] then
		return true
	end
	profile.Owned[product.Key] = true
	Data.MarkDirty(player)
	local ok = applyGrant(player, product)
	if ok then
		Shop.Purchased:Fire(player, product)
	end
	return ok
end

local function processReceipt(receipt)
	local player = Players:GetPlayerByUserId(receipt.PlayerId)
	-- A profile that could not be read is never saved, so a grant into it would be lost: Roblox retries later.
	if not player or not Data.IsLoaded(player) or Data.LoadFailed(player) then
		return Enum.ProductPurchaseDecision.NotProcessedYet
	end
	local product = byProductId[receipt.ProductId]
	if not product then
		warn("[OmniKit] receipt for an unknown product", receipt.ProductId)
		return Enum.ProductPurchaseDecision.NotProcessedYet
	end
	if not Shop.GrantPurchase(player, product, tostring(receipt.PurchaseId)) then
		return Enum.ProductPurchaseDecision.NotProcessedYet
	end
	-- Confirmed only once the receipt is saved; until then Roblox retries it and the recorded receipt stops a
	-- second grant.
	if not Data.IsMemoryOnly() and not Data.Save(player, false) then
		return Enum.ProductPurchaseDecision.NotProcessedYet
	end
	Analytics.Event("purchase", player, { key = product.Key, kind = "product", robux = receipt.CurrencySpent })
	Analytics.Custom(player, "Purchase_" .. product.Key, receipt.CurrencySpent)
	notify(player, "Thanks for buying " .. product.Name .. "!", "purchase")
	Effects.Reward(player, nil, "✨ " .. product.Name, Color3.fromRGB(120, 255, 140))
	return Enum.ProductPurchaseDecision.PurchaseGranted
end

-- A playtest purchase: granted at once and reported as a test (no Robux), so the owner can try every
-- product without spending anything.
local function testPurchase(player: any, product: any)
	Analytics.Event("shop_prompt", player, { key = product.Key })
	local isPass = product.Kind == "GamePass"
	if isPass then
		if Shop.Owns(player, product.Key) then
			notify(player, "You already own " .. product.Name .. ".", "info")
			return
		end
		if not Shop.GrantPass(player, product) then
			notify(player, "The test purchase of " .. product.Name .. " did not work (see the output).", "error")
			return
		end
	elseif not Shop.GrantPurchase(player, product, "playtest-" .. HttpService:GenerateGUID(false)) then
		notify(player, "The test purchase of " .. product.Name .. " did not work (see the output).", "error")
		return
	end
	Data.SaveSoon(player)
	Analytics.Event("purchase", player, { key = product.Key, kind = if isPass then "pass" else "product", robux = 0, test = true })
	notify(player, "Test purchase: " .. product.Name .. " (free in playtests)", "purchase")
	Effects.Reward(player, nil, "✨ " .. product.Name, Color3.fromRGB(120, 255, 140))
end

function Shop.Prompt(player: any, key: string)
	local product = byKey[key]
	if not product or not Util.IsRealPlayer(player) then
		return
	end
	if playtest then
		testPurchase(player, product)
		return
	end
	if (product.Id or 0) <= 0 then
		notify(player, product.Name .. " is coming soon!", "info")
		return
	end
	if Data.LoadFailed(player) then
		notify(player, "Your progress could not be loaded, so the shop is closed until you rejoin.", "error")
		return
	end
	if product.Kind ~= "GamePass" and not canBuy(player, product) then
		notify(player, product.Name .. " cannot do anything for you right now.", "info")
		return
	end
	Analytics.Event("shop_prompt", player, { key = key })
	if product.Kind == "GamePass" then
		if Shop.Owns(player, key) then
			notify(player, "You already own " .. product.Name .. ".", "info")
			return
		end
		MarketplaceService:PromptGamePassPurchase(player, product.Id)
	else
		MarketplaceService:PromptProductPurchase(player, product.Id)
	end
end

function Shop.Start()
	MarketplaceService.ProcessReceipt = processReceipt

	MarketplaceService.PromptGamePassPurchaseFinished:Connect(function(player, passId, purchased)
		local product = byPassId[passId]
		if not purchased or not product then
			return
		end
		boughtHere[player.UserId] = boughtHere[player.UserId] or {}
		boughtHere[player.UserId][product.Key] = true
		Shop.GrantPass(player, product)
		Analytics.Event("purchase", player, { key = product.Key, kind = "pass", robux = product.Price })
		Analytics.Custom(player, "Purchase_" .. product.Key, product.Price)
		notify(player, "You now own " .. product.Name .. "!", "purchase")
		Effects.Reward(player, nil, "✨ " .. product.Name, Color3.fromRGB(120, 255, 140))
	end)

	Data.Loaded:Connect(function(player)
		applyOwnedPasses(player)
	end)

	Net.Event("ShopPrompt").OnServerEvent:Connect(function(player, key)
		if type(key) == "string" and promptReady(player.UserId) then
			Shop.Prompt(player, key)
		end
	end)

	Net.Function("ShopState").OnServerInvoke = function(player)
		local profile = Data.Get(player)
		local owned = {}
		if profile then
			for key in pairs(profile.Owned) do
				table.insert(owned, key)
			end
		end
		return { owned = owned }
	end
end

return Shop
