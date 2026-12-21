-- ============================================================================
-- Sega Combat Jet & Rail Chase Adapter (segaxbd.cpp & segaybd.cpp):
--   aburner / aburner2  (genre = "flight")
--   gloc / strkfgtr     (genre = "flight", real hydraulic piston outputs!)
--   rchase              (genre = "space",  dynamic per-ROM genre override!)
-- Verified MAME ports & outputs:
--   aburner*: :mainpcb:ADC0 Stick X (0x20..0xe0), :mainpcb:ADC1 Stick Y (0x40..0xc0, PORT_REVERSE),
--             :mainpcb:ADC2 Throttle (0..255), :mainpcb:IO1PORTA (IP_ACTIVE_LOW) 0x10 Vulcan / 0x20 Missile,
--             lamp1 Danger, lamp2 Altitude Warning, throttle > 0.85 -> afterburner boost
--   gloc/strkfgtr: :ADC.5 Stick X (0x20..0xe0), :ADC.3 Stick Y (0x40..0xc0, PORT_REVERSE),
--             :ADC.4 Throttle (0..255), :GENERAL (IP_ACTIVE_LOW) 0x01 After Burner / 0x10 Vulcan / 0x20 Missile,
--             left_motor_position_nor & right_motor_position_nor (2..28, center 15 -> avg=motor_y, diff=motor_x),
--             crash_lamp -> hit, danger_lamp -> ffb
--   rchase:   :ADC.0 / :ADC.1 P1 Gun X/Y (0..255), :GENERAL 0x02 P1 Fire, P1_Gun_Recoil -> weapons/ffb
-- ============================================================================

local adapter = {
    id = "afterburner",
    name = "After Burner / G-LOC / Strike Fighter / Rail Chase",
    genre = "flight",
    rom_prefixes = { "aburner", "aburner2", "gloc", "strkfgtr", "rchase" }
}

function adapter.discover(ctx)
    local is_rchase = ctx.starts_with(ctx.rom, "rchase")
    local is_yboard_jet = ctx.starts_with(ctx.rom, "gloc") or ctx.starts_with(ctx.rom, "strkfgtr")
    local is_r360 = ctx.starts_with(ctx.rom, "glocr360")

    local st = {
        is_rchase = is_rchase,
        is_yboard_jet = is_yboard_jet,
        is_r360 = is_r360,
        genre = is_rchase and "space" or "flight",
        f_x = nil,
        f_y = nil,
        f_throttle = nil,
        smooth_x = 0.0,
        smooth_y = 0.0,
        smooth_mx = 0.0,
        smooth_my = 0.0,
        speed_norm = 0.65,
        hit_env = 0.0,
        recoil_env = 0.0,
        inputs = "none"
    }

    local bound = {}
    if is_rchase then
        st.f_x = ctx.field_first(":ADC.0")
        st.f_y = ctx.field_first(":ADC.1")
        if st.f_x then table.insert(bound, "gun_x") end
        if st.f_y then table.insert(bound, "gun_y") end
        if ctx.port(":GENERAL") then table.insert(bound, "fire") end
    elseif is_yboard_jet then
        st.f_x = ctx.field_first(":ADC.5")
        st.f_y = ctx.field_first(":ADC.3")
        st.f_throttle = ctx.field_first(":ADC.4")
        if st.f_x then table.insert(bound, "stick_x") end
        if st.f_y then table.insert(bound, "stick_y(rev)") end
        if st.f_throttle then table.insert(bound, "throttle") end
        if ctx.port(":GENERAL") then table.insert(bound, "ab+vulcan+missile") end
    else
        -- aburner / aburner2 (segaxbd.cpp :mainpcb: prefix!)
        st.f_x = ctx.field_first(":mainpcb:ADC0")
        st.f_y = ctx.field_first(":mainpcb:ADC1")
        st.f_throttle = ctx.field_first(":mainpcb:ADC2")
        if st.f_x then table.insert(bound, "stick_x") end
        if st.f_y then table.insert(bound, "stick_y(rev)") end
        if st.f_throttle then table.insert(bound, "throttle") end
        if ctx.port(":mainpcb:IO1PORTA") then table.insert(bound, "vulcan+missile") end
    end

    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"
    return st
end

