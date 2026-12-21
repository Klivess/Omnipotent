-- OmniKit · Data
-- Saves each player's progress in a DataStore with a session lock: a server claims a profile when the
-- player joins and releases it when they leave, and a joining server waits briefly for another server
-- to let go, so hopping between servers never loses progress. A profile that could not be read is
-- never written back (no wiping saves on a DataStore outage).
--
-- Engine tests (Config.Testing) and Studio playtests keep profiles in memory only. Tests give every case
-- its own fresh stand-in player and drop its profile afterwards (Data.Forget), so no test sees another's data.

local DataStoreService = game:GetService("DataStoreService")
local Players = game:GetService("Players")
local RunService = game:GetService("RunService")

local Config = require(script.Parent.Config)
local Util = require(game:GetService("ReplicatedStorage"):WaitForChild("OmniKit"):WaitForChild("Util"))

local Data = {}

-- A playtest build (Config.Playtest) never touches the real game's saves: it uses a store of its own,
-- or memory only where there are no DataStores (a place file opened in Studio). Decided here, at
-- require time, because modules that start before Data (the leaderboard) ask about it.
local playtest = Config.Playtest
local STORE_NAME = if playtest and type(playtest.DataStore) == "string" and playtest.DataStore ~= "" then playtest.DataStore else "OmniKit_v1"
local AUTOSAVE_SECONDS = 90
local LOCK_STALE_SECONDS = 180 -- a lock older than this belongs to a dead server
local LOCK_WAIT_SECONDS = 20

local profiles: { [number]: any } = {}
local loadFailed: { [number]: boolean } = {}
local dirtyAt: { [number]: number } = {}
local loading: { [number]: boolean } = {}
local saving: { [number]: boolean } = {}
local releasing: { [number]: boolean } = {}
local store: DataStore? = nil
local memoryOnly = Config.Testing == true or (playtest ~= nil and playtest.MemoryData == true)

Data.Loaded = Util.Signal()
Data.Changed = Util.Signal()

local function startingCurrencies(): { [string]: number }
	local wallet = {}
	for _, currency in ipairs(Config.Currencies or {}) do
		if type(currency) == "table" and type(currency.Name) == "string" then
			wallet[currency.Name] = tonumber(currency.Start) or 0
		end
	end
	return wallet
end

function Data.Defaults(): { [string]: any }
	return {
		Version = 2,
		Currency = Config.StartingCurrency or 0,
		Currencies = startingCurrencies(),
		Stage = 1,
		BestStage = 1,
		Completed = false,
		Owned = {},
		Receipts = {},
		ReceiptOrder = {},
		Upgrades = {},
		Stats = {},
		Counters = {},
		Zones = {},
		Rebirths = 0,
		Quest = { Index = 1, Progress = 0 },
		LastDaily = 0,
		DailyStreak = 0,
		Settings = {},
		FirstJoin = os.time(),
		Sessions = 0,
		SeenTips = false,
	}
end

local function reconcile(data, template)
	for key, value in pairs(template) do
		if data[key] == nil then
			data[key] = if type(value) == "table" then table.clone(value) else value
		elseif type(value) == "table" and type(data[key]) == "table" and next(value) ~= nil and #value == 0 then
			-- Fill new keys inside nested tables (a new currency added to an existing game, for instance).
			reconcile(data[key], value)
		end
	end
	return data
end

local function keyFor(userId: number): string
	return "u_" .. tostring(userId)
end

local function attempt(fn: () -> any, tries: number): (boolean, any)
	local lastError = nil
	for i = 1, tries do
		local ok, result = pcall(fn)
		if ok then
			return true, result
		end
		lastError = result
		task.wait(i * 1.5)
	end
	return false, lastError
end

-- Tests (and places where DataStores are unavailable) keep profiles in memory only.
function Data.UseMemory(enabled: boolean)
	memoryOnly = enabled
end

function Data.IsMemoryOnly(): boolean
	return memoryOnly
end

