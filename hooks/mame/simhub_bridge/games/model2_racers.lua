-- ============================================================================
-- Sega Model 2 Racers Adapter (sega/model2.cpp — genre = "racing")
-- Verified MAME ports & outputs:
--   daytona: :STEER/:ACCEL/:BRAKE (0x20..0xe0),
--            :IN1 0x70 daytona_gearbox_r -> g = (~in1 >> 4) & 7 (5->1, 6->2, 1->3, 2->4, 0->N)
--   srally*: :STEER/:ACCEL/:BRAKE (0..255), :IN2 Hand Brake (0..255 -> instant drift/skid),
--            :IN1 0x70 same daytona_gearbox_r H-shifter decoding
--   indy500 / stcc: :STEER/:ACCEL/:BRAKE (0..255), :IN1 (IP_ACTIVE_LOW) 0x10 Shift Up / 0x20 Shift Down,
--            stcc lamp1 = Rev Max
--   sgt24h / overrev: same as indy500, EXCEPT :ACCEL & :BRAKE have PORT_REVERSE (0xff rest -> 0x00 full)
--   Optional RawDrive output if present in custom MAME builds
-- ============================================================================

local adapter = {
    id = "model2_racers",
    name = "Sega Model 2 Racers (Daytona USA / Sega Rally / Indy 500 / STCC / Super GT 24h / Over Rev)",
    genre = "racing",
    rom_prefixes = { "daytona", "srally", "indy500", "stcc", "sgt24h", "overrev" }
}

local function decode_daytona_gearbox(in1)
    if in1 == nil then return nil, nil end
    local g = ((~math.floor(in1)) >> 4) & 7
    if g == 5 then return "1", 1 end
    if g == 6 then return "2", 2 end
    if g == 1 then return "3", 3 end
    if g == 2 then return "4", 4 end
    if g == 0 then return "N", 0 end
    return nil, nil
end

