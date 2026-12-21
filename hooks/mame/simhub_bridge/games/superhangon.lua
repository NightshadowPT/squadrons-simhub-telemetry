-- ============================================================================
-- Sega Arcade Motorcycles Adapter (genre = "bike"):
--   shangon / shangupb (segaorun.cpp :ADC.0/.1/.2 + :UNKNOWN 0x20,
--                       AND segahang.cpp :ADC0/.1/.2 + :SERVICE 0x20!)
--   hangon             (segahang.cpp :ADC0/.1/.2)
--   enduror / endurob* (segahang.cpp :ADC3 lean, :ADC0 gas, :ADC1 brake, :ADC2 wheelie pitch)
--   gprider            (segaxbd.cpp :mainpcb:ADC0/.1/.2 + :mainpcb:IO1PORTA shift down/up)
--   abcop              (segaxbd.cpp :mainpcb:ADC0/.1 + :mainpcb:IO1PORTA 0x20 jump)
-- ============================================================================

local adapter = {
    id = "superhangon",
    name = "Super Hang-On / Hang-On / Enduro Racer / GP Rider / A.B. Cop",
    genre = "bike",
    rom_prefixes = { "shangon", "shangupb", "hangon", "enduror", "endurob", "gprider", "abcop" }
}

function adapter.discover(ctx)
    local variant = "shangon"
    if ctx.starts_with(ctx.rom, "gprider") then
        variant = "gprider"
    elseif ctx.starts_with(ctx.rom, "abcop") then
        variant = "abcop"
    elseif ctx.starts_with(ctx.rom, "enduro") then
        variant = "enduror"
    elseif ctx.starts_with(ctx.rom, "hangon") then
        variant = "hangon"
    end

    local st = {
        variant = variant,
        f_lean = nil,
        f_gas = nil,
        f_brake = nil,
        f_wheelie = nil,
        turbo_port = nil,
        speed_norm = 0.0,
        smooth_lean = 0.0,
        smooth_wheelie = 0.0,
        vib_pwm_env = 0.0,
        jump_env = 0.0,
        crash_env = 0.0,
        gear_num = 1,
        prev_up = false,
        prev_down = false,
        prev_jump = false,
        inputs = "none"
    }

    local bound = {}
    if variant == "gprider" then
        st.f_lean = ctx.field_first(":mainpcb:ADC0")
        st.f_gas = ctx.field_first(":mainpcb:ADC1")
        st.f_brake = ctx.field_first(":mainpcb:ADC2")
        if st.f_lean then table.insert(bound, "lean") end
        if st.f_gas then table.insert(bound, "gas(rev)") end
        if st.f_brake then table.insert(bound, "brake(rev)") end
        if ctx.port(":mainpcb:IO1PORTA") then table.insert(bound, "shift") end
    elseif variant == "abcop" then
        st.f_lean = ctx.field_first(":mainpcb:ADC0")
        st.f_gas = ctx.field_first(":mainpcb:ADC1")
        if st.f_lean then table.insert(bound, "lean(rev)") end
        if st.f_gas then table.insert(bound, "accel") end
        if ctx.port(":mainpcb:IO1PORTA") then table.insert(bound, "jump") end
    elseif variant == "enduror" then
        st.f_lean = ctx.field_first(":ADC3")
        st.f_gas = ctx.field_first(":ADC0")
        st.f_brake = ctx.field_first(":ADC1")
        st.f_wheelie = ctx.field_first(":ADC2")
        if st.f_lean then table.insert(bound, "lean(rev)") end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
        if st.f_wheelie then table.insert(bound, "wheelie") end
    elseif variant == "hangon" then
        st.f_lean = ctx.field_first(":ADC0")
        st.f_gas = ctx.field_first(":ADC1")
        st.f_brake = ctx.field_first(":ADC2")
        if st.f_lean then table.insert(bound, "lean(rev)") end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
    else
        -- shangon (segaorun.cpp :ADC.0/.1/.2 + :UNKNOWN) OR shangonro/ho/rb/shangupb (segahang.cpp :ADC0/.1/.2 + :SERVICE)
        st.f_lean = ctx.field_first(":ADC.0") or ctx.field_first(":ADC0")
        st.f_gas = ctx.field_first(":ADC.1") or ctx.field_first(":ADC1")
        st.f_brake = ctx.field_first(":ADC.2") or ctx.field_first(":ADC2")
        if ctx.port(":UNKNOWN") then
            st.turbo_port = ":UNKNOWN"
        elseif ctx.port(":SERVICE") then
            st.turbo_port = ":SERVICE"
        end
        if st.f_lean then table.insert(bound, "lean(rev)") end
        if st.f_gas then table.insert(bound, "gas") end
        if st.f_brake then table.insert(bound, "brake") end
        if st.turbo_port then table.insert(bound, "turbo") end
    end

    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"
    return st
end

