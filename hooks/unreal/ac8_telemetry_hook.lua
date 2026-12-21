-- ============================================================================
-- [EXPERIMENTAL PREVIEW] Ace Combat 8: Wings of Theve — UE5 / UE4SS Telemetry Hook (v2.1.0)
-- STATUS: EXPERIMENTAL PREVIEW — UE5 pawn/controller APIs may vary across final builds.
-- Install (Single-Player):
--   1) Install LuaSocket (socket.lua + socket/core.dll) into:
--      <ACE COMBAT 8>\Game\Binaries\Win64\ue4ss\Mods\shared\
--      (Stock UE4SS does NOT bundle LuaSocket.)
--   2) Copy this file to:
--      <ACE COMBAT 8>\Game\Binaries\Win64\ue4ss\Mods\SimHubTelemetry\scripts\main.lua
--   3) Add "SimHubTelemetry : 1" to mods.txt, then select "Ace Combat 8" +
--      "ExternalHookUdp" in Motion Forge!
-- Streams UE5 double-precision aircraft orientation, velocity, and afterburner state over UDP 127.0.0.1:20791.
-- ============================================================================

local TARGET_HOST = "127.0.0.1"
local TARGET_PORT = 20791
local CM_TO_M = 0.01

local ok_socket, socket = pcall(require, "socket")
if not ok_socket or not socket then
    print("[MotionForge][ERROR] [EXPERIMENTAL PREVIEW] Ace Combat 8 hook FAILED to load: LuaSocket ('socket') is unavailable.\n")
    print("[MotionForge][ERROR] LuaSocket is NOT bundled with stock UE4SS. Install LuaSocket (socket.lua + socket/core.dll) into ue4ss/Mods/shared/ and restart the game.\n")
    print("[MotionForge][ERROR] require('socket') detail: " .. tostring(socket) .. "\n")
    return
end

if type(ExecuteInGameThread) ~= "function" or type(LoopAsync) ~= "function" then
    print("[MotionForge][ERROR] [EXPERIMENTAL PREVIEW] Ace Combat 8 hook requires UE4SS ExecuteInGameThread() and LoopAsync(). Hook disabled.\n")
    return
end

local ok_udp, udp = pcall(function()
    local s = socket.udp()
    if not s then error("socket.udp() returned nil") end
    s:settimeout(0)
    local ok_peer, peer_err = s:setpeername(TARGET_HOST, TARGET_PORT)
    if not ok_peer then error("setpeername failed: " .. tostring(peer_err)) end
    return s
end)

if not ok_udp or not udp then
    print("[MotionForge][ERROR] [EXPERIMENTAL PREVIEW] Ace Combat 8 hook failed to open UDP socket to " .. TARGET_HOST .. ":" .. tostring(TARGET_PORT) .. " — " .. tostring(udp) .. "\n")
    return
end

local function finite(v)
    if type(v) ~= "number" or v ~= v or math.abs(v) == math.huge then
        return 0.0
    end
    return v
end

local function is_non_flying_pawn(pawn)
    local ok_cls, cls_name = pcall(function()
        local cls = pawn:GetClass()
        if cls and cls:IsValid() then
            return cls:GetFName():ToString()
        end
        return ""
    end)
    if not ok_cls or type(cls_name) ~= "string" then
        return false
    end
    local lower = string.lower(cls_name)
    return string.find(lower, "spectator", 1, true) ~= nil
        or string.find(lower, "defaultpawn", 1, true) ~= nil
        or string.find(lower, "camera", 1, true) ~= nil
        or string.find(lower, "menu", 1, true) ~= nil
end

local pending = false
local idle_ticks = 0
local frozen_frames = 0
local last_pitch, last_roll, last_yaw = nil, nil, nil
local last_x, last_y, last_z = nil, nil, nil

