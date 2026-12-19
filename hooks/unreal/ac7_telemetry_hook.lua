-- ============================================================================
-- Ace Combat 7: Skies Unknown — UE4SS Telemetry Hook (v2.0.0)
-- Install: Copy into <AceCombat7>\Game\Binaries\Win64\ue4ss\Mods\SimHubTelemetry\scripts\main.lua
-- Add "SimHubTelemetry : 1" to mods.txt, then select "Ace Combat 7" + "ExternalHookUdp" in the Bridge!
-- Streams live aircraft orientation, velocity, and Mach speed over UDP 127.0.0.1:20791.
-- ============================================================================

local ok_socket, socket = pcall(require, "socket")
local udp = nil
if ok_socket and socket then
    udp = socket.udp()
    udp:settimeout(0)
    udp:setpeername("127.0.0.1", 20791)
end

local last_send = 0
local CM_TO_M = 0.01

local function send_telemetry(pawn)
    if not udp or not pawn or not pawn:IsValid() then return end

    local ok, rot, vel, loc = pcall(function()
        return pawn:K2_GetActorRotation(), pawn:GetVelocity(), pawn:K2_GetActorLocation()
    end)
    if not ok or not rot or not vel then return end

    local vx = (vel.X or 0) * CM_TO_M
    local vy = (vel.Y or 0) * CM_TO_M
    local vz = (vel.Z or 0) * CM_TO_M
    local speed_mps = math.sqrt(vx * vx + vy * vy + vz * vz)
    local speed_kmh = speed_mps * 3.6
    local afterburner = speed_kmh > 1150

    local payload = string.format(
        '{"game":"Ace Combat 7","vehicle":"AC7 Fighter Jet","vehicle_id":"ac7_jet","in_game":true,"pitch":%.3f,"roll":%.3f,"yaw":%.3f,"vx":%.3f,"vy":%.3f,"vz":%.3f,"x":%.2f,"y":%.2f,"z":%.2f,"speed_kmh":%.2f,"boost":%s}',
        -(rot.Pitch or 0),
        (rot.Roll or 0),
        (rot.Yaw or 0),
        vy, vz, vx,
        (loc and loc.Y or 0) * CM_TO_M,
        (loc and loc.Z or 0) * CM_TO_M,
        (loc and loc.X or 0) * CM_TO_M,
        speed_kmh,
        afterburner and "true" or "false"
    )
    pcall(function() udp:send(payload) end)
end

LoopAsync(16, function()
    local pc = FindFirstOf("PlayerController")
    if pc and pc:IsValid() then
        local ok, pawn = pcall(function() return pc:K2_GetPawn() end)
        if ok and pawn and pawn:IsValid() then
            send_telemetry(pawn)
        end
    end
    return false
end)

print("[SimHubTelemetry] Ace Combat 7 UE4SS hook active -> udp://127.0.0.1:20791\n")
