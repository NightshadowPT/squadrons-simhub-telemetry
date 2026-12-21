-- ============================================================================
-- Power Drift / Super Monaco GP / OutRunners Adapter (genre = "racing")
-- Verified MAME ports & outputs:
--   pdrift (segaybd.cpp):
--     :ADC.5 Steer (0x20..0xe0), :ADC.4 Gas (0..255), :ADC.3 Brake (0..255),
--     :GENERAL 0x20 (IP_ACTIVE_HIGH PORT_TOGGLE Gear Shift),
--     Outputs: bank_motor_position (1..7, (v-4)/3 -> motor_x/road_curve),
--              vibration_motor (0..7 -> /7 ffb), upright_wheel_motor (0/1)
--   smgp (segaxbd.cpp):
--     :mainpcb:ADC0 Steer (0x38..0xc8), :mainpcb:ADC1 Gas (0x38..0xb8),
--     :mainpcb:ADC2 Brake (0x28..0xa8), :mainpcb:IO1PORTA 0x10 Shift Down / 0x20 Shift Up
--   orunners (segas32.cpp):
--     Universal P1 input scan + MA_Steering_Wheel_motor / Vibration_motor output
-- ============================================================================

local adapter = {
    id = "powerdrift",
    name = "Power Drift / Super Monaco GP / OutRunners",
    genre = "racing",
    rom_prefixes = { "pdrift", "smgp", "orunners", "orunner" }
}

local function discover_orunners_fields()
    local f_steer, f_gas, f_brake, f_gear, f_left, f_right = nil, nil, nil, nil, nil, nil
    local gear_is_toggle = false
    local ok, ioport = pcall(function() return manager.machine.ioport end)
    if ok and ioport and ioport.ports then
        pcall(function()
            for _, port in pairs(ioport.ports) do
                if port and port.fields then
                    for _, field in pairs(port.fields) do
                        local ok_m, tc, name = pcall(function()
                            return tostring(field.type_class or ""), tostring(field.name or "")
                        end)
                        if ok_m then
                            local tl = string.lower(tc .. " " .. name)
                            local is_p2 = string.find(tl, "p2 ", 1, true) ~= nil
                                or string.find(tl, "player 2", 1, true) ~= nil
                            if not is_p2 then
                                if not f_steer and (string.find(tl, "paddle", 1, true) or string.find(tl, "dial", 1, true) or string.find(tl, "wheel", 1, true) or string.find(tl, "steer", 1, true)) then
                                    f_steer = field
                                elseif not f_gas and (string.find(tl, "pedal", 1, true) or string.find(tl, "accel", 1, true) or string.find(tl, "gas", 1, true)) and not string.find(tl, "2", 1, true) and not string.find(tl, "brake", 1, true) then
                                    f_gas = field
                                elseif not f_brake and (string.find(tl, "brake", 1, true) or string.find(tl, "pedal 2", 1, true)) then
                                    f_brake = field
                                elseif not f_gear and (string.find(tl, "shift", 1, true) or string.find(tl, "gear", 1, true)) then
                                    f_gear = field
                                    local ok_tog, tog = pcall(function() return field.is_toggle end)
                                    if ok_tog and tog == true then gear_is_toggle = true end
                                elseif not f_left and string.find(tl, "p1 left", 1, true) then
                                    f_left = field
                                elseif not f_right and string.find(tl, "p1 right", 1, true) then
                                    f_right = field
                                end
                            end
                        end
                    end
                end
            end
        end)
    end
    return f_steer, f_gas, f_brake, f_gear, gear_is_toggle, f_left, f_right
end

