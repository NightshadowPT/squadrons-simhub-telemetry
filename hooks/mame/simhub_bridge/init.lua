-- ============================================================================
-- Motion Forge (Universal SimHub Telemetry Bridge) — Stock MAME Lua Plugin (v3.5.1)
-- Works on stock MAME (0.240 - 0.290+, Windows & Linux) with zero patches or DLLs.
-- Streams 60 Hz v3 multi-genre JSON telemetry over a 100% NON-BLOCKING local TCP
-- listening socket (127.0.0.1:20791-20794) so MAME NEVER hangs or stutters even when
-- Motion Forge is closed, paused, or switched to another game.
--
-- Modular Architecture:
--   - Thin core router + zero-allocation ctx helper API + universal fallback (this file)
--   - Per-cabinet verified adapters in games/*.lua loaded via pcall(loadfile, ...)
--   - Longest-prefix ROM matching across Racing, Motorcycle, Combat Jet & Space cabs
--   - Emits exact MAME game_name, rom & parent_rom so Motion Forge auto-selects each game's profile
--   - Uses ONLY verified MAME ioport tags, outputs, HUD memory shares, & sound CPU channels
--     (ZERO unverified 68000 workram guesses)
--
-- Usage:
--   Enable "simhub_bridge 1" in plugin.ini (auto-configured by Motion Forge),
--   or launch directly: mame -plugin simhub_bridge outrun
-- ============================================================================

local exports = {
    name = "simhub_bridge",
    version = "3.5.1",
    description = "Streams MAME multi-genre arcade telemetry to Motion Forge",
    license = "MIT",
    author = "Motion Forge",
    subscriptions = {}
}

local simhub_bridge = exports
local plugin_folder = nil

function simhub_bridge.set_folder(path)
    if type(path) == "string" and path ~= "" then
        plugin_folder = path
    end
end

local ADAPTER_MODULES = {
    "outrun",
    "chasehq",
    "afterburner",
    "galaxyforce",
    "spaceharrier",
    "superhangon",
    "powerdrift",
    "starwars",
    "model2_racers"
}

local UNIVERSAL_VIBRATION_OUTPUTS = {
    "Vibration_motor",
    "vibration_motor",
    "Wheel_vibration",
    "Wheel_Vibration",
    "MA_Steering_Wheel_motor",
    "MB_Steering_Wheel_motor",
    "upright_wheel_motor",
    "P1_Gun_Recoil",
    "motor",
    "genout2",
    "genout7"
}

local function resolve_plugin_dir()
    if type(plugin_folder) == "string" and plugin_folder ~= "" then
        return plugin_folder
    end
    local ok, info = pcall(function() return debug.getinfo(1, "S") end)
    if ok and info and type(info.source) == "string" then
        local src = info.source
        if string.sub(src, 1, 1) == "@" then
            src = string.sub(src, 2)
        end
        local dir = src:match("^(.*)[/\\][^/\\]+$")
        if dir and dir ~= "" then
            return dir
        end
    end
    return "plugins/simhub_bridge"
end

local function sanitize_json_str(s)
    if type(s) ~= "string" then return "" end
    return (s:gsub('[\\"\r\n%z\001-\031]', ""))
end

local function finite(v, fallback)
    if type(v) ~= "number" or v ~= v or math.abs(v) == math.huge then
        return fallback or 0.0
    end
    return v
end

local function clamp(v, lo, hi)
    v = finite(v, lo or 0.0)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function bool_json(v)
    return v and "true" or "false"
end

local function starts_with(str, prefix)
    if type(str) ~= "string" or type(prefix) ~= "string" then return false end
    local plen = #prefix
    return plen > 0 and string.sub(str, 1, plen) == prefix
end

-- ============================================================================
-- Built-in Universal Fallback Adapter (any unlisted MAME ROM)
-- ============================================================================
local universal_adapter = {
    id = "universal",
    name = "Universal MAME Arcade",
    genre = "racing",
    rom_prefixes = {}
}

function universal_adapter.discover(ctx)
    local st = {
        f_steer = nil,
        f_stick_y = nil,
        f_left = nil,
        f_right = nil,
        f_up = nil,
        f_down = nil,
        f_gas = nil,
        f_brake = nil,
        f_gear = nil,
        f_turbo = nil,
        f_fire = nil,
        f_missile = nil,
        gear_is_toggle = false,
        prev_gear_btn = false,
        gear_num = 1,
        speed_norm = 0.0,
        smooth_x = 0.0,
        smooth_y = 0.0,
        vib_env = 0.0,
        crash_env = 0.0,
        genre = "racing",
        inputs = "none"
    }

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
                                if not st.f_steer and (
                                    string.find(tl, "paddle", 1, true)
                                    or string.find(tl, "dial", 1, true)
                                    or string.find(tl, "wheel", 1, true)
                                    or string.find(tl, "steer", 1, true)
                                    or string.find(tl, "stick x", 1, true)
                                    or string.find(tl, "ad stick x", 1, true)
                                    or string.find(tl, "lightgun x", 1, true)
                                ) then
                                    st.f_steer = field
                                elseif not st.f_stick_y and (
                                    string.find(tl, "stick y", 1, true)
                                    or string.find(tl, "ad stick y", 1, true)
                                    or string.find(tl, "lightgun y", 1, true)
                                ) then
                                    st.f_stick_y = field
                                elseif not st.f_gas and (
                                    string.find(tl, "pedal", 1, true)
                                    or string.find(tl, "accel", 1, true)
                                    or string.find(tl, "gas", 1, true)
                                    or string.find(tl, "throttle", 1, true)
                                ) and not string.find(tl, "2", 1, true)
                                  and not string.find(tl, "3", 1, true)
                                  and not string.find(tl, "brake", 1, true) then
                                    st.f_gas = field
                                elseif not st.f_brake and (
                                    string.find(tl, "brake", 1, true)
                                    or string.find(tl, "pedal 2", 1, true)
                                ) then
                                    st.f_brake = field
                                elseif not st.f_gear and (
                                    string.find(tl, "shift", 1, true)
                                    or string.find(tl, "gear", 1, true)
                                ) then
                                    st.f_gear = field
                                    local ok_tog, tog = pcall(function() return field.is_toggle end)
                                    if ok_tog and tog == true then
                                        st.gear_is_toggle = true
                                    end
                                elseif not st.f_turbo and (
                                    string.find(tl, "turbo", 1, true)
                                    or string.find(tl, "boost", 1, true)
                                    or string.find(tl, "nitro", 1, true)
                                    or string.find(tl, "afterburner", 1, true)
                                    or string.find(tl, "supercharger", 1, true)
                                ) then
                                    st.f_turbo = field
                                elseif not st.f_fire and (
                                    string.find(tl, "fire", 1, true)
                                    or string.find(tl, "vulcan", 1, true)
                                    or string.find(tl, "shoot", 1, true)
                                    or string.find(tl, "trigger", 1, true)
                                    or string.find(tl, "p1 button 1", 1, true)
                                ) then
                                    st.f_fire = field
                                elseif not st.f_missile and (
                                    string.find(tl, "missile", 1, true)
                                    or string.find(tl, "p1 button 2", 1, true)
                                ) then
                                    st.f_missile = field
                                elseif not st.f_left and string.find(tl, "p1 left", 1, true) then
                                    st.f_left = field
                                elseif not st.f_right and string.find(tl, "p1 right", 1, true) then
                                    st.f_right = field
                                elseif not st.f_up and string.find(tl, "p1 up", 1, true) then
                                    st.f_up = field
                                elseif not st.f_down and string.find(tl, "p1 down", 1, true) then
                                    st.f_down = field
                                end
                            end
                        end
                    end
                end
            end
        end)
    end

    if st.f_stick_y and not st.f_gas and not st.f_brake then
        st.genre = "flight"
    else
        st.genre = "racing"
    end

    local bound = {}
    if st.f_steer then
        table.insert(bound, "steer")
    elseif st.f_left or st.f_right then
        table.insert(bound, "steer(btn)")
    end
    if st.f_stick_y then table.insert(bound, "stick_y") end
    if st.f_gas then table.insert(bound, "gas") end
    if st.f_brake then table.insert(bound, "brake") end
    if st.f_gear then table.insert(bound, st.gear_is_toggle and "gear(tog)" or "gear") end
    if st.f_turbo then table.insert(bound, "turbo") end
    if st.f_fire then table.insert(bound, "fire") end
    if st.f_missile then table.insert(bound, "missile") end
    st.inputs = (#bound > 0) and table.concat(bound, "+") or "none"

    return st
end

function universal_adapter.sample(ctx, st)
    local x_raw = 0.0
    if st.f_steer then
        x_raw = ctx.read_analog(st.f_steer, true, 0, 255, nil)
    else
        local l = ctx.read_button(st.f_left) and -1.0 or 0.0
        local r = ctx.read_button(st.f_right) and 1.0 or 0.0
        x_raw = l + r
    end
    st.smooth_x = st.smooth_x + (x_raw - st.smooth_x) * 0.35

    local y_raw = 0.0
    if st.f_stick_y then
        y_raw = ctx.read_analog(st.f_stick_y, true, 0, 255, nil)
    elseif st.genre == "flight" then
        local u = ctx.read_button(st.f_up) and -1.0 or 0.0
        local d = ctx.read_button(st.f_down) and 1.0 or 0.0
        y_raw = u + d
    end
    st.smooth_y = st.smooth_y + (y_raw - st.smooth_y) * 0.35

    local gas = 0.0
    if st.f_gas then
        if ctx.is_analog(st.f_gas) then
            gas = ctx.read_analog(st.f_gas, false, 0, 255, nil)
        else
            gas = ctx.read_button(st.f_gas) and 1.0 or 0.0
        end
    elseif st.genre == "flight" then
        gas = 0.70
    end

    local brake = 0.0
    if st.f_brake then
        if ctx.is_analog(st.f_brake) then
            brake = ctx.read_analog(st.f_brake, false, 0, 255, nil)
        else
            brake = ctx.read_button(st.f_brake) and 1.0 or 0.0
        end
    end

    local turbo = ctx.read_button(st.f_turbo)
    local weapons = ctx.read_button(st.f_fire)
    local missile = ctx.read_button(st.f_missile)

    local gear_pressed = ctx.read_button(st.f_gear)
    if st.f_gear then
        if st.gear_is_toggle then
            st.gear_num = gear_pressed and 2 or 1
        else
            if gear_pressed and not st.prev_gear_btn then
                st.gear_num = (st.gear_num == 1) and 2 or 1
            end
        end
    else
        st.gear_num = (st.speed_norm > 0.52) and 2 or 1
    end
    st.prev_gear_btn = gear_pressed

    -- Scan common MAME vibration / FFB outputs
    local vib_peak = 0.0
    for _, name in ipairs(UNIVERSAL_VIBRATION_OUTPUTS) do
        local v = ctx.output(name)
        if v ~= 0 then
            local n = math.abs(v)
            if n > 1.0 then
                n = math.min(1.0, n / 255.0)
            end
            if n > vib_peak then vib_peak = n end
        end
    end
    if vib_peak > st.vib_env then
        st.vib_env = st.vib_env + (vib_peak - st.vib_env) * 0.55
    else
        st.vib_env = st.vib_env * 0.90
        if st.vib_env < 0.01 then st.vib_env = 0.0 end
    end

    -- Speed kinematics
    local dt = ctx.dt
    local max_spd = turbo and 1.15 or 1.0
    local accel = gas * 0.36 + (turbo and 0.20 or 0.0)
    local decel = brake * 0.78 + 0.09 * st.speed_norm
    st.speed_norm = ctx.clamp(st.speed_norm + (accel - decel) * dt, 0.0, max_spd)

    local corner_load = math.abs(st.smooth_x) * st.speed_norm
    local skid = (corner_load > 0.58) and ctx.clamp((corner_load - 0.58) * 2.4, 0.0, 1.0) or 0.0
    local offroad = (st.vib_env > 0.12 and st.speed_norm > 0.08) and st.vib_env or 0.0

    local crash_imp = (st.vib_env > 0.85 and st.speed_norm < 0.20) and 0.55 or 0.0
    st.crash_env = math.max(crash_imp, st.crash_env * 0.88)
    if st.crash_env < 0.02 then st.crash_env = 0.0 end

    return {
        genre = st.genre,
        inputs = st.inputs,
        in_game = true,
        speed_kmh = -1.0,
        speed_norm = st.speed_norm,
        rpm_norm = -1.0,
        steer = st.smooth_x,
        throttle = gas,
        brake = brake,
        road_curve = 0.0,
        gear = tostring(st.gear_num),
        skid = skid,
        offroad = offroad,
        crash = st.crash_env,
        ffb = st.vib_env,
        boost = turbo,
        turbo = turbo,
        siren = false,
        pitch = -st.smooth_y,
        roll = st.smooth_x,
        yaw = st.smooth_x * 0.35,
        lean = st.smooth_x,
        motor_x = 0.0,
        motor_y = 0.0,
        motor_z = 0.0,
        weapons = weapons,
        missile = missile,
        hit = 0.0
    }
end

-- ============================================================================
-- Adapter Loader (fault-isolated via pcall(loadfile, ...))
-- ============================================================================
local function load_adapters(plugin_dir)
    local adapters = {}
    local sep = plugin_dir:find("\\", 1, true) and "\\" or "/"

    for _, mod_name in ipairs(ADAPTER_MODULES) do
        local path = plugin_dir .. sep .. "games" .. sep .. mod_name .. ".lua"
        local ok_load, chunk = pcall(loadfile, path)
        if not ok_load or type(chunk) ~= "function" then
            local fallback_path = "plugins/simhub_bridge/games/" .. mod_name .. ".lua"
            ok_load, chunk = pcall(loadfile, fallback_path)
        end

        if ok_load and type(chunk) == "function" then
            local ok_exec, adapter = pcall(chunk)
            if ok_exec
                and type(adapter) == "table"
                and type(adapter.discover) == "function"
                and type(adapter.sample) == "function"
                and type(adapter.rom_prefixes) == "table"
            then
                if type(adapter.id) ~= "string" or adapter.id == "" then
                    adapter.id = mod_name
                end
                table.insert(adapters, adapter)
            end
        end
    end

    return adapters
end

local function select_adapter(adapters, rom_lower)
    local best = nil
    local best_len = 0
    for _, adapter in ipairs(adapters) do
        for _, prefix in ipairs(adapter.rom_prefixes) do
            local p = string.lower(tostring(prefix or ""))
            local plen = #p
            if plen > best_len and string.sub(rom_lower, 1, plen) == p then
                best_len = plen
                best = adapter
            end
        end
    end
    return best or universal_adapter
end

-- ============================================================================
-- Zero-Allocation Top-Level Helpers (avoid creating closures per frame at 60 Hz)
-- ============================================================================
local function raw_port_read(port)
    return port:read()
end

local function raw_field_live_state(field)
    return field.live_state
end

local function raw_output_get(out_mgr, name)
    return out_mgr:get_value(name)
end

local function raw_sock_open(f, target)
    return f:open(target)
end

local function raw_sock_read(f, len)
    return f:read(len)
end

local function raw_sock_write(f, data)
    return f:write(data)
end

local function raw_sock_close(f)
    return f:close()
end

local function raw_share_u16(s, offset)
    return s:read_u16(offset)
end

local function raw_space_u8(sp, addr)
    return sp:read_u8(addr)
end

local function raw_space_u16(sp, addr)
    return sp:read_u16(addr)
end

-- ============================================================================
-- Plugin Entry Point
-- ============================================================================
function simhub_bridge.startplugin()
    -- Non-blocking listening socket pool (bind+listen takes <0.05 ms and NEVER blocks MAME's main thread,
    -- unlike client-mode connect() which stalls Windows for ~2 seconds every 3 seconds when disconnected).
    -- Multiple slots cleanly bypass Windows TIME_WAIT on rapid ROM restarts (MAME's winsocket.cpp omits SO_REUSEADDR).
    local LISTEN_HOST = "127.0.0.1"
    local LISTEN_PORTS = { 20791, 20792, 20793, 20794 }
    local listen_slot_idx = 0

    local plugin_dir = resolve_plugin_dir()
    local loaded_adapters = load_adapters(plugin_dir)

    local sock = nil
    local client_connected = false
    local active_listen_port = 0
    local announced_listen = false
    local next_bind_frame = 0
    local frame_count = 0

    local rom_name = ""
    local rom_lower = ""
    local game_name = ""
    local parent_rom = ""
    local active_adapter = universal_adapter
    local adapter_state = {}
    local inputs_summary = "none"

    -- Per-session caches cleared on machine reset/stop to eliminate 60 Hz hash lookups and closure allocations
    local port_cache = {}
    local share_cache = {}
    local space_cache = {}
    local field_meta_cache = setmetatable({}, { __mode = "k" })
    local cached_output_mgr = nil

    -- Shared ctx helper API passed to every adapter's discover(ctx) & sample(ctx, state)
    local ctx = {
        rom = "",
        dt = 1.0 / 60.0,
        frame = 0,
        clamp = clamp,
        finite = finite,
        starts_with = starts_with
    }

    local function reset_session_caches()
        port_cache = {}
        share_cache = {}
        space_cache = {}
        field_meta_cache = setmetatable({}, { __mode = "k" })
        cached_output_mgr = nil
    end

    function ctx.port(tag)
        if type(tag) ~= "string" or tag == "" then return nil end
        local cached = port_cache[tag]
        if cached ~= nil then
            return (cached ~= false) and cached or nil
        end
        local ok, p = pcall(function()
            local ioport = manager.machine.ioport
            if not ioport or not ioport.ports then return nil end
            local ports = ioport.ports
            local found = ports[tag]
            if found then return found end
            if string.sub(tag, 1, 1) == ":" then
                return ports[string.sub(tag, 2)]
            else
                return ports[":" .. tag]
            end
        end)
        local resolved = (ok and p) or nil
        port_cache[tag] = resolved or false
        return resolved
    end

    function ctx.field_first(tag)
        local port = ctx.port(tag)
        if not port then return nil end
        local ok, f = pcall(function()
            if not port.fields then return nil end
            for _, field in pairs(port.fields) do
                return field
            end
            return nil
        end)
        return ok and f or nil
    end

    function ctx.field_by_mask(tag, mask)
        local port = ctx.port(tag)
        if not port or type(mask) ~= "number" then return nil end
        local ok, f = pcall(function()
            if not port.fields then return nil end
            for _, field in pairs(port.fields) do
                if field.mask == mask then
                    return field
                end
            end
            return nil
        end)
        return ok and f or nil
    end

    function ctx.is_analog(field)
        if not field then return false end
        local ok, result = pcall(function()
            if field.is_analog ~= nil then
                return field.is_analog == true
            end
            local maxv = field.maxvalue
            local minv = field.minvalue or 0
            return type(maxv) == "number" and (maxv - minv) > 1
        end)
        return ok and result == true
    end

    function ctx.read_port_raw(tag)
        local port = ctx.port(tag)
        if not port then return nil end
        local ok, v = pcall(raw_port_read, port)
        if ok and type(v) == "number" then
            return math.floor(v)
        end
        return nil
    end

    local function get_field_meta(field, default_min, default_max)
        local meta = field_meta_cache[field]
        if meta then return meta end

        local port = nil
        local has_port_read = false
        local mask = 255
        local minv = nil
        local maxv = nil
        local is_rev = false
        local active_low = false

        pcall(function()
            if field.port and field.port.read then
                port = field.port
                has_port_read = true
            end
        end)
        pcall(function()
            if type(field.mask) == "number" and field.mask > 0 then
                mask = math.floor(field.mask)
            end
        end)
        pcall(function()
            if type(field.minvalue) == "number" then
                minv = field.minvalue
            end
            if type(field.maxvalue) == "number" then
                maxv = field.maxvalue
            end
        end)
        pcall(function()
            is_rev = (field.analog_reverse == true or field.reverse == true or field.is_reversed == true)
        end)
        pcall(function()
            local defv = field.defvalue
            if type(defv) == "number" and ((math.floor(defv) & mask) ~= 0) then
                active_low = true
            end
        end)

        local shift = 0
        local m = mask
        while (m & 1) == 0 and shift < 32 do
            m = m >> 1
            shift = shift + 1
        end
        local span_max = mask >> shift

        meta = {
            port = port,
            has_port_read = has_port_read,
            mask = mask,
            shift = shift,
            span_max = span_max,
            minv = minv,
            maxv = maxv,
            is_rev = is_rev,
            active_low = active_low
        }
        field_meta_cache[field] = meta
        return meta
    end

    -- Direct port-level analog reader (bypasses port.fields / field.port completely; uses the exact same
    -- ctx.port(tag):read() path verified across MAME 0.240 - 0.290+).
    function ctx.read_port_analog(tag, centered, default_min, default_max, reversed, mask)
        local raw_val = ctx.read_port_raw(tag)
        if raw_val == nil then return nil end

        local m = (type(mask) == "number" and mask > 0) and math.floor(mask) or 0xFF
        local shift = 0
        local tmp = m
        while (tmp & 1) == 0 and shift < 32 do
            tmp = tmp >> 1
            shift = shift + 1
        end
        local raw = (raw_val & m) >> shift
        local minv = (type(default_min) == "number") and default_min or 0
        local maxv = (type(default_max) == "number" and default_max > minv) and default_max or (m >> shift)
        if maxv <= minv then maxv = minv + 255 end

        local norm = clamp((raw - minv) / (maxv - minv), 0.0, 1.0)
        if reversed == true then
            norm = 1.0 - norm
        end
        if centered then
            return (norm * 2.0) - 1.0
        end
        return norm
    end

    -- Hardened zero-allocation analog ioport reader across MAME 0.240 - 0.290+:
    -- Prefers cached field.port:read() with masked bit-shift extraction + explicit PORT_REVERSE support.
    function ctx.read_analog(field, centered, default_min, default_max, reversed)
        if not field then return 0.0 end

        local meta = get_field_meta(field, default_min, default_max)
        local val = nil
        if meta.has_port_read and meta.port then
            local ok_port, port_val = pcall(raw_port_read, meta.port)
            if ok_port and type(port_val) == "number" then
                val = port_val
            end
        end
        if val == nil then
            local ok_ls, ls_val = pcall(raw_field_live_state, field)
            if ok_ls and type(ls_val) == "number" then
                val = ls_val
            end
        end

        if type(val) ~= "number" then return 0.0 end

        local raw = (math.floor(val) & meta.mask) >> meta.shift
        local minv = meta.minv
        local maxv = meta.maxv
        if type(minv) ~= "number" then minv = default_min or 0 end
        if type(maxv) ~= "number" or maxv <= minv then
            maxv = default_max or ((meta.span_max > minv) and meta.span_max or (minv + 255))
        end

        local norm = clamp((raw - minv) / (maxv - minv), 0.0, 1.0)
        local is_rev = meta.is_rev
        if reversed ~= nil then
            is_rev = (reversed == true)
        end
        if is_rev then
            norm = 1.0 - norm
        end

        if centered then
            return (norm * 2.0) - 1.0
        end
        return norm
    end

    function ctx.read_button(field)
        if not field then return false end
        local meta = get_field_meta(field, 0, 1)
        if not meta.has_port_read or not meta.port or meta.mask <= 0 then
            return false
        end
        local ok, v = pcall(raw_port_read, meta.port)
        if not ok or type(v) ~= "number" then
            return false
        end
        local active = ((math.floor(v) & meta.mask) ~= 0)
        return meta.active_low and (not active) or active
    end

    -- Direct bit read for verified IP_ACTIVE_LOW (active_low=true) or IP_ACTIVE_HIGH (active_low=false) ports
    function ctx.read_port_bit(tag, mask, active_low)
        if type(mask) ~= "number" or mask <= 0 then return false end
        local raw = ctx.read_port_raw(tag)
        if raw == nil then return false end
        local bit_set = ((raw & math.floor(mask)) ~= 0)
        if active_low then
            return not bit_set
        end
        return bit_set
    end

    function ctx.output(name)
        if type(name) ~= "string" or name == "" then return 0 end
        if cached_output_mgr == nil then
            local ok_m, out_mgr = pcall(function()
                local out = manager.machine.output
                return (out and out.get_value) and out or nil
            end)
            cached_output_mgr = (ok_m and out_mgr) or false
        end
        if not cached_output_mgr then return 0 end
        local ok, v = pcall(raw_output_get, cached_output_mgr, name)
        return (ok and type(v) == "number") and finite(v, 0) or 0
    end

    -- Verified MAME memory share helper (e.g. ":textram" HUD tile memory in segaorun.cpp)
    function ctx.share(tag)
        if type(tag) ~= "string" or tag == "" then return nil end
        local cached = share_cache[tag]
        if cached ~= nil then
            return (cached ~= false) and cached or nil
        end
        local ok, sh = pcall(function()
            local mem = manager.machine.memory
            if not mem or not mem.shares then return nil end
            local shares = mem.shares
            local found = shares[tag]
            if found then return found end
            if string.sub(tag, 1, 1) == ":" then
                return shares[string.sub(tag, 2)]
            else
                return shares[":" .. tag]
            end
        end)
        local resolved = (ok and sh) or nil
        share_cache[tag] = resolved or false
        return resolved
    end

    function ctx.share_u16(tag, offset)
        local sh = ctx.share(tag)
        if not sh or type(offset) ~= "number" then return nil end
        local ok, v = pcall(raw_share_u16, sh, offset)
        if ok and type(v) == "number" then
            return math.floor(v)
        end
        return nil
    end

    -- Verified MAME device address-space reader (e.g. ":soundcpu" Z80 PCM channel status in segaorun.cpp)
    function ctx.cpu_space(cpu_tag, space_name)
        if type(cpu_tag) ~= "string" or cpu_tag == "" then return nil end
        local sname = (type(space_name) == "string" and space_name ~= "") and space_name or "program"
        local key = cpu_tag .. "|" .. sname
        local cached = space_cache[key]
        if cached ~= nil then
            return (cached ~= false) and cached or nil
        end
        local ok, sp = pcall(function()
            local devs = manager.machine.devices
            if not devs then return nil end
            local dev = devs[cpu_tag]
            if not dev then
                if string.sub(cpu_tag, 1, 1) == ":" then
                    dev = devs[string.sub(cpu_tag, 2)]
                else
                    dev = devs[":" .. cpu_tag]
                end
            end
            if not dev or not dev.spaces then return nil end
            return dev.spaces[sname]
        end)
        local resolved = (ok and sp) or nil
        space_cache[key] = resolved or false
        return resolved
    end

    function ctx.cpu_u8(cpu_tag, space_name, addr)
        local sp = ctx.cpu_space(cpu_tag, space_name)
        if not sp or type(addr) ~= "number" then return nil end
        local ok, v = pcall(raw_space_u8, sp, addr)
        if ok and type(v) == "number" then
            return math.floor(v) & 0xFF
        end
        return nil
    end

    function ctx.cpu_u16(cpu_tag, space_name, addr)
        local sp = ctx.cpu_space(cpu_tag, space_name)
        if not sp or type(addr) ~= "number" then return nil end
        local ok, v = pcall(raw_space_u16, sp, addr)
        if ok and type(v) == "number" then
            return math.floor(v) & 0xFFFF
        end
        return nil
    end

    local function close_sock()
        if sock then
            pcall(raw_sock_close, sock)
        end
        sock = nil
        client_connected = false
        active_listen_port = 0
        announced_listen = false
    end

    local function try_popmessage(msg)
        pcall(function()
            if manager and manager.machine and manager.machine.popmessage then
                manager.machine:popmessage(msg)
            end
        end)
    end

    -- Opens a 100% NON-BLOCKING local TCP listening socket (OPEN_FLAG_READ | WRITE | CREATE = 7 = "rwc").
    -- Matches MAME 0.251's built-in gdbstub/init.lua idiom (emu.file("", 7)), with fallback to emu.file("rwc").
    -- In MAME's winsocket.cpp, OPEN_FLAG_CREATE calls bind()+listen() (<0.05 ms, never blocks!).
    local function ensure_listener()
        if sock then return true end
        if frame_count < next_bind_frame then return false end

        local count = #LISTEN_PORTS
        for attempt = 1, count do
            local idx = ((listen_slot_idx + attempt - 1) % count) + 1
            local port = LISTEN_PORTS[idx]
            local ok, f = pcall(emu.file, "", 7)
            if not ok or not f then
                ok, f = pcall(emu.file, "rwc")
            end
            if ok and f then
                local ok_open, err = pcall(raw_sock_open, f, "socket." .. LISTEN_HOST .. ":" .. tostring(port))
                if ok_open and not err then
                    sock = f
                    client_connected = false
                    active_listen_port = port
                    listen_slot_idx = idx
                    announced_listen = false
                    return true
                else
                    pcall(raw_sock_close, f)
                end
            end
        end

        -- All 4 slots occupied; retry in ~3 seconds (still 100% non-blocking bind checks)
        next_bind_frame = frame_count + 180
        return false
    end

    -- Non-blocking client accept + handshake poll via select(0) inside MAME's win_osd_socket::read().
    -- When Motion Forge connects it immediately sends "MF\n":
    --   Read #1 : sock:read(64) accepts the client (m_listening -> false) in <0.05 ms and returns ""
    --   Read #2 : immediate second non-blocking sock:read(64) reads "MF\n" (#chunk > 0) on the SAME tick!
    local function poll_client_ready()
        if client_connected and sock then return true end
        if not ensure_listener() then return false end

        local ok_r, chunk = pcall(raw_sock_read, sock, 64)
        if not ok_r then
            close_sock()
            next_bind_frame = frame_count + 30
            return false
        end

        if type(chunk) == "string" and #chunk == 0 then
            -- If Read #1 just accepted the client socket, Read #2 immediately consumes "MF\n" without waiting an extra frame.
            local ok_r2, chunk2 = pcall(raw_sock_read, sock, 64)
            if not ok_r2 then
                close_sock()
                next_bind_frame = frame_count + 30
                return false
            end
            chunk = chunk2
        end

        if type(chunk) == "string" and #chunk > 0 then
            client_connected = true
            local label_rom = (rom_name ~= "") and rom_name or "mame"
            try_popmessage(
                "Motion Forge v3 connected (:" .. tostring(active_listen_port) .. " | " .. label_rom .. " | " .. active_adapter.id .. ")"
            )
            return true
        end

        return false
    end

    local function format_v3_json(t)
        local adapter_id = sanitize_json_str(t.adapter or active_adapter.id or "universal")
        local genre = sanitize_json_str(t.genre or active_adapter.genre or "racing")
        local inputs = sanitize_json_str(t.inputs or inputs_summary or "none")
        local gear = sanitize_json_str(tostring(t.gear or "1"))
        if gear == "" then gear = "1" end

        local in_game = (t.in_game == nil) and true or (t.in_game == true)
        local paused = (t.paused == true)

        local speed_mvp = clamp((t.speed ~= nil) and t.speed or (t.speed_norm or 0.0), 0.0, 1.0)
        local curvature_mvp = clamp((t.curvature ~= nil) and t.curvature or (t.road_curve or 0.0), -1.0, 1.0)
        local slope_mvp = clamp(t.slope or 0.0, -1.0, 1.0)
        local offroad_flag = ((t.offroad_flag == 1) or (t.offroad_flag == true) or ((t.offroad or 0.0) > 0.12)) and 1 or 0
        local crash_flag = ((t.crash_flag == 1) or (t.crash_flag == true) or ((t.crash or 0.0) > 0.10)) and 1 or 0
        local gear_high = 0
        if t.gear_high ~= nil then
            gear_high = ((t.gear_high == 1) or (t.gear_high == true)) and 1 or 0
        else
            gear_high = (gear ~= "1" and gear ~= "0" and gear ~= "N") and 1 or 0
        end

        return string.format(
            '{"adapter":"%s","genre":"%s","rom":"%s","parent_rom":"%s","game_name":"%s","inputs":"%s","in_game":%s,"paused":%s,'
                .. '"speed":%.4f,"curvature":%.4f,"slope":%.4f,"offroad_flag":%d,"crash_flag":%d,"gear_high":%d,'
                .. '"speed_kmh":%.2f,"speed_norm":%.4f,"rpm_norm":%.4f,'
                .. '"steer":%.4f,"throttle":%.4f,"brake":%.4f,"road_curve":%.4f,"gear":"%s",'
                .. '"skid":%.4f,"offroad":%.4f,"crash":%.4f,"ffb":%.4f,'
                .. '"boost":%s,"turbo":%s,"siren":%s,'
                .. '"pitch":%.4f,"roll":%.4f,"yaw":%.4f,"lean":%.4f,'
                .. '"motor_x":%.4f,"motor_y":%.4f,"motor_z":%.4f,'
                .. '"weapons":%s,"missile":%s,"hit":%.4f}\n',
            adapter_id,
            genre,
            rom_name,
            parent_rom,
            game_name,
            inputs,
            bool_json(in_game),
            bool_json(paused),
            speed_mvp,
            curvature_mvp,
            slope_mvp,
            offroad_flag,
            crash_flag,
            gear_high,
            finite(t.speed_kmh, -1.0),
            clamp(t.speed_norm or 0.0, 0.0, 1.5),
            clamp(t.rpm_norm ~= nil and t.rpm_norm or -1.0, -1.0, 1.0),
            clamp(t.steer or 0.0, -1.0, 1.0),
            clamp(t.throttle or 0.0, 0.0, 1.0),
            clamp(t.brake or 0.0, 0.0, 1.0),
            clamp(t.road_curve or 0.0, -1.0, 1.0),
            gear,
            clamp(t.skid or 0.0, 0.0, 1.0),
            clamp(t.offroad or 0.0, 0.0, 1.0),
            clamp(t.crash or 0.0, 0.0, 1.0),
            clamp(t.ffb or 0.0, 0.0, 1.0),
            bool_json(t.boost == true),
            bool_json(t.turbo == true),
            bool_json(t.siren == true),
            clamp(t.pitch or 0.0, -1.0, 1.0),
            clamp(t.roll or 0.0, -1.0, 1.0),
            clamp(t.yaw or 0.0, -1.0, 1.0),
            clamp(t.lean or 0.0, -1.0, 1.0),
            clamp(t.motor_x or 0.0, -1.0, 1.0),
            clamp(t.motor_y or 0.0, -1.0, 1.0),
            clamp(t.motor_z or 0.0, -1.0, 1.0),
            bool_json(t.weapons == true),
            bool_json(t.missile == true),
            clamp(t.hit or 0.0, 0.0, 1.0)
        )
    end

    local function on_start()
        reset_session_caches()
        rom_name = sanitize_json_str(emu.romname() or "unknown")
        rom_lower = string.lower(rom_name)
        game_name = ""
        parent_rom = ""
        pcall(function()
            if manager and manager.machine and manager.machine.system then
                local sys = manager.machine.system
                if type(sys.description) == "string" and sys.description ~= "" then
                    game_name = sanitize_json_str(sys.description)
                end
                if type(sys.parent) == "string" and sys.parent ~= "" and sys.parent ~= "0" then
                    parent_rom = sanitize_json_str(sys.parent)
                end
            end
        end)
        frame_count = 0
        next_bind_frame = 0

        ctx.rom = rom_lower
        ctx.frame = 0

        active_adapter = select_adapter(loaded_adapters, rom_lower)
        if active_adapter == universal_adapter and parent_rom ~= "" then
            active_adapter = select_adapter(loaded_adapters, string.lower(parent_rom))
        end
        if game_name == "" then
            if active_adapter and active_adapter ~= universal_adapter and type(active_adapter.name) == "string" and active_adapter.name ~= "" then
                game_name = sanitize_json_str(active_adapter.name)
            else
                game_name = rom_name
            end
        end
        local ok_d, st = pcall(active_adapter.discover, ctx)
        if ok_d and type(st) == "table" then
            adapter_state = st
        else
            active_adapter = universal_adapter
            local ok_u, ust = pcall(universal_adapter.discover, ctx)
            adapter_state = (ok_u and type(ust) == "table") and ust or {}
        end
        inputs_summary = sanitize_json_str(adapter_state.inputs or "none")

        if ensure_listener() and not client_connected and not announced_listen then
            announced_listen = true
            try_popmessage(
                "Motion Forge v3.5 ready (:" .. tostring(active_listen_port) .. " | " .. game_name .. " [" .. rom_name .. "] | " .. active_adapter.id .. ")"
            )
        end
    end

    local function on_periodic()
        if not client_connected then
            poll_client_ready()
        end
    end

    local function on_frame()
        frame_count = frame_count + 1
        ctx.frame = frame_count
        if not poll_client_ready() then return end

        local ok_s, telemetry = pcall(active_adapter.sample, ctx, adapter_state)
        if not ok_s or type(telemetry) ~= "table" then
            return
        end

        if telemetry.inputs and telemetry.inputs ~= "" then
            inputs_summary = sanitize_json_str(telemetry.inputs)
        end

        local payload = format_v3_json(telemetry)
        local ok_w, written = pcall(raw_sock_write, sock, payload)
        if not ok_w or not written or written <= 0 then
            close_sock()
            -- Re-open a fresh non-blocking listener shortly on the next slot
            next_bind_frame = frame_count + 15
        end
    end

    local function on_stop()
        reset_session_caches()
        close_sock()
    end

    -- Open non-blocking listener immediately at plugin load (matches MAME 0.251 gdbstub/init.lua)
    ensure_listener()

    -- Dual-API lifecycle registration:
    --   - MAME 0.254+ : emu.add_machine_reset_notifier / stop / frame
    --   - MAME <= 0.253 (incl. 0.251): emu.register_start / register_stop / register_frame / register_periodic
    if type(emu.add_machine_reset_notifier) == "function" then
        table.insert(simhub_bridge.subscriptions, emu.add_machine_reset_notifier(on_start))
    elseif type(emu.register_start) == "function" then
        emu.register_start(on_start)
    end

    if type(emu.add_machine_stop_notifier) == "function" then
        table.insert(simhub_bridge.subscriptions, emu.add_machine_stop_notifier(on_stop))
    elseif type(emu.register_stop) == "function" then
        emu.register_stop(on_stop)
    end

    if type(emu.add_machine_frame_notifier) == "function" then
        table.insert(simhub_bridge.subscriptions, emu.add_machine_frame_notifier(on_frame))
    elseif type(emu.register_frame) == "function" then
        emu.register_frame(on_frame)
    elseif type(emu.register_frame_done) == "function" then
        emu.register_frame_done(on_frame)
    end

    if type(emu.register_periodic) == "function" then
        emu.register_periodic(on_periodic)
    end
end

return exports
