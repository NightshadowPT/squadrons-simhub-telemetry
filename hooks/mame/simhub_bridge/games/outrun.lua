-- ============================================================================
-- OutRun / Turbo OutRun Adapter (Sega OutRun hardware — sega/segaorun.cpp)
-- Verified MAME hardware telemetry sources (Cross-verified with MAME segaorun.cpp & CannonBall):
--   1. Real HUD Speed (0..293 km/h) & 20-bar Rev Counter + In-Game state:
--        MAME share ":textram" offsets 0xCB6, 0xCB8, 0xCBA (tiles 0x8C60 + digit*2)
--        and 0xDB4..0xDDA (20 rev segments: 0x8120 blank, 0x81FD/0x81FE lit)
--   2. Real Tire Skid / Slip:
--        MAME ":soundcpu" Z80 RAM 0xFA20 (PCM_FX3 active flag) & 0xFA2E == 0x09 (INIT_SLIP = 0x8A - 0x81)
--   3. Real Collision / Crash / Rebound:
--        MAME ":soundcpu" Z80 RAM 0xFA60 (PCM_FX5 active flag) & 0xFA6E in {0x0E CRASH1, 0x0F REBOUND, 0x11 CRASH2}
--        + secondary verified speed-collapse & Deluxe Bank_Motor oscillation detection
--   4. Real Gear Shift (Low/High):
--        MAME ioport ":SERVICE" bit 0x10 (IP_ACTIVE_HIGH PORT_TOGGLE)
--        (Turbo OutRun ":SERVICE" bit 0x20 IP_ACTIVE_LOW Turbo button)
--   5. Off-Road & Cabinet FFB Outputs:
--        Outputs: Vibration_motor (0/1 PWM), Bank_Motor_Direction (0/1/2),
--                 Bank_Motor_Speed (0..7), Brake_lamp (0/1)
--   6. Fallback Analog Inputs (for pure-MAME mode or Turbo OutRun):
--        :ADC.0 Steer (0x20..0xe0), :ADC.1 Gas (0..255), :ADC.2 Brake (0..255), :ADC.3 Bank pos
-- ============================================================================

local adapter = {
    id = "outrun",
    name = "OutRun / Turbo OutRun",
    genre = "racing",
    rom_prefixes = { "outrun", "toutrun" }
}

local function normalize_tile16(w)
    if type(w) ~= "number" then return nil end
    return w & 0xFFFF
end

local function decode_outrun_speed_digit(w)
    if type(w) ~= "number" then return nil end
    w = w & 0xFFFF
    if w == 0x0000 or w == 0x0020 or w == 0x2000 or w == 0x8120 or w == 0x2081 or ((w & 0x80FF) == 0x8020) then
        return -1 -- blank leading digit
    end
    local v = w
    if v < 0x8C60 or v > 0x8C73 then
        local sw = ((w & 0xFF) << 8) | ((w >> 8) & 0xFF)
        if sw >= 0x8C60 and sw <= 0x8C73 then
            v = sw
        elseif (v & 0x8000) == 0 and (sw & 0x8000) ~= 0 then
            v = sw
        end
    end
    if v >= 0x8C60 and v <= 0x8C73 then
        local d = (v - 0x8C60) >> 1
        if d >= 0 and d <= 9 then
            return d
        end
    end
    -- Palette-tolerant fallback: priority bit set + OutRun digit tile index 0x60..0x73 (even step)
    if (v & 0x8000) ~= 0 then
        local tile = v & 0x01FF
        if tile >= 0x60 and tile <= 0x73 and ((tile & 1) == 0) then
            local d = (tile - 0x60) >> 1
            if d >= 0 and d <= 9 then
                return d
            end
        end
    end
    return nil
end

local function is_rev_tile(w)
    if type(w) ~= "number" then return false, false end
    w = w & 0xFFFF
    local v = w
    if (v & 0x8000) == 0 then
        local sw = ((w & 0xFF) << 8) | ((w >> 8) & 0xFF)
        if (sw & 0x8000) ~= 0 then
            v = sw
        end
    end
    local lo = v & 0xFF
    if (v & 0x8000) ~= 0 then
        if lo == 0xFD or lo == 0xFE then
            return true, true
        elseif lo == 0x20 then
            return true, false
        end
    end
    return false, false
