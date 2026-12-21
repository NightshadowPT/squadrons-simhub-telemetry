-- ============================================================================
-- Space Harrier Adapter (Sega Hang-On hardware — sega/segahang.cpp)
-- Verified MAME ports (no dot in :ADC0/:ADC1):
--   :ADC0 X (0x20..0xe0, PORT_REVERSE -> roll/yaw)
--   :ADC1 Y (0x20..0xe0, PORT_REVERSE -> pitch)
--   :SERVICE (IP_ACTIVE_LOW): 0x20 / 0x40 / 0x80 Fire (weapons)
-- ============================================================================

local adapter = {
    id = "spaceharrier",
    name = "Space Harrier",
    genre = "space",
    rom_prefixes = { "sharrier" }
}

function adapter.discover(ctx)
    local st = {
        f_x = ctx.field_first(":ADC0"),
        f_y = ctx.field_first(":ADC1"),
        has_service = ctx.port(":SERVICE") ~= nil,
        smooth_x = 0.0,
        smooth_y = 0.0,
        inputs = "none"
    }

    local bound = {}
    if st.f_x then table.insert(bound, "stick_x(rev)") end
    if st.f_y then table.insert(bound, "stick_y(rev)") end
    if st.has_service then table.insert(bound, "fire") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    local raw_x = ctx.read_analog(st.f_x, true, 0x20, 0xE0, true) -- PORT_REVERSE verified in segahang.cpp
    local raw_y = ctx.read_analog(st.f_y, true, 0x20, 0xE0, true) -- PORT_REVERSE verified in segahang.cpp

    st.smooth_x = st.smooth_x + (raw_x - st.smooth_x) * 0.40
    st.smooth_y = st.smooth_y + (raw_y - st.smooth_y) * 0.40

    local weapons = false
    if st.has_service then
        weapons = ctx.read_port_bit(":SERVICE", 0x20, true)
            or ctx.read_port_bit(":SERVICE", 0x40, true)
            or ctx.read_port_bit(":SERVICE", 0x80, true)
    end

    local pitch = -st.smooth_y -- -1 pull back (nose up), +1 push forward (nose down)

    return {
        genre = "space",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = 0.78,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = 0.75,
        brake = 0.0,
        road_curve = 0.0,
        gear = "1",
        skid = 0.0,
        offroad = 0.0,
        crash = 0.0,
        ffb = weapons and 0.22 or 0.0,
        boost = false,
        turbo = false,
        siren = false,
        pitch = pitch,
        roll = st.smooth_x,
        yaw = st.smooth_x * 0.55,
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