local function send_paused_state()
    idle_ticks = idle_ticks + 1
    if idle_ticks % 4 ~= 1 then return end
    local payload = '{"game":"Ace Combat 8: Wings of Theve","vehicle":"AC8 Fighter Jet","vehicle_id":"ac8_jet","in_game":false,"paused":true,"pitch":0.000,"roll":0.000,"yaw":0.000,"vx":0.000,"vy":0.000,"vz":0.000,"x":0.00,"y":0.00,"z":0.00,"speed_kmh":0.00,"boost":false}'
    pcall(function() udp:send(payload) end)
end

local function sample_on_game_thread()
    local pc = FindFirstOf("PlayerController")
    if not pc or not pc:IsValid() then
        frozen_frames = 0
        send_paused_state()
        return
    end

    local ok_paused, is_paused = pcall(function() return pc:IsPaused() end)
    if ok_paused and is_paused == true then
        frozen_frames = 0
        send_paused_state()
        return
    end

    local ok_pawn, pawn = pcall(function() return pc:K2_GetPawn() end)
    if not ok_pawn or not pawn or not pawn:IsValid() or is_non_flying_pawn(pawn) then
        frozen_frames = 0
        send_paused_state()
        return
    end

    local ok_data, rot, vel, loc = pcall(function()
        return pawn:K2_GetActorRotation(), pawn:GetVelocity(), pawn:K2_GetActorLocation()
    end)
    if not ok_data or not rot or not vel then
        send_paused_state()
        return
    end

    local vx = finite(vel.X) * CM_TO_M
    local vy = finite(vel.Y) * CM_TO_M
    local vz = finite(vel.Z) * CM_TO_M
    local speed_mps = math.sqrt(vx * vx + vy * vy + vz * vz)
    local speed_kmh = speed_mps * 3.6

    local pitch = -finite(rot.Pitch)
    local roll = finite(rot.Roll)
    local yaw = finite(rot.Yaw)
    local px = finite(loc and loc.Y or 0) * CM_TO_M
    local py = finite(loc and loc.Z or 0) * CM_TO_M
    local pz = finite(loc and loc.X or 0) * CM_TO_M

    local pose_unchanged = (last_pitch ~= nil)
        and math.abs(pitch - last_pitch) < 0.001
        and math.abs(roll - last_roll) < 0.001
        and math.abs(yaw - last_yaw) < 0.001
        and math.abs(px - last_x) < 0.001
        and math.abs(py - last_y) < 0.001
        and math.abs(pz - last_z) < 0.001

    last_pitch, last_roll, last_yaw = pitch, roll, yaw
    last_x, last_y, last_z = px, py, pz

    if speed_kmh < 2.0 and pose_unchanged then
        frozen_frames = frozen_frames + 1
    else
        frozen_frames = 0
    end

    if frozen_frames >= 30 then
        send_paused_state()
        return
    end

    idle_ticks = 0
    local afterburner = speed_kmh > 1200.0

    local payload = string.format(
        '{"game":"Ace Combat 8: Wings of Theve","vehicle":"AC8 Fighter Jet","vehicle_id":"ac8_jet","in_game":true,"paused":false,"pitch":%.3f,"roll":%.3f,"yaw":%.3f,"vx":%.3f,"vy":%.3f,"vz":%.3f,"x":%.2f,"y":%.2f,"z":%.2f,"speed_kmh":%.2f,"boost":%s}',
        pitch,
        roll,
        yaw,
        vy, vz, vx,
        px, py, pz,
        speed_kmh,
        afterburner and "true" or "false"
    )
    pcall(function() udp:send(payload) end)
end

LoopAsync(16, function()
    if pending then
        return false
    end
    pending = true
    ExecuteInGameThread(function()
        pcall(sample_on_game_thread)
        pending = false
    end)
    return false
end)

print("[MotionForge][EXPERIMENTAL PREVIEW] Ace Combat 8 UE5/UE4SS hook active -> udp://" .. TARGET_HOST .. ":" .. tostring(TARGET_PORT) .. "\n")
