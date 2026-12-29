# Motion Forge (v2.25.0-alpha.7) — Peripherals to Motion Translation Engine (Racing • Flight • Space)

A native **Windows (.NET 8 WPF)** multi-game telemetry bridge, **Simagic Wheel & Pedals / MOZA AB9 DirectInput Force Feedback** driver, **Hybrid Audio + Screen Hit Detector**, game-hook suite, and live cockpit HUD that translates HOTAS, steering wheels, pedals, shifters, and game hooks into 6DOF motion, wheel/stick FFB, wind, and ButtKicker/ShakeIt haptics for **SimHub 9.11.5+ External Sim Integration** at 100 Hz — protected by a **6-layer motion rig safety pipeline** and a **Telemetry Output Gate**.

### What's New in v2.25.0-alpha.7 (Phase 1B, 2 & 3 — Sidebar Rail, Effect Matrix, Searchable Game Picker & VR/Tray Polish)
- **Collapsible Left Sidebar Rail & Zero-Scroll Sub-Tabs**: Replaced the tall 3-row header and 5-tab bar with a sleek compact Command Top Bar + **4-section Collapsible Left Sidebar Rail** (`Dashboard & HUD` · `Game & Controllers [Game/Hook/Gate | Controllers & Bindings]` · `Tuning & Effects [Effect Matrix | 6DOF Axis & Safety | Hit Detector Sensors]` · `Apps & Settings`), eliminating cross-tab duplication and the 1,400 px MAME Hybrid scroll wall.
- **Grouped & Searchable Game Picker + Flattened Per-Game HOTAS**: Instant search across all 23+ games/ROMs with **Favorites (★)**, **Recently Played**, grouped categories, dynamic custom MAME ROM cleanup, and flattened per-game HOTAS storage (with seamless migration of existing per-ship bindings).
- **Aligned 3-Device Effect Matrix & Device-Isolated Test Bench**: All 7 shared effects aligned strictly row-by-row across **Motion Rig (Cyan)**, **Stick/Wheel FFB (Violet)**, and **ButtKicker (Ember)** with per-device steady LED dots, **1-click Mute (`M`)** preserving saved gains, **double-click numeric-pill reset**, genre-aware Test Bench buttons, and **`[Motion] [FFB] [ButtKicker]` device-isolation toggles**.
- **Global Tactile Hardware, Multi-Monitor Hit Sensors & VR/Tray Craft**: Promoted **ButtKicker Hardware Layout** & **ShakeIt Channel Routing** to global settings in `Apps & Settings`; collapsed advanced SimHub UDP/signatures into an `Expander`; upgraded `RegionPickerWindow` & `ScreenImpactCaptureService` to full multi-monitor virtual desktop with a **3-second Alt-Tab countdown** and threshold-marked sensor bars; made Dashboard's Hook Monitor state-aware; added independent **`Minimize to System Tray`**, **color-coded live Tray Icon states** (Standby / LIVE / Attention / E-STOP), and wired VR voice previews + optional **E-STOP** & **Game Switch** cockpit alerts.

