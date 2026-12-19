# STAR WARS: Squadrons — SimHub Telemetry Bridge

A native **Windows (.NET 8 WPF)** telemetry bridge and live cockpit HUD that extracts 6DOF flight telemetry from *STAR WARS: Squadrons* and streams it into **SimHub 9.11.5+ External Sim Integration** at 100 Hz — complete with a **6-layer motion rig safety pipeline** designed to prevent violent kicks, roll-wrap snaps, and memory-glitch spikes.

> **Direct Download (Ready-to-Run Windows x64 + Full Source):** **[Download SquadronsSimHubTelemetry.zip](https://github.com/NightshadowPT/squadrons-simhub-telemetry/raw/main/releases/SquadronsSimHubTelemetry.zip)** (or view the [v1.0.0 Release Page](https://github.com/NightshadowPT/squadrons-simhub-telemetry/releases/latest)).

---

## Table of Contents
1. [What's Inside the Download](#1-whats-inside-the-download)
2. [Prerequisites](#2-prerequisites)
3. [Step-by-Step Installation Guide (Windows)](#3-step-by-step-installation-guide-windows)
4. [SimHub 9.11.5+ Setup & 1-Click Sync](#4-simhub-9115-setup--1-click-sync)
5. [First-Run Motion Rig Safety Test (Mandatory!)](#5-first-run-motion-rig-safety-test-mandatory)
6. [6-Layer Motion Rig Safety Architecture](#6-6-layer-motion-rig-safety-architecture)
7. [Configuring SimHub Motion, Wind Sim & ShakeIt Haptics](#7-configuring-simhub-motion-wind-sim--shakeit-haptics)
8. [Using Online-Safe HOTAS Flight Model Mode](#8-using-online-safe-hotas-flight-model-mode)
9. [Using Offline Single-Player Memory Reader & Matrix Scanner](#9-using-offline-single-player-memory-reader--matrix-scanner)
10. [Building from Source (Optional)](#10-building-from-source-optional)
11. [Troubleshooting](#11-troubleshooting)

---

## 1. What's Inside the Download

When you extract `SquadronsSimHubTelemetry.zip`, you will see:

```text
SquadronsSimHubTelemetry/
├── app/                              # Ready-to-run Windows x64 application!
│   ├── SquadronsSimHubBridge.exe     # Double-click this on Windows
│   └── simhub/
│       ├── StarWarsSquadrons.simdef  # SimHub 9.11.5+ External Sim definition
│       └── Sync-SimHubDefinition.ps1 # Automatic signature sync & installer
├── simhub/                           # Source copies of .simdef & sync script
├── src/                              # Full C# / .NET 8 WPF source code
├── tests/                            # xUnit test suite (13 automated tests)
├── SquadronsSimHubTelemetry.sln      # Visual Studio / .NET 8 solution
└── README.md                         # This guide
```

---

## 2. Prerequisites

Before starting, make sure your Windows PC has:

1. **Windows 10 or Windows 11 (64-bit)**.
2. **.NET 8 Desktop Runtime (x64)** — required to run `SquadronsSimHubBridge.exe`:
   - Download from Microsoft: <https://dotnet.microsoft.com/en-us/download/dotnet/8.0>
   - Choose **".NET Desktop Runtime 8.0.x — Windows x64 Installer"** (or install the **.NET 8 SDK** if you plan to build from source).
3. **SimHub 9.11.5 or newer** (required for official External Sim Integration):
   - Download/update SimHub: <https://www.simhubdash.com/download-2/>
4. **STAR WARS: Squadrons** (Steam, EA App, or Epic Games).

---

## 3. Step-by-Step Installation Guide (Windows)

### Step 1: Extract the ZIP Archive
1. Download `SquadronsSimHubTelemetry.zip`.
2. **Right-click** the `.zip` file → **Properties** → if you see an **Unblock** checkbox at the bottom, check it and click **OK** (prevents Windows SmartScreen from blocking the PowerShell sync script).
3. Extract the entire archive to a permanent folder on your PC, for example:
   ```text
   C:\Games\SquadronsSimHubTelemetry\
   ```
   > **Important:** Do not run the app directly from inside the `.zip` preview window — always extract all files first.

### Step 2: Launch the App
1. Open the extracted `app\` folder (`C:\Games\SquadronsSimHubTelemetry\app\`).
2. Double-click **`SquadronsSimHubBridge.exe`**.
   - *(Tip: If you plan to use the Offline Memory Reader, right-click `SquadronsSimHubBridge.exe` → **Run as administrator**.)*
3. Notice that on first launch, the top-right button starts in **`SAFE STANDBY (ENGAGE UDP)`** mode. **No telemetry is sent to your rig until you explicitly click it.**

---

## 4. SimHub 9.11.5+ Setup & 1-Click Sync

SimHub 9.11.5+ validates every External Sim UDP packet using two cryptographic signatures (`GameSignature` and `TelemetrySignature`) computed by your local `SimHub.Plugins.dll`. Our built-in sync button handles this automatically in one click:

1. **Close SimHub** completely (including from the system tray) so it rescans external sims cleanly on restart.
2. In **SquadronsSimHubBridge**, click the **`SIMHUB SETUP & SYNC`** tab.
3. Verify **SimHub Installation Folder** points to your SimHub directory (default: `C:\Program Files (x86)\SimHub`).
4. Click **`1-Click Sync & Install to SimHub`**.
   - What this does automatically:
     1. Calls `simhub\Sync-SimHubDefinition.ps1` using Windows PowerShell 5.1.
     2. Loads `SimHub.Plugins.dll` to compute the exact `GameSignature` and `TelemetrySignature` for `StarWarsSquadrons.simdef`.
     3. Verifies the binary packet size is exactly **568 bytes**.
     4. Copies `StarWarsSquadrons.simdef` into `%LOCALAPPDATA%\SimHub\ExternalSims\Definitions\StarWarsSquadrons\`.
     5. Creates the registration pointer `%LOCALAPPDATA%\SimHub\ExternalSims\Registrations\9a7c3d8e-54b2-4f10-8e6a-4c92d8f01b52.shlink`.
     6. Automatically updates the app's live `GameSignature` and `TelemetrySignature` fields and saves your config.
   - Verify the top bar pill now turns to **`SIMHUB SYNCED (0x...)`**.
5. **Start SimHub**.
6. In SimHub's **Games** list, search for and select:
   **`STAR WARS: Squadrons (Telemetry Bridge)`**

### Manual Sync Fallback (If PowerShell Is Restricted)
If your PC blocks script execution from inside the app, run PowerShell manually:
```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Games\SquadronsSimHubTelemetry\app\simhub\Sync-SimHubDefinition.ps1" -SimHubDirectory "C:\Program Files (x86)\SimHub"
```
Then click **`Reload .simdef`** in the app's **SIMHUB SETUP & SYNC** tab and restart SimHub.

---

## 5. First-Run Motion Rig Safety Test (Mandatory!)

> **⚠️ WARNING:** Motion platforms move heavy hardware carrying a person. Always keep your **physical hardware Emergency Stop** within arm's reach, keep pets/children/cables clear, and **always verify axis directions at very low gain first**.

1. **Lower your SimHub Motion Addon Master Gain to 15–25%** before your first test.
2. In **SquadronsSimHubBridge**, verify:
   - **SOURCE** is set to **`TestSimulator`**.
   - **TEST SIMULATOR MANEUVER** is set to **`ManualSliders`**.
   - In the **`MOTION TUNING & HAPTICS`** tab, confirm safe defaults are active (`Master Gain = 0.50x`, `Soft Max Pitch/Roll = ±25°`, `Soft Max G-Force = ±2.0 G`, `Angle Slew Cap = 75 °/s`, `Accel Slew Cap = 5.0 G/s`).
3. Click **`SAFE STANDBY (ENGAGE UDP)`** in the top bar. Output ramps in gently over `1.5 s`, and the **UDP RATE** indicator should read ~`100.0 Hz`.
4. Confirm in SimHub that telemetry is arriving (you can also check SimHub's External Sim Telemetry Tester).
5. Slowly move one **Manual Slider** at a time (`Pitch`, `Roll`, `Surge`, `Sway`, `Heave`) and confirm your rig moves in the **expected direction** (invert any reversed axis inside SimHub Motion).
6. Test the **`SOFT E-STOP [F12]`** button (or press **`F12`** while the window is focused) — verify the rig glides smoothly back to neutral center over `0.8 s` without jerking.
7. Once verified, switch Maneuver to **`DogfightOrbit`**, then **`BoostAndDrift`**, and gradually raise gains to taste.

---

## 6. 6-Layer Motion Rig Safety Architecture

Every single telemetry frame passes through **six independent safety layers** before a UDP packet leaves the app:

| Layer | Protection | Default | What Violent Event It Prevents |
| :--- | :--- | :--- | :--- |
| **1. Input Watchdog & Spike Guard** | Rejects `NaN`, `Infinity`, non-orthonormal memory matrices, and teleport jumps > threshold (`m/frame`), incrementing `PhysicsDiscontinuityCounter`. | `35 m/frame` | Game loading screens, ship respawns, hangar cutscenes, or memory pointer shifts slamming the rig. |
| **2. Space-Flight Roll Folding + Washout** | Maps roll smoothly via `sin(roll) × MaxRoll` and applies gentle high-pass washout (`AngleWashoutHz`). | Enabled, `0.20 Hz` | **±180° Euler wrap snaps** during 360° barrel rolls and vertical loops in space! |
| **3. Low-Pass EMA Smoothing** | First-order exponential filter strips high-frequency jitter. | `8.0 Hz` | Actuator buzzing, high-frequency oscillation, and noisy frame-delta derivatives. |
| **4. Asymptotic Soft-Knee `tanh` Clamping** | Smoothly compresses excessive Pitch, Roll, Angular Rates, and Surge/Sway/Heave G-forces into a soft ceiling. | `±25°`, `±2.0 G`, `140 °/s` | Hard mechanical end-stop impacts during crashes, explosions, or extreme maneuvers. |
| **5. Hard Per-Axis Slew-Rate Limiters** | Mathematically caps maximum change per second on every motion axis (`°/s` and `G/s`). | `75 °/s`, `5.0 G/s` | Instantaneous single-frame kicks/jolts from memory glitches, source switches, or sudden slider jumps. |
| **6. Safe Standby, Soft-Start & Soft E-STOP** | App boots in **Safe Standby** (`OutputEnabled = false`); engaging UDP uses a smooth S-curve `SoftStartSeconds` ramp; **`SOFT E-STOP [F12]`** gently parks all outputs to `0.0` over `0.8 s`. | `1.5 s` ramp-in, `0.8 s` park | Startup slam into current ship attitude, or abrupt jerk when pausing/stopping mid-bank. |

The top bar displays a live **`SAFETY GUARD`** counter showing whenever any limiter intervenes, and **`Restore Conservative Safe Defaults`** in Tab 2 resets every safety cap in one click.

---

## 7. Configuring SimHub Motion, Wind Sim & ShakeIt Haptics

Once **`STAR WARS: Squadrons (Telemetry Bridge)`** is active in SimHub, all 4 categories of channels are automatically mapped:

| SimHub Feature | Standard Field Used | Starfighter Cue |
| :--- | :--- | :--- |
| **Motion — Pitch / Roll / Yaw** | `PitchDegrees`, `RollDegrees`, `YawDegrees` + `Rates` | Starfighter banking, diving, climbing, turning |
| **Motion — Surge / Sway / Heave** | `LocalSurgeMs2`, `LocalSwayMs2`, `LocalHeaveMs2` | Throttle acceleration, Boost kick, Drift lateral slip, turn G-forces |
| **Wind Sim / Speed Scaling** | `SpeedKmh`, `GroundSpeedKmh`, `Throttle` | Airflow scaling with speed and afterburner boost |
| **Motion Profile Auto-Switch** | `VehicleName`, `VehicleId` | Separate SimHub motion profiles per ship (`sws_xwing`, `sws_awing`, `sws_tieinter`, etc.) |
| **ShakeIt — Engine Vibration** | `EngineRpm` / `EngineMaxRpm` (`10000`) | Ion engine hum rising with throttle and screaming on Boost |
| **ShakeIt — Gear Shift Effect** | `Gear` (`"1"` → `"2"`) | Tactile thump when Boost engages |
| **ShakeIt — ABS / Road Vibration** | `AbsActive` (9 Hz pulse) | Rhythmic laser cannon recoil pulse |
| **ShakeIt — 4-Corner Suspension** | `SuspensionVelocityFL/FR/RL/RR` | `FL`/`FR`: alternating wing-mounted cannons; `RL`/`RR`: boost & drift engine rumble |
| **Dashboards / Custom Effects** | `BoostActive`, `DriftActive`, `WeaponsFiring`, `BoostLevel`, `DataSourceMode` | Exposed as SimHub Custom Properties |

---

## 8. Using Online-Safe HOTAS Flight Model Mode

This mode works in **both online multiplayer and offline play** and never accesses game memory (100% Easy Anti-Cheat safe):

1. Open the **`HOTAS / FLIGHT MODEL (ONLINE-SAFE)`** tab.
2. Click **`Refresh`** to verify your HOTAS stick, throttle, rudder pedals, or Xbox/XInput gamepad is detected.
3. Choose your **Starfighter Preset** (`T-65B X-Wing`, `RZ-1 A-Wing`, `BTL-A4 Y-Wing`, `UT-60D U-Wing`, `TIE/ln Fighter`, `TIE/in Interceptor`, `TIE/sa Bomber`, or `TIE/d Defender`).
4. Map your **Pitch**, **Roll**, **Yaw**, and **Throttle** axis slots, toggle any inversions, and verify the **Live Raw Controller Input** bars move smoothly as you move your stick.
5. Map your **Fire**, **Boost**, **Drift**, and **Aux Fire** joystick button numbers (1–32).
6. Click **`Save HOTAS Config`**.
7. Switch top-bar **SOURCE** to **`HotasFlightModel`**, engage UDP output, and launch *STAR WARS: Squadrons* normally!

---

## 9. Using Offline Single-Player Memory Reader & Matrix Scanner

> **Offline Single-Player Only:** *STAR WARS: Squadrons* uses Easy Anti-Cheat (EAC), which blocks external memory reads (`OpenProcess` returns Access Denied) whenever EAC is active. Only use Memory Reader mode in offline single-player sessions when EAC is inactive. For online play, always use `HotasFlightModel`.

1. Run **`SquadronsSimHubBridge.exe` as Administrator**.
2. Launch *STAR WARS: Squadrons* offline and enter a flight mission or Practice Mode.
3. Switch **SOURCE** to **`MemoryReader`** and open the **`MEMORY HOOK & SCANNER (OFFLINE)`** tab.
4. Check **LIVE ATTACHMENT**:
   - If the default pointer chain resolves, you'll see a live `PID` + `Matrix: 0x...` address and the Attitude Indicator will immediately mirror your ship!
   - **If your game build (Steam / EA App / Epic) uses different static pointers**, use the built-in **2-Stage Matrix Scanner**:
     1. Fly straight in space and click **`1. Scan Orthonormal Matrices`** (scans for Frostbite 4×4 transform matrices).
     2. Pitch, bank, and fly forward for 2–3 seconds, then click **`2. Filter Moving`**.
     3. Repeat step 2 once more if needed until only a few live ship matrices remain.
     4. Select a candidate whose Pitch/Roll/Yaw matches your ship and click **`3. Lock Selected Address`**.

---

## 10. Building from Source (Optional)

If you want to customize or rebuild the project yourself:

```powershell
# Install .NET 8 SDK first, then from the extracted root folder:
dotnet build SquadronsSimHubTelemetry.sln -c Release

# Run all 13 unit tests (protocol + 6-layer safety verification):
dotnet test tests\SquadronsTelemetry.Core.Tests\SquadronsTelemetry.Core.Tests.csproj -c Release

# Publish a fresh Windows x64 folder:
dotnet publish src\SquadronsTelemetry.App\SquadronsTelemetry.App.csproj -c Release -r win-x64 --self-contained false -o app
```

---

## 11. Troubleshooting

- **SimHub doesn't show "STAR WARS: Squadrons (Telemetry Bridge)":**
  - Ensure SimHub is **9.11.5 or newer**, run **1-Click Sync & Install to SimHub**, and fully restart SimHub (check `C:\Program Files (x86)\SimHub\logs` for any `.simdef` messages).
- **SimHub shows the game, but no data arrives:**
  - Verify the top-right button says **`TRANSMITTING TO SIMHUB`** (not `SAFE STANDBY`), **UDP RATE** is ~`100 Hz`, and **`SIMHUB SYNCED`** shows a non-zero hex signature.
  - Check that no firewall is blocking localhost UDP port `20780`.
- **Memory Reader says "Access Denied":**
  - EAC is active (switch to `HotasFlightModel` for online play) or the bridge was not launched as Administrator.
- **Rig feels too strong or too soft:**
  - Adjust **Master Gain**, **Soft Max Pitch/Roll**, **Soft Max G-Force**, **Angle/Accel Slew Caps**, and **Low-Pass Smoothing** live on the **MOTION TUNING & HAPTICS** tab and click **Save Tuning Settings**.