function adapter.discover(ctx)
    local variant = "pdrift"
    if ctx.starts_with(ctx.rom, "smgp") then
        variant = "smgp"
    elseif ctx.starts_with(ctx.rom, "orunner") then
        variant = "orunners"
    end

    local st = {
        variant = variant,
        f_steer = nil,
        f_gas = nil,
        f_brake = nil,
        f_gear = nil,
        f_left = nil,
        f_right = nil,
        gear_is_toggle = false,
        prev_gear_btn = false,
        prev_up = false,
        prev_down = false,
        gear_num = 1,
        speed_norm = 0.0,
        smooth_steer = 0.0,
        smooth_bank = 0.0,
        vib_env = 0.0,
        crash_env = 0.0,
        inputs = "none"
    }

    local bound = {}
    if variant == "pdrift" then
        st.f_steer = ctx.field_first(":ADC.5")
        st.f_gas = ctx.field_first(":ADC.4")
        st.f_brake = ctx.field_first(":ADC.3")
        if st.f_steer then table.insert(bound, "steer") end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
        if ctx.port(":GENERAL") then table.insert(bound, "gear(tog)") end
    elseif variant == "smgp" then
        st.f_steer = ctx.field_first(":mainpcb:ADC0")
        st.f_gas = ctx.field_first(":mainpcb:ADC1")
        st.f_brake = ctx.field_first(":mainpcb:ADC2")
        if st.f_steer then table.insert(bound, "steer") end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
        if ctx.port(":mainpcb:IO1PORTA") then table.insert(bound, "shift(7sp)") end
    else
        st.f_steer, st.f_gas, st.f_brake, st.f_gear, st.gear_is_toggle, st.f_left, st.f_right = discover_orunners_fields()
        if st.f_steer then
            table.insert(bound, "steer")
        elseif st.f_left or st.f_right then
            table.insert(bound, "steer(btn)")
        end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
        if st.f_gear then table.insert(bound, st.gear_is_toggle and "gear(tog)" or "gear") end
    end

    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"
    return st
end

