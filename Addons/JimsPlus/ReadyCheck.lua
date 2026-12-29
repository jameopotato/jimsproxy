local ADDON_NAME, namespace = ...

-- JimsPlus ReadyCheck: the two settings on the Ready Check page, and the end-of-check line.
--
-- A vanilla server sends ready check answers to the raid leader only. The proxy ends every check
-- on the 1.14 side and, when the leader shares, passes the answers the leader receives on to the
-- other proxies in the raid, whose raid frames always show them. For sharing this file only tells
-- the proxy what the player chose ("R" sideband, like the heal settings). The raid chat line is
-- done here: when the player leads, one line when the check ends. So is the end-of-check line in
-- the player's own chat (always on): it tells "not ready" from no answer, and a plain member
-- whose leader shares gets it too.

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
-- The answers of the last check
---------------------------------------------------------------------------
local status = {}   -- name -> "ready" | "notready" | "waiting"
local order = {}    -- names in roster order, for a stable line
local offline = 0   -- members left out because they were offline when the check started
local running = false

-- For a plain member: were the others' answers passed on by the leader? Without sharing a
-- member's client hears nothing about anyone else, and the proxy ends its check by marking
-- everyone ready once the time is up, which says nothing either.
local startedAt, timeGiven = 0, 0   -- GetTime() at the start; the seconds the check was given
local sawOthersAnswer = false       -- another player's answer arrived while the check ran

-- The end-of-check lines in the player's own chat (further down), per check:
local printed = false            -- its lines are in chat
local clientLineHidden = false   -- the client's own line was taken out of chat
local finished = false           -- its end event has come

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

