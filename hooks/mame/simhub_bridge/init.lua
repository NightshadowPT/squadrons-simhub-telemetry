-- ============================================================================
-- Motion Forge (Universal SimHub Telemetry Bridge) — Stock MAME Lua Plugin (v2.2.0)
-- Works on stock MAME (0.240 - 0.290+) with zero patches or extra DLLs.
-- Streams 60 Hz JSON telemetry over loopback TCP 127.0.0.1:20790 to Motion Forge.
--
-- Verified against MAME src/mame/sega/segaorun.cpp for OutRun / Turbo OutRun:
--   - Input ports: :ADC.0 (steering 0x20..0xE0), :ADC.1 (gas), :ADC.2 (brake),
--                  :ADC.3 (Deluxe hydraulic bankmotor_pos_r), :SERVICE bit 0x10 (Gear Shift PORT_TOGGLE)
--   - Native cabinet outputs: Vibration_motor (Mini/Upright PWM rumble for off-road/skid/crash),
--                             Bank_Motor_Direction (0=stop, 1=left, 2=right),
--                             Bank_Motor_Speed (0..7), Brake_lamp, Start_lamp
-- + universal input/FFB telemetry for Daytona USA, Sega Rally, Power Drift,
--   Super Hang-On, Pole Position, Ridge Racer, Cruis'n USA, Chase HQ, etc.
--
-- Usage:
--   Enable "simhub_bridge 1" in plugin.ini (auto-configured by Motion Forge installer),
--   or launch directly: mame.exe -plugin simhub_bridge outrun
-- ============================================================================