-- The DataStore profiles are saved in (the playtest's own one in a playtest build).
Data.StoreName = STORE_NAME

function Data.Get(player: any): any
	return profiles[player.UserId]
end

function Data.IsLoaded(player: any): boolean
	return profiles[player.UserId] ~= nil
end

-- True when the saved profile could not be read: the player plays on defaults that are never saved.
function Data.LoadFailed(player: any): boolean
	return loadFailed[player.UserId] == true
end

-- Mutate a profile and tell listeners (UI sync, leaderstats) it changed.
function Data.Update(player: any, mutator: (any) -> any): any
	local profile = profiles[player.UserId]
	if not profile then
		return nil
	end
	local result = mutator(profile)
	dirtyAt[player.UserId] = os.clock()
	Data.Changed:Fire(player, profile)
	return result
end

function Data.MarkDirty(player: any)
	dirtyAt[player.UserId] = os.clock()
	local profile = profiles[player.UserId]
	if profile then
		Data.Changed:Fire(player, profile)
	end
end

-- A number the game counts per player (trees felled, cars washed…). Saved with the profile.
function Data.Count(player: any, name: string, amount: number?): number
	local profile = profiles[player.UserId]
	if not profile then
		return 0
	end
	profile.Counters[name] = (profile.Counters[name] or 0) + (amount or 1)
	dirtyAt[player.UserId] = os.clock()
	return profile.Counters[name]
end

local function getStore(): DataStore?
	if memoryOnly then
		return nil
	end
	if store then
		return store
	end
	local ok, result = pcall(function()
		return DataStoreService:GetDataStore(STORE_NAME)
	end)
	if ok then
		store = result
	end
	return store
end

-- Writes a snapshot under the session lock. True only when the DataStore took it: false when it failed three
-- times, or when another server owns the profile now and the transform declined to write.
local function write(ds: DataStore, userId: number, snapshot: any, release: boolean?): (boolean, any)
	local wrote = false
	local ok, err = attempt(function()
		ds:UpdateAsync(keyFor(userId), function(old)
			if old and old._Session and old._Session.Job ~= game.JobId and os.time() - (old._Session.Time or 0) < LOCK_STALE_SECONDS then
				wrote = false
				return nil -- another server owns this profile now; never clobber it
			end
			wrote = true
			snapshot._Session = if release then nil else { Job = game.JobId, Time = os.time() }
			return snapshot
		end)
		return true
	end, 3)
	if ok and not wrote then
		return false, "another server holds the profile"
	end
	return ok, err
end

function Data.Load(player: any): any
	local userId = player.UserId
	-- One load per player at a time, and a rejoin into this server while the last session's leave-save is
	-- still running waits for it: it then reads what that save wrote, not the profile about to be dropped.
	while loading[userId] or releasing[userId] do
		task.wait(0.2)
	end
	if profiles[userId] then
		return profiles[userId]
	end
	loading[userId] = true
	local ds = getStore()
	local data = nil
	if ds then
		local deadline = os.clock() + LOCK_WAIT_SECONDS
		while true do
			local blocked = false
			local ok, result = attempt(function()
				return (ds :: DataStore):UpdateAsync(keyFor(userId), function(old)
					old = old or Data.Defaults()
					local lock = old._Session
					if lock and lock.Job ~= game.JobId and os.time() - (lock.Time or 0) < LOCK_STALE_SECONDS and os.clock() < deadline then
						blocked = true
						return nil -- leave it alone; the other server is still saving
					end
					blocked = false
					old._Session = { Job = game.JobId, Time = os.time() }
					return old
				end)
			end, 3)
			if not ok then
				warn("[OmniKit] could not load data for", userId, result)
				loadFailed[userId] = true
				break
			end
			if not blocked then
				data = result
				break
			end
			if Util.IsRealPlayer(player) and not player.Parent then
				loading[userId] = nil
				return nil
			end
			task.wait(2)
		end
	end
	if Util.IsRealPlayer(player) and not player.Parent then
		-- They left while the load ran, so PlayerRemoving had nothing to release: let go of the lock claimed
		-- above here, or their next server waits for it and this one keeps the profile for good.
		if ds and data ~= nil then
			local ok, err = write(ds :: DataStore, userId, data, true)
			if not ok then
				warn("[OmniKit] could not release data for", userId, err)
			end
		end
		loadFailed[userId] = nil
		loading[userId] = nil
		return nil
	end
	data = reconcile(data or Data.Defaults(), Data.Defaults())
	data._Session = nil
	data.Sessions += 1
	profiles[userId] = data
	loading[userId] = nil
	Data.Loaded:Fire(player, data)
	return data
end

-- A copy that shares no table with the live profile. The save's transform runs after a network read (and again
-- on a retry), so a shared Receipts table could be stored with a purchase whose currency the copy lacks.
local function deepCopy(value: any, seen: { [any]: any }): any
	if type(value) ~= "table" then
		return value
	end
	if seen[value] then
		return seen[value]
	end
	local copy = {}
	seen[value] = copy
	for key, item in pairs(value) do
		copy[key] = deepCopy(item, seen)
	end
	return copy
