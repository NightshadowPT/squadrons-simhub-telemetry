-- ============================================================================
-- OutRun / Turbo OutRun Adapter (Sega OutRun hardware — sega/segaorun.cpp)
-- Verified MAME ports & outputs:
--   :ADC.0 Steer (0x20..0xe0), :ADC.1 Gas (0..255), :ADC.2 Brake (0..255),
--   :ADC.3 Deluxe bankmotor_pos_r (0x20..0xe0)
--   :SERVICE 0x10 (IP_ACTIVE_HIGH PORT_TOGGLE Gear Shift),
--   :SERVICE 0x20 (IP_ACTIVE_LOW Turbo on toutrun)
--   Outputs: Vibration_motor (0/1 PWM), Bank_Motor_Direction (0/1/2),
--            Bank_Motor_Speed (0..7), Brake_lamp (0/1)
-- ============================================================================

local adapter = {
    id = "outrun",
    name = "OutRun / Turbo OutRun",
    genre = "racing",
    rom_prefixes = { "outrun", "toutrun" }
}

function adapter.discover(ctx)
    local is_turbo = ctx.starts_with(ctx.rom, "toutrun")
    local st = {
        is_turbo = is_turbo,
        has_steer = ctx.port(":ADC.0") ~= nil,
        has_gas = ctx.port(":ADC.1") ~= nil,
        has_brake = ctx.port(":ADC.2") ~= nil,
        has_bank_pos = ctx.port(":ADC.3") ~= nil,
        f_steer = ctx.field_first(":ADC.0"),
        f_gas = ctx.field_first(":ADC.1"),
        f_brake = ctx.field_first(":ADC.2"),
        f_bank_pos = ctx.field_first(":ADC.3"),
        has_service = ctx.port(":SERVICE") ~= nil,
        speed_norm = 0.0,
        smooth_steer = 0.0,
        smooth_bank_pos = 0.0,
        vib_pwm_env = 0.0,
        crash_env = 0.0,
        inputs = "none"
    }

    local bound = {}
    if st.has_steer or st.f_steer then table.insert(bound, "steer") end
    if st.has_gas or st.f_gas then table.insert(bound, "gas") end
    if st.has_brake or st.f_brake then table.insert(bound, "brake") end
    if st.has_service then table.insert(bound, "gear(tog)") end
    if st.has_bank_pos or st.f_bank_pos then table.insert(bound, "bank_pos") end
    if is_turbo and st.has_service then table.insert(bound, "turbo") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    -- Direct port-level ADC reads (exact same ctx.port(tag):read() path as :SERVICE, zero dependency on port.fields)
    local steer_raw = (ctx.read_port_analog and ctx.read_port_analog(":ADC.0", true, 0x20, 0xE0, false, 0xFF))
        or ctx.read_analog(st.f_steer, true, 0x20, 0xE0, false)
    st.smooth_steer = st.smooth_steer + (steer_raw - st.smooth_steer) * 0.40

    local gas = (ctx.read_port_analog and ctx.read_port_analog(":ADC.1", false, 0, 255, false, 0xFF))
        or ctx.read_analog(st.f_gas, false, 0, 255, false)
    local brake = (ctx.read_port_analog and ctx.read_port_analog(":ADC.2", false, 0, 255, false, 0xFF))
        or ctx.read_analog(st.f_brake, false, 0, 255, false)

    -- Brake lamp fallback (e.g. digital brake mapping or ROM brake state)
    local brake_lamp = ctx.output("Brake_lamp")
    if brake < 0.05 and brake_lamp ~= 0 then
        brake = 0.85
    end

    -- :SERVICE 0x10 is IP_ACTIVE_HIGH PORT_TOGGLE (false=Low/1, true=High/2)
    local gear_high = st.has_service and ctx.read_port_bit(":SERVICE", 0x10, false) or false
    local gear_num = gear_high and 2 or 1

    -- Turbo OutRun :SERVICE 0x20 is IP_ACTIVE_LOW Turbo button
    local turbo = st.is_turbo and st.has_service and ctx.read_port_bit(":SERVICE", 0x20, true) or false

    -- Deluxe hydraulic cabinet bank motor outputs + :ADC.3 position sensor
    local bank_dir = math.floor(ctx.output("Bank_Motor_Direction"))
    local bank_spd = math.floor(ctx.output("Bank_Motor_Speed"))
    local bank_curve = 0.0
    if bank_spd > 0 and (bank_dir == 1 or bank_dir == 2) then
        local mag = ctx.clamp(math.abs(bank_spd) / 7.0, 0.0, 1.0)
        local sign = (bank_dir == 2) and 1.0 or -1.0
        bank_curve = mag * sign * 0.70
    end

    if st.has_bank_pos or st.f_bank_pos then
        local bank_pos = (ctx.read_port_analog and ctx.read_port_analog(":ADC.3", true, 0x20, 0xE0, false, 0xFF))
            or ctx.read_analog(st.f_bank_pos, true, 0x20, 0xE0, false)
        st.smooth_bank_pos = st.smooth_bank_pos + (bank_pos - st.smooth_bank_pos) * 0.30
    else
        st.smooth_bank_pos = 0.0
    end

    local motor_x = bank_curve
    if math.abs(st.smooth_bank_pos) > 0.04 then
        motor_x = ctx.clamp(bank_curve * 0.65 + st.smooth_bank_pos * 0.55, -1.0, 1.0)
    end

    -- Mini/Upright Vibration_motor 30 Hz PWM -> smooth 0..1 envelope
    local vib_raw = (ctx.output("Vibration_motor") ~= 0) and 1.0 or 0.0
    if vib_raw > st.vib_pwm_env then
        st.vib_pwm_env = st.vib_pwm_env + (vib_raw - st.vib_pwm_env) * 0.55
    else
        st.vib_pwm_env = st.vib_pwm_env * 0.90
        if st.vib_pwm_env < 0.01 then st.vib_pwm_env = 0.0 end
    end

    -- Speed kinematics tuned for OutRun Low (~180 km/h) / High (~293 km/h) & Turbo OutRun boost
    local dt = ctx.dt
    local max_for_gear = (gear_num == 1) and 0.62 or (turbo and 1.12 or 1.0)
    local accel = gas * ((gear_num == 1) and 0.52 or 0.36) + (turbo and 0.25 or 0.0)
    local decel = brake * 0.85 + 0.09 * st.speed_norm
    st.speed_norm = st.speed_norm + (accel - decel) * dt
    if st.speed_norm > max_for_gear then
        st.speed_norm = st.speed_norm - (st.speed_norm - max_for_gear) * 2.5 * dt
    end
    st.speed_norm = ctx.clamp(st.speed_norm, 0.0, turbo and 1.15 or 1.0)

    -- 6 MVP direct variables for OutRun motion profile:
    --   1. speed        : 0.0..1.0 normalized based on OutRun max ~293 km/h
    --   2. curvature    : -1.0 (left) to +1.0 (right), 0.0 straight
    --   3. slope        : -1.0 (downhill) to +1.0 (uphill), 0.0 flat
    --   4. offroad_flag : 0 or 1 (wheels off tarmac onto sand/grass/dirt)
    --   5. crash_flag   : 0 or 1 (collision / spinout / flip)
    --   6. gear_high    : 0 (Low) or 1 (High)
    local mvp_speed = ctx.clamp(st.speed_norm, 0.0, 1.0)
    local mvp_curvature = ctx.clamp(st.smooth_steer - motor_x * 0.65, -1.0, 1.0)
    local mvp_slope = 0.0

    local corner_load = math.abs(st.smooth_steer) * st.speed_norm
    local skid = (corner_load > 0.55) and ctx.clamp((corner_load - 0.55) * 2.5, 0.0, 1.0) or 0.0
    local offroad = (st.vib_pwm_env > 0.12 and st.speed_norm > 0.08) and st.vib_pwm_env or 0.0
    local offroad_flag = (offroad > 0.12) and 1 or 0

    local crash_imp = (st.vib_pwm_env > 0.85 and st.speed_norm < 0.20) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end
    local crash_flag = (crash_imp > 0.10 or st.crash_env > 0.25) and 1 or 0

    return {
        genre = "racing",
        inputs = st.inputs,
        in_game = true,
        speed = mvp_speed,
        curvature = mvp_curvature,
        slope = mvp_slope,
        offroad_flag = offroad_flag,
        crash_flag = crash_flag,
        gear_high = gear_high and 1 or 0,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_steer,
        throttle = gas,
        brake = brake,
        road_curve = motor_x,
        gear = tostring(gear_num),
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.vib_pwm_env,
        boost = turbo,
        turbo = turbo,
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