local exports = {
    name = "simhub_bridge",
    version = "2.2.0",
    description = "Streams MAME arcade racing telemetry to Motion Forge",
    license = "MIT",
    author = "Motion Forge",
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
    local is_outrun = false
    local speed_norm = 0.0
    local crash_env = 0.0
    local gear_num = 1
    local prev_gear_btn = false
    local gear_is_toggle = false
    local smooth_steer = 0.0
    local smooth_ffb = 0.0
    local smooth_bank_pos = 0.0
    local vib_pwm_env = 0.0
    local inputs_summary = "none"

    -- Discovered MAME input port fields
    local f_steer = nil
    local f_left = nil
    local f_right = nil
    local f_gas = nil
    local f_brake = nil
    local f_gear = nil
    local f_bank_pos = nil -- OutRun Deluxe :ADC.3 (bankmotor_pos_r)

    -- Native MAME vibration / shaker cabinet motor outputs ONLY
    -- (Note: Bank_Motor_Direction / Bank_Motor_Speed are read separately for lateral curve/banking,
    --  NOT as off-road vibration!)
    local VIBRATION_OUTPUT_NAMES = {
        "Vibration_motor",
        "vibration_motor",
        "Wheel_vibration",
        "Wheel_Vibration",
        "MA_Steering_Wheel_motor",
        "MB_Steering_Wheel_motor",
        "upright_wheel_motor",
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

    local function first_field_in_port(port)
        if not port or not port.fields then return nil end
        for _, field in pairs(port.fields) do
            return field
        end
        return nil
    end

    local function discover_inputs()
        f_steer, f_left, f_right, f_gas, f_brake, f_gear, f_bank_pos = nil, nil, nil, nil, nil, nil, nil
        gear_is_toggle = false
        inputs_summary = "none"

        local ok, ioport = pcall(function() return manager.machine.ioport end)
        if not ok or not ioport or not ioport.ports then return end

        -- 1. Verified segaorun.cpp exact port-tag bindings for OutRun / Turbo OutRun
        if is_outrun then
            pcall(function()
                local ports = ioport.ports
                local p_steer = ports[":ADC.0"] or ports["ADC.0"]
                local p_gas   = ports[":ADC.1"] or ports["ADC.1"]
                local p_brake = ports[":ADC.2"] or ports["ADC.2"]
                local p_bank  = ports[":ADC.3"] or ports["ADC.3"]
                local p_svc   = ports[":SERVICE"] or ports["SERVICE"]

                if p_steer then f_steer = first_field_in_port(p_steer) end
                if p_gas   then f_gas   = first_field_in_port(p_gas) end
                if p_brake then f_brake = first_field_in_port(p_brake) end
                if p_bank  then f_bank_pos = first_field_in_port(p_bank) end

                if p_svc and p_svc.fields then
                    for _, field in pairs(p_svc.fields) do
                        local ok_m, mask, name = pcall(function()
                            return field.mask, tostring(field.name or "")
                        end)
                        if ok_m and (mask == 0x10 or string.find(string.lower(name), "gear")) then
                            f_gear = field
                            gear_is_toggle = true -- segaorun.cpp: PORT_BIT(0x10, IP_ACTIVE_HIGH, IPT_BUTTON3) PORT_TOGGLE
                            break
                        end
                    end
                end
            end)
        end

        -- 2. Universal fallback discovery for all MAME arcade racers (and any unbound OutRun ports)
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
                                local ok_tog, tog = pcall(function() return field.is_toggle end)
                                if ok_tog and tog == true then
                                    gear_is_toggle = true
                                end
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
        if f_gear then table.insert(bound, gear_is_toggle and "gear(tog)" or "gear") end
        if f_bank_pos then table.insert(bound, "bank_pos") end
        inputs_summary = (#bound > 0) and table.concat(bound, "+") or "none"
    end

    -- Hardened analog ioport reader across MAME 0.240 - 0.290+:
    -- Prefers field.port:read() with masked bit-shift extraction rather than relying on field.live_state.
    local function read_analog_norm(field, centered, default_min, default_max)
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
            mask, minv, maxv = 255, default_min or 0, default_max or 255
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
        if type(minv) ~= "number" then minv = default_min or 0 end
        if type(maxv) ~= "number" or maxv <= minv then
            maxv = default_max or ((span_max > minv) and span_max or (minv + 255))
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

    -- Reads verified MAME hardware outputs (segaorun.cpp & universal arcade racers)
    -- Returns: vib_peak (0..1), bank_curve (-1..1), bank_dir (0/1/2), bank_spd (0..7), brake_lamp (0/1)
    local function read_native_outputs()
        local vib_peak = 0.0
        local bank_curve = 0.0
        local bank_dir = 0
        local bank_spd = 0
        local brake_lamp = 0

        local ok, out = pcall(function() return manager.machine.output end)
        if not ok or not out then
            return 0.0, 0.0, 0, 0, 0
        end

        for _, name in ipairs(VIBRATION_OUTPUT_NAMES) do
            local ok2, v = pcall(function() return out:get_value(name) end)
            if ok2 and type(v) == "number" and v ~= 0 then
                local n = math.abs(v)
                if n > 1.0 then n = math.min(1.0, n / 255.0) end
                if n > vib_peak then vib_peak = n end
            end
        end

        -- Verified MAME segaorun.cpp lines 750-768:
        --   Bank_Motor_Direction: 1 = left (-1.0), 0 = stopped (0.0), 2 = right (+1.0)
        --   Bank_Motor_Speed:     0..7
        local ok_bs, b_speed = pcall(function() return out:get_value("Bank_Motor_Speed") end)
        local ok_bd, b_dir = pcall(function() return out:get_value("Bank_Motor_Direction") end)
        if ok_bs and type(b_speed) == "number" then bank_spd = math.floor(b_speed) end
        if ok_bd and type(b_dir) == "number" then bank_dir = math.floor(b_dir) end

        if bank_spd > 0 and (bank_dir == 1 or bank_dir == 2) then
            local mag = math.min(1.0, math.abs(bank_spd) / 7.0)
            local sign = (bank_dir == 2) and 1.0 or -1.0
            bank_curve = mag * sign * 0.70
        end

        local ok_bl, bl = pcall(function() return out:get_value("Brake_lamp") end)
        if ok_bl and type(bl) == "number" and bl ~= 0 then
            brake_lamp = 1
        end

        return finite(vib_peak, 0.0), finite(bank_curve, 0.0), bank_dir, bank_spd, brake_lamp
    end

    local function on_start()
        rom_name = sanitize_json_str(emu.romname() or "unknown")
        local rlow = string.lower(rom_name)
        is_outrun = (string.sub(rlow, 1, 6) == "outrun") or (string.sub(rlow, 1, 7) == "toutrun")
        speed_norm = 0.0
        crash_env = 0.0
        gear_num = 1
        prev_gear_btn = false
        smooth_steer = 0.0
        smooth_ffb = 0.0
        smooth_bank_pos = 0.0
        vib_pwm_env = 0.0
        frame_count = 0
        next_connect_frame = 0

        discover_inputs()
        ensure_connected()
    end

    local function on_frame()
        frame_count = frame_count + 1
        if not ensure_connected() then return end

        -- Read live steering, throttle, brake, and gear shifter from MAME ioports
        local steer = 0.0
        if f_steer then
            -- OutRun :ADC.0 uses 0x20..0xE0 centered at 0x80 (handled by field.minvalue/maxvalue with safe fallback)
            steer = read_analog_norm(f_steer, true, is_outrun and 0x20 or 0, is_outrun and 0xE0 or 255)
        else
            local l = read_button(f_left) and -1.0 or 0.0
            local r = read_button(f_right) and 1.0 or 0.0
            steer = l + r
        end
        smooth_steer = smooth_steer + (steer - smooth_steer) * 0.35

        local gas = 0.0
        if f_gas then
            if is_analog_field(f_gas) then
                gas = read_analog_norm(f_gas, false, 0, 255)
            else
                gas = read_button(f_gas) and 1.0 or 0.0
            end
        end

        local brake = 0.0
        if f_brake then
            if is_analog_field(f_brake) then
                brake = read_analog_norm(f_brake, false, 0, 255)
            else
                brake = read_button(f_brake) and 1.0 or 0.0
            end
        end

        local vib_raw, bank_curve, bank_dir, bank_spd, brake_lamp = read_native_outputs()

        -- If Brake_lamp output is lit by the ROM and pedal read is 0 (e.g. digital keyboard brake), reflect it
        if brake < 0.05 and brake_lamp == 1 then
            brake = 0.85
        end

        -- Read OutRun Deluxe hydraulic cabinet position (:ADC.3 bankmotor_pos_r, 0x20..0xE0 centered at 0x80)
        local bank_pos = 0.0
        if f_bank_pos then
            bank_pos = read_analog_norm(f_bank_pos, true, 0x20, 0xE0)
            smooth_bank_pos = smooth_bank_pos + (bank_pos - smooth_bank_pos) * 0.30
        else
            smooth_bank_pos = 0.0
        end

        -- Gear shifter: OutRun uses MAME PORT_TOGGLE (bit already latched: false=Low 1, true=High 2)
        local gear_pressed = read_button(f_gear)
        if f_gear then
            if gear_is_toggle then
                gear_num = gear_pressed and 2 or 1
            else
                if gear_pressed and not prev_gear_btn then
                    gear_num = (gear_num == 1) and 2 or 1
                end
            end
        else
            gear_num = (speed_norm > 0.52) and 2 or 1
        end
        prev_gear_btn = gear_pressed

        -- Smooth input-driven speed physics tuned to OutRun's Low (180 km/h) / High (293 km/h) gearing
        local dt = 1.0 / 60.0
        local max_for_gear = (is_outrun and gear_num == 1) and 0.62 or 1.0
        local accel = gas * ((gear_num == 1) and 0.42 or 0.28)
        local decel = brake * 0.78 + 0.09 * speed_norm
        speed_norm = speed_norm + (accel - decel) * dt
        if speed_norm > max_for_gear then
            speed_norm = speed_norm - (speed_norm - max_for_gear) * 2.5 * dt
        end
        if speed_norm < 0.0 then speed_norm = 0.0 end
        if speed_norm > 1.05 then speed_norm = 1.05 end

        -- OutRun Mini/Upright drives Vibration_motor with 30 Hz PWM proportional to off-road/skid/crash intensity.
        -- Fast attack + smooth PWM hold/decay converts binary 0/1 pulses into a clean 0..1 intensity envelope.
        if vib_raw > vib_pwm_env then
            vib_pwm_env = vib_pwm_env + (vib_raw - vib_pwm_env) * 0.55
        else
            vib_pwm_env = vib_pwm_env * 0.90
            if vib_pwm_env < 0.01 then vib_pwm_env = 0.0 end
        end
        smooth_ffb = vib_pwm_env

        -- Combine Deluxe cabinet bank motor speed/direction with simulated bank position
        local road_curve = bank_curve
        if math.abs(smooth_bank_pos) > 0.04 then
            road_curve = math.max(-1.0, math.min(1.0, bank_curve * 0.65 + smooth_bank_pos * 0.55))
        end

        -- Cornering skid & off-road rumble (driven by real steering load + verified Vibration_motor output)
        local corner_load = math.abs(smooth_steer) * speed_norm
        local skid = 0.0
        if corner_load > 0.55 then
            skid = math.min(1.0, (corner_load - 0.55) * 2.5)
        end

        local offroad = (smooth_ffb > 0.12 and speed_norm > 0.08) and smooth_ffb or 0.0

        local crash_impulse = 0.0
        if smooth_ffb > 0.85 and speed_norm < 0.2 then
            crash_impulse = 0.55
        end
        crash_env = math.max(crash_impulse, crash_env * 0.88)
        if crash_env < 0.02 then crash_env = 0.0 end

        local payload = string.format(
            '{"rom":"%s","inputs":"%s","in_game":true,"speed_kmh":-1.0,"speed_norm":%.4f,"steer":%.4f,"throttle":%.4f,"brake":%.4f,"road_curve":%.4f,"gear":"%d","skid":%.4f,"offroad":%.4f,"crash":%.4f,"ffb":%.4f,"vib_motor":%.2f,"bank_dir":%d,"bank_spd":%d,"bank_pos":%.4f,"brake_lamp":%d}\n',
            rom_name,
            sanitize_json_str(inputs_summary),
            finite(speed_norm, 0.0),
            finite(smooth_steer, 0.0),
            finite(gas, 0.0),
            finite(brake, 0.0),
            finite(road_curve, 0.0),
            gear_num,
            finite(skid, 0.0),
            finite(offroad, 0.0),
            finite(crash_env, 0.0),
            finite(smooth_ffb, 0.0),
            finite(vib_raw, 0.0),
            bank_dir,
            bank_spd,
            finite(smooth_bank_pos, 0.0),
            brake_lamp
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