end

local function read_textram_u16(ctx, st, offset)
    if st.has_textram and ctx.share_u16 then
        local w = ctx.share_u16(":textram", offset)
        if w ~= nil then
            return normalize_tile16(w)
        end
    end
    if st.has_maincpu and ctx.cpu_u16 then
        local w = ctx.cpu_u16(":maincpu", "program", 0x110000 + offset)
        if w ~= nil then
            return normalize_tile16(w)
        end
    end
    return nil
end

local function read_outrun_hud(ctx, st)
    local w3 = read_textram_u16(ctx, st, 0xCB6)
    local w2 = read_textram_u16(ctx, st, 0xCB8)
    local w1 = read_textram_u16(ctx, st, 0xCBA)
    if w1 == nil then
        return false, -1.0, -1.0, false
    end

    local d1 = decode_outrun_speed_digit(w1)
    local d2 = decode_outrun_speed_digit(w2)
    local d3 = decode_outrun_speed_digit(w3)

    -- Check 20-segment live rev counter (0xDB4..0xDDA) — ONLY drawn when game_state > GS_INIT_GAME
    local rev_valid_cells = 0
    local rev_lit_cells = 0
    for i = 0, 19 do
        local rw = read_textram_u16(ctx, st, 0xDB4 + i * 2)
        local valid, lit = is_rev_tile(rw)
        if valid then
            rev_valid_cells = rev_valid_cells + 1
            if lit then
                rev_lit_cells = rev_lit_cells + 1
            end
        end
    end

    local has_rev_hud = rev_valid_cells >= 10
    local has_speed_hud = (d1 ~= nil and d1 >= 0) and (d2 ~= nil) and (d3 ~= nil)
    if not has_speed_hud then
        return false, -1.0, has_rev_hud and (rev_lit_cells / 20.0) or -1.0, has_rev_hud
    end

    local hundreds = (d3 > 0) and d3 or 0
    local tens = (d2 > 0) and d2 or 0
    local speed_kmh = hundreds * 100 + tens * 10 + d1
    if speed_kmh < 0 or speed_kmh > 360 then
        return false, -1.0, -1.0, false
    end

    local rpm_norm = has_rev_hud and ctx.clamp(rev_lit_cells / 20.0, 0.0, 1.0) or -1.0
    -- In-game is true when rev counter bar is active or vehicle speed is live
    local in_game = has_rev_hud or (speed_kmh > 0)
    return true, speed_kmh, rpm_norm, in_game
end