function adapter.sample(ctx, st)
    if st.is_rchase then
        local ax = ctx.read_analog(st.f_x, true, 0, 255, false)
        local ay = ctx.read_analog(st.f_y, true, 0, 255, false)
        st.smooth_x = st.smooth_x + (ax - st.smooth_x) * 0.35
        st.smooth_y = st.smooth_y + (ay - st.smooth_y) * 0.35

        local fire_btn = ctx.read_port_bit(":GENERAL", 0x02, true)
        local recoil_out = (ctx.output("P1_Gun_Recoil") ~= 0)
        local weapons = fire_btn or recoil_out

        local rec_target = recoil_out and 0.75 or (fire_btn and 0.35 or 0.0)
        if rec_target > st.recoil_env then
            st.recoil_env = rec_target
        else
            st.recoil_env = st.recoil_env * 0.85
            if st.recoil_env < 0.01 then st.recoil_env = 0.0 end
        end

        return {
            genre = "space",
            inputs = st.inputs,
            in_game = true,
            speed_kmh = -1.0,
            speed_norm = 0.70,
            rpm_norm = -1.0,
            steer = st.smooth_x,
            throttle = 0.70,
            brake = 0.0,
            road_curve = 0.0,
            gear = "1",
            skid = 0.0,
            offroad = 0.0,
            crash = 0.0,
            ffb = st.recoil_env,
            boost = false,
            turbo = false,
            siren = false,
            pitch = -st.smooth_y * 0.70,
            roll = st.smooth_x * 0.65,
            yaw = st.smooth_x,
            lean = 0.0,
            motor_x = 0.0,
            motor_y = 0.0,
            motor_z = 0.0,
            weapons = weapons,
            missile = false,
            hit = 0.0
        }
    end

    local raw_x, raw_y, throttle, weapons, missile, boost
    local motor_x, motor_y, ffb, hit_imp = 0.0, 0.0, 0.0, 0.0

    if st.is_yboard_jet then
        -- G-LOC / Strike Fighter (segaybd.cpp)
        local xmin, xmax = st.is_r360 and 0x00 or 0x20, st.is_r360 and 0xFF or 0xE0
        local ymin, ymax = st.is_r360 and 0x00 or 0x40, st.is_r360 and 0xFF or 0xC0
        raw_x = ctx.read_analog(st.f_x, true, xmin, xmax, false)
        raw_y = ctx.read_analog(st.f_y, true, ymin, ymax, true) -- PORT_REVERSE verified in segaybd.cpp
        throttle = st.f_throttle and ctx.read_analog(st.f_throttle, false, 0, 255, false) or 0.68

        local ab_btn = ctx.read_port_bit(":GENERAL", 0x01, true)
        weapons = ctx.read_port_bit(":GENERAL", 0x10, true)
        missile = ctx.read_port_bit(":GENERAL", 0x20, true)
        boost = ab_btn or (throttle > 0.88)

        -- Real hydraulic piston outputs: left_motor_position_nor & right_motor_position_nor (2..28, center 15)
        local l_pos = ctx.output("left_motor_position_nor")
        local r_pos = ctx.output("right_motor_position_nor")
        if l_pos > 0 and r_pos > 0 then
            local l_norm = ctx.clamp((l_pos - 15.0) / 13.0, -1.0, 1.0)
            local r_norm = ctx.clamp((r_pos - 15.0) / 13.0, -1.0, 1.0)
            motor_y = ctx.clamp((l_norm + r_norm) * 0.5, -1.0, 1.0)
            motor_x = ctx.clamp((l_norm - r_norm) * 0.5, -1.0, 1.0)
        end

        local l_spd = ctx.output("left_motor_speed")
        local r_spd = ctx.output("right_motor_speed")
        local motor_rumble = ctx.clamp(math.max(math.abs(l_spd), math.abs(r_spd)) / 7.0, 0.0, 1.0) * 0.35

        local crash_lamp = ctx.output("crash_lamp") ~= 0
        local danger_lamp = ctx.output("danger_lamp") ~= 0
        if crash_lamp then hit_imp = 0.90 end
        ffb = math.max(motor_rumble, danger_lamp and 0.40 or 0.0, weapons and 0.25 or 0.0)
    else
        -- After Burner / After Burner II (segaxbd.cpp)
        raw_x = ctx.read_analog(st.f_x, true, 0x20, 0xE0, false)
        raw_y = ctx.read_analog(st.f_y, true, 0x40, 0xC0, true) -- PORT_REVERSE verified in segaxbd.cpp
        throttle = st.f_throttle and ctx.read_analog(st.f_throttle, false, 0, 255, false) or 0.65

        weapons = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x10, true)
        missile = ctx.read_port_bit(":mainpcb:IO1PORTA", 0x20, true)
        boost = throttle > 0.85

        local danger_lamp = ctx.output("lamp1") ~= 0
        local alt_warn = ctx.output("lamp2") ~= 0
        ffb = math.max((danger_lamp or alt_warn) and 0.35 or 0.0, weapons and 0.25 or 0.0)
    end

    st.smooth_x = st.smooth_x + (raw_x - st.smooth_x) * 0.38
    st.smooth_y = st.smooth_y + (raw_y - st.smooth_y) * 0.38
    st.smooth_mx = st.smooth_mx + (motor_x - st.smooth_mx) * 0.35
    st.smooth_my = st.smooth_my + (motor_y - st.smooth_my) * 0.35

    st.hit_env = math.max(hit_imp, st.hit_env * 0.86)
    if st.hit_env < 0.02 then st.hit_env = 0.0 end

    local target_spd = 0.45 + throttle * 0.55 + (boost and 0.25 or 0.0)
    st.speed_norm = st.speed_norm + (target_spd - st.speed_norm) * (2.8 * ctx.dt)
    st.speed_norm = ctx.clamp(st.speed_norm, 0.25, 1.30)

    local pitch = -st.smooth_y -- -1 pull back (nose up), +1 push forward (nose down)

    return {
        genre = "flight",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = throttle,
        brake = 0.0,
        road_curve = 0.0,
        gear = boost and "2" or "1",
        skid = 0.0,
        offroad = 0.0,
        crash = st.hit_env,
        ffb = math.max(ffb, st.hit_env),
        boost = boost,
        turbo = boost,
        siren = false,
        pitch = pitch,
        roll = st.smooth_x,
        yaw = st.smooth_x * 0.25,
        lean = 0.0,
        motor_x = st.smooth_mx,
        motor_y = st.smooth_my,
        motor_z = 0.0,
        weapons = weapons,
        missile = missile,
        hit = st.hit_env
    }
end

return adapter
