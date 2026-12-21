-- ============================================================================
-- Taito Z-System Adapter (taito/taito_z.cpp):
--   chasehq, sci, contcirc (genre = "racing")
--   nightstr               (genre = "space" — dynamic per-ROM genre override!)
-- Verified MAME ports & outputs:
--   chasehq:  :STEER (0x20..0xe0), :GAS/:BRAKE (0..7 Cockpit) or :IN1 0x20 / :IN0 0x20 (Upright),
--             :IN1 0x01 Turbo, :IN1 0x10 Shifter (IP_ACTIVE_LOW PORT_TOGGLE: 0=High/2, 1=Low/1),
--             genout5/genout6 -> siren, genout7 -> ffb
--   sci:      :STEER (0x20..0xe0), :IN1 0x20 Gas / :IN0 0x20 Brake / :IN0 0x02 Gun Trigger,
--             :IN1 0x01 Turbo, :IN1 0x10 Shifter, genout5/genout6 -> siren, genout7 -> ffb
--   contcirc: :STEER (0x20..0xe0, PORT_REVERSE), :GAS/:BRAKE (0..7 Cockpit) or :IN0/:IN1 Upright,
--             :IN1 0x10 Shifter
--   nightstr: :STICKX (0..255), :STICKY (0..255, PORT_REVERSE), :IN2 0x40 Fire / 0x80 Aux,
--             Motor_1..3_Direction & Motor_1..3_Speed (0..15) -> motor_x/y/z, lamp6/7 -> hit
-- ============================================================================

local adapter = {
    id = "chasehq",
    name = "Taito Z-System (Chase HQ / S.C.I. / Continental Circus / Night Striker)",
    genre = "racing",
    rom_prefixes = { "chasehq", "sci", "contcirc", "nightstr" }
}

local function decode_taito_motor(ctx, idx)
    local dir = math.floor(ctx.output("Motor_" .. idx .. "_Direction"))
    local spd = math.floor(ctx.output("Motor_" .. idx .. "_Speed"))
    if spd <= 0 then return 0.0 end
    local mag = ctx.clamp(math.abs(spd) / 15.0, 0.0, 1.0)
    if dir == 1 then return mag end
    if dir == 2 then return -mag end
    return 0.0
end

function adapter.discover(ctx)
    local is_nightstr = ctx.starts_with(ctx.rom, "nightstr")
    local is_contcirc = ctx.starts_with(ctx.rom, "contcirc")
    local is_sci = ctx.starts_with(ctx.rom, "sci")

    local st = {
        is_nightstr = is_nightstr,
        is_contcirc = is_contcirc,
        is_sci = is_sci,
        genre = is_nightstr and "space" or "racing",
        f_steer = nil,
        f_stickx = nil,
        f_sticky = nil,
        f_gas_analog = nil,
        f_brake_analog = nil,
        speed_norm = 0.0,
        smooth_x = 0.0,
        smooth_y = 0.0,
        smooth_mx = 0.0,
        smooth_my = 0.0,
        smooth_mz = 0.0,
        ffb_env = 0.0,
        hit_env = 0.0,
        crash_env = 0.0,
        inputs = "none"
    }

    local bound = {}
    if is_nightstr then
        st.f_stickx = ctx.field_first(":STICKX")
        st.f_sticky = ctx.field_first(":STICKY")
        if st.f_stickx then table.insert(bound, "stick_x") end
        if st.f_sticky then table.insert(bound, "stick_y(rev)") end
        if ctx.port(":IN2") then table.insert(bound, "fire+aux") end
    else
        st.f_steer = ctx.field_first(":STEER")
        st.f_gas_analog = ctx.field_first(":GAS")
        st.f_brake_analog = ctx.field_first(":BRAKE")
        if st.f_steer then
            table.insert(bound, is_contcirc and "steer(rev)" or "steer")
        end
        if st.f_gas_analog then
            table.insert(bound, "gas(ana/dig)")
        elseif ctx.port(":IN1") then
            table.insert(bound, "gas(dig)")
        end
        if st.f_brake_analog then
            table.insert(bound, "brake(ana/dig)")
        elseif ctx.port(":IN0") then
            table.insert(bound, "brake(dig)")
        end
        if ctx.port(":IN1") then table.insert(bound, "gear(tog)") end
        if not is_contcirc and ctx.port(":IN1") then table.insert(bound, "turbo") end
        if is_sci and ctx.port(":IN0") then table.insert(bound, "gun") end
    end

    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"
    return st