function adapter.sample(ctx, st)
    local lean_raw = 0.0
    local gas = 0.0
    local brake = 0.0
    local turbo = false
    local pitch = 0.0
    local motor_z = 0.0

    if st.variant == "gprider" then
        lean_raw = ctx.read_analog(st.f_lean, true, 0x01, 0xFF, false)
        gas = ctx.read_analog(st.f_gas, false, 0x10, 0xEF, true)   -- PORT_REVERSE verified in segaxbd.cpp
        brake = ctx.read_analog(st.f_brake, false, 0x10, 0xEF, true) -- PORT_REVERSE verified in segaxbd.cpp

        local shift_dn = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x10, true)
        local shift_up = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x20, true)
        if shift_up and not st.prev_up and st.gear_num < 6 then
            st.gear_num = st.gear_num + 1
        end
        if shift_dn and not st.prev_down and st.gear_num > 1 then
            st.gear_num = st.gear_num - 1
        end
        st.prev_up = shift_up
        st.prev_down = shift_dn
    elseif st.variant == "abcop" then
        lean_raw = ctx.read_analog(st.f_lean, true, 0x20, 0xE0, true) -- PORT_REVERSE verified in segaxbd.cpp
        gas = ctx.read_analog(st.f_gas, false, 0, 255, false)
        brake = 0.0

        local jump = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x20, true)
        turbo = jump
        if jump and not st.prev_jump then
            st.jump_env = 0.90
        else
            st.jump_env = st.jump_env * 0.88
            if st.jump_env < 0.02 then st.jump_env = 0.0 end
        end
        st.prev_jump = jump
        motor_z = st.jump_env
        pitch = -st.jump_env * 0.65 -- nose up during cyber-bike jump
        st.gear_num = (st.speed_norm > 0.55) and 2 or 1
    elseif st.variant == "enduror" then
        lean_raw = ctx.read_analog(st.f_lean, true, 0x01, 0xFF, true) -- PORT_REVERSE verified in segahang.cpp
        gas = ctx.read_analog(st.f_gas, false, 0, 255, false)
        brake = ctx.read_analog(st.f_brake, false, 0, 255, false)

        if st.f_wheelie then
            -- :ADC2 rest default is 0x20 (~0.125); pulling handlebars back raises value toward 0xFF
            local w_raw = ctx.read_analog(st.f_wheelie, false, 0, 255, false)
            local wheelie = ctx.clamp((w_raw - 0.125) / 0.875, 0.0, 1.0)
            st.smooth_wheelie = st.smooth_wheelie + (wheelie - st.smooth_wheelie) * 0.35
            pitch = -st.smooth_wheelie -- -1 = nose UP (wheelie!)
            motor_z = st.smooth_wheelie * 0.65
        end
        st.gear_num = (st.speed_norm > 0.50) and 2 or 1
    elseif st.variant == "hangon" then
        lean_raw = ctx.read_analog(st.f_lean, true, 0x20, 0xE0, true) -- PORT_REVERSE verified in segahang.cpp
        gas = ctx.read_analog(st.f_gas, false, 0, 255, false)
        brake = ctx.read_analog(st.f_brake, false, 0, 255, false)
        st.gear_num = (st.speed_norm > 0.55) and 2 or 1
    else
        -- Super Hang-On (segaorun.cpp & segahang.cpp variants)
        lean_raw = ctx.read_analog(st.f_lean, true, 0x20, 0xE0, true) -- PORT_REVERSE verified in both drivers
        gas = ctx.read_analog(st.f_gas, false, 0, 255, false)
        brake = ctx.read_analog(st.f_brake, false, 0, 255, false)
        if st.turbo_port then
            turbo = ctx.read_port_bit(st.turbo_port, 0x20, true)
        end
        st.gear_num = turbo and 2 or ((st.speed_norm > 0.58) and 2 or 1)
    end

    st.smooth_lean = st.smooth_lean + (lean_raw - st.smooth_lean) * 0.35

    -- Super Hang-On Vibration_motor output (segaorun.cpp)
    local vib_raw = (ctx.output("Vibration_motor") ~= 0) and 1.0 or 0.0
    if vib_raw > st.vib_pwm_env then
        st.vib_pwm_env = st.vib_pwm_env + (vib_raw - st.vib_pwm_env) * 0.55
    else
        st.vib_pwm_env = st.vib_pwm_env * 0.90
        if st.vib_pwm_env < 0.01 then st.vib_pwm_env = 0.0 end
    end

    -- Motorcycle speed kinematics
    local dt = ctx.dt
    local max_spd = turbo and 1.15 or 1.0
    local accel = gas * 0.44 + (turbo and 0.26 or 0.0)
    local decel = brake * 0.84 + 0.09 * st.speed_norm
    st.speed_norm = st.speed_norm + (accel - decel) * dt
    if st.speed_norm > max_spd then
        st.speed_norm = st.speed_norm - (st.speed_norm - max_spd) * 2.4 * dt
    end
    st.speed_norm = ctx.clamp(st.speed_norm, 0.0, 1.18)

    local corner_load = math.abs(st.smooth_lean) * st.speed_norm
    local skid = (corner_load > 0.72) and ctx.clamp((corner_load - 0.72) * 2.6, 0.0, 1.0) or 0.0
    local offroad = (st.vib_pwm_env > 0.12 and st.speed_norm > 0.08) and st.vib_pwm_env or 0.0
    if st.variant == "enduror" and st.speed_norm > 0.15 then
        offroad = math.max(offroad, 0.25 * st.speed_norm) -- dirt motocross surface feel
    end

    local crash_imp = (st.vib_pwm_env > 0.85 and st.speed_norm < 0.20) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end

    return {
        genre = "bike",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_lean,
        throttle = gas,
        brake = brake,
        road_curve = 0.0,
        gear = tostring(st.gear_num),
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.vib_pwm_env,
        boost = turbo,
        turbo = turbo,
        siren = false,
        pitch = pitch,
        roll = st.smooth_lean,
        yaw = 0.0,
        lean = st.smooth_lean,
        motor_x = 0.0,
        motor_y = 0.0,
        motor_z = motor_z,
        weapons = false,
        missile = false,
        hit = 0.0
    }
end

return adapter
