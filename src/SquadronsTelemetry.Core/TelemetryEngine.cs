using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Safety;
using SquadronsTelemetry.Core.Sources;

namespace SquadronsTelemetry.Core;

public enum TelemetryOutputState
{
    Standby = 0,
    Transmitting = 1,
    StoppingToFlat = 2
}

public enum InlineTestBurstKind
{
    None = 0,
    EngineSweep = 1,
    GunBurst = 2,
    MissileLaunch = 3,
    AfterburnerBurst = 4,
    DriftSkidBurst = 5,
    HitImpact = 6
}

/// <summary>
/// High-frequency (60-120 Hz) telemetry orchestrator with an always-active universal hardware safety layer:
///   1) UniversalMotionSafetyGuard (9-channel NaN watchdog, 1-frame attitude jump guard, stale-hook smooth decay, crash cooldown)
///   2) Space-flight roll folding (eliminates +/-180 deg barrel-roll snaps) + angle washout
///   3) Low-pass EMA smoothing (hard-capped <= 30 Hz)
///   4) Asymptotic soft-knee tanh clamping (angles <= 35 deg, linear G-forces <= 3.0 G, axis gains <= 2.0x)
///   5) Hard per-axis slew-rate limiters on ALL 6DOF axes (including Yaw + dedicated vibration slew limiters)
///   6) Safe Standby (held strictly flat), Soft-Start ramp-in, Dynamic Park-to-Flat on Stop, &amp; Soft E-STOP
/// </summary>
public sealed class TelemetryEngine : IDisposable
{
    public const int HistoryCapacity = 300;
    public const int DiagnosticTraceCapacity = 1000;
    public const float MaxAllowedPitchRollDeg = 35.0f;
    public const float MaxAllowedGForce = 3.0f;
    public const float MaxAllowedAngleSlewDegPerSec = 180.0f;
    public const float MaxAllowedAccelSlewGPerSec = 15.0f;
    public const float MaxAllowedSmoothingHz = 30.0f;
    public const float MaxAllowedAxisGain = 2.0f;
    public const float MaxCombinedVibHeaveMs2 = 3.8f;
    public const float MaxCombinedVibSwayMs2 = 2.2f;
    private const float GravityMs2 = 9.80665f;
    private const float FlatSettleHoldSeconds = 0.35f;

    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly Dictionary<TelemetrySourceMode, ITelemetrySource> _sources = new();
    private readonly SimHubUdpSender _udpSender = new();
    private readonly ButtKickerTactileSynthesizer _tactileSynthesizer = new();
    private readonly UniversalMotionSafetyGuard _universalSafetyGuard = new();
    private readonly object _stateLock = new();
    private readonly object _traceLock = new();
    private readonly object _ffbLock = new();

    private readonly LowPassFilter _pitchLp = new();
    private readonly LowPassFilter _rollLp = new();
    private readonly LowPassFilter _yawRateLp = new();
    private readonly LowPassFilter _pitchRateLp = new();
    private readonly LowPassFilter _rollRateLp = new();
    private readonly LowPassFilter _surgeLp = new();
    private readonly LowPassFilter _swayLp = new();
    private readonly LowPassFilter _heaveLp = new();

    private readonly WashoutFilter _pitchWashout = new();
    private readonly WashoutFilter _rollWashout = new();

    // Layer 5: Hard slew-rate limiters on every motion axis + dedicated micro-vibration slew limiters
    private readonly SlewRateLimiter _pitchSlew = new();
    private readonly SlewRateLimiter _rollSlew = new();
    private readonly SlewRateLimiter _pitchRateSlew = new();
    private readonly SlewRateLimiter _rollRateSlew = new();
    private readonly SlewRateLimiter _yawRateSlew = new();
    private readonly SlewRateLimiter _surgeSlew = new();
    private readonly SlewRateLimiter _swaySlew = new();
    private readonly SlewRateLimiter _heaveSlew = new();
    private readonly SlewRateLimiter _vibHeaveSlew = new();
    private readonly SlewRateLimiter _vibSwaySlew = new();
    private float _yawOutDeg;

    private readonly TelemetryFrame[] _history = new TelemetryFrame[HistoryCapacity];
    private int _historyHead;
    private int _historyCount;

    // 10-second (1,000-frame @ 100 Hz) lock-safe diagnostic trace ring buffer
    private readonly DiagnosticTraceEntry[] _traceRing = new DiagnosticTraceEntry[DiagnosticTraceCapacity];
    private int _traceHead;
    private int _traceCount;

    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private TelemetrySourceMode _activeMode;
    private TelemetryFrame _latestRaw = new();
    private TelemetryFrame _lastEffectiveRaw = new();
    private TelemetryFrame _latestProcessed = new();
    private bool _stickFfbStoppedForStandby;
    private bool _stickFfbPausedForGate;
    private int _lastStickConnectGen;

    private float _weaponPulseTimer;
    private float _hapticClock;
    private bool _prevBoostActive;
    private float _boostKickTimer;
    private float _boostElapsedSec;
    private float _boostSustainFade;
    private float _boostVibPhasePrimary;
    private float _boostVibPhaseHarmonic;
    private float _boostVibPhaseLateral;
    private float _activeFade;
    private float _flatSettleTimer;
    private float _ambientRumbleFade;
    private float _recentActivityTimer;
    private float _idleStandbyTimer;
    private float _prevThrottle;
    private float _prevThrottleForRumble;
    private bool _hasPrevThrottleForRumble;
    private float _throttleDynamicMod;
    private float _turbinePhasePrimary;
    private float _turbinePhaseHarmonic;
    private float _turbinePhaseLateral;
    private float _missileLaunchTimer;
    private float _missileCooldownTimer;

    [Flags]
    public enum InlineTestTargetMask
    {
        None = 0,
        Motion = 1,
        Ffb = 2,
        ButtKicker = 4,
        All = Motion | Ffb | ButtKicker
    }

    // Inline per-effect test burst state (plays short safe previews through real Motion + ButtKicker + StickFfb pipeline)
    private InlineTestBurstKind _activeTestBurst = InlineTestBurstKind.None;
    private float _testBurstDurationSec;
    private float _testBurstElapsedSec;
    private bool _testBurstActionTriggered;
    private volatile int _testTargetMask = (int)InlineTestTargetMask.All;

    private readonly Func<bool> _isGameFocused;
    private readonly Func<bool>? _isHardwareEmergencyStopPressed;
    private readonly Func<bool>? _isMotionToggleHotkeyPressed;
    private readonly IStickFfbService? _stickFfbService;
    private readonly StickFfbSynthesizer _stickFfbSynthesizer = new();
    private readonly HybridImpactDetector _impactDetector = new();
    private readonly Stopwatch _hotkeyDebounceClock = Stopwatch.StartNew();
    private StickFfbCommand _latestFfbCommand = StickFfbCommand.Zero;
    private ImpactTelemetryState _latestImpactState;
    private volatile bool _emergencyParked;
    private volatile bool _pauseSyncActive;
    private volatile bool _manualMotionActive;
    private volatile TelemetryOutputState _outputState;
    private volatile bool _isSoftStartTargetActive;
    private bool _prevHwEmergencyStopPressed;
    private bool _prevMotionTogglePressed;
    private double _lastMotionToggleTimeSec = -10.0;
    private float _lastActiveDisplayRpm;
    private long _safetyInterventionCount;

    public TelemetryEngine(
        AppConfig config,
        Func<bool>? isGameFocused = null,
        IStickFfbService? stickFfbService = null,
        Func<bool>? isHardwareEmergencyStopPressed = null,
        Func<bool>? isMotionToggleHotkeyPressed = null)
    {
        Config = config;
        _isGameFocused = isGameFocused ?? (() => true);
        _stickFfbService = stickFfbService;
        _isHardwareEmergencyStopPressed = isHardwareEmergencyStopPressed;
        _isMotionToggleHotkeyPressed = isMotionToggleHotkeyPressed;
        _activeMode = config.ActiveSource;
        _outputState = config.SimHub.OutputEnabled
            ? TelemetryOutputState.Transmitting
            : TelemetryOutputState.Standby;
    }

    public AppConfig Config { get; }
    public bool IsRunning => _workerThread != null && _workerThread.IsAlive;
    public bool IsEmergencyParked => _emergencyParked;
    public bool PauseSyncActive { get => _pauseSyncActive; set => _pauseSyncActive = value; }
    public void TogglePauseSync() => _pauseSyncActive = !_pauseSyncActive;
    public bool ManualMotionActive => _manualMotionActive;
    public TelemetryOutputState OutputState => _outputState;
    public float ActiveSoftStartProgress => Volatile.Read(ref _activeFade);
    public bool IsSoftStartRamping =>
        _outputState == TelemetryOutputState.Transmitting &&
        !_emergencyParked &&
        _isSoftStartTargetActive &&
        Volatile.Read(ref _activeFade) < 0.99f;
    public bool IsTransmittingWaitingForActive =>
        _outputState == TelemetryOutputState.Transmitting &&
        !_emergencyParked &&
        !_isSoftStartTargetActive;
    public long SafetyInterventionCount => Interlocked.Read(ref _safetyInterventionCount);
    public StickFfbCommand LatestFfbCommand { get { lock (_stateLock) return _latestFfbCommand; } }
    public HybridImpactDetector ImpactDetector => _impactDetector;
    public ImpactTelemetryState LatestImpactState { get { lock (_stateLock) return _latestImpactState; } }
    public InlineTestBurstKind ActiveTestBurst { get { lock (_stateLock) return _activeTestBurst; } }
    public bool IsInlineTestActive { get { lock (_stateLock) return _activeTestBurst != InlineTestBurstKind.None && _testBurstElapsedSec < _testBurstDurationSec; } }
    public InlineTestTargetMask TestTargetMask
    {
        get => (InlineTestTargetMask)_testTargetMask;
        set => _testTargetMask = (int)value;
    }
    public int DiagnosticTraceCount { get { lock (_traceLock) return _traceCount; } }

    /// <summary>
    /// Raised outside locks whenever the in-game hotkey or manual toggle button engages (true) or disengages (false)
    /// motion in ManualHotkey mode. Audio-band impact detection is automatically suppressed before invoking subscribers
    /// when voice confirmation is enabled so WASAPI loopback never mistakes the cockpit voice for an incoming hit.
    /// </summary>
    public event Action<bool>? ManualMotionToggled;

    /// <summary>
    /// Suppresses WASAPI audio-band impact detection for <paramref name="durationSeconds"/> while a voice cue plays
    /// (screen damage flash / shield drop detection stays active).
    /// </summary>
    public void SuppressAudioImpactForVoiceCue(float durationSeconds = 2.2f) =>
        _impactDetector.SuppressAudioForVoiceCue(durationSeconds);

    /// <summary>
    /// Explicitly arms or disarms in-game motion when OutputGateMode == ManualHotkey.
    /// ISO 13850 interlock: arming (active == true) is strictly refused while Soft E-STOP is latched
    /// or while OutputState is not Transmitting; disarming (active == false) is always permitted.
    /// </summary>
    public void SetManualMotionActive(bool active)
    {
        if (!active)
        {
            _manualMotionActive = false;
            return;
        }

        lock (_stateLock)
        {
            if (_emergencyParked || _outputState != TelemetryOutputState.Transmitting)
                return;
            _pauseSyncActive = false;
            _manualMotionActive = true;
        }
    }

    public void ToggleManualMotion()
    {
        bool previous = _manualMotionActive;
        SetManualMotionActive(!previous);
        bool current = _manualMotionActive;
        if (current != previous)
            NotifyManualMotionToggled(current);
    }

    private void NotifyManualMotionToggled(bool activated)
    {
        if (Config.Tuning.MotionHotkeyVoiceEnabled)
            _impactDetector.SuppressAudioForVoiceCue(2.2f);
        try { ManualMotionToggled?.Invoke(activated); } catch { }
    }

    /// <summary>
    /// Polls the optional modifier-agnostic hardware E-Stop key callback (e.g. physical VK_F12) on rising edges.
    /// Strictly engages Soft E-Stop (never clears on double-tap per ISO 13850). Public for deterministic unit testing.
    /// </summary>
    public void PollHardwareEmergencyStop()
    {
        if (_isHardwareEmergencyStopPressed == null)
            return;

        bool pressed = false;
        try { pressed = _isHardwareEmergencyStopPressed(); } catch { }
        if (pressed && !_prevHwEmergencyStopPressed)
            TriggerEmergencyPark();
        _prevHwEmergencyStopPressed = pressed;
    }

