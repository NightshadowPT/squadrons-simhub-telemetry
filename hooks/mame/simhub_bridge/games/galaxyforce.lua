-- ============================================================================
-- Galaxy Force II Adapter (Sega Y-Board — sega/segaybd.cpp)
-- Verified MAME ports:
--   :ADC.0 Stick X (0x01..0xff -> roll)
--   :ADC.1 Stick Y (0x01..0xff, PORT_REVERSE -> pitch)
--   :ADC.2 Throttle (0x01..0xff -> throttle, >0.88 -> boost)
--   :GENERAL (IP_ACTIVE_LOW): 0x10 Shoot (weapons), 0x20 Missile (missile)
-- ============================================================================

local adapter = {
    id = "galaxyforce",
    name = "Galaxy Force II",
    genre = "space",
    rom_prefixes = { "gforce2", "gforce" }
}

function adapter.discover(ctx)
    local st = {
        f_x = ctx.field_first(":ADC.0"),
        f_y = ctx.field_first(":ADC.1"),
        f_throttle = ctx.field_first(":ADC.2"),
        has_general = ctx.port(":GENERAL") ~= nil,
        smooth_x = 0.0,
        smooth_y = 0.0,
        speed_norm = 0.65,
        missile_env = 0.0,
        prev_missile = false,
        inputs = "none"
    }

    local bound = {}
    if st.f_x then table.insert(bound, "stick_x") end
    if st.f_y then table.insert(bound, "stick_y(rev)") end
    if st.f_throttle then table.insert(bound, "throttle") end
    if st.has_general then table.insert(bound, "shoot+missile") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    local raw_x = ctx.read_analog(st.f_x, true, 0x01, 0xFF, false)
    local raw_y = ctx.read_analog(st.f_y, true, 0x01, 0xFF, true) -- PORT_REVERSE verified in segaybd.cpp
    local throttle = st.f_throttle and ctx.read_analog(st.f_throttle, false, 0x01, 0xFF, false) or 0.65

    st.smooth_x = st.smooth_x + (raw_x - st.smooth_x) * 0.38
    st.smooth_y = st.smooth_y + (raw_y - st.smooth_y) * 0.38

    local weapons = st.has_general and ctx.read_port_bit(":GENERAL", 0x10, true) or false
    local missile = st.has_general and ctx.read_port_bit(":GENERAL", 0x20, true) or false
    local boost = throttle > 0.88

    if missile and not st.prev_missile then
        st.missile_env = 0.50
    else
        st.missile_env = st.missile_env * 0.85
        if st.missile_env < 0.01 then st.missile_env = 0.0 end
    end
    st.prev_missile = missile

    local target_spd = 0.35 + throttle * 0.65 + (boost and 0.25 or 0.0)
    st.speed_norm = st.speed_norm + (target_spd - st.speed_norm) * (2.6 * ctx.dt)
    st.speed_norm = ctx.clamp(st.speed_norm, 0.25, 1.30)

    local ffb = math.max(st.missile_env, weapons and 0.22 or 0.0)
    local pitch = -st.smooth_y -- -1 pull back (nose up), +1 push forward (nose down)

    return {
        genre = "space",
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
        crash = 0.0,
        ffb = ffb,
        boost = boost,
        turbo = boost,
        siren = false,
        pitch = pitch,
        roll = st.smooth_x,
        yaw = st.smooth_x * 0.35,
        lean = 0.0,
        motor_x = 0.0,
        motor_y = 0.0,
        motor_z = 0.0,
        weapons = weapons,
        missile = missile,
        hit = 0.0
    }
end

return adapter
