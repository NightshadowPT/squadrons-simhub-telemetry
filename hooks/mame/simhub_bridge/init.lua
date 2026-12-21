-- ============================================================================
-- Motion Forge (Universal SimHub Telemetry Bridge) — Stock MAME Lua Plugin (v2.1.0)
-- Works on stock MAME (0.240 - 0.290+) with zero patches or extra DLLs.
-- Streams 60 Hz JSON telemetry over loopback TCP 127.0.0.1:20790 to Motion Forge.
--
-- Dedicated 68000 RAM telemetry for OutRun (outrun/outrunra/outrunb/outrundx)
-- + universal input/FFB telemetry for Turbo OutRun, Daytona USA, Sega Rally,
-- Power Drift, Super Hang-On, Pole Position, Ridge Racer, Cruis'n USA, Chase HQ,
-- and other MAME arcade racers.
--
-- Usage:
--   Enable "simhub_bridge 1" in plugin.ini (auto-configured by Motion Forge installer),
--   or launch directly: mame.exe -plugin simhub_bridge outrun
-- ============================================================================

local exports = {
    name = "simhub_bridge",
    version = "2.1.0",
    description = "Streams MAME arcade racing telemetry to Motion Forge",
    license = "MIT",
    author = "Motion Forge",
    subscriptions = {}
}

local simhub_bridge = exports