    /// <summary>
    /// Polls the per-game Manual In-Game Motion Toggle hotkey (keyboard key or USB HOTAS/wheel button) on rising edges
    /// with 250 ms debounce. Strictly respects Soft E-STOP, Transmitting state, and optional game-focus requirement.
    /// Public with optional timestamp override for deterministic unit testing.
    /// </summary>
    public void PollMotionToggleHotkey(double? nowSecondsOverride = null)
    {
        if (_isMotionToggleHotkeyPressed == null)
            return;

        bool pressed = false;
        try { pressed = _isMotionToggleHotkeyPressed(); } catch { }

        bool risingEdge = pressed && !_prevMotionTogglePressed;
        _prevMotionTogglePressed = pressed;

        if (!risingEdge)
            return;

        if (Config.Tuning.OutputGateMode != TelemetryOutputGateMode.ManualHotkey)
            return;

        double nowSec = nowSecondsOverride ?? _hotkeyDebounceClock.Elapsed.TotalSeconds;
        if (nowSec - _lastMotionToggleTimeSec < 0.25)
            return;

        if (_manualMotionActive)
        {
            // Disarming to flat menu-safe state is always allowed immediately
            _manualMotionActive = false;
            _lastMotionToggleTimeSec = nowSec;
            NotifyManualMotionToggled(false);
            return;
        }

        // Arming requires live Transmitting output, no active E-STOP, and (if configured) game window focus
        if (_emergencyParked || _outputState != TelemetryOutputState.Transmitting)
            return;

        if (Config.Tuning.MotionHotkeyRequiresGameFocus)
        {
            bool focused = false;
            try { focused = _isGameFocused(); } catch { }
            if (!focused)
                return;
        }

        SetManualMotionActive(true);
        if (_manualMotionActive)
        {
            _lastMotionToggleTimeSec = nowSec;
            NotifyManualMotionToggled(true);
        }
    }

    // Existing direct Stick FFB test helpers (work in Safe Standby, strictly blocked while E-STOP or StoppingToFlat is active)
    public void TriggerTestStickGunBurst()
    {
        if (_emergencyParked || _outputState == TelemetryOutputState.StoppingToFlat)
            return;
        lock (_ffbLock)
        {
            if (_emergencyParked || _outputState == TelemetryOutputState.StoppingToFlat)
                return;
            _stickFfbSynthesizer.TriggerTestGunBurst();
        }
    }

    public void TriggerTestStickMissileKick()
    {
        if (_emergencyParked || _outputState == TelemetryOutputState.StoppingToFlat)
            return;
        lock (_ffbLock)
        {
            if (_emergencyParked || _outputState == TelemetryOutputState.StoppingToFlat)
                return;
            _stickFfbSynthesizer.TriggerTestMissileLaunch();
        }
    }

    // Inline Per-Effect Test Bursts (play 1.2-2.0s previews through real Motion + ButtKicker + StickFfb pipeline, bypassing focus gate)
    public void TriggerTestEngineSweep() => StartInlineTestBurst(InlineTestBurstKind.EngineSweep, 2.0f);

    public void TriggerTestGunBurst()
    {
        if (_emergencyParked)
            return;
        if (_outputState == TelemetryOutputState.Standby)
        {
            TriggerTestStickGunBurst();
            return;
        }
        StartInlineTestBurst(InlineTestBurstKind.GunBurst, 1.5f);
    }

    public void TriggerTestMissileLaunch()
    {
        if (_emergencyParked)
            return;
        if (_outputState == TelemetryOutputState.Standby)
        {
            TriggerTestStickMissileKick();
            return;
        }
        StartInlineTestBurst(InlineTestBurstKind.MissileLaunch, 1.4f);
    }

    public void TriggerTestAfterburnerBurst() => StartInlineTestBurst(InlineTestBurstKind.AfterburnerBurst, 1.8f);

    public void TriggerTestDriftSkidBurst() => StartInlineTestBurst(InlineTestBurstKind.DriftSkidBurst, 1.6f);

    public void TriggerTestHitImpact()
    {
        if (_emergencyParked || _outputState != TelemetryOutputState.Transmitting)
            return;
        _impactDetector.TriggerTestHitImpact();
        StartInlineTestBurst(InlineTestBurstKind.HitImpact, 1.2f);
    }

    public void CancelTestBurst()
    {
        lock (_stateLock)
        {
            _activeTestBurst = InlineTestBurstKind.None;
            _testBurstDurationSec = 0f;
            _testBurstElapsedSec = 0f;
            _testBurstActionTriggered = false;
        }
    }

    private void StartInlineTestBurst(InlineTestBurstKind kind, float durationSeconds)
    {
        // ISO 13850 & state interlock: only allow inline motion bursts while actively Transmitting and NOT E-STOP parked
        if (_emergencyParked || _outputState != TelemetryOutputState.Transmitting)
            return;

        lock (_stateLock)
        {
            if (_emergencyParked || _outputState != TelemetryOutputState.Transmitting)
                return;
            _activeTestBurst = kind;
            _testBurstDurationSec = durationSeconds;
            _testBurstElapsedSec = 0f;
            _testBurstActionTriggered = false;
            if (kind == InlineTestBurstKind.MissileLaunch)
                _missileCooldownTimer = 0f;
            else if (kind == InlineTestBurstKind.AfterburnerBurst)
                _prevBoostActive = false;
        }
    }

    /// <summary>
    /// Engages SimHub UDP transmission starting strictly from a flat, level platform (0°, 0 G)
    /// and ramping smoothly in over SoftStartSeconds.
    /// ISO 13850 interlock: strictly refuses to engage while Soft E-STOP is active (must call ClearEmergencyPark first!).
    /// </summary>
    public void EngageOutput()
    {
        if (_emergencyParked)
            return;

        lock (_stateLock)
        {
            if (_emergencyParked || _outputState == TelemetryOutputState.StoppingToFlat)
                return;

            if (_sources.TryGetValue(_activeMode, out var src) && src is SimulatorTelemetrySource sim)
                sim.ResetToFlat();

            if (_outputState == TelemetryOutputState.Standby)
            {
                // Platform is parked in standby — reset all filters & slew limiters to dead-flat 0.0
                ResetFiltersToZeroInternal();
                _udpSender.StartNewSession();
            }

            // Clear any pending inline test burst so engaging motion always starts cleanly flat
            _activeTestBurst = InlineTestBurstKind.None;
            _testBurstDurationSec = 0f;
            _testBurstElapsedSec = 0f;
            _testBurstActionTriggered = false;

            _flatSettleTimer = 0f;
            _idleStandbyTimer = 0f;
            _manualMotionActive = false;
            _outputState = TelemetryOutputState.Transmitting;
            Config.SimHub.OutputEnabled = true;
        }
    }

    /// <summary>
    /// Gracefully stops SimHub UDP transmission by smoothly gliding every axis back to flat 0.0,
    /// holding level until actuators settle, and only then transitioning to Standby.
    /// </summary>
    public void BeginStopToFlat()
    {
        lock (_stateLock)
        {
            if (_outputState == TelemetryOutputState.Standby)
                return;

            _activeTestBurst = InlineTestBurstKind.None;
            _testBurstDurationSec = 0f;
            _testBurstElapsedSec = 0f;
            _testBurstActionTriggered = false;
            _manualMotionActive = false;
            _isSoftStartTargetActive = false;
            _outputState = TelemetryOutputState.StoppingToFlat;
            _flatSettleTimer = 0f;
            // Keep OutputEnabled = true while StoppingToFlat so SimHub receives the smooth return-to-flat packets!
            Config.SimHub.OutputEnabled = true;
        }
    }

    public void TriggerEmergencyPark()
    {
        // Hold _stateLock -> _ffbLock (matching ClearEmergencyPark lock order) so concurrent
        // HW F12 E-Stop and UI ClearEmergencyPark are strictly linearizable with zero split-state race!
        lock (_stateLock)
        {
            _emergencyParked = true;
            _manualMotionActive = false;
            _isSoftStartTargetActive = false;
            _activeTestBurst = InlineTestBurstKind.None;
            _testBurstDurationSec = 0f;
            _testBurstElapsedSec = 0f;
            _testBurstActionTriggered = false;

            // ISO 13850 §4.1.4: Transition active Transmitting into StoppingToFlat so the rig smoothly
            // levels into Standby while E-Stop stays latched — clearing E-Stop alone NEVER restarts live motion!
            if (_outputState == TelemetryOutputState.Transmitting)
            {
                _outputState = TelemetryOutputState.StoppingToFlat;
                _flatSettleTimer = 0f;
                Config.SimHub.OutputEnabled = true;
            }

            _impactDetector.Reset();
            _udpSender.SignalDiscontinuity();

            // Serialize FFB cut-off with the 100 Hz RunLoop so no in-flight ApplyCommand can re-energize the AB9 after E-STOP
            lock (_ffbLock)
            {
                _stickFfbSynthesizer.Reset();
                _stickFfbService?.SetEmergencyInhibit(true);
                _stickFfbService?.StopAll();
                _stickFfbStoppedForStandby = true;
                _stickFfbPausedForGate = false;
            }
        }
    }

    public void ClearEmergencyPark()
    {
        lock (_stateLock)
        {
            _emergencyParked = false;
            _manualMotionActive = false;
            _isSoftStartTargetActive = false;
            _activeFade = 0f;
            _idleStandbyTimer = 0f;
            // ISO 13850 §4.1.4: Disengaging E-Stop NEVER auto-energizes live motion; if still StoppingToFlat
            // it finishes leveling cleanly into Standby, requiring a deliberate START MOTION (EngageOutput).
            if (_outputState == TelemetryOutputState.Transmitting)
            {
                _outputState = TelemetryOutputState.Standby;
                Config.SimHub.OutputEnabled = false;
            }
            if (_sources.TryGetValue(_activeMode, out var src) && src is SimulatorTelemetrySource sim)
                sim.ResetToFlat();
            _udpSender.SignalDiscontinuity();

            lock (_ffbLock)
            {
                if (!_emergencyParked)
                    _stickFfbService?.SetEmergencyInhibit(false);
            }
        }
    }

    public void RegisterSource(ITelemetrySource source)
    {
        lock (_stateLock)
        {
            _sources[source.Mode] = source;
        }
    }

    public void SetActiveSource(TelemetrySourceMode mode)
    {
        lock (_stateLock)
        {
            if (_activeMode == mode)
                return;

            if (_sources.TryGetValue(_activeMode, out var oldSrc))
                oldSrc.Stop();

            _activeMode = mode;
            Config.ActiveSource = mode;
            _manualMotionActive = false;

            // Keep slew-rate limiters continuous if currently transmitting so switching sources never jolts!
            if (_outputState == TelemetryOutputState.Standby)
                ResetFiltersToZeroInternal();
            else
                ResetDynamicFiltersKeepingSlewInternal();

            _udpSender.SignalDiscontinuity();

            if (_sources.TryGetValue(_activeMode, out var newSrc))
                newSrc.Start();
        }
    }

    public void Start()
    {
        if (IsRunning)
            return;

        lock (_stateLock)
        {
            ResetFiltersToZeroInternal();
            if (_sources.TryGetValue(_activeMode, out var src))
                src.Start();
        }

        _udpSender.StartNewSession();
        _cts = new CancellationTokenSource();
        _workerThread = new Thread(() => RunLoop(_cts.Token))
        {
            Name = "SquadronsTelemetryEngine",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.Start();
    }

    private static float SanitizeFinite(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    /// <summary>
    /// Computes the dynamic park-to-flat shutdown deadline (1500..22000 ms) from live platform tilt,
    /// yaw heading distance, linear acceleration state, configured slew caps, and settle hold time
    /// so even minimum legal slew rates (10 deg/s from 180 deg yaw = 19.8 s, or 0.5 G/s) never truncate return-to-flat.
    /// </summary>
    public int ComputeSafeStopTimeoutMs()
    {
        float maxTilt;
        float maxAccelG;
        float liveRpm;
        float liveSusp;
        lock (_stateLock)
        {
            float pitchDist = System.Math.Max(MathF.Abs(_latestProcessed.PitchDegrees), MathF.Abs(_pitchSlew.Value));
            float rollDist = System.Math.Max(MathF.Abs(_latestProcessed.RollDegrees), MathF.Abs(_rollSlew.Value));
            float yawDist = System.Math.Max(
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(_latestProcessed.YawDegrees, 0f)),
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(_yawOutDeg, 0f)));
            maxTilt = System.Math.Max(System.Math.Max(pitchDist, rollDist), yawDist);

            float surgeDist = System.Math.Max(MathF.Abs(_latestProcessed.LocalSurgeMs2), MathF.Abs(_surgeSlew.Value));
            float swayDist = System.Math.Max(MathF.Abs(_latestProcessed.LocalSwayMs2), MathF.Abs(_swaySlew.Value));
            float heaveDist = System.Math.Max(MathF.Abs(_latestProcessed.LocalHeaveMs2), MathF.Abs(_heaveSlew.Value));
            maxAccelG = System.Math.Max(System.Math.Max(surgeDist, swayDist), heaveDist) / GravityMs2;

            liveRpm = System.Math.Max(_lastActiveDisplayRpm, _latestProcessed.SimHubEngineRpm ?? _latestProcessed.EngineRpm);
            liveSusp = System.Math.Max(
                System.Math.Max(_latestProcessed.SuspVelFL, _latestProcessed.SuspVelFR),
                System.Math.Max(_latestProcessed.SuspVelRL, _latestProcessed.SuspVelRR));
        }

        float angleSlew = System.Math.Clamp(SanitizeFinite(Config.Tuning.MaxAngleSlewDegPerSec, 65f), 10f, MaxAllowedAngleSlewDegPerSec);
        float accelSlewG = System.Math.Clamp(SanitizeFinite(Config.Tuning.MaxAccelSlewGPerSec, 4.5f), 0.5f, MaxAllowedAccelSlewGPerSec);
        float tactileDecayRate = System.Math.Clamp(SanitizeFinite(Config.Tactile.PauseIdleDecayRatePerSec, 8.0f), 1.5f, 30.0f);
        float angleSec = maxTilt / angleSlew;
        float accelSec = maxAccelG / accelSlewG;
        float rpmDecaySec = liveRpm > 10f ? MathF.Log(liveRpm / 10f) / tactileDecayRate : 0f;
        float suspDecaySec = liveSusp > 0.001f ? MathF.Log(liveSusp / 0.001f) / tactileDecayRate : 0f;
        float tactileDecaySec = System.Math.Max(rpmDecaySec, suspDecaySec);
        float estimatedSeconds = 0.85f + System.Math.Max(System.Math.Max(angleSec, accelSec), tactileDecaySec) + FlatSettleHoldSeconds + 0.60f;
        return (int)System.Math.Clamp(MathF.Ceiling(estimatedSeconds * 1000f), 1500f, 22000f);
    }