end

local function sample_nightstr(ctx, st)
    local rx = ctx.read_analog(st.f_stickx, true, 0, 255, false)
    local ry = ctx.read_analog(st.f_sticky, true, 0, 255, true) -- PORT_REVERSE verified in taito_z.cpp
    st.smooth_x = st.smooth_x + (rx - st.smooth_x) * 0.35
    st.smooth_y = st.smooth_y + (ry - st.smooth_y) * 0.35

    local weapons = ctx.read_port_bit(":IN2", 0x40, true)
    local missile = ctx.read_port_bit(":IN2", 0x80, true)

    local m1 = decode_taito_motor(ctx, 1)
    local m2 = decode_taito_motor(ctx, 2)
    local m3 = decode_taito_motor(ctx, 3)
    local target_mx = (math.abs(m3) > 0.01) and ctx.clamp((m1 - m3) * 0.5, -1.0, 1.0) or m1
    st.smooth_mx = st.smooth_mx + (target_mx - st.smooth_mx) * 0.35
    st.smooth_my = st.smooth_my + (m2 - st.smooth_my) * 0.35
    st.smooth_mz = st.smooth_mz + (m3 - st.smooth_mz) * 0.35

    -- lamp6 / lamp7 = spot L/R hit/dying lamps
    local hit_lamp = (ctx.output("lamp6") ~= 0) or (ctx.output("lamp7") ~= 0)
    local hit_imp = hit_lamp and 0.85 or 0.0
    st.hit_env = math.max(hit_imp, st.hit_env * 0.86)
    if st.hit_env < 0.02 then st.hit_env = 0.0 end

    local ffb = math.max(st.hit_env, weapons and 0.25 or 0.0)
    local pitch = -st.smooth_y -- -1 pull back (nose up), +1 push forward (nose down)

    return {
        genre = "space",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = 0.72,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = 0.75,
        brake = 0.0,
        road_curve = 0.0,
        gear = "1",
        skid = 0.0,
        offroad = 0.0,
        crash = st.hit_env,
        ffb = ffb,
        boost = false,
        turbo = false,
        siren = false,
        pitch = pitch,
        roll = st.smooth_x,
        yaw = st.smooth_x * 0.45,
        lean = 0.0,
        motor_x = st.smooth_mx,
        motor_y = st.smooth_my,
        motor_z = st.smooth_mz,
        weapons = weapons,
        missile = missile,
        hit = st.hit_env
    }
end

