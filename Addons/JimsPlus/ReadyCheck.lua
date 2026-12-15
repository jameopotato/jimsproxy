local ADDON_NAME, namespace = ...

-- JimsPlus ReadyCheck: the two settings on the Ready Check page.
--
-- A vanilla server sends ready check answers to the raid leader only. The proxy ends every check
-- on the 1.14 side and, when the leader shares, passes the answers the leader receives on to the
-- other proxies in the raid, whose raid frames always show them. For sharing this file only tells
-- the proxy what the player chose ("R" sideband, like the heal settings). The raid chat line is
-- done here: when the player leads, one line when the check ends.

local function DB()
    return namespace.db or JimsPlusDB
end

local function IsOn(key, default)
    local db = DB()
    if not db or db[key] == nil then return default end
    return db[key] and true or false
end

local function SendChoice(verb, on)
    if C_ChatInfo and C_ChatInfo.SendAddonMessage then
        C_ChatInfo.SendAddonMessage("JP", "R\t" .. verb .. "\t" .. (on and "1" or "0"), "WHISPER", UnitName("player"))
    end
end

local function SendChoices()
    SendChoice("SHARE", IsOn("readyCheckShare", true))
end

---------------------------------------------------------------------------
-- Settings API (Options.lua)
---------------------------------------------------------------------------
local NAMES = {
    readyCheckPost = "Post ready check results in raid chat",
    readyCheckShare = "Share ready check answers with the raid",
}
local DEFAULTS = { readyCheckPost = false, readyCheckShare = true }

function namespace:IsReadyCheckOptionOn(key)
    return IsOn(key, DEFAULTS[key])
end

function namespace:SetReadyCheckOption(key, on)
    on = on and true or false
    local db = DB()
    if db then db[key] = on end
    if key == "readyCheckShare" then SendChoice("SHARE", on) end
    print("|cFF00FF00[JimsPlus]|r " .. (NAMES[key] or key) .. ": " .. (on and "on" or "off") .. ".")
end

---------------------------------------------------------------------------
-- Raid chat results (leader only)
---------------------------------------------------------------------------
local MAX_CHAT = 255
local status = {}   -- name -> "ready" | "notready" | "waiting"
local order = {}    -- names in roster order, for a stable line
local running = false

local function GroupUnits()
    local units = {}
    if IsInRaid() then
        for i = 1, GetNumGroupMembers() do units[#units + 1] = "raid" .. i end
    else
        units[1] = "player"
        for i = 1, GetNumSubgroupMembers() do units[#units + 1] = "party" .. i end
    end
    return units
end

local function OnStart(initiator)
    wipe(status)
    wipe(order)
    for _, unit in ipairs(GroupUnits()) do
        local name = UnitName(unit)
        -- Offline members can't answer and are left out of the count, as on 1.12.
        if name and UnitIsConnected(unit) then
            status[name] = "waiting"
            order[#order + 1] = name
        end
    end
    -- The client marks whoever started the check as ready.
    if initiator then
        local name = strsplit("-", initiator)
        if status[name] then status[name] = "ready" end
    end
    running = true
end

local function OnConfirm(unit, isReady)
    if not running or not unit then return end
    local name = UnitName(unit)
    if name and status[name] then
        status[name] = (isReady == true or isReady == 1) and "ready" or "notready"
    end
end

-- "Not ready: a, b" with as many names as fit in the space left, then "and N more".
local function NameList(label, names, room)
    if #names == 0 then return "" end
    local text = " " .. label .. ": "
    for i, name in ipairs(names) do
        local piece = (i > 1 and ", " or "") .. name
        local rest = #names - i
        local tail = rest > 0 and (" and " .. rest .. " more.") or "."
        if #text + #piece + #tail > room then
            if i == 1 then return " " .. label .. ": " .. #names .. "." end
            return text .. " and " .. (#names - i + 1) .. " more."
        end
        text = text .. piece
    end
    return text .. "."
end

local function BuildLine()
    local ready, notReady, afk = 0, {}, {}
    for _, name in ipairs(order) do
        local s = status[name]
        if s == "ready" then
            ready = ready + 1
        elseif s == "notready" then
            notReady[#notReady + 1] = name
        else
            afk[#afk + 1] = name
        end
    end
    local line = "Ready check: " .. ready .. "/" .. #order .. " ready."
    line = line .. NameList("Not ready", notReady, MAX_CHAT - #line)
    line = line .. NameList("AFK", afk, MAX_CHAT - #line)
    return line
end

local function OnFinish()
    if not running then return end
    running = false
    if not IsOn("readyCheckPost", false) or not UnitIsGroupLeader("player") or #order == 0 then return end
    SendChatMessage(BuildLine(), IsInRaid() and "RAID" or "PARTY")
end

local f = CreateFrame("Frame")
f:RegisterEvent("PLAYER_ENTERING_WORLD")
f:RegisterEvent("READY_CHECK")
f:RegisterEvent("READY_CHECK_CONFIRM")
f:RegisterEvent("READY_CHECK_FINISHED")
f:SetScript("OnEvent", function(_, event, arg1, arg2)
    if event == "PLAYER_ENTERING_WORLD" then
        -- The proxy's flag is per session: send the saved choice every time.
        SendChoices()
    elseif event == "READY_CHECK" then
        OnStart(arg1)
    elseif event == "READY_CHECK_CONFIRM" then
        OnConfirm(arg1, arg2)
    elseif event == "READY_CHECK_FINISHED" then
        OnFinish()
    end
end)