function simhub_bridge.startplugin()
    local TARGET_HOST = "127.0.0.1"
    local TARGET_PORT = 20790

    -- Verified Sega OutRun 68000 work RAM addresses
    local OUTRUN_RAM_GAME_STATE  = 0x6080D -- u8: 0x0C = active race, 0x0D/0x0E = bonus/finish
    local OUTRUN_RAM_CAR_SPEED   = 0x60A00 -- u16: car speed in km/h (0..293)
    local OUTRUN_RAM_SLIP_STATE  = 0x60A16 -- u8: tire slip / skid indicator
    local OUTRUN_RAM_WHEEL_STATE = 0x60A18 -- u8: 0=road, 1=left off-road, 2=right off-road, 3=both off-road
    local OUTRUN_MAX_KMH         = 293.0

    local sock = nil
    local connected = false
    local next_connect_frame = 0
    local frame_count = 0

    -- Per-ROM telemetry state
    local rom_name = ""
    local main_space = nil
    local is_outrun = false
    local speed_norm = 0.0
    local prev_ram_speed_kmh = nil
    local crash_env = 0.0
    local gear_num = 1
    local prev_gear_btn = false
    local smooth_steer = 0.0
    local smooth_ffb = 0.0
    local inputs_summary = "none"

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

    local function sanitize_json_str(s)
        if type(s) ~= "string" then return "" end
        return s:gsub('[\\"\r\n]', "")
    end

    local function finite(v, fallback)
        if type(v) ~= "number" or v ~= v or math.abs(v) == math.huge then
            return fallback or 0.0
        end
        return v
    end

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

        local ok_open, err = pcall(function()
            return f:open("socket." .. TARGET_HOST .. ":" .. tostring(TARGET_PORT))
        end)
        if ok_open and not err then
            sock = f
            connected = true
            pcall(function()
                manager.machine:popmessage("Motion Forge connected (" .. rom_name .. " | " .. inputs_summary .. ")")
            end)
            return true
        end
        return false
    end

    local function is_analog_field(field)
        if not field then return false end
        local ok, is_analog = pcall(function()
            if field.is_analog ~= nil then
                return field.is_analog == true
            end
            local maxv = field.maxvalue
            local minv = field.minvalue or 0
            return type(maxv) == "number" and (maxv - minv) > 1
        end)
        return ok and is_analog == true
    end

    local function discover_inputs()
        f_steer, f_left, f_right, f_gas, f_brake, f_gear = nil, nil, nil, nil, nil, nil
        inputs_summary = "none"

        local ok, ioport = pcall(function() return manager.machine.ioport end)
        if not ok or not ioport or not ioport.ports then return end

        pcall(function()
            for _, port in pairs(ioport.ports) do
                if port and port.fields then
                    for _, field in pairs(port.fields) do
                        local ok_meta, tc, name = pcall(function()
                            return tostring(field.type_class or ""), tostring(field.name or "")
                        end)
                        if ok_meta then
                            local tl = string.lower(tc .. " " .. name)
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
            end
        end)

        local bound = {}
        if f_steer then
            table.insert(bound, "steer")
        elseif f_left or f_right then
            table.insert(bound, "steer(btn)")
        end
        if f_gas then table.insert(bound, "gas") end
        if f_brake then table.insert(bound, "brake") end
        if f_gear then table.insert(bound, "gear") end
        inputs_summary = (#bound > 0) and table.concat(bound, "+") or "none"
    end

    -- Hardened analog ioport reader across MAME 0.240 - 0.290+:
    -- Prefers field.port:read() with masked bit-shift extraction rather than relying on field.live_state.
    local function read_analog_norm(field, centered)
        if not field then return 0.0 end

        local val = nil
        local ok_port, port_val = pcall(function()
            if field.port and field.port.read then
                return field.port:read()
            end
            return nil
        end)
        if ok_port and type(port_val) == "number" then
            val = port_val
        else
            local ok_ls, ls_val = pcall(function() return field.live_state end)
            if ok_ls and type(ls_val) == "number" then
                val = ls_val
            end
        end

        if type(val) ~= "number" then return 0.0 end

        local ok_meta, mask, minv, maxv = pcall(function()
            return field.mask, field.minvalue, field.maxvalue
        end)
        if not ok_meta then
            mask, minv, maxv = 255, 0, 255
        end

        mask = (type(mask) == "number" and mask > 0) and math.floor(mask) or 255
        local val_int = math.floor(val)

        local shift = 0
        local m = mask
        while (m & 1) == 0 and shift < 32 do
            m = m >> 1
            shift = shift + 1
        end

        local raw = (val_int & mask) >> shift
        local span_max = mask >> shift
        if type(minv) ~= "number" then minv = 0 end
        if type(maxv) ~= "number" or maxv <= minv then
            maxv = (span_max > minv) and span_max or (minv + 255)
        end

        local norm = (raw - minv) / (maxv - minv)
        norm = finite(norm, 0.0)
        if norm < 0.0 then norm = 0.0 elseif norm > 1.0 then norm = 1.0 end

        if centered then
            return (norm * 2.0) - 1.0
        end
        return norm
    end

    local function read_button(field)
        if not field then return false end
        local ok, pressed = pcall(function()
            if not field.port or not field.port.read then return false end
            local v = math.floor(field.port:read())
            local mask = math.floor(field.mask or 0)
            if mask <= 0 then return false end
            local active = ((v & mask) ~= 0)
            local defv = field.defvalue
            if type(defv) == "number" and ((math.floor(defv) & mask) ~= 0) then
                return not active
            end
            return active
        end)
        return ok and pressed == true
    end

    local function read_native_ffb()
        local peak = 0.0
        local bank_curve = 0.0
        local ok, out = pcall(function() return manager.machine.output end)
        if not ok or not out then return 0.0, 0.0 end

        for _, name in ipairs(FFB_OUTPUT_NAMES) do
            local ok2, v = pcall(function() return out:get_value(name) end)
            if ok2 and type(v) == "number" and v ~= 0 then
                local n = math.abs(v)
                if n > 1.0 then n = math.min(1.0, n / 255.0) end
                if n > peak then peak = n end
            end
        end

        -- OutRun DX / Sega deluxe cabinet bank motor direction + speed hint for road curve
        local ok_bs, b_speed = pcall(function() return out:get_value("Bank_Motor_Speed") end)
        local ok_bd, b_dir = pcall(function() return out:get_value("Bank_Motor_Direction") end)
        if ok_bs and type(b_speed) == "number" and b_speed ~= 0 then
            local mag = math.min(1.0, math.abs(b_speed) / 7.0)
            local sign = (ok_bd and type(b_dir) == "number" and b_dir ~= 0) and 1.0 or -1.0
            bank_curve = mag * sign * 0.65
        end

        return finite(peak, 0.0), finite(bank_curve, 0.0)
    end

    -- Reads Sega OutRun 68000 RAM safely inside pcall; returns nil fields if unavailable or out of sanity bounds
    local function read_outrun_ram()
        if not is_outrun or not main_space then
            return nil
        end

        local data = {
            in_game = nil,
            speed_kmh = nil,
            offroad = nil,
            skid = nil,
            crash = 0.0
        }

        local ok_state, state = pcall(function() return main_space:read_u8(OUTRUN_RAM_GAME_STATE) end)
        if ok_state and type(state) == "number" then
            data.in_game = (state == 0x0C or state == 0x0D or state == 0x0E)
        end

        local ok_spd, raw_speed = pcall(function() return main_space:read_u16(OUTRUN_RAM_CAR_SPEED) end)
        if ok_spd and type(raw_speed) == "number" and raw_speed >= 0 and raw_speed <= 350 then
            data.speed_kmh = raw_speed
            -- Sudden large single-frame speed drop indicates an arcade crash/obstacle impact
            if prev_ram_speed_kmh ~= nil and data.in_game ~= false then
                local drop = prev_ram_speed_kmh - raw_speed
                if drop > 30.0 then
                    data.crash = math.min(1.0, (drop - 25.0) / 85.0)
                end
            end
            prev_ram_speed_kmh = raw_speed
        else
            prev_ram_speed_kmh = nil
        end

        local ok_wh, wheel_state = pcall(function() return main_space:read_u8(OUTRUN_RAM_WHEEL_STATE) end)
        if ok_wh and type(wheel_state) == "number" and wheel_state >= 0 and wheel_state <= 3 then
            if wheel_state == 3 then
                data.offroad = 1.0
            elseif wheel_state == 1 or wheel_state == 2 then
                data.offroad = 0.55
            else
                data.offroad = 0.0
            end
        end

        local ok_sl, slip_state = pcall(function() return main_space:read_u8(OUTRUN_RAM_SLIP_STATE) end)
        if ok_sl and type(slip_state) == "number" and slip_state <= 32 then
            data.skid = (slip_state > 0) and 0.75 or 0.0
        end

        return data
    end

    local function on_start()
        rom_name = sanitize_json_str(emu.romname() or "unknown")
        is_outrun = (string.sub(string.lower(rom_name), 1, 6) == "outrun")
        speed_norm = 0.0
        prev_ram_speed_kmh = nil
        crash_env = 0.0
        gear_num = 1
        prev_gear_btn = false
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

        local ram = read_outrun_ram()
        local in_game = true
        if ram and ram.in_game ~= nil then
            in_game = ram.in_game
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
            if is_analog_field(f_gas) then
                gas = read_analog_norm(f_gas, false)
            else
                gas = read_button(f_gas) and 1.0 or 0.0
            end
        end

        local brake = 0.0
        if f_brake then
            if is_analog_field(f_brake) then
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

        -- Prefer real OutRun 68000 RAM speed when available; gracefully fall back to input speed model
        local speed_kmh = -1.0
        if ram and ram.speed_kmh ~= nil then
            if in_game then
                speed_kmh = ram.speed_kmh
                speed_norm = math.min(1.05, math.max(0.0, ram.speed_kmh / OUTRUN_MAX_KMH))
            else
                speed_kmh = 0.0
                speed_norm = 0.0
            end
        else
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
        end

        local ffb, road_curve = read_native_ffb()
        smooth_ffb = smooth_ffb + (ffb - smooth_ffb) * 0.4

        -- Combine OutRun RAM feedback with universal cornering/FFB fallback
        local corner_load = math.abs(smooth_steer) * speed_norm
        local skid = 0.0
        if corner_load > 0.55 then
            skid = math.min(1.0, (corner_load - 0.55) * 2.5)
        end
        if ram and ram.skid ~= nil and ram.skid > skid and speed_norm > 0.25 then
            skid = ram.skid
        end

        local offroad = (smooth_ffb > 0.15 and speed_norm > 0.1) and smooth_ffb or 0.0
        if ram and ram.offroad ~= nil and speed_norm > 0.05 then
            offroad = math.max(offroad, ram.offroad)
        end

        local crash_impulse = (ram and ram.crash) or 0.0
        if smooth_ffb > 0.85 and speed_norm < 0.2 then
            crash_impulse = math.max(crash_impulse, 0.5)
        end
        crash_env = math.max(crash_impulse, crash_env * 0.88)
        if crash_env < 0.02 then crash_env = 0.0 end

        local payload = string.format(
            '{"rom":"%s","inputs":"%s","in_game":%s,"speed_kmh":%.2f,"speed_norm":%.4f,"steer":%.4f,"throttle":%.4f,"brake":%.4f,"road_curve":%.4f,"gear":"%d","skid":%.4f,"offroad":%.4f,"crash":%.4f,"ffb":%.4f}\n',
            rom_name,
            sanitize_json_str(inputs_summary),
            in_game and "true" or "false",
            finite(speed_kmh, -1.0),
            finite(speed_norm, 0.0),
            finite(smooth_steer, 0.0),
            finite(gas, 0.0),
            finite(brake, 0.0),
            finite(road_curve, 0.0),
            gear_num,
            finite(skid, 0.0),
            finite(offroad, 0.0),
            finite(crash_env, 0.0),
            finite(smooth_ffb, 0.0)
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