function adapter.sample(ctx, st)
    local steer_raw = 0.0
    local gas = 0.0
    local brake = 0.0
    local motor_x = 0.0
    local vib_raw = 0.0

    if st.variant == "pdrift" then
        steer_raw = ctx.read_analog(st.f_steer, true, 0x20, 0xE0, false)
        gas = ctx.read_analog(st.f_gas, false, 0, 255, false)
        brake = ctx.read_analog(st.f_brake, false, 0, 255, false)

        -- :GENERAL 0x20 is IP_ACTIVE_HIGH PORT_TOGGLE Gear Shift
        local gear_high = ctx.read_port_bit(":GENERAL", 0x20, false)
        st.gear_num = gear_high and 2 or 1

        -- Verified segaybd.cpp outputs: bank_motor_position (1..7, center 4), vibration_motor (0..7), upright_wheel_motor (0/1)
        local bank_pos = math.floor(ctx.output("bank_motor_position"))
        if bank_pos >= 1 and bank_pos <= 7 then
            local target_bank = ctx.clamp((bank_pos - 4.0) / 3.0, -1.0, 1.0)
            st.smooth_bank = st.smooth_bank + (target_bank - st.smooth_bank) * 0.35
        else
            st.smooth_bank = st.smooth_bank * 0.85
            if math.abs(st.smooth_bank) < 0.01 then st.smooth_bank = 0.0 end
        end
        motor_x = st.smooth_bank

        local vib_spd = ctx.clamp(math.abs(ctx.output("vibration_motor")) / 7.0, 0.0, 1.0)
        local upright_vib = (ctx.output("upright_wheel_motor") ~= 0) and 0.75 or 0.0
        vib_raw = math.max(vib_spd, upright_vib)
    elseif st.variant == "smgp" then
        steer_raw = ctx.read_analog(st.f_steer, true, 0x38, 0xC8, false)
        gas = ctx.read_analog(st.f_gas, false, 0x38, 0xB8, false)
        brake = ctx.read_analog(st.f_brake, false, 0x28, 0xA8, false)

        -- :mainpcb:IO1PORTA IP_ACTIVE_LOW: 0x10 Shift Down, 0x20 Shift Up (7-speed F1)
        local shift_dn = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x10, true)
        local shift_up = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x20, true)
        if shift_up and not st.prev_up and st.gear_num < 7 then
            st.gear_num = st.gear_num + 1
        end
        if shift_dn and not st.prev_down and st.gear_num > 1 then
            st.gear_num = st.gear_num - 1
        end
        st.prev_up = shift_up
        st.prev_down = shift_dn
    else
        -- OutRunners (universal P1 controls + MA_Steering_Wheel_motor output)
        if st.f_steer then
            steer_raw = ctx.read_analog(st.f_steer, true, 0, 255, nil)
        else
            local l = ctx.read_button(st.f_left) and -1.0 or 0.0
            local r = ctx.read_button(st.f_right) and 1.0 or 0.0
            steer_raw = l + r
        end
        if st.f_gas then
            gas = ctx.is_analog(st.f_gas) and ctx.read_analog(st.f_gas, false, 0, 255, nil)
                or (ctx.read_button(st.f_gas) and 1.0 or 0.0)
        end
        if st.f_brake then
            brake = ctx.is_analog(st.f_brake) and ctx.read_analog(st.f_brake, false, 0, 255, nil)
                or (ctx.read_button(st.f_brake) and 1.0 or 0.0)
        end

        local gear_pressed = ctx.read_button(st.f_gear)
        if st.f_gear then
            if st.gear_is_toggle then
                st.gear_num = gear_pressed and 2 or 1
            elseif gear_pressed and not st.prev_gear_btn then
                st.gear_num = (st.gear_num == 1) and 2 or 1
            end
        else
            st.gear_num = (st.speed_norm > 0.52) and 2 or 1
        end
        st.prev_gear_btn = gear_pressed

        local ma = math.abs(ctx.output("MA_Steering_Wheel_motor"))
        local vib = math.abs(ctx.output("Vibration_motor"))
        if ma > 1.0 then ma = ctx.clamp(ma / 255.0, 0.0, 1.0) end
        if vib > 1.0 then vib = ctx.clamp(vib / 255.0, 0.0, 1.0) end
        vib_raw = math.max(ma, vib)
    end

    st.smooth_steer = st.smooth_steer + (steer_raw - st.smooth_steer) * 0.35

    if vib_raw > st.vib_env then
        st.vib_env = st.vib_env + (vib_raw - st.vib_env) * 0.55
    else
        st.vib_env = st.vib_env * 0.88
        if st.vib_env < 0.01 then st.vib_env = 0.0 end
    end

    local dt = ctx.dt
    local max_for_gear = 1.0
    if st.variant == "pdrift" or st.variant == "orunners" then
        max_for_gear = (st.gear_num == 1) and 0.64 or 1.0
    elseif st.variant == "smgp" then
        max_for_gear = ctx.clamp(0.28 + (st.gear_num / 7.0) * 0.72, 0.35, 1.0)
    end

    local accel = gas * 0.40
    local decel = brake * 0.82 + 0.09 * st.speed_norm
    st.speed_norm = st.speed_norm + (accel - decel) * dt
    if st.speed_norm > max_for_gear then
        st.speed_norm = st.speed_norm - (st.speed_norm - max_for_gear) * 2.5 * dt
    end
    st.speed_norm = ctx.clamp(st.speed_norm, 0.0, 1.05)

    local corner_load = math.abs(st.smooth_steer) * st.speed_norm
    local skid = (corner_load > 0.52) and ctx.clamp((corner_load - 0.52) * 2.4, 0.0, 1.0) or 0.0
    local offroad = (st.vib_env > 0.12 and st.speed_norm > 0.08) and st.vib_env or 0.0

    local crash_imp = (st.vib_env > 0.85 and st.speed_norm < 0.20) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end

    return {
        genre = "racing",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_steer,
        throttle = gas,
        brake = brake,
        road_curve = motor_x,
        gear = tostring(st.gear_num),
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.vib_env,
        boost = false,
        turbo = false,
        siren = false,
        pitch = 0.0,
        roll = 0.0,
        yaw = 0.0,
        lean = 0.0,
        motor_x = motor_x,
        motor_y = 0.0,
        motor_z = 0.0,
        weapons = false,
        missile = false,
        hit = 0.0
    }
end

return adapter