function adapter.discover(ctx)
    local is_turbo = ctx.starts_with(ctx.rom, "toutrun")
    local has_textram = (not is_turbo) and (ctx.share ~= nil and ctx.share(":textram") ~= nil)
    local has_maincpu = (not is_turbo) and (ctx.cpu_space ~= nil and ctx.cpu_space(":maincpu", "program") ~= nil)
    local has_soundcpu = (not is_turbo) and (ctx.cpu_space ~= nil and ctx.cpu_space(":soundcpu", "program") ~= nil)

    local st = {
        is_turbo = is_turbo,
        has_textram = has_textram,
        has_maincpu = has_maincpu,
        has_soundcpu = has_soundcpu,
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
        prev_speed_kmh = 0.0,
        smooth_steer = 0.0,
        smooth_bank_pos = 0.0,
        vib_pwm_env = 0.0,
        prev_bank_dir = 0,
        bank_flip_timer = 0.0,
        bank_flip_count = 0,
        skid_env = 0.0,
        crash_env = 0.0,
        prev_z80_crash = false,
        saw_live_hud = false,
        hud_missing_frames = 0,
        last_hud_speed_kmh = 0.0,
        last_hud_rpm_norm = -1.0,
        inputs = "none"
    }

    local bound = {}
    if has_textram or has_maincpu then table.insert(bound, "hud_speed") end
    if has_soundcpu then table.insert(bound, "z80_skid_crash") end
    if st.has_service then table.insert(bound, "gear(tog)") end
    if st.has_steer or st.f_steer then table.insert(bound, "steer") end
    if st.has_gas or st.f_gas then table.insert(bound, "gas") end
    if st.has_brake or st.f_brake then table.insert(bound, "brake") end
    if st.has_bank_pos or st.f_bank_pos then table.insert(bound, "bank_pos") end
    if is_turbo and st.has_service then table.insert(bound, "turbo") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    local dt = ctx.dt

    -- Direct port-level ADC reads (exact same ctx.port(tag):read() path as :SERVICE)
    local steer_raw = (ctx.read_port_analog and ctx.read_port_analog(":ADC.0", true, 0x20, 0xE0, false, 0xFF))
        or ctx.read_analog(st.f_steer, true, 0x20, 0xE0, false)
    st.smooth_steer = st.smooth_steer + (steer_raw - st.smooth_steer) * 0.40

    local gas = (ctx.read_port_analog and ctx.read_port_analog(":ADC.1", false, 0, 255, false, 0xFF))
        or ctx.read_analog(st.f_gas, false, 0, 255, false)
    local brake = (ctx.read_port_analog and ctx.read_port_analog(":ADC.2", false, 0, 255, false, 0xFF))
        or ctx.read_analog(st.f_brake, false, 0, 255, false)

    -- Brake lamp fallback (verified segaorun.cpp Brake_lamp output)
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

    -- Track rapid Deluxe bank motor left<->right reversals (do_motor_crash / do_motor_offroad)
    if (bank_dir == 1 or bank_dir == 2) and (st.prev_bank_dir == 1 or st.prev_bank_dir == 2) and bank_dir ~= st.prev_bank_dir then
        st.bank_flip_count = st.bank_flip_count + 1
        st.bank_flip_timer = 0.30
    end
    if bank_dir == 1 or bank_dir == 2 then
        st.prev_bank_dir = bank_dir
    end
    if st.bank_flip_timer > 0.0 then
        st.bank_flip_timer = st.bank_flip_timer - dt
        if st.bank_flip_timer <= 0.0 then
            st.bank_flip_timer = 0.0
            st.bank_flip_count = 0
        end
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

    -- Mini/Upright Vibration_motor PWM (17%..50% duty cycle in OutRun's do_vibrate_mini/upright)
    local vib_raw = (ctx.output("Vibration_motor") ~= 0) and 1.0 or 0.0
    if vib_raw > st.vib_pwm_env then
        st.vib_pwm_env = st.vib_pwm_env + (vib_raw - st.vib_pwm_env) * 0.65
    else
        st.vib_pwm_env = st.vib_pwm_env * 0.93
        if st.vib_pwm_env < 0.01 then st.vib_pwm_env = 0.0 end
    end

    -- 1. REAL SPEED (0..293 km/h) & REAL REV COUNTER from verified ":textram" (or ":maincpu" 0x110000 fallback)
    --    Hysteresis prevents single-frame HUD redraws from flickering in_game=false, and NEVER locks out
    --    ROM revisions where the HUD tile signature has not yet been seen.
    local hud_ok = false
    local hud_speed_kmh = -1.0
    local hud_rpm_norm = -1.0
    local in_game = true

    if st.has_textram or st.has_maincpu then
        local raw_hud_ok, raw_speed_kmh, raw_rpm_norm, raw_in_game = read_outrun_hud(ctx, st)
        if raw_hud_ok and raw_in_game then
            st.saw_live_hud = true
            st.hud_missing_frames = 0
            st.last_hud_speed_kmh = raw_speed_kmh
            st.last_hud_rpm_norm = raw_rpm_norm
            hud_ok = true
            hud_speed_kmh = raw_speed_kmh
            hud_rpm_norm = raw_rpm_norm
            in_game = true
        elseif st.saw_live_hud then
            st.hud_missing_frames = st.hud_missing_frames + 1
            if st.hud_missing_frames <= 10 then
                -- Hold last valid HUD reading across brief redraw / palette flash frames (zero speed dropout)
                hud_ok = true
                hud_speed_kmh = st.last_hud_speed_kmh
                hud_rpm_norm = st.last_hud_rpm_norm
                in_game = true
            elseif st.hud_missing_frames < 30 then
                -- Grace window (~0.50s total) before declaring Attract/Title screen
                hud_ok = true
                hud_speed_kmh = st.last_hud_speed_kmh
                hud_rpm_norm = st.last_hud_rpm_norm
                in_game = true
            else
                -- Continuously absent for >= 30 frames (~0.5s): confirmed Title/Attract/Music Select
                in_game = false
            end
        else
            -- Never seen live HUD yet: keep in_game=true and fall back smoothly to pedal kinematics
            -- so non-standard OutRun ROM revisions or custom builds NEVER lock out motion!
            in_game = true
        end
    end

    local speed_kmh_out = -1.0
    if hud_ok then
        -- Reject 1-frame torn :textram digit-carry glitches (e.g. 200->100 km/h mid-write) that previously
        -- caused phantom speed-drop crashes and sudden ButtKicker bumps!
        if st.saw_live_hud and st.prev_speed_kmh > 10.0 and math.abs(hud_speed_kmh - st.prev_speed_kmh) > 45.0 then
            st.hud_glitch_frames = (st.hud_glitch_frames or 0) + 1
            if st.hud_glitch_frames < 2 then
                hud_speed_kmh = st.prev_speed_kmh
            end
        else
            st.hud_glitch_frames = 0
        end
        speed_kmh_out = hud_speed_kmh
        st.speed_norm = ctx.clamp(hud_speed_kmh / 293.0, 0.0, 1.15)
    elseif st.saw_live_hud and not in_game then
        -- Confirmed Title/Attract screen after live HUD disappeared: hold cleanly at 0 km/h
        st.hud_glitch_frames = 0
        speed_kmh_out = 0.0
        st.speed_norm = 0.0
    else
        st.hud_glitch_frames = 0
        -- Fallback speed kinematics (Turbo OutRun or when textram HUD is unavailable)
        local max_for_gear = (gear_num == 1) and 0.62 or (turbo and 1.12 or 1.0)
        local accel = gas * ((gear_num == 1) and 0.52 or 0.36) + (turbo and 0.25 or 0.0)
        local decel = brake * 0.85 + 0.09 * st.speed_norm
        st.speed_norm = st.speed_norm + (accel - decel) * dt
        if st.speed_norm > max_for_gear then
            st.speed_norm = st.speed_norm - (st.speed_norm - max_for_gear) * 2.5 * dt
        end
        st.speed_norm = ctx.clamp(st.speed_norm, 0.0, turbo and 1.15 or 1.0)
        speed_kmh_out = st.speed_norm * 293.0
    end

    local speed_drop_kmh = st.prev_speed_kmh - speed_kmh_out
    st.prev_speed_kmh = speed_kmh_out

    -- 2. REAL TIRE SKID & REAL CRASH from verified ":soundcpu" Z80 PCM channel RAM!
    --    PCM_FX3 (0xFA20): active != 0 & cmd (0xFA2E) == 0x09 (INIT_SLIP = 0x8A - 0x81)
    --    PCM_FX5 (0xFA60): active != 0 & cmd (0xFA6E) in {0x0E CRASH1, 0x0F REBOUND, 0x11 CRASH2}
    local z80_skid = false
    local z80_crash = false
    local z80_crash_strength = 0.0

    if st.has_soundcpu and in_game then
        local skid_ctrl = ctx.cpu_u8(":soundcpu", "program", 0xFA20)
        local skid_cmd = ctx.cpu_u8(":soundcpu", "program", 0xFA2E)
        if skid_ctrl ~= nil and skid_ctrl ~= 0 and skid_cmd == 0x09 then
            z80_skid = true
        end

        local crash_ctrl = ctx.cpu_u8(":soundcpu", "program", 0xFA60)
        local crash_cmd = ctx.cpu_u8(":soundcpu", "program", 0xFA6E)
        if crash_ctrl ~= nil and crash_ctrl ~= 0 then
            if crash_cmd == 0x11 then
                z80_crash = true
                z80_crash_strength = 1.0  -- CRASH2: heavy spin/flip impact
            elseif crash_cmd == 0x0E then
                z80_crash = true
                z80_crash_strength = 0.85 -- CRASH1: solid collision impact
            elseif crash_cmd == 0x0F then
                z80_crash = true
                z80_crash_strength = 0.65 -- REBOUND: bounce/bump impact
            end
        end
    end

    -- Combine verified Z80 skid with graceful high-speed cornering fallback (works on all OutRun & Turbo OutRun revisions)
    local skid_target = 0.0
    if z80_skid then
        -- Scale intensity slightly with speed so high-speed slides feel stronger than slow slides
        skid_target = ctx.clamp(0.55 + st.speed_norm * 0.45, 0.55, 1.0)
    elseif in_game then
        local corner_load = math.abs(st.smooth_steer) * st.speed_norm
        local bank_load = math.abs(bank_curve) * st.speed_norm
        if corner_load > 0.58 then
            skid_target = ctx.clamp((corner_load - 0.58) * 2.4, 0.0, 0.85)
        elseif bank_load > 0.48 then
            skid_target = ctx.clamp((bank_load - 0.48) * 2.2, 0.0, 0.75)
        end
    end
    if skid_target > st.skid_env then
        st.skid_env = st.skid_env + (skid_target - st.skid_env) * 0.65
    else
        st.skid_env = st.skid_env * 0.82
        if st.skid_env < 0.02 then st.skid_env = 0.0 end
    end

    -- Combine verified Z80 crash with secondary speed-collapse & Deluxe motor-oscillation detectors
    local crash_trigger = 0.0
    if z80_crash and not st.prev_z80_crash then
        crash_trigger = z80_crash_strength
    elseif z80_crash then
        crash_trigger = z80_crash_strength * 0.70
    end
    st.prev_z80_crash = z80_crash

    -- Secondary crash confirmation (only for non-soundcpu ROMs like Turbo OutRun & Deluxe moving cabs;
    -- OutRun already uses exact Z80 PCM_FX5 hardware crash RAM so HUD redraws never cause phantom bumps!)
    if in_game and crash_trigger < 0.10 then
        if (not st.has_soundcpu) and hud_ok and speed_drop_kmh > 40.0 and brake < 0.60 and (st.hud_glitch_frames or 0) >= 2 then
            crash_trigger = 0.80
        -- Deluxe cab rapid bank motor crash oscillation (do_motor_crash flips left<->right rapidly)
        elseif st.bank_flip_count >= 2 and bank_spd >= 4 then
            crash_trigger = 0.75
        end
    end

    st.crash_env = math.max(crash_trigger, st.crash_env * 0.86)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end
    local crash_flag = (z80_crash or crash_trigger > 0.10 or st.crash_env > 0.25) and 1 or 0

    -- 3. REAL OFF-ROAD: Vibration_motor PWM (or Deluxe motor shake) when NOT crashing and NOT skidding
    local offroad = 0.0
    if in_game and not z80_crash and not z80_skid and st.speed_norm > 0.04 then
        if st.vib_pwm_env > 0.08 then
            offroad = ctx.clamp(st.vib_pwm_env * 1.45, 0.0, 1.0)
        elseif st.bank_flip_count >= 1 and bank_spd >= 2 then
            offroad = ctx.clamp(bank_spd / 7.0, 0.0, 0.85)
        end
    end
    local offroad_flag = (offroad > 0.10) and 1 or 0

    -- 6 MVP direct variables for OutRun motion profile:
    local mvp_speed = in_game and ctx.clamp(st.speed_norm, 0.0, 1.0) or 0.0
    local mvp_curvature = in_game and ctx.clamp(st.smooth_steer - motor_x * 0.65, -1.0, 1.0) or 0.0
    local mvp_slope = 0.0

    return {
        genre = "racing",
        inputs = st.inputs,
        in_game = in_game,
        speed = mvp_speed,
        curvature = mvp_curvature,
        slope = mvp_slope,
        offroad_flag = offroad_flag,
        crash_flag = crash_flag,
        gear_high = gear_high and 1 or 0,
        speed_kmh = speed_kmh_out,
        speed_norm = st.speed_norm,
        rpm_norm = hud_rpm_norm,
        steer = st.smooth_steer,
        throttle = gas,
        brake = brake,
        road_curve = motor_x,
        gear = tostring(gear_num),
        skid = st.skid_env,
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
        hit = st.crash_env
    }
end

return adapter