end

-- True only when the DataStore took the save: false when it failed three times, when the profile could not
-- be read at join (it is never written back), or when another server holds the lock and the write was declined.
function Data.Save(player: any, release: boolean?): boolean
	local userId = player.UserId
	-- One save per player at a time, so a retrying autosave can never land after the leave-save and put back
	-- an older snapshot and a fresh lock.
	while saving[userId] do
		task.wait(0.1)
	end
	local profile = profiles[userId]
	local ds = getStore()
	if not profile or not ds or loadFailed[userId] then
		return false
	end
	saving[userId] = true
	local markedAt = dirtyAt[userId]
	local ok, err = write(ds :: DataStore, userId, deepCopy(profile, {}), release)
	saving[userId] = nil
	if not ok then
		warn("[OmniKit] save failed for", userId, err)
	elseif dirtyAt[userId] == markedAt then
		-- Changes made while the save was in flight stay marked for the next one.
		dirtyAt[userId] = nil
	end
	return ok
end

-- Saves within a few seconds (purchases call this so a crash cannot lose a receipt).
function Data.SaveSoon(player: any)
	task.spawn(Data.Save, player, false)
end

function Data.Release(player: any)
	local userId = player.UserId
	if releasing[userId] then
		-- Already leaving (PlayerRemoving and BindToClose both release): wait for that save to finish.
		while releasing[userId] do
			task.wait(0.1)
		end
		return
	end
	local profile = profiles[userId]
	if profile then
		releasing[userId] = true
		Data.Save(player, true)
		releasing[userId] = nil
	end
	if profiles[userId] == profile then
		profiles[userId] = nil
		loadFailed[userId] = nil
		dirtyAt[userId] = nil
	end
end

-- Drops a profile without saving it: tests clean up their stand-in players with this.
function Data.Forget(player: any)
	profiles[player.UserId] = nil
	loadFailed[player.UserId] = nil
	dirtyAt[player.UserId] = nil
end

function Data.Start()
	Players.PlayerAdded:Connect(function(player)
		Data.Load(player)
	end)
	for _, player in ipairs(Players:GetPlayers()) do
		task.spawn(Data.Load, player)
	end
	Players.PlayerRemoving:Connect(function(player)
		Data.Release(player)
	end)

	task.spawn(function()
		while true do
			task.wait(AUTOSAVE_SECONDS)
			for _, player in ipairs(Players:GetPlayers()) do
				if dirtyAt[player.UserId] then
					task.spawn(Data.Save, player, false)
				end
			end
		end
	end)

	game:BindToClose(function()
		if RunService:IsStudio() then
			task.wait(1)
		end
		local pending = 0
		for _, player in ipairs(Players:GetPlayers()) do
			pending += 1
			task.spawn(function()
				Data.Release(player)
				pending -= 1
			end)
		end
		local deadline = os.clock() + 25
		while pending > 0 and os.clock() < deadline do
			task.wait(0.2)
		end
	end)
end

return Data