function adapter.sample(ctx, st)
    if st.is_nightstr then
        return sample_nightstr(ctx, st)
    end

    local steer_raw = ctx.read_analog(st.f_steer, true, 0x20, 0xE0, st.is_contcirc)
    st.smooth_steer = (st.smooth_steer or 0.0) + (steer_raw - (st.smooth_steer or 0.0)) * 0.35
    st.smooth_x = st.smooth_steer

    -- Gas & Brake: respect :DSWA cabinet DIP (Cockpit analog 0..7 vs Upright digital IP_ACTIVE_LOW)
    local gas = 0.0
    local brake = 0.0
    local dswa = ctx.read_port_raw(":DSWA")

    if st.is_sci then
        gas = ctx.read_port_bit(":IN1", 0x20, true) and 1.0 or 0.0
        brake = ctx.read_port_bit(":IN0", 0x20, true) and 1.0 or 0.0
    elseif st.is_contcirc then
        local is_cockpit = (dswa == nil) or ((dswa & 0x01) == 1)
        if is_cockpit and st.f_gas_analog then
            gas = ctx.read_analog(st.f_gas_analog, false, 0, 7, false)
        else
            gas = ctx.read_port_bit(":IN0", 0x20, true) and 1.0 or 0.0
        end
        if is_cockpit and st.f_brake_analog then
            brake = ctx.read_analog(st.f_brake_analog, false, 0, 7, false)
        else
            brake = ctx.read_port_bit(":IN1", 0x20, true) and 1.0 or 0.0
        end
    else
        -- chasehq: DSWA & 0x02 == 0 is Cockpit/Deluxe (analog 0..7), else Upright (digital)
        local is_cockpit = (dswa ~= nil) and ((dswa & 0x02) == 0)
        if is_cockpit and st.f_gas_analog then
            gas = ctx.read_analog(st.f_gas_analog, false, 0, 7, false)
        else
            gas = ctx.read_port_bit(":IN1", 0x20, true) and 1.0 or 0.0
        end
        if is_cockpit and st.f_brake_analog then
            brake = ctx.read_analog(st.f_brake_analog, false, 0, 7, false)
        else
            brake = ctx.read_port_bit(":IN0", 0x20, true) and 1.0 or 0.0
        end
    end

    -- :IN1 0x10 IP_ACTIVE_LOW PORT_TOGGLE: bit=0 -> High (2), bit=1 -> Low (1)
    local gear_high = ctx.read_port_bit(":IN1", 0x10, true)
    local gear_num = gear_high and 2 or 1

    -- :IN1 0x01 IP_ACTIVE_LOW Turbo (chasehq & sci)
    local turbo = (not st.is_contcirc) and ctx.read_port_bit(":IN1", 0x01, true) or false

    -- S.C.I. :IN0 0x02 IP_ACTIVE_LOW Gun Trigger
    local weapons = st.is_sci and ctx.read_port_bit(":IN0", 0x02, true) or false

    -- Verified outputs: genout5 / genout6 (patrol siren), genout7 (vibration/FFB)
    local siren = (not st.is_contcirc) and ((ctx.output("genout5") ~= 0) or (ctx.output("genout6") ~= 0)) or false
    local vib_raw = (ctx.output("genout7") ~= 0) and 1.0 or 0.0
    if vib_raw > st.ffb_env then
        st.ffb_env = st.ffb_env + (vib_raw - st.ffb_env) * 0.55
    else
        st.ffb_env = st.ffb_env * 0.88
        if st.ffb_env < 0.01 then st.ffb_env = 0.0 end
    end

    local dt = ctx.dt
    local max_for_gear = (gear_num == 1) and 0.62 or (turbo and 1.15 or 1.0)
    local accel = gas * ((gear_num == 1) and 0.44 or 0.30) + (turbo and 0.28 or 0.0)
    local decel = brake * 0.82 + 0.09 * st.speed_norm
    st.speed_norm = st.speed_norm + (accel - decel) * dt
    if st.speed_norm > max_for_gear then
        st.speed_norm = st.speed_norm - (st.speed_norm - max_for_gear) * 2.5 * dt
    end
    st.speed_norm = ctx.clamp(st.speed_norm, 0.0, turbo and 1.18 or 1.05)

    local corner_load = math.abs(st.smooth_x) * st.speed_norm
    local skid = (corner_load > 0.54) and ctx.clamp((corner_load - 0.54) * 2.4, 0.0, 1.0) or 0.0
    local offroad = (st.ffb_env > 0.12 and st.speed_norm > 0.08) and st.ffb_env or 0.0

    local crash_imp = (st.ffb_env > 0.85 and st.speed_norm < 0.22) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end

    return {
        genre = "racing",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = gas,
        brake = brake,
        road_curve = 0.0,
        gear = tostring(gear_num),
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.ffb_env,
        boost = turbo,
        turbo = turbo,
        siren = siren,
        pitch = 0.0,
        roll = 0.0,
        yaw = 0.0,
        lean = 0.0,
        motor_x = 0.0,
        motor_y = 0.0,
        motor_z = 0.0,
        weapons = weapons,
        missile = false,
        hit = 0.0
    }
end

return adapter
