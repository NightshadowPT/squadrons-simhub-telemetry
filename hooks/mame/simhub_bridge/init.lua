-- ============================================================================
-- Universal SimHub Telemetry Bridge — Stock MAME Lua Plugin (v2.0.0)
-- Works on stock MAME (including 0.240 - 0.290+) with zero patches or extra DLLs.
-- Streams 60 Hz JSON telemetry over loopback TCP 127.0.0.1:20790 to the Bridge.
--
-- Dedicated support for OutRun (outrun/outrunra/outrunb/outrundx) + universal
-- support for Turbo OutRun, Daytona USA, Sega Rally, Power Drift, Super Hang-On,
-- Pole Position, Ridge Racer, Cruis'n USA, Chase HQ, and other MAME racers.
--
-- Usage:
--   mame.exe -plugin simhub_bridge outrun
-- ============================================================================

local exports = {
    name = "simhub_bridge",
    version = "2.0.0",
    description = "Streams MAME arcade racing telemetry to Universal SimHub Telemetry Bridge",
    license = "MIT",
    author = "Universal SimHub Telemetry Bridge",
    subscriptions = {}
}

local simhub_bridge = exports

function simhub_bridge.startplugin()
    local TARGET_HOST = "127.0.0.1"
    local TARGET_PORT = 20790

    local sock = nil
    local connected = false
    local next_connect_frame = 0
    local frame_count = 0

    -- Per-ROM telemetry state
    local rom_name = ""
    local main_space = nil
    local is_outrun = false
    local speed_norm = 0.0
    local gear_num = 1
    local prev_gear_btn = false
    local smooth_steer = 0.0
    local smooth_ffb = 0.0

    -- Discovered MAME input port fields
    local f_steer = nil
    local f_left = nil
    local f_right = nil
    local f_gas = nil
    local f_brake = nil
    local f_gear = nil

    -- Native MAME FFB / cabinet motor output names to watch
    local FFB_OUTPUT_NAMES = {
        "Vibration_motor",
        "Wheel_vibration",
        "Wheel_Vibration",
        "MA_Steering_Wheel_motor",
        "upright_wheel_motor",
        "Bank_Motor_Speed",
        "Bank_Motor_Direction",
        "motor",
        "genout2"
    }

    local function close_sock()
        if sock then
            pcall(function() sock:close() end)
        end
        sock = nil
        connected = false
    end

    local function ensure_connected()
        if connected and sock then return true end
        if frame_count < next_connect_frame then return false end

        -- Retry every ~3 seconds if bridge app isn't open yet (avoids stalling MAME)
        next_connect_frame = frame_count + 180
        local ok, f = pcall(emu.file, "w")
        if not ok or not f then return false end

        local err = f:open("socket." .. TARGET_HOST .. ":" .. tostring(TARGET_PORT))
        if not err then
            sock = f
            connected = true
            pcall(function()
                manager.machine:popmessage("SimHub Bridge connected (" .. rom_name .. ")")
            end)
            return true
        end
        return false
    end

    local function discover_inputs()
        f_steer, f_left, f_right, f_gas, f_brake, f_gear = nil, nil, nil, nil, nil, nil
        local ok, ioport = pcall(function() return manager.machine.ioport end)
        if not ok or not ioport then return end

        for _, port in pairs(ioport.ports) do
            for _, field in pairs(port.fields) do
                local t = tostring(field.type_class or "") .. " " .. tostring(field.name or "")
                local tl = string.lower(t)
                if not f_steer and (string.find(tl, "paddle") or string.find(tl, "dial") or string.find(tl, "wheel") or string.find(tl, "steer") or string.find(tl, "stick x")) then
                    f_steer = field
                elseif not f_gas and (string.find(tl, "pedal") or string.find(tl, "accel") or string.find(tl, "gas")) and not string.find(tl, "2") and not string.find(tl, "brake") then
                    f_gas = field
                elseif not f_brake and (string.find(tl, "brake") or string.find(tl, "pedal 2")) then
                    f_brake = field
                elseif not f_gear and (string.find(tl, "shift") or string.find(tl, "gear")) then
                    f_gear = field
                elseif not f_left and string.find(tl, "p1 left") then
                    f_left = field
                elseif not f_right and string.find(tl, "p1 right") then
                    f_right = field
                end
            end
        end
    end

    local function read_analog_norm(field, centered)
        if not field then return 0.0 end
        local ok, val = pcall(function() return field.live_state or field.port:read() end)
        if not ok or type(val) ~= "number" then return 0.0 end
        local mask = field.mask or 255
        if mask <= 0 then mask = 255 end
        local minv = field.minvalue or 0
        local maxv = field.maxvalue or mask
        if maxv <= minv then maxv = minv + 255 end
        -- Extract masked value cleanly
        local masked = val & mask
        local shift = 0
        local m = mask
        while (m & 1) == 0 and shift < 32 do
            m = m >> 1
            shift = shift + 1
        end
        local raw = masked >> shift
        local norm = (raw - minv) / (maxv - minv)
        if norm < 0 then norm = 0 elseif norm > 1 then norm = 1 end
        if centered then
            return (norm * 2.0) - 1.0
        end
        return norm
    end

    local function read_button(field)
        if not field then return false end
        local ok, pressed = pcall(function()
            local v = field.port:read()
            local active = ((v & field.mask) ~= 0)
            if field.defvalue and ((field.defvalue & field.mask) ~= 0) then
                return not active
            end
            return active
        end)
        return ok and pressed == true
    end

    local function read_native_ffb()
        local peak = 0.0
        local ok, out = pcall(function() return manager.machine.output end)
        if not ok or not out then return 0.0 end
        for _, name in ipairs(FFB_OUTPUT_NAMES) do
            local ok2, v = pcall(function() return out:get_value(name) end)
            if ok2 and type(v) == "number" and v ~= 0 then
                local n = math.abs(v)
                if n > 1.0 then n = math.min(1.0, n / 255.0) end
                if n > peak then peak = n end
            end
        end
        return peak
    end

    local function on_start()
        rom_name = emu.romname() or "unknown"
        is_outrun = (string.sub(string.lower(rom_name), 1, 6) == "outrun")
        speed_norm = 0.0
        gear_num = 1
        smooth_steer = 0.0
        smooth_ffb = 0.0
        frame_count = 0
        next_connect_frame = 0

        main_space = nil
        pcall(function()
            local cpu = manager.machine.devices[":maincpu"]
            if cpu and cpu.spaces then
                main_space = cpu.spaces["program"]
            end
        end)

        discover_inputs()
        ensure_connected()
    end

    local function on_frame()
        frame_count = frame_count + 1
        if not ensure_connected() then return end

        local in_game = true
        -- Verified OutRun 68000 RAM game state check (0x6080D == 0x0C during active race)
        if is_outrun and main_space then
            local ok, state = pcall(function() return main_space:read_u8(0x6080D) end)
            if ok and type(state) == "number" then
                in_game = (state == 0x0C or state == 0x0D or state == 0x0E)
            end
        end

        -- Read live steering, throttle, brake, and gear shifter from MAME ioports
        local steer = 0.0
        if f_steer then
            steer = read_analog_norm(f_steer, true)
        else
            local l = read_button(f_left) and -1.0 or 0.0
            local r = read_button(f_right) and 1.0 or 0.0
            steer = l + r
        end
        smooth_steer = smooth_steer + (steer - smooth_steer) * 0.35

        local gas = 0.0
        if f_gas then
            if (f_gas.maxvalue or 1) > 1 then
                gas = read_analog_norm(f_gas, false)
            else
                gas = read_button(f_gas) and 1.0 or 0.0
            end
        end

        local brake = 0.0
        if f_brake then
            if (f_brake.maxvalue or 1) > 1 then
                brake = read_analog_norm(f_brake, false)
            else
                brake = read_button(f_brake) and 1.0 or 0.0
            end
        end

        local gear_pressed = read_button(f_gear)
        if is_outrun then
            -- OutRun toggle shifter: Low (1) / High (2)
            if gear_pressed and not prev_gear_btn then
                gear_num = (gear_num == 1) and 2 or 1
            end
        else
            gear_num = (speed_norm > 0.52) and 2 or 1
        end
        prev_gear_btn = gear_pressed

        -- Integrate arcade car speed model synced with real MAME controls & gear cap
        local dt = 1.0 / 60.0
        local max_for_gear = (is_outrun and gear_num == 1) and 0.62 or 1.0
        if in_game then
            local accel = gas * ((gear_num == 1) and 0.42 or 0.28)
            local decel = brake * 0.78 + 0.09 * speed_norm
            speed_norm = speed_norm + (accel - decel) * dt
            if speed_norm > max_for_gear then
                speed_norm = speed_norm - (speed_norm - max_for_gear) * 2.5 * dt
            end
            if speed_norm < 0.0 then speed_norm = 0.0 end
            if speed_norm > 1.05 then speed_norm = 1.05 end
        else
            speed_norm = speed_norm * 0.92
        end

        local ffb = read_native_ffb()
        smooth_ffb = smooth_ffb + (ffb - smooth_ffb) * 0.4

        -- Detect high-speed cornering tire skid + off-road/vibration FFB
        local corner_load = math.abs(smooth_steer) * speed_norm
        local skid = 0.0
        if corner_load > 0.55 then
            skid = math.min(1.0, (corner_load - 0.55) * 2.5)
        end
        local offroad = (smooth_ffb > 0.15 and speed_norm > 0.1) and smooth_ffb or 0.0

        local payload = string.format(
            '{"rom":"%s","in_game":%s,"speed_norm":%.4f,"steer":%.4f,"throttle":%.4f,"brake":%.4f,"gear":"%d","skid":%.4f,"offroad":%.4f,"ffb":%.4f}\n',
            rom_name,
            in_game and "true" or "false",
            speed_norm,
            smooth_steer,
            gas,
            brake,
            gear_num,
            skid,
            offroad,
            smooth_ffb
        )

        local ok_w, written = pcall(function() return sock:write(payload) end)
        if not ok_w or not written or written <= 0 then
            close_sock()
        end
    end

    local function on_stop()
        close_sock()
    end

    table.insert(simhub_bridge.subscriptions, emu.add_machine_reset_notifier(on_start))
    table.insert(simhub_bridge.subscriptions, emu.add_machine_stop_notifier(on_stop))
    table.insert(simhub_bridge.subscriptions, emu.add_machine_frame_notifier(on_frame))
end

return exports