> **Direct Download (Ready-to-Run Windows x64 `MotionForge.exe` + All Game Hooks + ShakeIt Profile + Full Source):**
> **[Download MotionForge.zip (v2.25.0-alpha.7)](https://github.com/NightshadowPT/squadrons-simhub-telemetry/releases/download/v2.25.0-alpha.7/MotionForge.zip)**  |  **[Mirror (repo `releases/MotionForge.zip`)](https://github.com/NightshadowPT/squadrons-simhub-telemetry/raw/main/releases/MotionForge.zip)**
> *(View [All GitHub Releases](https://github.com/NightshadowPT/squadrons-simhub-telemetry/releases))*

---

## Supported Games & Included Hooks

| Game / Series | Genre | Included Hook / Telemetry Modes | Motion, MOZA AB9 FFB & ButtKicker Highlights |
| :--- | :--- | :--- | :--- |
| **STAR WARS: Squadrons** | Space Flight | `ControllerPhysics` (**Verified Built-In**, 100% EAC online-safe) + Offline `MemoryReader` (**Experimental**) | 6DOF dogfighting, 360° space-roll folding, Boost kick, Drift slip, MOZA AB9 gun/missile FFB |
| **Rebel Galaxy Outlaw** | Space Flight | `ControllerPhysics` (**Verified Built-In** — Per-Ship Auto-Save, 1-Click Listen-to-Bind + 2nd-order Ship Inertia) + Direct `MemoryReader` (**Experimental**) | Full ship catalog (`Platypus` → `Coyote`) with **automatic per-ship joystick & per-game tuning auto-save**, **MOZA AB9 stick FFB**, ambient flight rumble |
| **Ace Combat 7: Skies Unknown** | Combat Jet | `ControllerPhysics` (**Verified Built-In**, default / online-safe) + **UE4SS Lua Hook** (**Mod Hook — Setup Required**, `hooks\unreal\ac7_telemetry_hook.lua` → `ExternalHookUdp`) | Supersonic high-G turns, afterburner thrust, high-G stall buffet on ButtKicker |
| **Ace Combat 8: Wings of Theve** | Combat Jet (UE5) | `ControllerPhysics` (**Verified Built-In**, default / online-safe) + **UE5 UE4SS Lua Hook** (**Experimental**, `hooks\unreal\ac8_telemetry_hook.lua` → `ExternalHookUdp`) | F-15EX / F-22A / F-35C / Su-57 / ASF-X profiles, afterburner & Mach G-scaling |
| **Wing Commander Series** | Space Flight | DOSBox WC1–WC4 / Privateer / Prophecy (`ControllerPhysics`, **Verified Built-In**) + **WC Saga / FS2Open Hook** (**Experimental**, `hooks\wingcommander\wc_telemetry-sct.tbm` → `ExternalHookUdp`) | Classic Hornet / Rapier / Hellcat / Excalibur / Centurion / Vampire profiles |
| **MAME Arcade Racing (OutRun & Classics)** | Arcade Racing | **1-Click Stock-MAME Lua Plugin** (**Mod Hook**, `hooks\mame\simhub_bridge\` → `MameTcpHook` TCP `20790`, auto-enables `plugin.ini`) + `ControllerPhysics` (**Verified Built-In**, Cannonball / other emulators) | **OutRun 68000 RAM speed/skid/crash & off-road reads**, car skidding yaw & sway shudder, braking pitch dive, Low/High gear kick, **speed-proportional ButtKicker road texture**! |

---

## Table of Contents
1. [What's Inside the Download](#1-whats-inside-the-download)
2. [Prerequisites](#2-prerequisites)
3. [Step-by-Step Installation Guide (Windows)](#3-step-by-step-installation-guide-windows)
4. [SimHub 9.11.5+ Setup & 1-Click Sync](#4-simhub-9115-setup--1-click-sync)
5. [First-Run Motion Rig Safety Test (Mandatory!)](#5-first-run-motion-rig-safety-test-mandatory)
6. [6-Layer Motion Rig Safety Architecture](#6-6-layer-motion-rig-safety-architecture)
7. [MAME Arcade Racing (OutRun & Classics) — Skid & ButtKicker Setup](#7-mame-arcade-racing-outrun--classics--skid--buttkicker-setup)
8. [Ace Combat 7 & Ace Combat 8 Hook Setup (UE4SS)](#8-ace-combat-7--ace-combat-8-hook-setup-ue4ss)
9. [Wing Commander Series Hook Setup (DOSBox & WC Saga)](#9-wing-commander-series-hook-setup-dosbox--wc-saga)
10. [STAR WARS: Squadrons & Rebel Galaxy Outlaw Setup](#10-star-wars-squadrons--rebel-galaxy-outlaw-setup)
11. [Configuring SimHub Motion, Wind Sim & ButtKicker (ShakeIt)](#11-configuring-simhub-motion-wind-sim--buttkicker-shakeit)
12. [Building from Source (Optional)](#12-building-from-source-optional)
13. [Troubleshooting](#13-troubleshooting)

---

## 1. What's Inside the Download

When you extract `MotionForge.zip`, you will see:

```text
MotionForge/
├── app/                                      # Ready-to-run Windows x64 application!
│   ├── MotionForge.exe                       # Double-click this on Windows
│   ├── Run-With-Diagnostics.bat              # Diagnostic launcher if needed
│   ├── simhub/
│   │   ├── StarWarsSquadrons.simdef          # SimHub 9.11.5+ External Sim definition (multi-game)
│   │   ├── MotionForge.siprofile             # Pre-tuned SimHub ShakeIt Bass Shakers profile (Mono ButtKicker)
│   │   ├── Sync-SimHubDefinition.ps1         # Automatic signature sync & installer
│   │   └── icon.jpg                          # SimHub game tile icon
│   └── hooks/                                # Shipped game hooks!
│       ├── mame/simhub_bridge/               # Stock-MAME Lua plugin (OutRun & arcade racers)
│       │   ├── plugin.json
│       │   └── init.lua
│       ├── unreal/                           # UE4SS Lua hooks for Ace Combat 7 & 8
│       │   ├── ac7_telemetry_hook.lua
│       │   └── ac8_telemetry_hook.lua
│       └── wingcommander/                    # FreeSpace 2 Open hook for Wing Commander Saga
│           └── wc_telemetry-sct.tbm
├── hooks/                                    # Source copies of all game hooks
├── simhub/                                   # Source copies of .simdef, .siprofile, icon, & sync script
├── src/                                      # Full C# / .NET 8 WPF source code
├── tests/                                    # Automated xUnit test suite
├── SquadronsSimHubTelemetry.sln              # Visual Studio / .NET 8 solution
└── README.md                                 # This guide
```

---

## 2. Prerequisites

Before starting, make sure your Windows PC has:

1. **Windows 10 or Windows 11 (64-bit)**.
2. **.NET 8 Desktop Runtime (x64)** (or .NET 9/10 Desktop Runtime — automatic major roll-forward is enabled):
   - Download from Microsoft: <https://dotnet.microsoft.com/en-us/download/dotnet/8.0>
   - Choose **".NET Desktop Runtime 8.0.x — Windows x64 Installer"**.
3. **SimHub 9.11.5 or newer** (required for official External Sim Integration):
   - Download/update SimHub: <https://www.simhubdash.com/download-2/>

---

## 3. Step-by-Step Installation Guide (Windows)

### Step 1: Extract the ZIP Archive
1. Download `SquadronsSimHubTelemetry.zip`.
2. **Right-click** the `.zip` file → **Properties** → if you see an **Unblock** checkbox at the bottom, check it and click **OK**.
3. Extract the entire archive to a permanent folder on your PC, for example:
   ```text
   C:\Games\SquadronsSimHubTelemetry\
   ```
   > **Important:** Always extract the ZIP completely before launching — do not run directly from inside the Windows ZIP preview.

### Step 2: Launch the App
1. Open the extracted `app\` folder (`C:\Games\SquadronsSimHubTelemetry\app\`).
2. Double-click **`SquadronsSimHubBridge.exe`**.
   - *(Tip: If you plan to use the Offline Memory Reader / Matrix Scanner for Squadrons or Rebel Galaxy Outlaw, right-click `SquadronsSimHubBridge.exe` → **Run as administrator**.)*
3. On every launch, the app starts in **`SAFE STANDBY (ENGAGE UDP)`** mode with the platform held flat (`0° / 0 G`). **No motion is sent until you click Engage.**

---

## 4. SimHub 9.11.5+ Setup, 1-Click Sync & Automated Health Check

> **Upgrading from v1.x or v2.0.0?** The app now includes a live **Automated SimHub Configuration Verification** checklist in Tab 4 (`4. SIMHUB & HEALTH CHECK`) and always resolves the current app version's bundled `.simdef` (fixing an upgrade bug where an older folder's `.simdef` could be re-synced).

1. **Close SimHub completely** (right-click SimHub's icon in the Windows system tray → **Exit**).
2. In **Universal SimHub Telemetry Bridge**, click **`4. SIMHUB & HEALTH CHECK`**.
3. Verify **SimHub Installation Folder** points to your SimHub directory (default: `C:\Program Files (x86)\SimHub`).
4. Click **`1-Click Sync & Install to SimHub`**.
   - Computes exact `GameSignature` and `TelemetrySignature` using your local `SimHub.Plugins.dll`.
   - Verifies the 568-byte binary packet layout and installs `StarWarsSquadrons.simdef` + `icon.jpg` into `%LOCALAPPDATA%\SimHub\ExternalSims\`.
   - Confirm every check in the **Automated SimHub Configuration Verification** list turns green (**`OK`**) and the top bar says **`SIMHUB READY`**.
5. **Start SimHub** and select:
   **`Universal SimHub Telemetry Bridge (Flight & Arcade)`**

### Manual Sync Fallback (If PowerShell Is Restricted)
```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Games\SquadronsSimHubTelemetry\app\simhub\Sync-SimHubDefinition.ps1" -SimHubDirectory "C:\Program Files (x86)\SimHub"
```
Then click **`Re-Check Now`** on Tab 4 (`4. SIMHUB & HEALTH CHECK`) and restart SimHub.

---

## 5. First-Run Motion Rig Safety Test (Mandatory!)

> **⚠️ WARNING:** Motion platforms move heavy hardware. Always keep your **physical hardware Emergency Stop** within arm's reach and verify axis directions at low SimHub gain first.

1. **Lower your SimHub Motion Addon Master Gain to 15–25%** before your first test.
2. Select a **GAME** in the top bar (e.g., `STAR WARS: Squadrons` or `MAME Arcade Racing (OutRun & Classics)`). Selecting a game automatically connects 1:1 to that game's primary telemetry hook.
3. Click **`TEST RIG MODE`** in the top bar (it lights up amber **`TEST RIG: ON`**) and choose **`ManualSliders`** at the bottom of **`1. LIVE HUD`**.
4. Click **`SAFE STANDBY (ENGAGE UDP)`** — the platform starts **strictly flat (`0° / 0 G`)** and fades in smoothly over `1.5 s`.
5. Test each slider (`Pitch`, `Roll`, `Surge`, `Sway`, `Heave`) slowly and invert any reversed axis inside SimHub Motion.
6. Try both flight and racing test maneuvers — switching maneuvers **smoothly crossfades** without jolting:
   - Flight: `DogfightOrbit`, `BoostAndDrift`, `BarrelRollTest`
   - Arcade Racing: `ArcadeCircuit`, `HighSpeedSkid`, `OffRoadRumble`
7. Click **`STOP & LEVEL PLATFORM`** and verify the rig glides smoothly back to **level flat** before entering Standby. Test **`SOFT E-STOP [F12]`** as well, then click **`TEST RIG: ON`** to exit Test Rig Mode and return directly to your selected game's live hook.

---

## 6. 6-Layer Motion Rig Safety Architecture

Every telemetry frame passes through **six independent hardware-grade safety layers**:

| Layer | Protection | Default | What It Prevents |
| :--- | :--- | :--- | :--- |
| **1. Input Watchdog & Spike Guard** | Rejects `NaN`, `Infinity`, non-orthonormal matrices, and teleport jumps > `35 m/frame`. | `35 m/frame` | Loading screens, respawns, or crash/reset teleports slamming the rig. |
| **2. Genre-Aware Roll Folding + Washout** | Auto-enabled for Space/Jets (`sin(roll) × MaxRoll` + washout); **auto-disabled for Arcade Racing** so cars tilt cleanly without wrap folding. | Space: On (`±25°`)<br>Racing: Off (`±14°/±16°`) | ±180° barrel-roll snaps in flight, while keeping true cornering lean in OutRun. |
| **3. Low-Pass EMA Smoothing** | Strips high-frequency jitter and frame noise. | `8.0 Hz` | Actuator buzzing and noisy derivatives. |
| **4. Soft-Knee `tanh` Clamping** | Smooth asymptotic limits on Pitch, Roll, Angular Rates, and Surge/Sway/Heave G-forces. | `±2.0 G`, `140 °/s` | Hard mechanical end-stop impacts on crashes or explosions. |
| **5. Hard Per-Axis Slew-Rate Limiters** | Caps maximum change per second on every axis (`°/s` and `G/s`). | `75 °/s`, `5.0 G/s` | Single-frame kicks from memory glitches, source switches, or sudden inputs. |
| **6. Safe Standby, Flat Start, Park-to-Flat & Soft E-STOP** | Boots in **Safe Standby**; engages strictly from flat `0° / 0 G`; **`STOP & LEVEL PLATFORM`** smoothly parks flat before Standby; **`SOFT E-STOP [F12]`** parks over `0.8 s`. | `1.5 s` ramp-in<br>`0.8 s` E-Stop | Unexpected startup movement, tilted starts, or abrupt drops when stopping. |

---

## 7. MAME Arcade Racing (OutRun & Classics) — Skid & ButtKicker Setup

Our MAME hook works with **stock MAME** (no patched MAME binary or extra Lua DLLs required!) using MAME's built-in Lua socket API (`127.0.0.1:20790`).

### 1-Click MAME Installation
1. In the bridge app, select **`GAME: MAME Arcade Racing (OutRun & Classics)`** in the top bar (automatically activates the MAME Lua Plugin Hook!).
2. Open **`2. GAME SETUP & CONTROLS`** — it shows **only** the MAME setup panel.
3. Set **MAME Installation Folder** to the folder containing your `mame.exe` (e.g., `C:\MAME`) and click **`1-Click Install MAME Plugin`**.
4. Launch MAME with the plugin enabled:
   ```cmd
   mame.exe -plugin simhub_bridge outrun
   ```
   *(Or enable `SimHub Telemetry Bridge` permanently inside MAME's **Plugins** menu, or add `plugin simhub_bridge` to `mame.ini`.)*
5. Engage UDP output in the bridge app — when you start your OutRun race, the HUD immediately shows **`MAME Live: Ferrari Testarossa (OutRun) (outrun)`**, real speed, Low/High gear, tire skid intensity, and off-road gravel!

### What OutRun & MAME Racers Send to Your Rig & ButtKicker
- **OutRun (`outrun`, `outrunra`, `outrunb`, etc.)**: Reads live 68000 game state (`0x6080D` — stays calm in attract mode, engages in active race), steering/gas/brake/Low-High gear, real speed estimate, road curve & traction-loss skid detection, off-road gravel shoulders, and native Sega Deluxe cabinet vibration motor outputs!
- **All Other MAME Racers** (`toutrun`, `daytona`, `srallyc`, `pdrift`, `shangon`, `polepos`, `ridgerac`, `crusn`, `chasehq`, etc.): Automatically reads MAME steering/gas/brake/gear ioports + native MAME cabinet FFB/vibration outputs and sends per-ROM `VehicleId` (`mame_outrun`, `mame_daytona`, `mame_srallyc`, etc.) to SimHub!
- **Car Skidding Motion**: When your car loses traction in a sharp high-speed corner, the rig reacts with **rear-end traction-loss Yaw Rate**, **lateral Sway tire shudder**, and **SimHub ABS + 4-corner ShakeIt skid chatter** (adjustable via **Car Skid / Traction-Loss Intensity** in **`3. MOTION & BUTTKICKER`**).
- **Speed-Proportional ButtKicker Rumble**: As speed climbs toward 293 km/h in OutRun, the bridge drives **speed-scaled asphalt road texture** across all 4 ShakeIt suspension channels (`SuspVelFL/FR/RL/RR`), **Engine RPM** (`EngineRpm`), **Low/High Gear Shift kicks** (`Gear` `"1"` ↔ `"2"`), and heavy **off-road shoulder / crash thumps** (adjustable via **Speed / Off-Road ButtKicker Strength** in **`3. MOTION & BUTTKICKER`**).
- **Using Cannonball (OutRun C++ engine) or another emulator?** On **`2. GAME SETUP & CONTROLS`**, switch the **Telemetry Hook Method** dropdown to **`Wheel & Pedals / Gamepad Physics`** and map your steering wheel, gas pedal, and brake pedal!

---

## 8. Ace Combat 7 & Ace Combat 8 Hook Setup (UE4SS)

Both **Ace Combat 7: Skies Unknown** (UE4) and **Ace Combat 8: Wings of Theve** (UE5) ship with ready-to-use **UE4SS Lua hooks** inside `app\hooks\unreal\` that read your live aircraft actor rotation, velocity, and afterburner state directly from Unreal Engine and stream JSON over localhost UDP `20791`:

### Option A: Direct Unreal Engine Telemetry (Best Fidelity — Single-Player)
1. Install **[UE4SS](https://github.com/UE4SS-RE/RE-UE4SS/releases)** into your game's `Win64` folder:
   - **Ace Combat 7**: `<Steam>\steamapps\common\ACE COMBAT 7\Game\Binaries\Win64\`
   - **Ace Combat 8**: `<Steam>\steamapps\common\ACE COMBAT 8\Game\Binaries\Win64\`
2. Click **`Open Hooks Folder`** in the bridge app's **GAME HOOKS** tab.
3. Create a folder `ue4ss\Mods\SimHubTelemetry\Scripts\` and copy:
   - For AC7: `hooks\unreal\ac7_telemetry_hook.lua` → rename to `main.lua`
   - For AC8: `hooks\unreal\ac8_telemetry_hook.lua` → rename to `main.lua`
4. Create an empty `enabled.txt` file inside `ue4ss\Mods\SimHubTelemetry\`.
5. In the bridge app, select **`Ace Combat 7`** or **`Ace Combat 8`**, click **`Use Recommended (ExternalHookUdp)`**, engage UDP, and launch the game!

### Option B: Online-Safe Controller Physics (Zero Modding / Multiplayer-Safe)
- Select **`Ace Combat 7`** or **`Ace Combat 8`**, switch **SOURCE** to **`ControllerPhysics`**, choose your jet preset (`F-15EX Eagle II`, `F-22A Raptor`, `F-35C`, `Su-57`, `X-02S`, `A-10C`), and fly immediately with your HOTAS or gamepad — includes supersonic Mach speed scaling, afterburner kick, and high-G stall buffet on your ButtKicker!

---

## 9. Wing Commander Series Hook Setup (DOSBox & WC Saga)

### Classic Wing Commander 1, 2, 3, 4, Privateer & Prophecy (DOSBox / GOG)
1. Select **`GAME PROFILE: Wing Commander Series (WC1–Prophecy / Saga)`**.
2. Set **SOURCE** to **`ControllerPhysics`** (zero DOSBox patching needed!).
3. Pick your starfighter preset in Tab 4 (`F-36 Hornet`, `F-44 Rapier`, `F-86 Hellcat V`, `F-103 Excalibur`, `Centurion`, `F-109 Vampire`), verify your joystick/HOTAS axes, engage UDP, and launch the game in DOSBox!

### Wing Commander Saga: The Darkest Dawn (FreeSpace 2 Open Engine)
1. Open `app\hooks\wingcommander\` (click **`Open Hooks Folder`** in Tab 3).
2. Copy **`wc_telemetry-sct.tbm`** into `<Wing Commander Saga>\data\tables\`.
3. Select **`Wing Commander Series`** and set **SOURCE** to **`ExternalHookUdp`** (UDP `20791`).
4. Launch Wing Commander Saga — live 6DOF ship pitch, bank, yaw, speed, afterburner, and velocity stream straight to SimHub!

---

## 10. STAR WARS: Squadrons & Rebel Galaxy Outlaw Setup

### Option A: Online-Safe Controller Physics (Instant Plug-and-Play)
1. Select **`STAR WARS: Squadrons`** or **`Rebel Galaxy Outlaw`** in the top bar.
2. Open **`2. GAME SETUP & CONTROLS`**, pick your ship preset (`T-65B X-Wing`, `TIE/in Interceptor`, `Platypus`, `Sandhawk`, `Coyote`, etc.), verify your stick/throttle/gamepad axes, and engage UDP.

### Option B: Direct Memory Reader + Hands-Free Auto-Detector (`F9` — Zero Alt-Tabbing!)
- **Rebel Galaxy Outlaw (Ogre3D engine)** has **no anti-cheat** — direct memory detection supports Ogre3D's Column-Translation `4×4` matrices out of the box!
- **STAR WARS: Squadrons (Frostbite engine)** uses Easy Anti-Cheat online — only use Direct Memory Reader in offline single-player when EAC is inactive.
1. Run **`SquadronsSimHubBridge.exe` as Administrator** and select **`Rebel Galaxy Outlaw`** (or **`STAR WARS: Squadrons`**).
2. In **`2. GAME SETUP & CONTROLS`**, switch **Telemetry Hook Method** to **Direct Memory Reader** and launch your game into open space flight.
3. **Press `F9` directly inside the game** (zero Alt-Tabbing! Or click **`AUTO-DETECT SHIP (HANDS-FREE) [F9]`** and switch back into the game — it waits automatically until the game is focused).
4. When you hear the **start beep**, simply **pitch up/down and roll left/right normally for ~6 seconds**.
   - The detector sweeps the full writable heap for both **Ogre3D (`ColumnTranslation4x4`)** and **Frostbite (`RowTranslation4x4`)** transforms, filters to live moving entities, correlates their rotations at 20 Hz against your live **HOTAS / Wheel / Gamepad / Mouse** inputs to isolate *your* ship from AI wingmen, **auto-locks**, and plays a **two-tone confirmation chime**!
5. If a mission reload or station undock moves your ship's address, just tap **`F9`** once in space to re-lock automatically.

---

## 11. Configuring SimHub Motion, Wind Sim & ButtKicker (ShakeIt)

Because every vehicle sends a distinct `VehicleId` (`sws_xwing`, `rgo_coyote`, `ac8_f15ex`, `mame_outrun`, `mame_daytona`, etc.), SimHub lets you save **separate Motion & ShakeIt profiles per game/vehicle**!

| SimHub Channel | Telemetry Field | Flight / Combat Jet Cue | MAME Arcade Racing (OutRun) Cue |
| :--- | :--- | :--- | :--- |
| **Motion — Pitch / Roll / Yaw** | `PitchDegrees`, `RollDegrees`, `YawRateDegPerSec` | Banking, diving, climbing, turning | Braking pitch dive, launch squat, cornering body roll, **traction-loss skid yaw** |
| **Motion — Surge / Sway / Heave** | `LocalSurgeMs2`, `LocalSwayMs2`, `LocalHeaveMs2` | Throttle, afterburner/boost kick, drift slip, turn G-forces | Gas/brake G-force, high-speed cornering sway + **skid shudder**, off-road gravel bumps |
| **Wind Sim** | `SpeedKmh`, `GroundSpeedKmh` | Speed & afterburner wind scaling | Open-top Ferrari Testarossa wind scaling up to 293 km/h! |
| **ButtKicker — Engine Vibration** | `EngineRpm` / `EngineMaxRpm` | Ion / jet turbine hum rising with throttle & afterburner | Ferrari V12 / arcade engine revs scaling with speed, gear & tire spin |
| **ButtKicker — Gear Shift** | `Gear` (`"1"`, `"2"`, `"3"`, `"4"`) | Tactile kick on Boost / Afterburner engage | Crisp Low ↔ High (or 1–4) arcade gear shift kick |
| **ButtKicker — ABS / Wheel Slip** | `AbsActive` | Laser cannon recoil pulses (9 Hz) | **Tire skid / traction-loss chatter** (14 Hz pulses!) |
| **ButtKicker — Road Vibration / Impacts (4-Corner)** | `SuspensionVelocityFL/FR/RL/RR` | Wing cannons (FL/FR), boost/drift/stall buffet (RL/RR) | **Speed-proportional road texture** + asymmetric cornering tire scrub + **off-road shoulder & crash impacts** |

**Recommended SimHub ShakeIt Bass Shakers Setup for OutRun / MAME:**
1. Enable **Engine Vibration** (scales with `EngineRpm`).
2. Enable **Gear Shift** (triggers when shifting Low ↔ High).
3. Enable **Road Vibration** & **Road Impacts** (driven by `SuspensionVelocityFL/FR/RL/RR` — scales dynamically with car speed, skids, off-road shoulders, and crashes!).
4. Enable **ABS Active** (fires immediately whenever your car starts skidding!).

---

## 12. Building from Source (Optional)

```powershell
# Install .NET 8 SDK (or newer), then from the extracted root folder:
dotnet build SquadronsSimHubTelemetry.sln -c Release

# Run the automated xUnit test suite:
dotnet test tests\SquadronsTelemetry.Core.Tests\SquadronsTelemetry.Core.Tests.csproj -c Release

# Publish a fresh Windows x64 folder:
dotnet publish src\SquadronsTelemetry.App\SquadronsTelemetry.App.csproj -c Release -r win-x64 --self-contained false -o app
```

---

## 13. Troubleshooting

- **SimHub doesn't show "Universal SimHub Telemetry Bridge (Flight & Arcade)":**
  - Ensure SimHub is **9.11.5 or newer**, click **`1-Click Sync & Install to SimHub`** in Tab 5, and completely restart SimHub.
- **MAME connects, or doesn't connect to `MameTcpHook`:**
  - Verify `simhub_bridge` was installed into `<MAME>\plugins\simhub_bridge\` and MAME was started with `-plugin simhub_bridge` (or enabled in MAME's Plugins menu).
  - Verify **SOURCE** is set to `MameTcpHook` and nothing else is using TCP port `20790`.
- **SimHub shows the game, but no data arrives:**
  - Verify the top-right button says **`STOP & LEVEL PLATFORM`** (meaning UDP is engaged), **UDP RATE** reads ~`100 Hz`, and **`SIMHUB SYNCED`** shows a non-zero hex signature.
- **Memory Reader says "Access Denied":**
  - Easy Anti-Cheat is active (use `ControllerPhysics` for online play) or the bridge was not run as Administrator.
- **App fails to start on Windows:**
  - Run `app\Run-With-Diagnostics.bat` to generate `startup.log`, and ensure **.NET 8 Desktop Runtime (x64)** is installed.