    public void Stop()
    {
        if (_cts == null)
            return;

        // If transmitting OR already mid-StoppingToFlat on app close, wait for platform to settle flat before terminating
        if (_outputState != TelemetryOutputState.Standby)
        {
            if (_outputState == TelemetryOutputState.Transmitting)
                BeginStopToFlat();

            int timeoutMs = ComputeSafeStopTimeoutMs();
            var sw = Stopwatch.StartNew();
            while (_outputState != TelemetryOutputState.Standby && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(25);
            }

            if (_outputState != TelemetryOutputState.Standby)
            {
                _outputState = TelemetryOutputState.Standby;
                Config.SimHub.OutputEnabled = false;
            }
        }

        _cts.Cancel();
        _workerThread?.Join(1000);
        _cts.Dispose();
        _cts = null;
        _workerThread = null;

        // MED-2 fix: unconditionally stop/unacquire infinite-duration DirectInput FFB effects whenever Stop() completes
        lock (_ffbLock)
        {
            _stickFfbSynthesizer.Reset();
            _stickFfbService?.StopAll();
            _stickFfbStoppedForStandby = true;
            _stickFfbPausedForGate = false;
        }

        lock (_stateLock)
        {
            if (_sources.TryGetValue(_activeMode, out var src))
                src.Stop();
        }
    }

    private int _latchedOutputEffectsMask;

    /// <summary>
    /// Returns and clears the union of all <see cref="ActiveOutputEffects"/> bits observed at 100 Hz
    /// since the previous UI poll so crisp 55–80 ms impulses (e.g. Gear Shifts) never slip between 30 Hz UI frames.
    /// </summary>
    public ActiveOutputEffects ConsumeLatchedActiveEffects()
        => (ActiveOutputEffects)unchecked((uint)Interlocked.Exchange(ref _latchedOutputEffectsMask, 0));

    public (TelemetryFrame Raw, TelemetryFrame Processed, UdpSenderStats Stats) GetSnapshot()
    {
        lock (_stateLock)
        {
            return (_latestRaw, _latestProcessed, _udpSender.GetStats(Config.SimHub));
        }
    }

    public TelemetryFrame[] GetHistorySnapshot()
    {
        lock (_stateLock)
        {
            var result = new TelemetryFrame[_historyCount];
            int start = (_historyHead - _historyCount + HistoryCapacity) % HistoryCapacity;
            for (int i = 0; i < _historyCount; i++)
            {
                result[i] = _history[(start + i) % HistoryCapacity];
            }
            return result;
        }
    }