local function OnStart(initiator, timeLeft)
    wipe(status)
    wipe(order)
    offline = 0
    for _, unit in ipairs(GroupUnits()) do
        local name = UnitName(unit)
        -- Offline members can't answer and are left out of the count, as on 1.12.
        if name and UnitIsConnected(unit) then
            status[name] = "waiting"
            order[#order + 1] = name
        elseif name then
            offline = offline + 1
        end
    end
    -- The client marks whoever started the check as ready.
    if initiator then
        local name = strsplit("-", initiator)
        if status[name] then status[name] = "ready" end
    end
    startedAt = GetTime()
    timeGiven = tonumber(timeLeft) or 0
    sawOthersAnswer = false
    printed, clientLineHidden, finished = false, false, false
    running = true
end

local function OnConfirm(unit, isReady)
    if not running or not unit then return end
    local name = UnitName(unit)
    if name and status[name] then
        status[name] = (isReady == true or isReady == 1) and "ready" or "notready"
        -- GetReadyCheckStatus only answers while the client's own check runs.
        if not UnitIsUnit(unit, "player") and GetReadyCheckStatus(unit) then sawOthersAnswer = true end
    end
end

-- The last check, in three groups: how many are ready, who answered "not ready", who never answered.
local function Tally()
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
    return ready, notReady, afk
end

---------------------------------------------------------------------------
-- Raid chat results (leader only)
---------------------------------------------------------------------------
local MAX_CHAT = 255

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
    local ready, notReady, afk = Tally()
    local line = "Ready check: " .. ready .. "/" .. #order .. " ready."
    line = line .. NameList("Not ready", notReady, MAX_CHAT - #line)
    line = line .. NameList("AFK", afk, MAX_CHAT - #line)
    return line
end

---------------------------------------------------------------------------
-- The end-of-check line in the player's own chat
---------------------------------------------------------------------------
-- When a check ends, the 1.14 client tells the leader and the assistants "The following players
-- are AFK: ..." and names everyone who is not ready: a player who answered "not ready" stands in
-- the same list as one who never answered. A plain member is told nothing. Both get the three
-- groups instead, from the answers this file saw:
--
--   Ready: 36
--   Not Ready: Ironbeard, Stonehelm
--   AFK: Frostbeard, Thunderaxe
--
-- A group with nobody in it is left out. Offline members aren't counted, as in the raid chat
-- line. For the leader and the assistants the groups take the place of the client's line;
-- "Everyone is Ready" is the client's own and stays. A plain member's lines are printed only
-- when the leader's proxy passed the answers on.

local function SummaryLines()
    local ready, notReady, afk = Tally()
    local lines = { "Ready: " .. ready }
    if #notReady > 0 then lines[#lines + 1] = "Not Ready: " .. table.concat(notReady, ", ") end
    if #afk > 0 then lines[#lines + 1] = "AFK: " .. table.concat(afk, ", ") end
    return lines
end

-- Each line as a chat message of its own (inside one message the chat window indents every line
-- after the first), in every chat window that shows system messages, in their color.
local function PrintSystem(lines)
    local info = ChatTypeInfo and ChatTypeInfo["SYSTEM"]
    for i = 1, NUM_CHAT_WINDOWS or 0 do
        local frame = _G["ChatFrame" .. i]
        if frame and frame:IsEventRegistered("CHAT_MSG_SYSTEM") then
            for _, line in ipairs(lines) do
                if info then
                    frame:AddMessage(line, info.r, info.g, info.b, info.id)
                else
                    frame:AddMessage(line, 1, 1, 0)
                end
            end
        end
    end
end

-- One set of lines per check, whichever path gets there first.
local function PrintOnce(lines)
    if printed then return end
    printed = true
    PrintSystem(lines)
end

-- Leader and assistants: the client's line is taken out of chat and the groups are printed in
-- its place. The line and the check's end event come together; either may be handled first, so
-- the groups are printed by whichever comes second.

-- A GlobalStrings format with one %s, as a pattern for the whole line.
local function LinePattern(format)
    if type(format) ~= "string" then return nil end
    local pattern = format:gsub("[%^%$%(%)%%%.%[%]%*%+%-%?]", "%%%0"):gsub("%%%%s", ".+")
    return "^" .. pattern .. "$"
end

local AFK_LINE = LinePattern(RAID_MEMBERS_AFK)

-- Runs once per chat window for the same line.
local function SummaryFilter(_, _, msg)
    if not AFK_LINE or type(msg) ~= "string" or not msg:find(AFK_LINE) then return false end
    -- No check seen from its start (a /reload in the middle of one): keep the client's line.
    if #order == 0 then return false end
    clientLineHidden = true
    if finished then PrintOnce(SummaryLines()) end
    return true
end

if type(ChatFrame_AddMessageEventFilter) == "function" then
    ChatFrame_AddMessageEventFilter("CHAT_MSG_SYSTEM", SummaryFilter)
end

-- What a plain member reads when the check ends: what the leader reads for the same answers.
local function MemberLines()
    local _, notReady, afk = Tally()
    if #notReady == 0 and #afk == 0 and offline == 0 and type(READY_CHECK_ALL_READY) == "string" then
        return { READY_CHECK_ALL_READY }
    end
    return SummaryLines()
end

local function OnFinish()
    if not running then return end
    running = false
    if #order == 0 then return end
    finished = true

    local leads = UnitIsGroupLeader("player")
    if leads and IsOn("readyCheckPost", false) then
        SendChatMessage(BuildLine(), IsInRaid() and "RAID" or "PARTY")
    end

    -- The client's own line was taken out of chat: the groups stand in for it.
    if clientLineHidden then
        PrintOnce(SummaryLines())
        return
    end

    -- The leader and the assistants have the client's own line: "Everyone is Ready" stays as it
    -- is, and any other is handled by the filter above when it comes.
    if leads or UnitIsGroupAssistant("player") then return end

    -- A member holds the leader's answers when one about another player came in while the check
    -- ran, or when the check ended before its time was up (the leader's proxy said everyone had
    -- answered). Otherwise nothing is known about the others, and nothing is printed.
    local endedEarly = GetTime() - startedAt < timeGiven - 1
    if sawOthersAnswer or endedEarly then PrintOnce(MemberLines()) end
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
        OnStart(arg1, arg2)
    elseif event == "READY_CHECK_CONFIRM" then
        OnConfirm(arg1, arg2)
    elseif event == "READY_CHECK_FINISHED" then
        OnFinish()
    end
end)
