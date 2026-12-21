-- ============================================================================
-- Star Wars (1983) / The Empire Strikes Back Adapter (atari/starwars.cpp)
-- Verified MAME ports & outputs:
--   :STICKX (0..255 -> yaw/roll, not reversed)
--   :STICKY (0..255 -> pitch, not reversed)
--   :IN0 (IP_ACTIVE_LOW): 0x80 BUTTON1, 0x40 BUTTON4
--   :IN1 (IP_ACTIVE_LOW): 0x20 BUTTON2, 0x10 BUTTON3 (quad yoke fire triggers)
--   Outputs: led0, led1, led2 (0/1)
-- ============================================================================

local adapter = {
    id = "starwars",
    name = "Star Wars (1983) / The Empire Strikes Back",
    genre = "space",
    rom_prefixes = { "starwars", "esb", "tomcatsw" }
}

function adapter.discover(ctx)
    local st = {
        f_x = ctx.field_first(":STICKX"),
        f_y = ctx.field_first(":STICKY"),
        has_in0 = ctx.port(":IN0") ~= nil,
        has_in1 = ctx.port(":IN1") ~= nil,
        smooth_x = 0.0,
        smooth_y = 0.0,
        inputs = "none"
    }

    local bound = {}
    if st.f_x then table.insert(bound, "yoke_x") end
    if st.f_y then table.insert(bound, "yoke_y") end
    if st.has_in0 or st.has_in1 then table.insert(bound, "quad_fire") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    local raw_x = ctx.read_analog(st.f_x, true, 0, 255, false)
    local raw_y = ctx.read_analog(st.f_y, true, 0, 255, false)

    st.smooth_x = st.smooth_x + (raw_x - st.smooth_x) * 0.40
    st.smooth_y = st.smooth_y + (raw_y - st.smooth_y) * 0.40

    local fire0 = st.has_in0 and (
        ctx.read_port_bit(":IN0", 0x80, true) or ctx.read_port_bit(":IN0", 0x40, true)
    ) or false
    local fire1 = st.has_in1 and (
        ctx.read_port_bit(":IN1", 0x20, true) or ctx.read_port_bit(":IN1", 0x10, true)
    ) or false
    local weapons = fire0 or fire1

    local led_active = (ctx.output("led0") ~= 0) or (ctx.output("led1") ~= 0) or (ctx.output("led2") ~= 0)
    local ffb = weapons and 0.30 or (led_active and 0.08 or 0.0)
    local pitch = -st.smooth_y -- -1 pull yoke back (nose up), +1 push forward (nose down)

    return {
        genre = "space",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = 0.80,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = 0.78,
        brake = 0.0,
        road_curve = 0.0,
        gear = "1",
        skid = 0.0,
        offroad = 0.0,
        crash = 0.0,
        ffb = ffb,
        boost = false,
        turbo = false,
        siren = false,
        pitch = pitch,
        roll = st.smooth_x * 0.75,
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

return adapter