    /// <summary>
    /// Processes a single raw telemetry frame through all 6 safety layers, output gate, filters, and haptic synthesis.
    /// Public for deterministic unit testing.
    /// </summary>
    public TelemetryFrame ProcessFrame(TelemetryFrame raw, float dt)
    {
        var tuning = Config.Tuning;
        dt = System.Math.Clamp(float.IsFinite(dt) ? dt : 0.01f, 0.001f, 0.25f);
        bool safetyEngaged = false;
        bool gameFocused = _isGameFocused();

        // While in Safe Standby, hold all internal filters & outputs cleanly flat at 0.0
        // so engaging telemetry NEVER inherits a stale tilted state!
        if (_outputState == TelemetryOutputState.Standby)
        {
            ImpactTelemetryState standbyImpact = _impactDetector.Step(raw, Config.Impact, gameFocused, _emergencyParked, dt);
            var standbyFrame = raw with
            {
                StatusMessage = _emergencyParked
                    ? "SOFT E-STOP ACTIVE — Rig Parked in Standby"
                    : $"Safe Standby (Flat) — {raw.StatusMessage}",
                OutputGateStatus = _emergencyParked ? "E-STOP Parked" : "Standby (Flat)",
                IsOutputGatedPaused = false,
                IsSessionPaused = true,
                PitchDegrees = 0f,
                RollDegrees = 0f,
                YawDegrees = 0f,
                PitchRateDegPerSec = 0f,
                RollRateDegPerSec = 0f,
                YawRateDegPerSec = 0f,
                LocalSurgeMs2 = 0f,
                LocalSwayMs2 = 0f,
                LocalHeaveMs2 = 0f,
                EngineRpm = 0f,
                SimHubEngineRpm = 0f,
                Gear = "1",
                AbsPulse = false,
                SuspVelFL = 0f,
                SuspVelFR = 0f,
                SuspVelRL = 0f,
                SuspVelRR = 0f,
                HitImpactIntensity = standbyImpact.HitEnvelope01,
                HitDirectionX = standbyImpact.HitDirectionX,
                SafetyLimiterEngaged = false,
                IsEmergencyParked = _emergencyParked
            };
            lock (_stateLock)
            {
                _latestImpactState = standbyImpact;
                _lastEffectiveRaw = raw;
                _latestProcessed = standbyFrame;
                ResetFiltersToZeroInternal();
            }
            RecordDiagnosticTrace(raw, standbyFrame, LatestFfbCommand);
            return standbyFrame;
        }

        bool stoppingToFlat = _outputState == TelemetryOutputState.StoppingToFlat;

        // Apply active inline per-effect test burst overlay (bypasses focus/play gate while active; respects all safety clamps)
        InlineTestBurstKind activeTestKind = InlineTestBurstKind.None;
        bool testBurstActive = false;
        if (!stoppingToFlat && !_emergencyParked)
        {
            raw = ApplyInlineTestBurstOverlay(raw, dt, out activeTestKind);
            testBurstActive = activeTestKind != InlineTestBurstKind.None;
        }

        // Layer 1 (Always-Active Universal Safety Guard): protects ALL current & future games/hooks against:
        // - NaN/Infinity on ALL 9 motion channels (angles, angular rates, linear accelerations) & auxiliary inputs
        // - 1-frame attitude discontinuities (>45 deg pitch or >60 deg roll jumps)
        // - Stale external hook streams (>0.45 s packet age -> smooth decay to flat)
        // - Sustained crash/flip slamming (650 ms rising-edge cooldown + 220 ms damped impulse window)
        UniversalSafetyEvaluation safetyEval = _universalSafetyGuard.Evaluate(
            raw,
            dt,
            isActiveContext: !stoppingToFlat && !_emergencyParked);
        raw = safetyEval.SanitizedFrame;

        // Always step Hybrid Impact Detector (Audio + Screen) with true gameFocused state
        // (TriggerTestHitImpact bypasses focus gate directly inside HybridImpactDetector without spoofing live detectors)
        ImpactTelemetryState impactState = _impactDetector.Step(raw, Config.Impact, gameFocused, _emergencyParked, dt);
        lock (_stateLock)
        {
            _latestImpactState = impactState;
            _lastEffectiveRaw = raw;
        }

        bool finiteInputs = !safetyEval.HasNonFiniteInput;
        if (safetyEval.SafetyEngaged)
            safetyEngaged = true;

        // Track recent pilot activity (stick movement, throttle/brake change, boost, fire, missiles) for idle standby & rumble gating
        float clampedRawThrottle = System.Math.Clamp(raw.Throttle, 0f, 1f);
        bool stickOrActionActive =
            MathF.Abs(raw.PitchDegrees) > 1.5f ||
            MathF.Abs(raw.RollDegrees) > 1.5f ||
            MathF.Abs(raw.PitchRateDegPerSec) > 2.0f ||
            MathF.Abs(raw.RollRateDegPerSec) > 2.0f ||
            MathF.Abs(raw.YawRateDegPerSec) > 4f ||
            MathF.Abs(raw.Throttle - _prevThrottle) > 0.015f ||
            raw.Brake > 0.02f ||
            raw.BoostActive ||
            raw.DriftActive ||
            raw.WeaponsFiring ||
            raw.MissileFired;
        _prevThrottle = raw.Throttle;

        if (stickOrActionActive)
            _recentActivityTimer = 4.5f;
        else if (_recentActivityTimer > 0f)
            _recentActivityTimer = System.Math.Max(0f, _recentActivityTimer - dt);

        if (clampedRawThrottle > 0.02f || stickOrActionActive || testBurstActive)
            _idleStandbyTimer = 0f;
        else
            _idleStandbyTimer += dt;

        // True 3-Mode Telemetry Output Gate:
        //  - AlwaysWhenStarted: streams whenever Transmitting (default for backward compatibility & desk testing)
        //  - OnlyWhenGameFocused: smoothly pauses to flat whenever !_isGameFocused() (except TestSimulator & inline test bursts)
        //  - GameFocusedAndPlaying: focus gate + hook pause/menu + PauseSyncActive + ControllerPhysics idle standby timeout
        bool isOutputGatedPaused = false;
        string outputGateStatus;

        if (stoppingToFlat)
        {
            outputGateStatus = "Stopping to Flat";
        }
        else if (_emergencyParked)
        {
            outputGateStatus = "E-STOP Parked";
        }
        else if (testBurstActive)
        {
            outputGateStatus = $"Test Preview — {FormatTestBurstLabel(activeTestKind)}";
        }
        else if (_pauseSyncActive)
        {
            isOutputGatedPaused = true;
            outputGateStatus = "Paused — Pause Sync";
        }
        else if (safetyEval.IsStaleStream)
        {
            isOutputGatedPaused = true;
            outputGateStatus = "Paused — Hook Stream Stale (Decaying Flat)";
        }
        else if (raw.SourceMode == TelemetrySourceMode.TestSimulator)
        {
            outputGateStatus = "Active (Test Simulator)";
        }
        else
        {
            switch (tuning.OutputGateMode)
            {
                case TelemetryOutputGateMode.OnlyWhenGameFocused:
                    if (!gameFocused)
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Game Not Focused";
                    }
                    else
                    {
                        outputGateStatus = "Active — Game Focused";
                    }
                    break;

                case TelemetryOutputGateMode.GameFocusedAndPlaying:
                    if (!gameFocused)
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Game Not Focused";
                    }
                    else if (raw.IsSessionPaused || !raw.IsSessionRunning)
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Game Menu / Paused";
                    }
                    else if (raw.SourceMode == TelemetrySourceMode.ControllerPhysics &&
                             _idleStandbyTimer >= System.Math.Clamp(SanitizeFinite(tuning.IdleStandbySeconds, 8f), 1f, 300f))
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Pilot Idle Standby";
                    }
                    else
                    {
                        outputGateStatus = "Active — Playing";
                    }
                    break;

                case TelemetryOutputGateMode.AlwaysWhenStarted:
                    if (raw.IsSessionRunning && raw.IsDataValid && !raw.IsSessionPaused)
                    {
                        outputGateStatus = "Active (Always On)";
                    }
                    else
                    {
                        outputGateStatus = raw.SourceMode switch
                        {
                            TelemetrySourceMode.MameHybridRacing or TelemetrySourceMode.MameTcpHook =>
                                !raw.IsDataValid ? "Waiting for MAME Lua Plugin" : "Waiting for MAME Race (Attract / Paused)",
                            TelemetrySourceMode.ExternalHookUdp => "Waiting for External Hook UDP",
                            TelemetrySourceMode.MemoryReader => "Waiting for Game Memory Lock",
                            _ => "Waiting for Source"
                        };
                    }
                    break;

                case TelemetryOutputGateMode.ManualHotkey:
                    if (tuning.MotionHotkeyRequiresGameFocus && !gameFocused)
                    {
                        // Auto-disarm on focus loss so Alt-Tabbing back into a game's pause menu stays safely flat!
                        _manualMotionActive = false;
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Game Not Focused (Hotkey Disarmed)";
                    }
                    else if (!_manualMotionActive)
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = $"Paused — Menu Safe (Press {tuning.FormatMotionToggleHotkeyDisplay()})";
                    }
                    else
                    {
                        outputGateStatus = $"Active — Manual Hotkey ON ({tuning.FormatMotionToggleHotkeyDisplay()})";
                    }
                    break;

                default: // Fail safe on corrupted enum values -> require game focus
                    if (!gameFocused)
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Game Not Focused";
                    }
                    else
                    {
                        outputGateStatus = "Active — Game Focused";
                    }
                    break;
            }
        }

        bool active = !stoppingToFlat && !_emergencyParked && !isOutputGatedPaused && finiteInputs && raw.IsSessionRunning && raw.IsDataValid && !raw.IsSessionPaused;
        _isSoftStartTargetActive = active;

        // Layer 6: Soft-start ramp-in / gentle park-to-flat ramp-out
        float softStartDur = System.Math.Clamp(SanitizeFinite(tuning.SoftStartSeconds, 1.5f), 0.1f, 5.0f);
        if (testBurstActive)
            softStartDur = System.Math.Min(softStartDur, 0.12f); // Crisp safe preview ramp (still bounded by slew limiters)
        float fadeTarget = active ? 1f : 0f;
        float rampRate = active ? (1.0f / softStartDur) : (1.0f / 0.85f);
        _activeFade += System.Math.Clamp(fadeTarget - _activeFade, -rampRate * dt, rampRate * dt);
        _activeFade = System.Math.Clamp(_activeFade, 0f, 1f);

        float smoothFade = _activeFade * _activeFade * (3f - 2f * _activeFade);

        bool resetDynamicState = safetyEval.DiscontinuityDetected || !finiteInputs;
        if (resetDynamicState)
        {
            // Keep LPFs initialized at 0.0 so the very next frame after a discontinuity is smoothly filtered instead of bypassing EMA!
            _surgeLp.ResetInitialized(0f);
            _swayLp.ResetInitialized(0f);
            _heaveLp.ResetInitialized(0f);
            _pitchRateLp.ResetInitialized(0f);
            _rollRateLp.ResetInitialized(0f);
            _yawRateLp.ResetInitialized(0f);
            safetyEngaged = true;
        }

        float cutoff = System.Math.Clamp(SanitizeFinite(tuning.SmoothingHz, 10f), 1.0f, MaxAllowedSmoothingHz);
        float masterGainRaw = System.Math.Clamp(SanitizeFinite(tuning.MasterGain, 0.70f), 0f, MaxAllowedAxisGain);
        float gain = masterGainRaw * smoothFade;

        // Layer 2: Space-flight roll folding (eliminates +/-180 deg wrap snaps during 360° barrel rolls).
        // Bypassed automatically in Direct Stick Cueing where angles are already bounded linearly to stick deflection!
        float maxPitchDeg = System.Math.Clamp(SanitizeFinite(tuning.MaxPitchAngleDeg, 18f), 5f, MaxAllowedPitchRollDeg);
        float maxRollDeg = System.Math.Clamp(SanitizeFinite(tuning.MaxRollAngleDeg, 22f), 5f, MaxAllowedPitchRollDeg);
        bool applyRollFold = tuning.UseSpaceRollFolding && !raw.DirectStickAngles;

        // MED-8 fix: UniversalMotionSafetyGuard already guaranteed finite Pitch/Roll and preserved the last clean
        // attitude baseline on single-channel rate/accel NaN — pass directly without injecting a 0 deg LPF dip!
        float rawPitch = raw.PitchDegrees;
        float rawRoll = applyRollFold
            ? MathF.Sin(raw.RollDegrees * AngleMath.DegToRad) * maxRollDeg
            : raw.RollDegrees;

        // Layer 3: Low-pass EMA smoothing
        float pitchSmoothed = _pitchLp.Update(rawPitch, dt, cutoff);
        float rollSmoothed = _rollLp.Update(rawRoll, dt, cutoff);

        float washoutHz = System.Math.Clamp(SanitizeFinite(tuning.AngleWashoutHz, 0f), 0f, 5.0f);
        if (washoutHz > 0.001f)
        {
            if (resetDynamicState)
            {
                _pitchWashout.ResetTo(pitchSmoothed);
                _rollWashout.ResetTo(rollSmoothed);
                pitchSmoothed = 0f;
                rollSmoothed = 0f;
            }
            else
            {
                pitchSmoothed = _pitchWashout.Update(pitchSmoothed, dt, washoutHz);
                rollSmoothed = _rollWashout.Update(rollSmoothed, dt, washoutHz);
            }
        }

        // Advance haptics clock & weapon firing pulse BEFORE final Surge/Heave clamping so gun recoil & ambient micro-rumble stay 100% safety-clamped!
        _hapticClock += dt;
        bool isRacing = raw.Genre.IsGroundVehicle();

        // Engine RPM Vibration (unified across Flight & Racing — strictly monotonic 0% -> 100% throttle/RPM):
        // - Silent at 0% throttle / 0 RPM
        // - Linearly and monotonically increases from 0% to 100% throttle (zero halfway dip, never stops at max!)
        // - Moving throttle forward (accelerating): smooth swell (+up to 32%)
        // - Pulling throttle back (decelerating): smooth dip (-up to 30%)
        // - Untouched: smoothly settles back to steady baseline proportional to throttle / Engine RPM
        float throttle = System.Math.Clamp(raw.Throttle, 0f, 1f);
        if (!_hasPrevThrottleForRumble)
        {
            _prevThrottleForRumble = throttle;
            _hasPrevThrottleForRumble = true;
        }

        float rawThrottleDelta = throttle - _prevThrottleForRumble;
        _prevThrottleForRumble = throttle;

        float rawThrottleRate = System.Math.Clamp(rawThrottleDelta / dt, -3.5f, 3.5f);
        if (MathF.Abs(rawThrottleRate) < 0.04f)
            rawThrottleRate = 0f; // Ignore tiny ADC/potentiometer flicker when throttle isn't being touched

        float targetDynMod = rawThrottleRate > 0f
            ? System.Math.Clamp(rawThrottleRate * 0.50f, 0f, 0.35f)
            : (rawThrottleRate < 0f
                ? System.Math.Clamp(rawThrottleRate * 0.52f, -0.38f, 0f)
                : 0f);

        float dynRate = MathF.Abs(targetDynMod) > MathF.Abs(_throttleDynamicMod) ? 12.0f : 4.5f;
        _throttleDynamicMod += (targetDynMod - _throttleDynamicMod) * (1f - MathF.Exp(-dynRate * dt));
        if (MathF.Abs(_throttleDynamicMod) < 0.002f && targetDynMod == 0f)
            _throttleDynamicMod = 0f;

        float rpmRatio = raw.EngineMaxRpm > 0f ? System.Math.Clamp(raw.EngineRpm / raw.EngineMaxRpm, 0f, 1f) : 0f;
        float baseThrottleLevel = throttle <= 0.015f
            ? 0f
            : System.Math.Clamp((throttle - 0.015f) / 0.985f, 0f, 1f);

        float baseEngineLevel = isRacing
            ? (raw.EngineRpm > 50f ? rpmRatio : 0f)
            : (baseThrottleLevel > 0f ? baseThrottleLevel : (raw.EngineRpm > 100f ? rpmRatio : 0f));

        float dynamicThrottleFactor = System.Math.Clamp(1.0f + _throttleDynamicMod, 0.62f, 1.35f);
        float engineRumbleScale = baseEngineLevel * dynamicThrottleFactor;

        // Smooth 0.30s spool-in / fade-out when Engine RPM Vibration activates or stops
        float rumbleFadeTarget = (active && baseEngineLevel > 0.01f) ? 1f : 0f;
        float rumbleRate = 1.0f / 0.30f;
        _ambientRumbleFade += System.Math.Clamp(rumbleFadeTarget - _ambientRumbleFade, -rumbleRate * dt, rumbleRate * dt);
        _ambientRumbleFade = System.Math.Clamp(_ambientRumbleFade, 0f, 1f);
        float rumbleSmooth = _ambientRumbleFade * _ambientRumbleFade * (3f - 2f * _ambientRumbleFade);

        // Motion-rig tuned Engine RPM vibration frequency (6.2..9.4 Hz physical actuator sweet spot — stays strong at 100% full throttle!)
        float turbineFreqHz = 6.2f + 3.2f * baseEngineLevel + System.Math.Clamp(_throttleDynamicMod * 1.8f, -0.8f, 1.0f);
        const float TwoPi = MathF.PI * 2f;
        _turbinePhasePrimary = (_turbinePhasePrimary + TwoPi * turbineFreqHz * dt) % TwoPi;
        _turbinePhaseHarmonic = (_turbinePhaseHarmonic + TwoPi * (turbineFreqHz * 1.45f) * dt) % TwoPi;
        _turbinePhaseLateral = (_turbinePhaseLateral + TwoPi * (turbineFreqHz * 0.78f) * dt) % TwoPi;

        bool weaponFirePulse = false;
        if (!isRacing && raw.WeaponsFiring && active)
        {
            _weaponPulseTimer += dt;
            if (_weaponPulseTimer >= 0.11f)
            {
                _weaponPulseTimer = 0f;
            }
            if (_weaponPulseTimer < 0.038f)
                weaponFirePulse = true;
        }
        else if (!isRacing)
        {
            _weaponPulseTimer = 0.11f;
        }

        // 2-Phase Deterministic Afterburner Timing (shared cleanly across Motion Rig & ButtKicker):
        // - Phase 1 (0.00s..0.15s): Crisp Ignition Kick
        // - Phase 2 (starts at 0.08s, full sustain by 0.18s — tight, fixed, short handoff!): Afterburner Sustain Vibration
        const float boostKickDuration = 0.15f;
        if (raw.BoostActive && !_prevBoostActive && active)
        {
            _boostKickTimer = boostKickDuration;
            _boostElapsedSec = 0f;
        }
        _prevBoostActive = raw.BoostActive && active;
        if (_boostKickTimer > 0f)
            _boostKickTimer = System.Math.Max(0f, _boostKickTimer - dt);

        if (raw.BoostActive && active)
        {
            _boostElapsedSec += dt;
            float targetSustain = System.Math.Clamp((_boostElapsedSec - 0.08f) / 0.10f, 0f, 1f);
            _boostSustainFade += System.Math.Clamp(targetSustain - _boostSustainFade, -dt / 0.06f, dt / 0.06f);
        }
        else
        {
            _boostElapsedSec = 0f;
            _boostSustainFade = System.Math.Max(0f, _boostSustainFade - dt / 0.14f);
        }
        float boostSustainSmooth = _boostSustainFade * _boostSustainFade * (3f - 2f * _boostSustainFade);
        // 7.4 Hz physical actuator sweet spot with independent % TwoPi accumulators (ZERO modulo-wrap discontinuity on Sway!)
        _boostVibPhasePrimary = (_boostVibPhasePrimary + TwoPi * 7.4f * dt) % TwoPi;
        _boostVibPhaseHarmonic = (_boostVibPhaseHarmonic + TwoPi * (7.4f * 1.48f) * dt) % TwoPi;
        _boostVibPhaseLateral = (_boostVibPhaseLateral + TwoPi * (7.4f * 0.83f) * dt) % TwoPi;

        // Fire 2 — Distinct Missile Launch (Motion Rig kick; ButtKicker damped impulse is synthesized independently in ButtKickerTactileSynthesizer)
        const float missileDuration = 0.42f;
        if (_missileCooldownTimer > 0f)
            _missileCooldownTimer = System.Math.Max(0f, _missileCooldownTimer - dt);
        if (_missileLaunchTimer > 0f)
            _missileLaunchTimer = System.Math.Max(0f, _missileLaunchTimer - dt);

        if (!isRacing && raw.MissileFired && active && _missileCooldownTimer <= 0f)
        {
            _missileLaunchTimer = missileDuration;
            _missileCooldownTimer = 0.75f; // Discrete missile launcher reload cadence
        }

        float missileStr = System.Math.Clamp(SanitizeFinite(tuning.MissileLaunchStrength, 0f), 0f, 2f);
        float missileSurgeMs2 = 0f;
        float missileHeaveMs2 = 0f;
        if (!isRacing && _missileLaunchTimer > 0.001f && active)
        {
            float elapsed = missileDuration - _missileLaunchTimer;
            if (elapsed < 0.085f)
            {
                // Phase 1: Crisp heavy ejection recoil kick + underwing pylon heave thump
                float env = 1f - (elapsed / 0.085f) * 0.35f;
                if (missileStr > 0.01f)
                {
                    missileSurgeMs2 = -7.5f * missileStr * env;
                    missileHeaveMs2 = 3.2f * missileStr * env;
                }
            }
            else
            {
                // Phase 2: Rocket motor ignition whoosh decaying smoothly over 0.33s
                float tNorm = (elapsed - 0.085f) / (missileDuration - 0.085f);
                float decay = MathF.Exp(-3.2f * tNorm);
                if (missileStr > 0.01f)
                    missileSurgeMs2 = -1.8f * missileStr * decay;
            }
        }

        var activeEffects = ActiveOutputEffects.None;

        // Motion Rig: Engine RPM Vibration, Primary Gun Recoil, Missile Kick, Boost Kick, Afterburner Sustain, Drift/Skid Buffet
        float weaponMotionStr = System.Math.Clamp(SanitizeFinite(tuning.WeaponRecoilMotionStrength, 0f), 0f, 2f);
        float gunRecoilSurgeMs2 = weaponFirePulse && weaponMotionStr > 0.01f
            ? -3.8f * weaponMotionStr
            : 0f;
        if (!isRacing && raw.WeaponsFiring && active && weaponMotionStr > 0.01f && tuning.SurgeGain > 0.01f && gain > 0.01f)
            activeEffects |= ActiveOutputEffects.MotionGunRecoil;
        else if (isRacing && raw.ShiftKickImpulse > 0.05f && active && weaponMotionStr > 0.01f && tuning.SurgeGain > 0.01f && gain > 0.01f)
            activeEffects |= ActiveOutputEffects.MotionGunRecoil;
        if (!isRacing && _missileLaunchTimer > 0.001f && active && missileStr > 0.01f && gain > 0.01f)
            activeEffects |= ActiveOutputEffects.MotionMissileKick;

        // Phase 1: Motion Rig Boost / Afterburner Ignition Kick (0.00s..0.15s)
        float boostMotionStr = System.Math.Clamp(SanitizeFinite(tuning.BoostMotionStrength, 0f), 0f, 2f);
        float boostKickSurgeMs2 = 0f;
        if (active && boostMotionStr > 0.01f && _boostKickTimer > 0.001f)
        {
            float kickEnv = _boostKickTimer / boostKickDuration;
            boostKickSurgeMs2 = 5.2f * kickEnv * boostMotionStr;
            if (MathF.Abs(boostKickSurgeMs2) > 0.01f && tuning.SurgeGain > 0.01f && gain > 0.01f)
                activeEffects |= ActiveOutputEffects.MotionBoostKick;
        }

        // Clamped axis gains (always-active hardware ceiling <= 2.0x per axis)
        float pitchGain = System.Math.Clamp(SanitizeFinite(tuning.PitchGain, 1f), 0f, MaxAllowedAxisGain);
        float rollGain = System.Math.Clamp(SanitizeFinite(tuning.RollGain, 1f), 0f, MaxAllowedAxisGain);
        float yawGain = System.Math.Clamp(SanitizeFinite(tuning.YawGain, 1f), 0f, MaxAllowedAxisGain);
        float surgeGain = System.Math.Clamp(SanitizeFinite(tuning.SurgeGain, 1f), 0f, MaxAllowedAxisGain);
        float swayGain = System.Math.Clamp(SanitizeFinite(tuning.SwayGain, 1f), 0f, MaxAllowedAxisGain);
        float heaveGain = System.Math.Clamp(SanitizeFinite(tuning.HeaveGain, 1f), 0f, MaxAllowedAxisGain);

        // Phase 2: Motion Rig Afterburner Sustain Vibration (starts smoothly at 0.08s; 0.00x = ZERO vibration!)
        // Scales continuously with boostSustainSmooth & gain (smoothFade) so pausing mid-afterburner fades out smoothly instead of dropping in 1 frame.
        float boostSustainMotionStr = System.Math.Clamp(SanitizeFinite(tuning.BoostSustainMotionStrength, 0f), 0f, 2f);
        float boostSustainSurgeMs2 = 0f;
        float boostSustainHeaveMs2 = 0f;
        float boostSustainSwayMs2 = 0f;
        float boostSustainAmp = 0f;
        if (!_emergencyParked && boostSustainMotionStr > 0.005f && boostSustainSmooth > 0.02f && gain > 0.005f)
        {
            boostSustainAmp = boostSustainMotionStr * boostSustainSmooth * gain;
            boostSustainSurgeMs2 = 1.60f * boostSustainMotionStr * boostSustainSmooth;
            boostSustainHeaveMs2 = (MathF.Sin(_boostVibPhasePrimary) * 0.72f + MathF.Sin(_boostVibPhaseHarmonic) * 0.28f) * boostSustainAmp * 3.60f * heaveGain;
            boostSustainSwayMs2 = MathF.Cos(_boostVibPhaseLateral) * boostSustainAmp * 2.00f * swayGain;
            if (active && (surgeGain > 0.01f || heaveGain > 0.01f || swayGain > 0.01f))
                activeEffects |= ActiveOutputEffects.MotionBoostSustain;
        }

        float skidMotionStr = System.Math.Clamp(SanitizeFinite(tuning.SkidMotionStrength, 0f), 0f, 2f);
        float buffetSwayMs2 = 0f;
        float buffetHeaveMs2 = 0f;
        if (active && skidMotionStr > 0.01f)
        {
            float motionBuffetLvl = isRacing
                ? System.Math.Clamp(raw.SkidIntensity + raw.OffRoadIntensity * 0.65f, 0f, 1.2f)
                : System.Math.Clamp((raw.DriftActive ? 0.55f : 0f) + raw.OffRoadIntensity * 0.55f, 0f, 1.0f);
            if (motionBuffetLvl > 0.10f)
            {
                buffetSwayMs2 = MathF.Sin(_hapticClock * 38f) * motionBuffetLvl * 1.35f * skidMotionStr;
                buffetHeaveMs2 = MathF.Cos(_hapticClock * 29f) * motionBuffetLvl * 0.85f * skidMotionStr;
                if (gain > 0.005f && (swayGain > 0.01f || heaveGain > 0.01f))
                    activeEffects |= ActiveOutputEffects.MotionDriftSkidBuffet;
            }
        }

        float freqComp = MathF.Pow(turbineFreqHz / 7.2f, 1.50f); // Keeps physical actuator travel climbing smoothly all the way to 100% throttle
        float rigRumbleStr = !_emergencyParked && gain > 0.005f && rumbleSmooth > 0.002f
            ? System.Math.Clamp(SanitizeFinite(tuning.EngineRpmMotionStrength, 0f), 0f, 2.0f) * rumbleSmooth * engineRumbleScale * gain * freqComp
            : 0f;
        float rumbleHeaveMs2 = rigRumbleStr > 0.001f
            ? (MathF.Sin(_turbinePhasePrimary) * 0.72f + MathF.Sin(_turbinePhaseHarmonic) * 0.28f) * rigRumbleStr * 2.80f * heaveGain
            : 0f;
        float rumbleSwayMs2 = rigRumbleStr > 0.001f
            ? MathF.Cos(_turbinePhaseLateral) * rigRumbleStr * 1.48f * swayGain
            : 0f;
        if (active && rigRumbleStr > 0.005f && (heaveGain > 0.01f || swayGain > 0.01f))
            activeEffects |= ActiveOutputEffects.MotionEngineRumble;

        // Hybrid Incoming Hit Impact (directional safety-bounded jolt on Surge, Sway, Heave)
        // Combines Hybrid Audio+Screen detector with direct game-hook hit events (e.g. MAME v3 "hit" field).
        float rawHitEnv = System.Math.Clamp(float.IsFinite(raw.HitImpactIntensity) ? raw.HitImpactIntensity : 0f, 0f, 1f);
        float combinedHitEnv = System.Math.Max(impactState.HitEnvelope01, rawHitEnv);
        float combinedHitDirX = rawHitEnv > impactState.HitEnvelope01 && MathF.Abs(raw.HitDirectionX) > 0.01f
            ? System.Math.Clamp(raw.HitDirectionX, -1f, 1f)
            : impactState.HitDirectionX;
        float hitEnv = active ? combinedHitEnv : 0f;
        float hitMotionStr = System.Math.Clamp(SanitizeFinite(Config.Impact.MotionHitStrength, 0f), 0f, 2f);
        float hitSurgeMs2 = 0f;
        float hitSwayMs2 = 0f;
        float hitHeaveMs2 = 0f;
        if (hitEnv > 0.01f && hitMotionStr > 0.01f)
        {
            float hullRing = 0.75f + 0.25f * MathF.Sin(_hapticClock * 42f);
            hitSurgeMs2 = -6.5f * hitEnv * hitMotionStr * hullRing;
            hitSwayMs2 = combinedHitDirX * 5.8f * hitEnv * hitMotionStr;
            hitHeaveMs2 = (-3.0f + impactState.HitDirectionY * 2.2f) * hitEnv * hitMotionStr;
            if (gain > 0.01f)
                activeEffects |= ActiveOutputEffects.MotionHitImpact;
        }
        else if (active && raw.Genre.IsGroundVehicle() && raw.CrashImpact > 0.05f && hitMotionStr > 0.01f && gain > 0.01f)
        {
            // Racing sources scale their calibrated damped crash surge/heave/pitch directly by MotionHitStrength;
            // light the UI indicator ONLY when MotionHitStrength > 0.01x!
            activeEffects |= ActiveOutputEffects.MotionHitImpact;
        }

        // Layer 4: Asymptotic soft-knee tanh clamps (angles <= 35 deg, angular rates, linear G-forces <= 3.0 G)
        float pitchTarget = SlewRateLimiter.SoftClamp(pitchSmoothed * pitchGain * gain, maxPitchDeg, out bool pClamp);
        float rollTarget = SlewRateLimiter.SoftClamp(rollSmoothed * rollGain * gain, maxRollDeg, out bool rClamp);
        safetyEngaged |= pClamp || rClamp;

        float maxAngRate = System.Math.Clamp(SanitizeFinite(tuning.MaxAngularRateDegPerSec, 180f), 20f, 360f);
        float pitchRateTarget = SlewRateLimiter.SoftClamp(
            _pitchRateLp.Update(raw.PitchRateDegPerSec, dt, cutoff) * pitchGain * gain, maxAngRate, out bool prClamp);
        float rollRateTarget = SlewRateLimiter.SoftClamp(
            _rollRateLp.Update(raw.RollRateDegPerSec, dt, cutoff) * rollGain * gain, maxAngRate, out bool rrClamp);
        float yawRateTarget = SlewRateLimiter.SoftClamp(
            _yawRateLp.Update(raw.YawRateDegPerSec, dt, cutoff) * yawGain * gain, maxAngRate, out bool yrClamp);
        safetyEngaged |= prClamp || rrClamp || yrClamp;

        float maxAccelMs2 = System.Math.Clamp(SanitizeFinite(tuning.MaxGForceClamp, 1.5f), 0.3f, MaxAllowedGForce) * GravityMs2;
        float surgeTarget = SlewRateLimiter.SoftClamp(
            (_surgeLp.Update(raw.LocalSurgeMs2, dt, cutoff) + gunRecoilSurgeMs2 + missileSurgeMs2 + boostKickSurgeMs2 + boostSustainSurgeMs2 + hitSurgeMs2) * surgeGain * gain, maxAccelMs2, out bool sClamp);
        float swayTarget = SlewRateLimiter.SoftClamp(
            (_swayLp.Update(raw.LocalSwayMs2, dt, cutoff) + buffetSwayMs2 + hitSwayMs2) * swayGain * gain, maxAccelMs2, out bool wClamp);
        float heaveTarget = SlewRateLimiter.SoftClamp(
            (_heaveLp.Update(raw.LocalHeaveMs2, dt, cutoff) + missileHeaveMs2 + buffetHeaveMs2 + hitHeaveMs2) * heaveGain * gain, maxAccelMs2, out bool hClamp);
        safetyEngaged |= sClamp || wClamp || hClamp;

        // Layer 5: Hard per-axis slew-rate limiters across ALL 6DOF axes (mathematically prevents violent kicks!)
        float maxAngleSlew = System.Math.Clamp(SanitizeFinite(tuning.MaxAngleSlewDegPerSec, 65f), 10f, MaxAllowedAngleSlewDegPerSec);
        float maxRateSlew = maxAngleSlew * 4.0f;
        float maxAccelSlewG = System.Math.Clamp(SanitizeFinite(tuning.MaxAccelSlewGPerSec, 4.5f), 0.5f, MaxAllowedAccelSlewGPerSec);
        float maxAccelSlewMs3 = maxAccelSlewG * GravityMs2;

        float pitchOut = _pitchSlew.Update(pitchTarget, dt, maxAngleSlew);
        float rollOut = _rollSlew.Update(rollTarget, dt, maxAngleSlew);

        // Continuous shortest-arc slew-limited Yaw:
        // - Returns smoothly to 0 deg ONLY on StoppingToFlat / E-STOP (holds heading stationary on transient Alt+Tab / focus pause!)
        // - Honors MasterGain == 0 and YawGain == 0 (holds stationary when muted)
        // - Scales step speed by Soft-Start smoothFade so initial engagement never snaps heading
        bool yawSlewClamped = false;
        if (stoppingToFlat || _emergencyParked)
        {
            float yawDeltaDeg = AngleMath.ShortestAngleDeltaDeg(0f, _yawOutDeg);
            float maxYawStepDeg = maxAngleSlew * dt;
            yawSlewClamped = MathF.Abs(yawDeltaDeg) > maxYawStepDeg + 1e-4f;
            _yawOutDeg = AngleMath.Wrap360(_yawOutDeg + System.Math.Clamp(yawDeltaDeg, -maxYawStepDeg, maxYawStepDeg));
        }
        else if (active && finiteInputs && masterGainRaw > 0.001f && yawGain > 0.001f)
        {
            float yawTargetDeg = AngleMath.Wrap360(raw.YawDegrees);
            float yawDeltaDeg = AngleMath.ShortestAngleDeltaDeg(yawTargetDeg, _yawOutDeg);
            float maxYawStepDeg = maxAngleSlew * System.Math.Max(0.05f, smoothFade) * dt;
            yawSlewClamped = MathF.Abs(yawDeltaDeg) > maxYawStepDeg + 1e-4f;
            _yawOutDeg = AngleMath.Wrap360(_yawOutDeg + System.Math.Clamp(yawDeltaDeg, -maxYawStepDeg, maxYawStepDeg));
        }
        float yawOut = _yawOutDeg;

        float pitchRateOut = _pitchRateSlew.Update(pitchRateTarget, dt, maxRateSlew);
        float rollRateOut = _rollRateSlew.Update(rollRateTarget, dt, maxRateSlew);
        float yawRateOut = _yawRateSlew.Update(yawRateTarget, dt, maxRateSlew);

        float surgeOut = _surgeSlew.Update(surgeTarget, dt, maxAccelSlewMs3);
        float swayOut = _swaySlew.Update(swayTarget, dt, maxAccelSlewMs3);
        float heaveOut = _heaveSlew.Update(heaveTarget, dt, maxAccelSlewMs3);

        // Layer 5b: Slew-consistent, exact-slope proportional AGC + C1 soft-knee Engine RPM & Afterburner Sustain micro-vibration (MED-1).
        // - At low user MaxAccelSlewGPerSec (<= 1.5 G/s), vibration slew stays <= 1.0x base slew (combined <= 2.0x).
        // - Proportional envelope AGC computes the exact instantaneous peak slope from turbineFreqHz & 7.4 Hz boost phase
        //   BEFORE SoftKneeClamp so zero-crossing slopes stay strictly < maxVibSlewMs3 (zero trapezoid slew-clipping!)
        //   while preserving full acceleration swell/dip dynamic range at default 4.5 G/s.
        float vibSlewMult = 1.0f + System.Math.Clamp((maxAccelSlewG - 1.5f) / 2.0f, 0f, 1.5f);
        float maxVibSlewMs3 = System.Math.Clamp(maxAccelSlewMs3 * vibSlewMult, maxAccelSlewMs3, 240f);
        float rumbleHeavePeak = rigRumbleStr * 2.80f * heaveGain;
        float boostHeavePeak = boostSustainAmp * 3.60f * heaveGain;
        float rumbleSwayPeak = rigRumbleStr * 1.48f * swayGain;
        float boostSwayPeak = boostSustainAmp * 2.00f * swayGain;

        // Exact worst-case peak slopes (rad/s) for the primary+harmonic sinusoids
        float rumbleHeaveOmega = TwoPi * System.Math.Max(1f, turbineFreqHz) * (0.72f + 0.28f * 1.45f);
        const float boostHeaveOmega = TwoPi * 7.4f * (0.72f + 0.28f * 1.48f);
        float rumbleSwayOmega = TwoPi * System.Math.Max(1f, turbineFreqHz) * 0.78f;
        const float boostSwayOmega = TwoPi * 7.4f * 0.83f;

        float estHeavePeak = rumbleHeavePeak + boostHeavePeak;
        float estSwayPeak = rumbleSwayPeak + boostSwayPeak;
        float estHeaveSlope = rumbleHeavePeak * rumbleHeaveOmega + boostHeavePeak * boostHeaveOmega;
        float estSwaySlope = rumbleSwayPeak * rumbleSwayOmega + boostSwayPeak * boostSwayOmega;

        float heaveVibHeadroom = System.Math.Clamp(maxAccelMs2 - MathF.Abs(heaveOut), 0f, MaxCombinedVibHeaveMs2);
        float swayVibHeadroom = System.Math.Clamp(maxAccelMs2 - MathF.Abs(swayOut), 0f, MaxCombinedVibSwayMs2);

        float heaveAgc = 1.0f;
        if (estHeaveSlope > maxVibSlewMs3 * 0.96f && estHeaveSlope > 1e-4f)
            heaveAgc = System.Math.Min(heaveAgc, (maxVibSlewMs3 * 0.96f) / estHeaveSlope);
        if (estHeavePeak > heaveVibHeadroom * 0.96f && estHeavePeak > 1e-4f)
            heaveAgc = System.Math.Min(heaveAgc, (heaveVibHeadroom * 0.96f) / estHeavePeak);

        float swayAgc = 1.0f;
        if (estSwaySlope > maxVibSlewMs3 * 0.96f && estSwaySlope > 1e-4f)
            swayAgc = System.Math.Min(swayAgc, (maxVibSlewMs3 * 0.96f) / estSwaySlope);
        if (estSwayPeak > swayVibHeadroom * 0.96f && estSwayPeak > 1e-4f)
            swayAgc = System.Math.Min(swayAgc, (swayVibHeadroom * 0.96f) / estSwayPeak);

        float combinedHeaveVibTarget = heaveVibHeadroom > 0.01f
            ? SlewRateLimiter.SoftKneeClamp((rumbleHeaveMs2 + boostSustainHeaveMs2) * heaveAgc, heaveVibHeadroom, 0.85f)
            : 0f;
        float combinedSwayVibTarget = swayVibHeadroom > 0.01f
            ? SlewRateLimiter.SoftKneeClamp((rumbleSwayMs2 + boostSustainSwayMs2) * swayAgc, swayVibHeadroom, 0.85f)
            : 0f;

        float postHeaveVib = _vibHeaveSlew.Update(combinedHeaveVibTarget, dt, maxVibSlewMs3);
        float postSwayVib = _vibSwaySlew.Update(combinedSwayVibTarget, dt, maxVibSlewMs3);
        if (postHeaveVib != 0f || postSwayVib != 0f)
        {
            heaveOut = System.Math.Clamp(heaveOut + postHeaveVib, -maxAccelMs2, maxAccelMs2);
            swayOut = System.Math.Clamp(swayOut + postSwayVib, -maxAccelMs2, maxAccelMs2);
        }

        // Report genuine motion safety interventions (exclude routine vibration waveform shaping from flooding the counter)
        bool slewEngaged =
            _pitchSlew.WasClamped || _rollSlew.WasClamped || yawSlewClamped ||
            _surgeSlew.WasClamped || _swaySlew.WasClamped || _heaveSlew.WasClamped;

        if (safetyEngaged || slewEngaged)
        {
            safetyEngaged = true;
            Interlocked.Increment(ref _safetyInterventionCount);
        }

        // ── Cockpit Haptics / ButtKicker / ShakeIt Synthesis (Centralized Hardware-Safe DSP) ──
        // Evaluated BEFORE StoppingToFlat completion so slow custom PauseIdleDecayRatePerSec finishes decaying
        // cleanly to 0 before the final flat paused UDP packet is emitted (MED-NEW-4).
        float displayRpmMax = raw.EngineMaxRpm > 0f ? raw.EngineMaxRpm : 10000f;
        float displayRpm;
        if (active && raw.EngineRpm > 0f)
        {
            displayRpm = System.Math.Clamp(raw.EngineRpm * smoothFade, 0f, displayRpmMax);
            _lastActiveDisplayRpm = displayRpm;
        }
        else if (_lastActiveDisplayRpm > 0f)
        {
            // MED-3 fix: smoothly decay EngineRpm at the exact same PauseIdleDecayRatePerSec as ButtKickerTactileSynthesizer
            // so SimHub ShakeIt / dashboard RPM channels never experience a frame-0 hard step on pause, focus-loss, or E-Stop!
            float rpmDecayRate = System.Math.Clamp(SanitizeFinite(Config.Tactile.PauseIdleDecayRatePerSec, 8.0f), 1.5f, 30.0f);
            _lastActiveDisplayRpm *= MathF.Exp(-rpmDecayRate * dt);
            if (_lastActiveDisplayRpm < 10f)
                _lastActiveDisplayRpm = 0f;
            displayRpm = _lastActiveDisplayRpm;
        }
        else
        {
            displayRpm = 0f;
            _lastActiveDisplayRpm = 0f;
        }

        var testMask = TestTargetMask;
        bool muteMotionForTest = testBurstActive && (testMask & InlineTestTargetMask.Motion) == 0;
        bool muteButtKickerForTest = testBurstActive && (testMask & InlineTestTargetMask.ButtKicker) == 0;

        var tactileInput = new ButtKickerSynthesizerInput(
            Raw: raw,
            Active: active && !muteButtKickerForTest,
            IsEmergencyParked: _emergencyParked,
            IsRacing: isRacing,
            SmoothFade: muteButtKickerForTest ? 0f : smoothFade,
            BaseEngineLevel: muteButtKickerForTest ? 0f : baseEngineLevel,
            EngineRpmScale: muteButtKickerForTest ? 0f : engineRumbleScale,
            EngineRumbleSmooth: muteButtKickerForTest ? 0f : rumbleSmooth,
            BoostSustainSmooth: muteButtKickerForTest ? 0f : boostSustainSmooth,
            CombinedHitEnv: muteButtKickerForTest ? 0f : hitEnv,
            CombinedHitDirX: combinedHitDirX,
            DisplayRpm: muteButtKickerForTest ? 0f : displayRpm,
            DisplayRpmMax: displayRpmMax);

        var tactile = _tactileSynthesizer.Step(tactileInput, tuning, Config.Impact, Config.Tactile, dt);
        activeEffects |= tactile.ActiveEffects;
        if (muteMotionForTest)
        {
            pitchOut = 0f;
            rollOut = 0f;
            pitchRateOut = 0f;
            rollRateOut = 0f;
            yawRateOut = 0f;
            surgeOut = 0f;
            swayOut = 0f;
            heaveOut = 0f;
            activeEffects &= ~(
                ActiveOutputEffects.MotionEngineRumble |
                ActiveOutputEffects.MotionGunRecoil |
                ActiveOutputEffects.MotionMissileKick |
                ActiveOutputEffects.MotionBoostKick |
                ActiveOutputEffects.MotionBoostSustain |
                ActiveOutputEffects.MotionDriftSkidBuffet |
                ActiveOutputEffects.MotionHitImpact);
        }

        // Complete graceful StoppingToFlat once every motion axis (including Yaw, angular rates, micro-vibrations)
        // AND tactile/RPM channels have reached flat/silent 0.0 and settled.
        if (stoppingToFlat)
        {
            bool isFlat =
                _activeFade <= 0.0001f &&
                !tactile.IsDecayingToSilent &&
                displayRpm <= 10f &&
                MathF.Abs(pitchOut) < 0.05f &&
                MathF.Abs(rollOut) < 0.05f &&
                MathF.Abs(AngleMath.ShortestAngleDeltaDeg(yawOut, 0f)) < 0.25f &&
                MathF.Abs(pitchRateOut) <= 0.5f &&
                MathF.Abs(rollRateOut) <= 0.5f &&
                MathF.Abs(yawRateOut) <= 0.5f &&
                MathF.Abs(surgeOut) < 0.05f &&
                MathF.Abs(swayOut) < 0.05f &&
                MathF.Abs(heaveOut) < 0.05f;

            if (isFlat)
            {
                _flatSettleTimer += dt;
                if (_flatSettleTimer >= FlatSettleHoldSeconds)
                {
                    _activeTestBurst = InlineTestBurstKind.None;
                    _outputState = TelemetryOutputState.Standby;
                    Config.SimHub.OutputEnabled = false;
                }
            }
        }

        bool absPulse = tactile.AbsPulse;
        float suspFL = tactile.SuspVelFL;
        float suspFR = tactile.SuspVelFR;
        float suspRL = tactile.SuspVelRL;
        float suspRR = tactile.SuspVelRR;
        float simHubRpmOut = tactile.SimHubEngineRpm;

        bool racingGearShiftHapticsEnabled =
            active &&
            tuning.EnableBoostGearKick &&
            tuning.HapticsStrength > 0.005f &&
            tuning.WeaponShakerIntensity > 0.005f;
        string gearOut = isRacing
            ? (racingGearShiftHapticsEnabled
                ? (string.IsNullOrWhiteSpace(raw.Gear) ? "1" : raw.Gear)
                : "1")
            : (tuning.EnableBoostGearKick && tuning.BoostShakerIntensity > 0.01f && raw.BoostActive && active ? "2" : "1");

        float simHubGroundSpeedKmh = isRacing
            ? (active && tuning.EnableSpeedRoadRumble && tuning.RoadRumbleStrength > 0.005f && tuning.HapticsStrength > 0.005f
                ? raw.SpeedKmh
                : 0f)
            : 0f;

        string statusMsg = _emergencyParked
            ? (stoppingToFlat ? "SOFT E-STOP ACTIVE — Leveling Rig to Neutral..." : "SOFT E-STOP ACTIVE — Rig Parked at Neutral")
            : (stoppingToFlat
                ? "Parking platform smoothly to flat level..."
                : (isOutputGatedPaused ? outputGateStatus : raw.StatusMessage));

        bool stillDecayingSession =
            _activeFade > 0.0001f ||
            tactile.IsDecayingToSilent ||
            MathF.Abs(pitchOut) > 0.05f ||
            MathF.Abs(rollOut) > 0.05f ||
            MathF.Abs(surgeOut) > 0.05f ||
            MathF.Abs(swayOut) > 0.05f ||
            MathF.Abs(heaveOut) > 0.05f;

        var processedFrame = raw with
        {
            StatusMessage = statusMsg,
            OutputGateStatus = outputGateStatus,
            IsOutputGatedPaused = isOutputGatedPaused,
            IsSessionRunning = stoppingToFlat || raw.IsSessionRunning || stillDecayingSession,
            IsSessionPaused = !stoppingToFlat && (raw.IsSessionPaused || _emergencyParked || isOutputGatedPaused),
            YawDegrees = yawOut,
            PitchDegrees = pitchOut,
            RollDegrees = rollOut,
            YawRateDegPerSec = yawRateOut,
            PitchRateDegPerSec = pitchRateOut,
            RollRateDegPerSec = rollRateOut,
            LocalSurgeMs2 = surgeOut,
            LocalSwayMs2 = swayOut,
            LocalHeaveMs2 = heaveOut,
            EngineRpm = displayRpm,
            SimHubEngineRpm = simHubRpmOut,
            SimHubGroundSpeedKmh = simHubGroundSpeedKmh,
            Gear = gearOut,
            AbsPulse = absPulse,
            SuspVelFL = suspFL,
            SuspVelFR = suspFR,
            SuspVelRL = suspRL,
            SuspVelRR = suspRR,
            HitImpactIntensity = hitEnv,
            HitDirectionX = combinedHitDirX,
            IsMissileLaunching = _missileLaunchTimer > 0.01f,
            IsFlightRumbleActive = rumbleSmooth > 0.05f && engineRumbleScale > 0.01f,
            ActiveEffects = activeEffects,
            SafetyLimiterEngaged = safetyEngaged,
            IsEmergencyParked = _emergencyParked
        };

        if (activeEffects != ActiveOutputEffects.None)
            Interlocked.Or(ref _latchedOutputEffectsMask, unchecked((int)(uint)activeEffects));

        lock (_stateLock)
        {
            _latestProcessed = processedFrame;
        }

        RecordDiagnosticTrace(raw, processedFrame, LatestFfbCommand);
        return processedFrame;
    }

    private TelemetryFrame ApplyInlineTestBurstOverlay(TelemetryFrame raw, float dt, out InlineTestBurstKind activeKind)
    {
        float elapsed;
        float duration;
        bool alreadyTriggered;

        lock (_stateLock)
        {
            activeKind = _activeTestBurst;
            if (activeKind == InlineTestBurstKind.None)
                return raw;

            elapsed = _testBurstElapsedSec;
            duration = _testBurstDurationSec;
            alreadyTriggered = _testBurstActionTriggered;
            _testBurstElapsedSec += dt;

            if (_testBurstElapsedSec >= duration)
            {
                _activeTestBurst = InlineTestBurstKind.None;
                _testBurstDurationSec = 0f;
                _testBurstElapsedSec = 0f;
                _testBurstActionTriggered = false;
            }
        }

        float maxRpm = raw.EngineMaxRpm > 0f ? raw.EngineMaxRpm : 10000f;
        bool isRacing = raw.Genre.IsGroundVehicle();

        // Start every inline test preview from a strictly neutral, level, non-stale base frame (including 0 Throttle/Brake/RPM/Speed)
        // so clicking a test button while the game is unfocused or frozen NEVER lurches toward stale attitude or frozen full throttle!
        TelemetryFrame neutralBase = raw with
        {
            IsSessionRunning = true,
            IsSessionPaused = false,
            IsDataValid = true,
            PacketAgeSeconds = 0.0,
            DiscontinuityTriggered = false,
            PitchDegrees = 0f,
            RollDegrees = 0f,
            YawDegrees = _yawOutDeg,
            PitchRateDegPerSec = 0f,
            RollRateDegPerSec = 0f,
            YawRateDegPerSec = 0f,
            LocalSurgeMs2 = 0f,
            LocalSwayMs2 = 0f,
            LocalHeaveMs2 = 0f,
            Throttle = 0f,
            Brake = 0f,
            EngineRpm = 0f,
            SpeedKmh = 0f,
            CrashImpact = 0f,
            ShiftKickImpulse = 0f,
            HitImpactIntensity = 0f,
            OffRoadIntensity = 0f,
            SkidIntensity = 0f,
            WeaponsFiring = false,
            MissileFired = false,
            BoostActive = false,
            BoostLevel = 0f,
            DriftActive = false
        };

        switch (activeKind)
        {
            case InlineTestBurstKind.EngineSweep:
            {
                // Smooth 2.0s sine sweep 0% -> 100% -> 0% throttle & RPM
                float tNorm = System.Math.Clamp(elapsed / System.Math.Max(0.1f, duration), 0f, 1f);
                float level = MathF.Sin(tNorm * MathF.PI);
                return neutralBase with
                {
                    Throttle = level,
                    EngineRpm = level * maxRpm * 0.90f,
                    EngineMaxRpm = maxRpm,
                    SpeedKmh = level * 180f,
                    StatusMessage = "Test Preview — Engine RPM Sweep"
                };
            }

            case InlineTestBurstKind.GunBurst:
            {
                bool firing = elapsed < System.Math.Max(0.2f, duration - 0.30f);
                return neutralBase with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    WeaponsFiring = firing,
                    StatusMessage = "Test Preview — Primary Gun Recoil"
                };
            }

            case InlineTestBurstKind.MissileLaunch:
            {
                // If ramping in from unfocused pause (_activeFade < 0.7), wait ~0.09s for fast safe fade-in so ejection kick lands cleanly
                bool readyToFire = !alreadyTriggered && (_activeFade >= 0.70f || elapsed >= 0.09f);
                if (readyToFire)
                {
                    lock (_stateLock)
                    {
                        _testBurstActionTriggered = true;
                        _missileCooldownTimer = 0f;
                    }
                }
                return neutralBase with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    MissileFired = readyToFire,
                    StatusMessage = "Test Preview — Missile Launch"
                };
            }

            case InlineTestBurstKind.AfterburnerBurst:
            {
                // Brief pre-roll if starting from flat pause so Phase 1 Ignition Kick + Phase 2 Sustain both land cleanly
                bool preRollDone = alreadyTriggered || _activeFade >= 0.70f || elapsed >= 0.09f;
                if (preRollDone && !alreadyTriggered)
                {
                    lock (_stateLock)
                    {
                        _testBurstActionTriggered = true;
                        _prevBoostActive = false;
                    }
                }
                bool boostOn = preRollDone && elapsed < System.Math.Max(0.4f, duration - 0.30f);
                return neutralBase with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    BoostActive = boostOn,
                    BoostLevel = boostOn ? 1.0f : 0f,
                    StatusMessage = "Test Preview — Afterburner Kick & Sustain"
                };
            }

            case InlineTestBurstKind.DriftSkidBurst:
            {
                bool buffetOn = elapsed < System.Math.Max(0.3f, duration - 0.30f);
                return neutralBase with
                {
                    DriftActive = buffetOn,
                    SkidIntensity = isRacing && buffetOn ? 0.85f : 0f,
                    OffRoadIntensity = buffetOn ? (isRacing ? 0.25f : 0.45f) : 0f,
                    SpeedKmh = buffetOn ? 180f : 0f,
                    StatusMessage = "Test Preview — Drift / Skid Buffet"
                };
            }

            case InlineTestBurstKind.HitImpact:
            {
                return neutralBase with
                {
                    StatusMessage = "Test Preview — Incoming Hit Impact"
                };
            }

            default:
                return raw;
        }
    }

    private static string FormatTestBurstLabel(InlineTestBurstKind kind) => kind switch
    {
        InlineTestBurstKind.EngineSweep => "Engine Sweep",
        InlineTestBurstKind.GunBurst => "Gun Burst",
        InlineTestBurstKind.MissileLaunch => "Missile Launch",
        InlineTestBurstKind.AfterburnerBurst => "Afterburner",
        InlineTestBurstKind.DriftSkidBurst => "Drift / Skid",
        InlineTestBurstKind.HitImpact => "Hit Impact",
        _ => "Test"
    };

    private unsafe void RecordDiagnosticTrace(TelemetryFrame raw, TelemetryFrame processed, StickFfbCommand ffb)
    {
        var pkt = SimHubTelemetryPacket.FromFrame(processed, Config.SimHub, 0UL, 0UL, 0UL, 0.0, 0u);
        string pktGear = SimHubTelemetryPacket.ReadUtf8Z(pkt.Gear, 8);

        var entry = new DiagnosticTraceEntry
        {
            TimestampUtc = processed.TimestampUtc,
            OutputGateStatus = processed.OutputGateStatus,
            IsOutputGatedPaused = processed.IsOutputGatedPaused,
            SourceMode = processed.SourceMode,
            Genre = processed.Genre,

            RawThrottle = raw.Throttle,
            RawPitchDeg = raw.PitchDegrees,
            RawRollDeg = raw.RollDegrees,
            RawYawRateDegPerSec = raw.YawRateDegPerSec,
            RawBoostActive = raw.BoostActive,
            RawDriftActive = raw.DriftActive,
            RawWeaponsFiring = raw.WeaponsFiring,
            RawMissileFired = raw.MissileFired,
            RawEngineRpm = raw.EngineRpm,

            PitchDeg = processed.PitchDegrees,
            RollDeg = processed.RollDegrees,
            YawDeg = processed.YawDegrees,
            SurgeG = processed.SurgeG,
            SwayG = processed.SwayG,
            HeaveG = processed.HeaveG,
            SafetyLimiterEngaged = processed.SafetyLimiterEngaged,

            SuspVelFL = processed.SuspVelFL,
            SuspVelFR = processed.SuspVelFR,
            SuspVelRL = processed.SuspVelRL,
            SuspVelRR = processed.SuspVelRR,
            AbsPulse = processed.AbsPulse,
            EngineRpm = processed.EngineRpm,

            StickFfbForceX = ffb.ConstantForceX,
            StickFfbForceY = ffb.ConstantForceY,
            StickFfbWeaponVibMag = ffb.WeaponVibMagnitude,
            StickFfbWeaponVibFreqHz = ffb.WeaponVibFreqHz,
            StickFfbEngineVibMag = ffb.EngineVibMagnitude,
            StickFfbEngineVibFreqHz = ffb.EngineVibFreqHz,
            StickFfbActive = ffb.IsActive,
            StickFfbCueSummary = ffb.ActiveCueSummary ?? "IDLE",
            StickFfbActiveEffects = ffb.ActiveEffects.ToString(),

            ActiveEffects = processed.ActiveEffects.ToString(),

            PacketEngineRpm = pkt.EngineRpm,
            PacketGroundSpeedKmh = pkt.GroundSpeedKmh,
            PacketSuspVelFL = pkt.SuspensionVelocityFrontLeftMps,
            PacketSuspVelFR = pkt.SuspensionVelocityFrontRightMps,
            PacketSuspVelRL = pkt.SuspensionVelocityRearLeftMps,
            PacketSuspVelRR = pkt.SuspensionVelocityRearRightMps,
            PacketAbsActive = pkt.AbsActive,
            PacketGear = pktGear,
            PacketIsSessionRunning = pkt.IsSessionRunning,
            PacketIsSessionPaused = pkt.IsSessionPaused
        };

        lock (_traceLock)
        {
            _traceRing[_traceHead] = entry;
            _traceHead = (_traceHead + 1) % DiagnosticTraceCapacity;
            if (_traceCount < DiagnosticTraceCapacity)
                _traceCount++;
        }
    }

    private void UpdateLatestTraceStickFfb(StickFfbCommand ffb)
    {
        lock (_traceLock)
        {
            if (_traceCount <= 0)
                return;

            int lastIdx = (_traceHead - 1 + DiagnosticTraceCapacity) % DiagnosticTraceCapacity;
            _traceRing[lastIdx] = _traceRing[lastIdx] with
            {
                StickFfbForceX = ffb.ConstantForceX,
                StickFfbForceY = ffb.ConstantForceY,
                StickFfbWeaponVibMag = ffb.WeaponVibMagnitude,
                StickFfbWeaponVibFreqHz = ffb.WeaponVibFreqHz,
                StickFfbEngineVibMag = ffb.EngineVibMagnitude,
                StickFfbEngineVibFreqHz = ffb.EngineVibFreqHz,
                StickFfbActive = ffb.IsActive,
                StickFfbCueSummary = ffb.ActiveCueSummary ?? "IDLE",
                StickFfbActiveEffects = ffb.ActiveEffects.ToString()
            };
        }
    }

    /// <summary>
    /// Returns a chronological snapshot of up to 1,000 recent frames (10 seconds at 100 Hz).
    /// </summary>
    public DiagnosticTraceEntry[] GetDiagnosticTraceSnapshot()
    {
        lock (_traceLock)
        {
            var result = new DiagnosticTraceEntry[_traceCount];
            int start = (_traceHead - _traceCount + DiagnosticTraceCapacity) % DiagnosticTraceCapacity;
            for (int i = 0; i < _traceCount; i++)
            {
                result[i] = _traceRing[(start + i) % DiagnosticTraceCapacity];
            }
            return result;
        }
    }

    /// <summary>
    /// Exports the 10-second diagnostic trace ring buffer to timestamped .json and .csv files
    /// inside <paramref name="outputDirectory"/> and returns the generated .json file path.
    /// </summary>
    public string ExportDiagnosticTrace(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Output directory cannot be null or empty.", nameof(outputDirectory));

        Directory.CreateDirectory(outputDirectory);
        DiagnosticTraceEntry[] frames = GetDiagnosticTraceSnapshot();

        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        string basePath = Path.Combine(outputDirectory, $"motion_forge_trace_{stamp}");
        string jsonPath = basePath + ".json";
        string csvPath = basePath + ".csv";

        var payload = new
        {
            ExportedAtUtc = DateTime.UtcNow,
            Config.ActiveGameId,
            ActiveSource = Config.ActiveSource.ToString(),
            OutputGateMode = Config.Tuning.OutputGateMode.ToString(),
            ButtKickerLayout = Config.Tuning.ButtKickerLayout.ToString(),
            FrameCount = frames.Length,
            Frames = frames
        };

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, TraceJsonOptions), Encoding.UTF8);

        var csv = new StringBuilder(frames.Length * 220 + 512);
        csv.AppendLine(
            "TimestampUtc,OutputGateStatus,IsOutputGatedPaused,SourceMode,Genre," +
            "RawThrottle,RawPitchDeg,RawRollDeg,RawYawRateDegPerSec,RawBoostActive,RawDriftActive,RawWeaponsFiring,RawMissileFired,RawEngineRpm," +
            "PitchDeg,RollDeg,YawDeg,SurgeG,SwayG,HeaveG,SafetyLimiterEngaged," +
            "SuspVelFL,SuspVelFR,SuspVelRL,SuspVelRR,AbsPulse,EngineRpm," +
            "StickFfbForceX,StickFfbForceY,StickFfbWeaponVibMag,StickFfbWeaponVibFreqHz,StickFfbEngineVibMag,StickFfbEngineVibFreqHz,StickFfbActive,StickFfbCueSummary,StickFfbActiveEffects," +
            "ActiveEffects," +
            "PacketEngineRpm,PacketGroundSpeedKmh,PacketSuspVelFL,PacketSuspVelFR,PacketSuspVelRL,PacketSuspVelRR,PacketAbsActive,PacketGear,PacketIsSessionRunning,PacketIsSessionPaused");

        var inv = CultureInfo.InvariantCulture;
        foreach (var f in frames)
        {
            csv.Append(f.TimestampUtc.ToString("O", inv)).Append(',');
            csv.Append(EscapeCsv(f.OutputGateStatus)).Append(',');
            csv.Append(f.IsOutputGatedPaused).Append(',');
            csv.Append(f.SourceMode).Append(',');
            csv.Append(f.Genre).Append(',');

            csv.Append(f.RawThrottle.ToString("F4", inv)).Append(',');
            csv.Append(f.RawPitchDeg.ToString("F3", inv)).Append(',');
            csv.Append(f.RawRollDeg.ToString("F3", inv)).Append(',');
            csv.Append(f.RawYawRateDegPerSec.ToString("F3", inv)).Append(',');
            csv.Append(f.RawBoostActive).Append(',');
            csv.Append(f.RawDriftActive).Append(',');
            csv.Append(f.RawWeaponsFiring).Append(',');
            csv.Append(f.RawMissileFired).Append(',');
            csv.Append(f.RawEngineRpm.ToString("F1", inv)).Append(',');

            csv.Append(f.PitchDeg.ToString("F3", inv)).Append(',');
            csv.Append(f.RollDeg.ToString("F3", inv)).Append(',');
            csv.Append(f.YawDeg.ToString("F3", inv)).Append(',');
            csv.Append(f.SurgeG.ToString("F4", inv)).Append(',');
            csv.Append(f.SwayG.ToString("F4", inv)).Append(',');
            csv.Append(f.HeaveG.ToString("F4", inv)).Append(',');
            csv.Append(f.SafetyLimiterEngaged).Append(',');

            csv.Append(f.SuspVelFL.ToString("F4", inv)).Append(',');
            csv.Append(f.SuspVelFR.ToString("F4", inv)).Append(',');
            csv.Append(f.SuspVelRL.ToString("F4", inv)).Append(',');
            csv.Append(f.SuspVelRR.ToString("F4", inv)).Append(',');
            csv.Append(f.AbsPulse).Append(',');
            csv.Append(f.EngineRpm.ToString("F1", inv)).Append(',');

            csv.Append(f.StickFfbForceX.ToString("F4", inv)).Append(',');
            csv.Append(f.StickFfbForceY.ToString("F4", inv)).Append(',');
            csv.Append(f.StickFfbWeaponVibMag.ToString("F4", inv)).Append(',');
            csv.Append(f.StickFfbWeaponVibFreqHz.ToString("F2", inv)).Append(',');
            csv.Append(f.StickFfbEngineVibMag.ToString("F4", inv)).Append(',');
            csv.Append(f.StickFfbEngineVibFreqHz.ToString("F2", inv)).Append(',');
            csv.Append(f.StickFfbActive).Append(',');
            csv.Append(EscapeCsv(f.StickFfbCueSummary)).Append(',');
            csv.Append(EscapeCsv(f.StickFfbActiveEffects)).Append(',');

            csv.Append(EscapeCsv(f.ActiveEffects)).Append(',');

            csv.Append(f.PacketEngineRpm.ToString("F1", inv)).Append(',');
            csv.Append(f.PacketGroundSpeedKmh.ToString("F2", inv)).Append(',');
            csv.Append(f.PacketSuspVelFL.ToString("F4", inv)).Append(',');
            csv.Append(f.PacketSuspVelFR.ToString("F4", inv)).Append(',');
            csv.Append(f.PacketSuspVelRL.ToString("F4", inv)).Append(',');
            csv.Append(f.PacketSuspVelRR.ToString("F4", inv)).Append(',');
            csv.Append(f.PacketAbsActive).Append(',');
            csv.Append(EscapeCsv(f.PacketGear)).Append(',');
            csv.Append(f.PacketIsSessionRunning).Append(',');
            csv.Append(f.PacketIsSessionPaused).AppendLine();
        }

        File.WriteAllText(csvPath, csv.ToString(), Encoding.UTF8);
        return jsonPath;
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private void RunLoop(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double lastTicks = sw.Elapsed.TotalSeconds;

        while (!ct.IsCancellationRequested)
        {
            // HIGH-3 fix: modifier-agnostic 100 Hz hardware F12 E-Stop monitor (works during Shift+F12 & fullscreen overlays!)
            PollHardwareEmergencyStop();
            // Per-game Manual In-Game Motion Toggle hotkey monitor (100 Hz rising edge + 250 ms debounce; E-Stop strictly wins)
            PollMotionToggleHotkey();

            int targetHz = System.Math.Clamp(Config.SimHub.TargetHz, 60, 200);
            double frameInterval = 1.0 / targetHz;

            double now = sw.Elapsed.TotalSeconds;
            float dt = (float)System.Math.Clamp(now - lastTicks, 0.001, 0.1);
            lastTicks = now;

            ITelemetrySource? source;
            lock (_stateLock)
            {
                _sources.TryGetValue(_activeMode, out source);
            }

            TelemetryFrame raw = source != null
                ? source.Sample(dt)
                : new TelemetryFrame { SourceMode = TelemetrySourceMode.Idle, StatusMessage = "No active source" };

            TelemetryOutputState stateBefore = _outputState;
            TelemetryFrame processed = ProcessFrame(raw, dt);
            TelemetryFrame effectiveRaw;
            bool inlineTestActive;
            lock (_stateLock)
            {
                effectiveRaw = _lastEffectiveRaw;
                inlineTestActive = _activeTestBurst != InlineTestBurstKind.None && _testBurstElapsedSec < _testBurstDurationSec;
            }

            // Serialize FFB synthesis + dispatch under _ffbLock so TriggerEmergencyPark() can NEVER race an in-flight ApplyCommand!
            // CRITICAL LOCK ORDER: Never acquire _stateLock while holding _ffbLock (TriggerEmergencyPark / ClearEmergencyPark lock _stateLock -> _ffbLock).
            StickFfbCommand ffbCmd;
            lock (_ffbLock)
            {
                if (_stickFfbService != null)
                {
                    _stickFfbService.SetRacingMode(effectiveRaw.Genre.IsGroundVehicle());
                    int gen = _stickFfbService.ConnectGeneration;
                    if (gen != _lastStickConnectGen)
                    {
                        _lastStickConnectGen = gen;
                        _stickFfbSynthesizer.ResetSoftEnableFade();
                    }
                }

                bool motionEnabled = _outputState == TelemetryOutputState.Transmitting && !_emergencyParked;
                bool muteFfbForTest = inlineTestActive && (TestTargetMask & InlineTestTargetMask.Ffb) == 0;
                ffbCmd = muteFfbForTest
                    ? StickFfbCommand.Zero
                    : _stickFfbSynthesizer.Synthesize(
                        effectiveRaw,
                        processed,
                        Config.StickFfb,
                        _emergencyParked,
                        dt,
                        Config.Impact.StickFfbHitStrength,
                        motionEnabled);

                DispatchStickFfbOutput(ffbCmd, motionEnabled && !muteFfbForTest, processed.IsOutputGatedPaused);
            }

            UpdateLatestTraceStickFfb(ffbCmd);

            // Transmit during Transmitting AND StoppingToFlat (force-sending the final flat/paused transition frame!)
            if (stateBefore != TelemetryOutputState.Standby)
            {
                bool isFinalFlatTransition = _outputState == TelemetryOutputState.Standby;
                _udpSender.Send(
                    isFinalFlatTransition ? processed with { IsSessionPaused = true } : processed,
                    Config.SimHub,
                    forceSend: isFinalFlatTransition);
            }

            lock (_stateLock)
            {
                _latestRaw = raw;
                _latestProcessed = processed;
                _latestFfbCommand = ffbCmd;
                _history[_historyHead] = processed;
                _historyHead = (_historyHead + 1) % HistoryCapacity;
                if (_historyCount < HistoryCapacity)
                    _historyCount++;
            }

            double elapsed = sw.Elapsed.TotalSeconds - now;
            double remaining = frameInterval - elapsed;
            if (remaining > 0.002)
            {
                Thread.Sleep((int)((remaining - 0.001) * 1000.0));
            }
            while (!ct.IsCancellationRequested && (sw.Elapsed.TotalSeconds - now) < frameInterval)
            {
                Thread.SpinWait(50);
            }
        }
    }

    /// <summary>
    /// Transition-guarded DirectInput FFB output dispatcher (public for deterministic testing):
    /// - Serialized with TriggerEmergencyPark() via _ffbLock so E-STOP can never be overwritten by an in-flight command.
    /// - Calls ApplyCommand whenever forces are actively playing (including smooth release fade &amp; UI test bursts).
    /// - Calls PauseEffects() ONCE when output-gated paused and release fade finishes (keeps AB9 acquired for 0 ms resume).
    /// - Calls StopAll() ONCE when entering Standby/E-Stop/Disabled (releases exclusive DI handle without 100 Hz thrashing).
    /// </summary>
    public void DispatchStickFfbOutput(StickFfbCommand ffbCmd, bool motionEnabled, bool isOutputGatedPaused)
    {
        if (_stickFfbService == null)
            return;

        lock (_ffbLock)
        {
            if (_emergencyParked)
            {
                if (!_stickFfbStoppedForStandby)
                {
                    _stickFfbService.StopAll();
                    _stickFfbStoppedForStandby = true;
                    _stickFfbPausedForGate = false;
                }
                return;
            }

            if ((!motionEnabled || !Config.StickFfb.Enabled) && !ffbCmd.IsActive)
            {
                if (!_stickFfbStoppedForStandby)
                {
                    _stickFfbService.StopAll();
                    _stickFfbStoppedForStandby = true;
                    _stickFfbPausedForGate = false;
                }
                return;
            }

            if (isOutputGatedPaused && !ffbCmd.IsActive)
            {
                if (!_stickFfbPausedForGate)
                {
                    _stickFfbService.PauseEffects();
                    _stickFfbPausedForGate = true;
                    _stickFfbStoppedForStandby = false;
                }
                return;
            }

            _stickFfbStoppedForStandby = false;
            _stickFfbPausedForGate = false;
            _stickFfbService.ApplyCommand(ffbCmd, Config.StickFfb);
        }
    }

    private void ResetFiltersToZeroInternal()
    {
        _pitchLp.Reset(0f);
        _rollLp.Reset(0f);
        _yawRateLp.Reset(0f);
        _pitchRateLp.Reset(0f);
        _rollRateLp.Reset(0f);
        _surgeLp.Reset(0f);
        _swayLp.Reset(0f);
        _heaveLp.Reset(0f);
        _pitchWashout.Reset();
        _rollWashout.Reset();
        _pitchSlew.Reset(0f);
        _rollSlew.Reset(0f);
        _pitchRateSlew.Reset(0f);
        _rollRateSlew.Reset(0f);
        _yawRateSlew.Reset(0f);
        _surgeSlew.Reset(0f);
        _swaySlew.Reset(0f);
        _heaveSlew.Reset(0f);
        _vibHeaveSlew.Reset(0f);
        _vibSwaySlew.Reset(0f);
        _yawOutDeg = 0f;
        _prevBoostActive = false;
        _boostKickTimer = 0f;
        _boostElapsedSec = 0f;
        _boostSustainFade = 0f;
        _missileLaunchTimer = 0f;
        _missileCooldownTimer = 0f;
        _activeFade = 0f;
        _isSoftStartTargetActive = false;
        _flatSettleTimer = 0f;
        _ambientRumbleFade = 0f;
        _idleStandbyTimer = 0f;
        _throttleDynamicMod = 0f;
        _hasPrevThrottleForRumble = false;
        _lastActiveDisplayRpm = 0f;
        _tactileSynthesizer.Reset();
        _universalSafetyGuard.Reset();
    }

    private void ResetDynamicFiltersKeepingSlewInternal()
    {
        _pitchWashout.Reset();
        _rollWashout.Reset();
        _prevBoostActive = false;
        _boostKickTimer = 0f;
        _boostElapsedSec = 0f;
        _boostSustainFade = 0f;
        _missileLaunchTimer = 0f;
        _universalSafetyGuard.ResetAttitudeBaseline();
    }

    public void Dispose()
    {
        Stop();
        _stickFfbService?.StopAll();
        _stickFfbService?.Dispose();
        foreach (var src in _sources.Values)
            src.Dispose();
        _udpSender.Dispose();
    }
}