function adapter.discover(ctx)
    local is_daytona = ctx.starts_with(ctx.rom, "daytona")
    local is_srally = ctx.starts_with(ctx.rom, "srally")
    local is_stcc = ctx.starts_with(ctx.rom, "stcc")
    local is_rev_pedals = ctx.starts_with(ctx.rom, "sgt24h") or ctx.starts_with(ctx.rom, "overrev")
    local has_h_shifter = is_daytona or is_srally

    local st = {
        is_daytona = is_daytona,
        is_srally = is_srally,
        is_stcc = is_stcc,
        is_rev_pedals = is_rev_pedals,
        has_h_shifter = has_h_shifter,
        f_steer = ctx.field_first(":STEER"),
        f_accel = ctx.field_first(":ACCEL"),
        f_brake = ctx.field_first(":BRAKE"),
        f_handbrake = is_srally and ctx.field_first(":IN2") or nil,
        has_in1 = ctx.port(":IN1") ~= nil,
        gear_str = "1",
        gear_num = 1,
        prev_up = false,
        prev_down = false,
        speed_norm = 0.0,
        smooth_steer = 0.0,
        ffb_env = 0.0,
        crash_env = 0.0,
        inputs = "none"
    }

    local bound = {}
    if st.f_steer then table.insert(bound, "steer") end
    if st.f_accel then table.insert(bound, is_rev_pedals and "accel(rev)" or "accel") end
    if st.f_brake then table.insert(bound, is_rev_pedals and "brake(rev)" or "brake") end
    if st.f_handbrake then table.insert(bound, "handbrake") end
    if st.has_in1 then
        table.insert(bound, has_h_shifter and "h-shifter" or "shift")
    end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function adapter.sample(ctx, st)
    local amin = st.is_daytona and 0x20 or 0x00
    local amax = st.is_daytona and 0xE0 or 0xFF

    local steer_raw = ctx.read_analog(st.f_steer, true, amin, amax, false)
    st.smooth_steer = st.smooth_steer + (steer_raw - st.smooth_steer) * 0.35

    local gas = ctx.read_analog(st.f_accel, false, amin, amax, st.is_rev_pedals)
    local brake = ctx.read_analog(st.f_brake, false, amin, amax, st.is_rev_pedals)
    local handbrake = st.f_handbrake and ctx.read_analog(st.f_handbrake, false, 0, 255, false) or 0.0

    -- Gearbox decoding
    if st.has_h_shifter and st.has_in1 then
        local in1 = ctx.read_port_raw(":IN1")
        local g_str, g_num = decode_daytona_gearbox(in1)
        if g_str ~= nil then
            st.gear_str = g_str
            st.gear_num = g_num
        end
    elseif st.has_in1 then
        -- indy500 / stcc / sgt24h / overrev: :IN1 (IP_ACTIVE_LOW) 0x10 Shift Up, 0x20 Shift Down
        local shift_up = ctx.read_port_bit(":IN1", 0x10, true)
        local shift_dn = ctx.read_port_bit(":IN1", 0x20, true)
        if shift_up and not st.prev_up and st.gear_num < 4 then
            st.gear_num = st.gear_num + 1
        end
        if shift_dn and not st.prev_down and st.gear_num > 1 then
            st.gear_num = st.gear_num - 1
        end
        st.prev_up = shift_up
        st.prev_down = shift_dn
        st.gear_str = tostring(st.gear_num)
    end

    -- Speed kinematics (4-speed H-shifter caps, with Automatic mode allowance when gear is "N")
    local dt = ctx.dt
    local max_for_gear = 1.0
    if st.gear_num == 1 then
        max_for_gear = 0.42
    elseif st.gear_num == 2 then
        max_for_gear = 0.65
    elseif st.gear_num == 3 then
        max_for_gear = 0.85
    elseif st.gear_num >= 4 or st.gear_num == 0 then
        max_for_gear = 1.0
    end

    local accel = gas * 0.42
    local decel = brake * 0.85 + handbrake * 0.45 + 0.08 * st.speed_norm
    st.speed_norm = st.speed_norm + (accel - decel) * dt
    if st.speed_norm > max_for_gear then
        st.speed_norm = st.speed_norm - (st.speed_norm - max_for_gear) * 2.5 * dt
    end
    st.speed_norm = ctx.clamp(st.speed_norm, 0.0, 1.05)

    -- Skid & Sega Rally instant handbrake drift
    local corner_load = math.abs(st.smooth_steer) * st.speed_norm
    local skid = (corner_load > 0.50) and ctx.clamp((corner_load - 0.50) * 2.4, 0.0, 1.0) or 0.0
    if st.is_srally and handbrake > 0.15 and st.speed_norm > 0.10 then
        local hb_skid = ctx.clamp(handbrake * (0.65 + st.speed_norm * 0.55), 0.0, 1.0)
        skid = math.max(skid, hb_skid)
    end

    -- Optional RawDrive output (custom MAME builds / drive-board patches; safely 0 in stock MAME)
    local raw_drive = math.floor(ctx.output("RawDrive"))
    local ffb_raw = 0.0
    if raw_drive ~= 0 then
        local mag = (raw_drive & 0x0F) / 15.0
        ffb_raw = ctx.clamp(mag, 0.0, 1.0)
    end
    if ffb_raw > st.ffb_env then
        st.ffb_env = st.ffb_env + (ffb_raw - st.ffb_env) * 0.50
    else
        st.ffb_env = st.ffb_env * 0.88
        if st.ffb_env < 0.01 then st.ffb_env = 0.0 end
    end

    -- STCC lamp1 = Rev Max indicator
    local rpm_norm = -1.0
    if st.is_stcc and ctx.output("lamp1") ~= 0 then
        rpm_norm = 0.98
    end

    -- Rally gravel surface feedback on Sega Rally when drifting hard
    local offroad = (st.ffb_env > 0.15 and st.speed_norm > 0.08) and st.ffb_env or 0.0
    if st.is_srally and skid > 0.40 and st.speed_norm > 0.15 then
        offroad = math.max(offroad, skid * 0.55)
    end

    local crash_imp = (st.ffb_env > 0.88 and st.speed_norm < 0.20) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end

    return {
        genre = "racing",
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = rpm_norm,
        steer = st.smooth_steer,
        throttle = gas,
        brake = brake,
        road_curve = 0.0,
        gear = st.gear_str,
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.ffb_env,
        boost = false,
        turbo = false,
        siren = false,
        pitch = 0.0,
        roll = 0.0,
        yaw = 0.0,
        lean = 0.0,
        motor_x = 0.0,
        motor_y = 0.0,
        motor_z = 0.0,
        weapons = false,
        missile = false,
        hit = 0.0
    }
end

return adapter
