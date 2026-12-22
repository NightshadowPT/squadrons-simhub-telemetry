using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SquadronsTelemetry.Core.Impact;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Output;
using SquadronsTelemetry.Core.Protocol;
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
/// High-frequency (60-120 Hz) telemetry orchestrator with a 6-layer motion rig safety pipeline:
///   1) Watchdog &amp; teleport/discontinuity rejection
///   2) Space-flight roll folding (eliminates +/-180 deg barrel-roll snaps) + angle washout
///   3) Low-pass EMA smoothing
///   4) Asymptotic soft-knee tanh clamping (angles, angular rates, linear G-forces)
///   5) Hard per-axis slew-rate limiters (deg/s and G/s) preventing violent kicks
///   6) Safe Standby (held strictly flat), Soft-Start ramp-in, Graceful Park-to-Flat on Stop, &amp; Soft E-STOP
/// </summary>
public sealed class TelemetryEngine : IDisposable
{
    public const int HistoryCapacity = 300;
    public const int DiagnosticTraceCapacity = 1000;
    private const float GravityMs2 = 9.80665f;
    private const float FlatSettleHoldSeconds = 0.35f;
    private const float ButtKickerKnee = 2.20f;
    private const float ButtKickerCeiling = 2.80f;

    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly Dictionary<TelemetrySourceMode, ITelemetrySource> _sources = new();
    private readonly SimHubUdpSender _udpSender = new();
    private readonly object _stateLock = new();
    private readonly object _traceLock = new();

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

    // Layer 5: Hard slew-rate limiters on every motion axis
    private readonly SlewRateLimiter _pitchSlew = new();
    private readonly SlewRateLimiter _rollSlew = new();
    private readonly SlewRateLimiter _pitchRateSlew = new();
    private readonly SlewRateLimiter _rollRateSlew = new();
    private readonly SlewRateLimiter _yawRateSlew = new();
    private readonly SlewRateLimiter _surgeSlew = new();
    private readonly SlewRateLimiter _swaySlew = new();
    private readonly SlewRateLimiter _heaveSlew = new();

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

    private float _weaponPulseTimer;
    private float _hapticClock;
    private bool _weaponSideToggle;
    private bool _prevBoostActive;
    private float _boostKickTimer;
    private float _boostElapsedSec;
    private float _boostSustainFade;
    private float _boostVibPhase;
    private float _activeFade;
    private float _flatSettleTimer;
    private float _ambientRumbleFade;
    private float _recentActivityTimer;
    private float _idleStandbyTimer;
    private float _singleSeatDuckAmount;
    private float _prevThrottle;
    private float _prevThrottleForRumble;
    private bool _hasPrevThrottleForRumble;
    private float _throttleDynamicMod;
    private float _turbinePhasePrimary;
    private float _turbinePhaseHarmonic;
    private float _turbinePhaseLateral;
    private float _bkEnginePhase;
    private float _roadPhase;
    private float _missileLaunchTimer;
    private float _missileCooldownTimer;

    // Inline per-effect test burst state (plays short safe previews through real Motion + ButtKicker + StickFfb pipeline)
    private InlineTestBurstKind _activeTestBurst = InlineTestBurstKind.None;
    private float _testBurstDurationSec;
    private float _testBurstElapsedSec;
    private bool _testBurstActionTriggered;

    private readonly Func<bool> _isGameFocused;
    private readonly IStickFfbService? _stickFfbService;
    private readonly StickFfbSynthesizer _stickFfbSynthesizer = new();
    private readonly HybridImpactDetector _impactDetector = new();
    private StickFfbCommand _latestFfbCommand = StickFfbCommand.Zero;
    private ImpactTelemetryState _latestImpactState;
    private volatile bool _emergencyParked;
    private volatile bool _pauseSyncActive;
    private volatile TelemetryOutputState _outputState;
    private long _safetyInterventionCount;

    public TelemetryEngine(AppConfig config, Func<bool>? isGameFocused = null, IStickFfbService? stickFfbService = null)
    {
        Config = config;
        _isGameFocused = isGameFocused ?? (() => true);
        _stickFfbService = stickFfbService;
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
    public TelemetryOutputState OutputState => _outputState;
    public long SafetyInterventionCount => Interlocked.Read(ref _safetyInterventionCount);
    public StickFfbCommand LatestFfbCommand { get { lock (_stateLock) return _latestFfbCommand; } }
    public HybridImpactDetector ImpactDetector => _impactDetector;
    public ImpactTelemetryState LatestImpactState { get { lock (_stateLock) return _latestImpactState; } }
    public InlineTestBurstKind ActiveTestBurst { get { lock (_stateLock) return _activeTestBurst; } }
    public bool IsInlineTestActive { get { lock (_stateLock) return _activeTestBurst != InlineTestBurstKind.None && _testBurstElapsedSec < _testBurstDurationSec; } }
    public int DiagnosticTraceCount { get { lock (_traceLock) return _traceCount; } }

    // Existing direct Stick FFB test helpers (work even in Safe Standby)
    public void TriggerTestStickGunBurst() => _stickFfbSynthesizer.TriggerTestGunBurst();
    public void TriggerTestStickMissileKick() => _stickFfbSynthesizer.TriggerTestMissileLaunch();

    // Inline Per-Effect Test Bursts (play 1.2-2.0s previews through real Motion + ButtKicker + StickFfb pipeline, bypassing focus gate)
    public void TriggerTestEngineSweep() => StartInlineTestBurst(InlineTestBurstKind.EngineSweep, 2.0f);

    public void TriggerTestGunBurst()
    {
        if (_outputState == TelemetryOutputState.Standby)
            _stickFfbSynthesizer.TriggerTestGunBurst();
        StartInlineTestBurst(InlineTestBurstKind.GunBurst, 1.5f);
    }

    public void TriggerTestMissileLaunch()
    {
        if (_outputState == TelemetryOutputState.Standby)
            _stickFfbSynthesizer.TriggerTestMissileLaunch();
        StartInlineTestBurst(InlineTestBurstKind.MissileLaunch, 1.4f);
    }

    public void TriggerTestAfterburnerBurst() => StartInlineTestBurst(InlineTestBurstKind.AfterburnerBurst, 1.8f);

    public void TriggerTestDriftSkidBurst() => StartInlineTestBurst(InlineTestBurstKind.DriftSkidBurst, 1.6f);

    public void TriggerTestHitImpact()
    {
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
        if (_emergencyParked)
            return;

        lock (_stateLock)
        {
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
    /// </summary>
    public void EngageOutput()
    {
        lock (_stateLock)
        {
            if (_sources.TryGetValue(_activeMode, out var src) && src is SimulatorTelemetrySource sim)
                sim.ResetToFlat();

            if (_outputState == TelemetryOutputState.Standby)
            {
                // Platform is parked in standby — reset all filters & slew limiters to dead-flat 0.0
                ResetFiltersToZeroInternal();
                _udpSender.StartNewSession();
            }

            _emergencyParked = false;
            _flatSettleTimer = 0f;
            _idleStandbyTimer = 0f;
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
            _outputState = TelemetryOutputState.StoppingToFlat;
            _flatSettleTimer = 0f;
            // Keep OutputEnabled = true while StoppingToFlat so SimHub receives the smooth return-to-flat packets!
            Config.SimHub.OutputEnabled = true;
        }
    }

    public void TriggerEmergencyPark()
    {
        _emergencyParked = true;
        CancelTestBurst();
        _stickFfbSynthesizer.Reset();
        _impactDetector.Reset();
        _stickFfbService?.StopAll();
        _udpSender.SignalDiscontinuity();
    }

    public void ClearEmergencyPark()
    {
        lock (_stateLock)
        {
            _emergencyParked = false;
            _activeFade = 0f;
            _idleStandbyTimer = 0f;
            if (_sources.TryGetValue(_activeMode, out var src) && src is SimulatorTelemetrySource sim)
                sim.ResetToFlat();
            _udpSender.SignalDiscontinuity();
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

    public void Stop()
    {
        if (_cts == null)
            return;

        // If transmitting on app close, gently park platform to flat before terminating
        if (_outputState == TelemetryOutputState.Transmitting)
        {
            BeginStopToFlat();
            var deadline = DateTime.UtcNow.AddMilliseconds(1300);
            while (_outputState != TelemetryOutputState.Standby && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }

        _cts.Cancel();
        _workerThread?.Join(1000);
        _cts.Dispose();
        _cts = null;
        _workerThread = null;

        lock (_stateLock)
        {
            if (_sources.TryGetValue(_activeMode, out var src))
                src.Stop();
        }
    }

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
        dt = System.Math.Clamp(dt, 0.001f, 0.25f);
        bool safetyEngaged = false;
        bool gameFocused = _isGameFocused();

        // While in Safe Standby, hold all internal filters & outputs cleanly flat at 0.0
        // so engaging telemetry NEVER inherits a stale tilted state!
        if (_outputState == TelemetryOutputState.Standby)
        {
            ImpactTelemetryState standbyImpact = _impactDetector.Step(raw, Config.Impact, gameFocused, _emergencyParked, dt);
            lock (_stateLock)
            {
                _latestImpactState = standbyImpact;
                _lastEffectiveRaw = raw;
            }
            ResetFiltersToZeroInternal();
            var standbyFrame = raw with
            {
                StatusMessage = $"Safe Standby (Flat) — {raw.StatusMessage}",
                OutputGateStatus = "Standby (Flat)",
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
                IsEmergencyParked = false
            };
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

        // Always step Hybrid Impact Detector (Audio + Screen) so live meters & MOZA AB9 test hits stay responsive
        ImpactTelemetryState impactState = _impactDetector.Step(raw, Config.Impact, gameFocused || testBurstActive, _emergencyParked, dt);
        lock (_stateLock)
        {
            _latestImpactState = impactState;
            _lastEffectiveRaw = raw;
        }

        // Layer 1: Watchdog check for non-finite inputs or E-STOP
        bool finiteInputs =
            float.IsFinite(raw.PitchDegrees) &&
            float.IsFinite(raw.RollDegrees) &&
            float.IsFinite(raw.YawDegrees) &&
            float.IsFinite(raw.LocalSurgeMs2) &&
            float.IsFinite(raw.LocalSwayMs2) &&
            float.IsFinite(raw.LocalHeaveMs2);

        if (!finiteInputs)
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
                             _idleStandbyTimer >= System.Math.Clamp(tuning.IdleStandbySeconds, 1f, 300f))
                    {
                        isOutputGatedPaused = true;
                        outputGateStatus = "Paused — Pilot Idle Standby";
                    }
                    else
                    {
                        outputGateStatus = "Active — Playing";
                    }
                    break;

                default: // AlwaysWhenStarted
                    outputGateStatus = (raw.IsSessionRunning && raw.IsDataValid && !raw.IsSessionPaused)
                        ? "Active (Always On)"
                        : "Waiting for Source";
                    break;
            }
        }

        bool active = !stoppingToFlat && !_emergencyParked && !isOutputGatedPaused && finiteInputs && raw.IsSessionRunning && raw.IsDataValid && !raw.IsSessionPaused;

        // Layer 6: Soft-start ramp-in / gentle park-to-flat ramp-out
        float softStartDur = System.Math.Clamp(tuning.SoftStartSeconds, 0.1f, 5.0f);
        if (testBurstActive)
            softStartDur = System.Math.Min(softStartDur, 0.12f); // Crisp safe preview ramp (still bounded by slew limiters)
        float fadeTarget = active ? 1f : 0f;
        float rampRate = active ? (1.0f / softStartDur) : (1.0f / 0.85f);
        _activeFade += System.Math.Clamp(fadeTarget - _activeFade, -rampRate * dt, rampRate * dt);
        _activeFade = System.Math.Clamp(_activeFade, 0f, 1f);

        float smoothFade = _activeFade * _activeFade * (3f - 2f * _activeFade);

        if (raw.DiscontinuityTriggered || !finiteInputs)
        {
            _surgeLp.Reset(0f);
            _swayLp.Reset(0f);
            _heaveLp.Reset(0f);
            safetyEngaged = true;
        }

        float cutoff = System.Math.Clamp(tuning.SmoothingHz, 1.0f, 50.0f);
        float gain = System.Math.Clamp(tuning.MasterGain, 0f, 2.0f) * smoothFade;

        // Layer 2: Space-flight roll folding (eliminates +/-180 deg wrap snaps during 360° barrel rolls).
        // Bypassed automatically in Direct Stick Cueing where angles are already bounded linearly to stick deflection!
        float maxPitchDeg = System.Math.Clamp(tuning.MaxPitchAngleDeg, 5f, 60f);
        float maxRollDeg = System.Math.Clamp(tuning.MaxRollAngleDeg, 5f, 60f);
        bool applyRollFold = tuning.UseSpaceRollFolding && !raw.DirectStickAngles;

        float rawPitch = finiteInputs ? raw.PitchDegrees : 0f;
        float rawRoll = finiteInputs
            ? (applyRollFold
                ? MathF.Sin(raw.RollDegrees * AngleMath.DegToRad) * maxRollDeg
                : raw.RollDegrees)
            : 0f;

        // Layer 3: Low-pass EMA smoothing
        float pitchSmoothed = _pitchLp.Update(rawPitch, dt, cutoff);
        float rollSmoothed = _rollLp.Update(rawRoll, dt, cutoff);

        if (tuning.AngleWashoutHz > 0.001f)
        {
            pitchSmoothed = _pitchWashout.Update(pitchSmoothed, dt, tuning.AngleWashoutHz);
            rollSmoothed = _rollWashout.Update(rollSmoothed, dt, tuning.AngleWashoutHz);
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

        // Alias-free ButtKicker Engine RPM modulation phase (12.5..17.5 Hz — well below SimHub's 30 Hz Nyquist at 60 Hz polling!)
        float bkEngineFreqHz = 12.5f + 5.0f * baseEngineLevel;
        _bkEnginePhase = (_bkEnginePhase + TwoPi * bkEngineFreqHz * dt) % TwoPi;

        bool weaponFirePulse = false;
        float weaponShakerEnv = 0f;
        if (!isRacing && raw.WeaponsFiring && active)
        {
            _weaponPulseTimer += dt;
            if (_weaponPulseTimer >= 0.11f)
            {
                _weaponPulseTimer = 0f;
                _weaponSideToggle = !_weaponSideToggle;
            }
            if (_weaponPulseTimer < 0.038f)
                weaponFirePulse = true;

            // Smooth 60 ms percussive cannon thump (10 ms sine attack + 50 ms cosine^2 decay, 50 ms gap between shots)
            // — prevents infinite-slope square-step clipping distortion in SimHub ShakeIt!
            float tPulse = _weaponPulseTimer + dt * 0.5f;
            if (tPulse < 0.060f)
            {
                weaponShakerEnv = tPulse < 0.010f
                    ? MathF.Sin((tPulse / 0.010f) * (MathF.PI * 0.5f))
                    : MathF.Pow(MathF.Cos(((tPulse - 0.010f) / 0.050f) * (MathF.PI * 0.5f)), 2f);
            }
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
        // 7.4 Hz physical actuator sweet spot (gives crisp ~1.3 mm continuous rumble instead of vanishing above 10 Hz!)
        _boostVibPhase = (_boostVibPhase + TwoPi * 7.4f * dt) % TwoPi;

        // Fire 2 — Distinct Missile Launch (raw 0..1 envelope shared; Motion Rig & ButtKicker intensities 100% independent!)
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

        float missileStr = System.Math.Clamp(tuning.MissileLaunchStrength, 0f, 2f);
        float missileSurgeMs2 = 0f;
        float missileHeaveMs2 = 0f;
        float missileHaptic = 0f;
        bool missileInitialThump = false;
        if (!isRacing && _missileLaunchTimer > 0.001f && active)
        {
            float elapsed = missileDuration - _missileLaunchTimer;
            if (elapsed < 0.085f)
            {
                // Phase 1: Crisp heavy ejection recoil kick + underwing pylon heave thump
                float env = 1f - (elapsed / 0.085f) * 0.35f;
                missileHaptic = 1.0f;
                missileInitialThump = true;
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
                missileHaptic = decay * (0.68f + 0.32f * MathF.Abs(MathF.Sin(_hapticClock * 52f)));
                if (missileStr > 0.01f)
                    missileSurgeMs2 = -1.8f * missileStr * decay;
            }
        }

        var activeEffects = ActiveOutputEffects.None;

        // Motion Rig: Engine RPM Vibration, Primary Gun Recoil, Missile Kick, Boost Kick, Afterburner Sustain, Drift/Skid Buffet
        float gunRecoilSurgeMs2 = weaponFirePulse && tuning.WeaponRecoilMotionStrength > 0.01f
            ? -3.8f * System.Math.Clamp(tuning.WeaponRecoilMotionStrength, 0f, 2f)
            : 0f;
        if (!isRacing && raw.WeaponsFiring && active && tuning.WeaponRecoilMotionStrength > 0.01f && tuning.SurgeGain > 0.01f && gain > 0.01f)
            activeEffects |= ActiveOutputEffects.MotionGunRecoil;
        if (!isRacing && _missileLaunchTimer > 0.001f && active && missileStr > 0.01f && gain > 0.01f)
            activeEffects |= ActiveOutputEffects.MotionMissileKick;

        // Phase 1: Motion Rig Boost / Afterburner Ignition Kick (0.00s..0.15s)
        float boostMotionStr = System.Math.Clamp(tuning.BoostMotionStrength, 0f, 2f);
        float boostKickSurgeMs2 = 0f;
        if (active && boostMotionStr > 0.01f && _boostKickTimer > 0.001f)
        {
            float kickEnv = _boostKickTimer / boostKickDuration;
            boostKickSurgeMs2 = 5.2f * kickEnv * boostMotionStr;
            if (MathF.Abs(boostKickSurgeMs2) > 0.01f && tuning.SurgeGain > 0.01f && gain > 0.01f)
                activeEffects |= ActiveOutputEffects.MotionBoostKick;
        }

        // Phase 2: Motion Rig Afterburner Sustain Vibration (starts smoothly at 0.08s; 0.00x = ZERO vibration!)
        float boostSustainMotionStr = System.Math.Clamp(tuning.BoostSustainMotionStrength, 0f, 2f);
        float boostSustainSurgeMs2 = 0f;
        float boostSustainHeaveMs2 = 0f;
        float boostSustainSwayMs2 = 0f;
        if (active && boostSustainMotionStr > 0.005f && boostSustainSmooth > 0.02f && gain > 0.005f)
        {
            float sustainAmp = boostSustainMotionStr * boostSustainSmooth * gain;
            boostSustainSurgeMs2 = 1.60f * boostSustainMotionStr * boostSustainSmooth;
            boostSustainHeaveMs2 = System.Math.Clamp(
                (MathF.Sin(_boostVibPhase) * 0.72f + MathF.Sin(_boostVibPhase * 1.48f) * 0.28f) * sustainAmp * 3.60f * tuning.HeaveGain,
                -4.8f, 4.8f);
            boostSustainSwayMs2 = System.Math.Clamp(
                MathF.Cos(_boostVibPhase * 0.83f) * sustainAmp * 2.00f * tuning.SwayGain,
                -2.6f, 2.6f);
            if (tuning.SurgeGain > 0.01f || tuning.HeaveGain > 0.01f || tuning.SwayGain > 0.01f)
                activeEffects |= ActiveOutputEffects.MotionBoostSustain;
        }

        float skidMotionStr = System.Math.Clamp(tuning.SkidMotionStrength, 0f, 2f);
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
                if (gain > 0.005f && (tuning.SwayGain > 0.01f || tuning.HeaveGain > 0.01f))
                    activeEffects |= ActiveOutputEffects.MotionDriftSkidBuffet;
            }
        }

        float freqComp = MathF.Pow(turbineFreqHz / 7.2f, 1.50f); // Keeps physical actuator travel climbing smoothly all the way to 100% throttle
        float rigRumbleStr = active && gain > 0.005f
            ? System.Math.Clamp(tuning.EngineRpmMotionStrength, 0f, 2.0f) * rumbleSmooth * engineRumbleScale * gain * freqComp
            : 0f;
        float rumbleHeaveMs2 = rigRumbleStr > 0.001f
            ? System.Math.Clamp((MathF.Sin(_turbinePhasePrimary) * 0.72f + MathF.Sin(_turbinePhaseHarmonic) * 0.28f) * rigRumbleStr * 2.80f * tuning.HeaveGain, -4.8f, 4.8f)
            : 0f;
        float rumbleSwayMs2 = rigRumbleStr > 0.001f
            ? System.Math.Clamp(MathF.Cos(_turbinePhaseLateral) * rigRumbleStr * 1.48f * tuning.SwayGain, -2.5f, 2.5f)
            : 0f;
        if (rigRumbleStr > 0.005f && (tuning.HeaveGain > 0.01f || tuning.SwayGain > 0.01f))
            activeEffects |= ActiveOutputEffects.MotionEngineRumble;

        // Hybrid Incoming Hit Impact (directional safety-bounded jolt on Surge, Sway, Heave)
        // Combines Hybrid Audio+Screen detector with direct game-hook hit events (e.g. MAME v3 "hit" field).
        float rawHitEnv = System.Math.Clamp(float.IsFinite(raw.HitImpactIntensity) ? raw.HitImpactIntensity : 0f, 0f, 1f);
        float combinedHitEnv = System.Math.Max(impactState.HitEnvelope01, rawHitEnv);
        float combinedHitDirX = rawHitEnv > impactState.HitEnvelope01 && MathF.Abs(raw.HitDirectionX) > 0.01f
            ? System.Math.Clamp(raw.HitDirectionX, -1f, 1f)
            : impactState.HitDirectionX;
        float hitEnv = active ? combinedHitEnv : 0f;
        float hitMotionStr = System.Math.Clamp(Config.Impact.MotionHitStrength, 0f, 2f);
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

        // Layer 4: Asymptotic soft-knee tanh clamps (angles, angular rates, linear G-forces)
        float pitchTarget = SlewRateLimiter.SoftClamp(pitchSmoothed * tuning.PitchGain * gain, maxPitchDeg, out bool pClamp);
        float rollTarget = SlewRateLimiter.SoftClamp(rollSmoothed * tuning.RollGain * gain, maxRollDeg, out bool rClamp);
        safetyEngaged |= pClamp || rClamp;

        float maxAngRate = System.Math.Clamp(tuning.MaxAngularRateDegPerSec, 20f, 360f);
        float pitchRateTarget = SlewRateLimiter.SoftClamp(
            _pitchRateLp.Update(raw.PitchRateDegPerSec, dt, cutoff) * tuning.PitchGain * gain, maxAngRate, out bool prClamp);
        float rollRateTarget = SlewRateLimiter.SoftClamp(
            _rollRateLp.Update(raw.RollRateDegPerSec, dt, cutoff) * tuning.RollGain * gain, maxAngRate, out bool rrClamp);
        float yawRateTarget = SlewRateLimiter.SoftClamp(
            _yawRateLp.Update(raw.YawRateDegPerSec, dt, cutoff) * tuning.YawGain * gain, maxAngRate, out bool yrClamp);
        safetyEngaged |= prClamp || rrClamp || yrClamp;

        float maxAccelMs2 = System.Math.Clamp(tuning.MaxGForceClamp, 0.3f, 6.0f) * GravityMs2;
        float surgeTarget = SlewRateLimiter.SoftClamp(
            (_surgeLp.Update(raw.LocalSurgeMs2, dt, cutoff) + gunRecoilSurgeMs2 + missileSurgeMs2 + boostKickSurgeMs2 + boostSustainSurgeMs2 + hitSurgeMs2) * tuning.SurgeGain * gain, maxAccelMs2, out bool sClamp);
        float swayTarget = SlewRateLimiter.SoftClamp(
            (_swayLp.Update(raw.LocalSwayMs2, dt, cutoff) + buffetSwayMs2 + hitSwayMs2) * tuning.SwayGain * gain, maxAccelMs2, out bool wClamp);
        float heaveTarget = SlewRateLimiter.SoftClamp(
            (_heaveLp.Update(raw.LocalHeaveMs2, dt, cutoff) + missileHeaveMs2 + buffetHeaveMs2 + hitHeaveMs2) * tuning.HeaveGain * gain, maxAccelMs2, out bool hClamp);
        safetyEngaged |= sClamp || wClamp || hClamp;

        // Layer 5: Hard per-axis slew-rate limiters (mathematically prevents violent kicks!)
        float maxAngleSlew = System.Math.Clamp(tuning.MaxAngleSlewDegPerSec, 10f, 300f);
        float maxRateSlew = maxAngleSlew * 4.0f;
        float maxAccelSlewMs3 = System.Math.Clamp(tuning.MaxAccelSlewGPerSec, 0.5f, 30f) * GravityMs2;

        float pitchOut = _pitchSlew.Update(pitchTarget, dt, maxAngleSlew);
        float rollOut = _rollSlew.Update(rollTarget, dt, maxAngleSlew);
        float yawOut = AngleMath.Wrap360(finiteInputs ? raw.YawDegrees : 0f);

        float pitchRateOut = _pitchRateSlew.Update(pitchRateTarget, dt, maxRateSlew);
        float rollRateOut = _rollRateSlew.Update(rollRateTarget, dt, maxRateSlew);
        float yawRateOut = _yawRateSlew.Update(yawRateTarget, dt, maxRateSlew);

        float surgeOut = _surgeSlew.Update(surgeTarget, dt, maxAccelSlewMs3);
        float swayOut = _swaySlew.Update(swayTarget, dt, maxAccelSlewMs3);
        float heaveOut = _heaveSlew.Update(heaveTarget, dt, maxAccelSlewMs3);

        // Layer crisp, safety-capped Engine RPM + Afterburner Sustain micro-vibration post-slew so actuator texture
        // stays sharp without tripping the low-frequency slew limiter (always 0 on Standby/Stop/E-Stop/0.00x).
        float postHeaveVib = rumbleHeaveMs2 + boostSustainHeaveMs2;
        float postSwayVib = rumbleSwayMs2 + boostSustainSwayMs2;
        if (postHeaveVib != 0f || postSwayVib != 0f)
        {
            heaveOut = System.Math.Clamp(heaveOut + postHeaveVib, -maxAccelMs2, maxAccelMs2);
            swayOut = System.Math.Clamp(swayOut + postSwayVib, -maxAccelMs2, maxAccelMs2);
        }

        bool slewEngaged =
            _pitchSlew.WasClamped || _rollSlew.WasClamped ||
            _surgeSlew.WasClamped || _swaySlew.WasClamped || _heaveSlew.WasClamped;

        if (safetyEngaged || slewEngaged)
        {
            safetyEngaged = true;
            Interlocked.Increment(ref _safetyInterventionCount);
        }

        // Complete graceful StoppingToFlat once every axis has reached flat 0.0 and settled
        if (stoppingToFlat)
        {
            bool isFlat =
                _activeFade <= 0.0001f &&
                MathF.Abs(pitchOut) < 0.05f &&
                MathF.Abs(rollOut) < 0.05f &&
                MathF.Abs(surgeOut) < 0.05f &&
                MathF.Abs(swayOut) < 0.05f &&
                MathF.Abs(heaveOut) < 0.05f;

            if (isFlat)
            {
                _flatSettleTimer += dt;
                if (_flatSettleTimer >= FlatSettleHoldSeconds)
                {
                    _outputState = TelemetryOutputState.Standby;
                    Config.SimHub.OutputEnabled = false;
                }
            }
        }

        // ── Cockpit Haptics / ButtKicker / ShakeIt Synthesis ──────────────────
        float hScale = System.Math.Clamp(tuning.HapticsStrength, 0f, 2f) * smoothFade;
        float roadScale = System.Math.Clamp(tuning.RoadRumbleStrength, 0f, 2f) * hScale;
        bool isSingleUnderSeat = tuning.ButtKickerLayout == ButtKickerLayoutMode.SingleUnderSeat;

        float weaponShakerScale = System.Math.Clamp(tuning.WeaponShakerIntensity, 0f, 2f);
        float missileShakerScale = System.Math.Clamp(tuning.MissileShakerIntensity, 0f, 2f);
        float boostKickShakerScale = System.Math.Clamp(tuning.BoostShakerIntensity, 0f, 2f);
        float boostSustainShakerScale = System.Math.Clamp(tuning.BoostSustainShakerIntensity, 0f, 2f);
        float driftBuffetScale = System.Math.Clamp(tuning.DriftBuffetShakerIntensity, 0f, 2f);
        float offRoadScale = System.Math.Clamp(tuning.OffRoadAndCrashShakerIntensity, 0f, 2f);
        float hitBkStr = System.Math.Clamp(Config.Impact.ButtKickerHitStrength, 0f, 2f);
        float bkKickEnv = _boostKickTimer > 0f ? (_boostKickTimer / boostKickDuration) : 0f;

        // Single Under-Seat Smart Transient Priority Soft-Ducking:
        // When high-priority transients fire (Missile, Incoming Hit Impact, Boost Kick, Primary Gun Recoil, Racing Crash),
        // smoothly duck background Engine RPM & Afterburner Sustain by ~40% so punches stand out crisply on a single piston.
        float transientPriority = 0f;
        if (isSingleUnderSeat && active && hScale > 0.001f)
        {
            if (!isRacing && missileHaptic > 0.01f && missileShakerScale > 0.001f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(missileHaptic * missileShakerScale, 0f, 1f));
            if (hitEnv > 0.02f && hitBkStr > 0.01f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(hitEnv * hitBkStr, 0f, 1f));
            if (bkKickEnv > 0.01f && boostKickShakerScale > 0.005f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(bkKickEnv * boostKickShakerScale, 0f, 1f));
            if (!isRacing && weaponShakerEnv > 0.005f && weaponShakerScale > 0.005f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(weaponShakerEnv * weaponShakerScale, 0f, 1f));
            if (isRacing && raw.CrashImpact > 0.05f && offRoadScale > 0.001f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(raw.CrashImpact * offRoadScale, 0f, 1f));
            if (isRacing && raw.ShiftKickImpulse > 0.02f)
                transientPriority = System.Math.Max(transientPriority, System.Math.Clamp(raw.ShiftKickImpulse * 0.75f, 0f, 1f));
        }

        float targetDuck = isSingleUnderSeat && active ? transientPriority : 0f;
        float duckRate = targetDuck > _singleSeatDuckAmount ? 65.0f : 8.0f;
        _singleSeatDuckAmount += (targetDuck - _singleSeatDuckAmount) * (1f - MathF.Exp(-duckRate * dt));
        if (_singleSeatDuckAmount < 0.001f && targetDuck == 0f)
            _singleSeatDuckAmount = 0f;
        float bgDuckFactor = isSingleUnderSeat ? (1.0f - 0.40f * _singleSeatDuckAmount) : 1.0f;

        bool absPulse = false;
        float suspFL = 0f, suspFR = 0f, suspRL = 0f, suspRR = 0f;

        if (isRacing && active)
        {
            float speedNorm = System.Math.Clamp(raw.SpeedKmh / 260f, 0f, 1.25f);

            // 1. Speed-proportional ButtKicker road texture rumble (incremental phase prevents variable-freq aliasing!)
            if (tuning.EnableSpeedRoadRumble && tuning.EnableSuspensionHaptics && speedNorm > 0.04f && roadScale > 0.001f)
            {
                float roadFreqHz = 10.0f + System.Math.Clamp(speedNorm, 0f, 1.25f) * 7.2f; // 10..19 Hz alias-free band
                _roadPhase = (_roadPhase + TwoPi * roadFreqHz * dt) % TwoPi;
                float roadBase = speedNorm * 0.68f * roadScale * (0.50f + 0.50f * MathF.Sin(_roadPhase));
                if (isSingleUnderSeat)
                {
                    float monoRoad = roadBase * 1.15f;
                    suspFL += monoRoad;
                    suspFR += monoRoad;
                    suspRL += monoRoad;
                    suspRR += monoRoad;
                }
                else
                {
                    suspFL += roadBase;
                    suspFR += roadBase;
                    suspRL += roadBase * 1.15f;
                    suspRR += roadBase * 1.15f;
                }
                activeEffects |= ActiveOutputEffects.ButtKickerRoadRumble;
            }

            // 2. Car/Bike Skidding / Tire Slip reaction (ABS pulses + lateral tire chatter on ButtKicker — independent of Motion Rig!)
            float skidShakerScale = driftBuffetScale;
            if (raw.SkidIntensity > 0.12f && skidShakerScale > 0.001f && hScale > 0.001f)
            {
                float skidMag = raw.SkidIntensity * skidShakerScale;
                _weaponPulseTimer += dt;
                float skidPeriod = System.Math.Clamp(0.14f - raw.SkidIntensity * 0.07f, 0.055f, 0.14f);
                if (_weaponPulseTimer >= skidPeriod)
                {
                    _weaponPulseTimer = 0f;
                    _weaponSideToggle = !_weaponSideToggle;
                }
                if (_weaponPulseTimer < 0.03f && tuning.EnableWeaponAbsHaptics && skidShakerScale >= 0.25f && hScale >= 0.15f)
                    absPulse = true;

                if (tuning.EnableSuspensionHaptics)
                {
                    float chatter = (0.25f + 0.75f * MathF.Abs(MathF.Sin(_hapticClock * 46f))) * skidMag * 0.95f * hScale;
                    if (isSingleUnderSeat)
                    {
                        suspFL += chatter;
                        suspFR += chatter;
                        suspRL += chatter;
                        suspRR += chatter;
                    }
                    else
                    {
                        suspRL += chatter;
                        suspRR += chatter;
                        suspFL += chatter * 0.6f;
                        suspFR += chatter * 0.6f;
                    }
                }
                if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                    activeEffects |= ActiveOutputEffects.ButtKickerDriftSkid;
            }

            // 3. Off-road gravel / curbs / crash impact thumps
            if (tuning.EnableSuspensionHaptics && offRoadScale > 0.001f && hScale > 0.001f && (raw.OffRoadIntensity > 0.05f || raw.CrashImpact > 0.05f))
            {
                float offL = raw.OffRoadIntensity * (0.25f + 0.75f * MathF.Abs(MathF.Sin(_hapticClock * 37f))) * 0.95f * offRoadScale * hScale;
                float offR = raw.OffRoadIntensity * (0.25f + 0.75f * MathF.Abs(MathF.Cos(_hapticClock * 31f))) * 0.95f * offRoadScale * hScale;
                float crash = raw.CrashImpact * 1.25f * offRoadScale * hScale;
                if (isSingleUnderSeat)
                {
                    float monoOffRoad = 0.5f * (offL + offR) + crash;
                    suspFL += monoOffRoad;
                    suspFR += monoOffRoad;
                    suspRL += monoOffRoad;
                    suspRR += monoOffRoad;
                }
                else
                {
                    suspFL += offL + crash;
                    suspFR += offR + crash;
                    suspRL += offL + crash;
                    suspRR += offR + crash;
                }
                activeEffects |= ActiveOutputEffects.ButtKickerOffRoadCrash;
            }

            // 4. Turbo / Nitro ignition kick (Super Hang-On, Chase HQ, Turbo OutRun, A.B. Cop)
            if (tuning.EnableSuspensionHaptics && bkKickEnv > 0.01f && boostKickShakerScale > 0.005f && hScale > 0.001f)
            {
                float turboKick = bkKickEnv * 1.25f * boostKickShakerScale * hScale;
                if (isSingleUnderSeat)
                {
                    suspFL += turboKick;
                    suspFR += turboKick;
                    suspRL += turboKick;
                    suspRR += turboKick;
                }
                else
                {
                    suspRL += turboKick;
                    suspRR += turboKick;
                    suspFL += turboKick * 0.45f;
                    suspFR += turboKick * 0.45f;
                }
                activeEffects |= ActiveOutputEffects.ButtKickerBoostShaker;
            }

            // 5. Gear-shift tactile thump (OutRun Low <-> High toggle and arcade gear shifts)
            if (tuning.EnableSuspensionHaptics && raw.ShiftKickImpulse > 0.02f && hScale > 0.001f)
            {
                float shiftGain = System.Math.Max(0.35f, boostKickShakerScale);
                float shiftThump = System.Math.Clamp(raw.ShiftKickImpulse, 0f, 1f) * 0.85f * shiftGain * hScale;
                if (isSingleUnderSeat)
                {
                    suspFL += shiftThump;
                    suspFR += shiftThump;
                    suspRL += shiftThump;
                    suspRR += shiftThump;
                }
                else
                {
                    suspRL += shiftThump;
                    suspRR += shiftThump;
                    suspFL += shiftThump * 0.35f;
                    suspFR += shiftThump * 0.35f;
                }
                activeEffects |= ActiveOutputEffects.ButtKickerBoostShaker;
            }
        }
        else
        {
            // Flight / Space / Combat Jet haptics
            if (raw.WeaponsFiring && active && weaponShakerScale > 0.005f && hScale > 0.001f &&
                (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics))
            {
                activeEffects |= ActiveOutputEffects.ButtKickerGunShaker;
            }
            if (weaponShakerEnv > 0.005f && weaponShakerScale > 0.005f && hScale > 0.001f)
            {
                if (tuning.EnableSuspensionHaptics)
                {
                    // Clean shaped percussive cannon thump (without harsh 1-bit ABS chatter distortion or square-wave edge clipping)
                    float gunAmp = weaponShakerEnv * 1.05f * weaponShakerScale * hScale;
                    if (isSingleUnderSeat)
                    {
                        suspFL += gunAmp;
                        suspFR += gunAmp;
                        suspRL += gunAmp;
                        suspRR += gunAmp;
                    }
                    else
                    {
                        float leftW = _weaponSideToggle ? 1.00f : 0.55f;
                        float rightW = _weaponSideToggle ? 0.55f : 1.00f;
                        suspFL += gunAmp * leftW;
                        suspFR += gunAmp * rightW;
                        suspRL += gunAmp * leftW * 0.90f;
                        suspRR += gunAmp * rightW * 0.90f;
                    }
                }
                else if (weaponFirePulse && tuning.EnableWeaponAbsHaptics && weaponShakerScale >= 0.25f && hScale >= 0.15f)
                {
                    // Fallback to ABS pulse only if the user explicitly disabled Suspension Haptics
                    absPulse = true;
                }
            }

            // Missile launch heavy thump + rocket whoosh (independent of Motion Rig MissileLaunchStrength!)
            if (missileHaptic > 0.01f && missileShakerScale > 0.001f && hScale > 0.001f)
            {
                if (missileInitialThump && tuning.EnableWeaponAbsHaptics && missileShakerScale >= 0.25f && hScale >= 0.15f)
                    absPulse = true;

                if (tuning.EnableSuspensionHaptics)
                {
                    float mFront = missileHaptic * 0.95f * missileShakerScale * hScale;
                    if (isSingleUnderSeat)
                    {
                        suspFL += mFront;
                        suspFR += mFront;
                        suspRL += mFront;
                        suspRR += mFront;
                    }
                    else
                    {
                        float mRear = missileHaptic * 0.85f * missileShakerScale * hScale;
                        suspFL += mFront;
                        suspFR += mFront;
                        suspRL += mRear;
                        suspRR += mRear;
                    }
                }
                if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                    activeEffects |= ActiveOutputEffects.ButtKickerMissileShaker;
            }

            if (tuning.EnableSuspensionHaptics && active && hScale > 0.001f)
            {
                // Phase 1 (0.00s..0.15s): Crisp Boost / Afterburner Ignition Kick
                float kick = bkKickEnv * 1.45f * boostKickShakerScale;

                // Phase 2 (starts at 0.08s, full by 0.18s): Full-swing 24 Hz pulsing wave so SimHub ShakeIt
                // suspension/road-impact high-pass filters feel it unmistakably (0.00x = completely silent!)
                float boostSustainMod = 0.55f + 0.45f * MathF.Sin(_hapticClock * 150f);
                float boostSustainRumble = boostSustainSmooth > 0.02f && boostSustainShakerScale > 0.005f
                    ? boostSustainSmooth * 2.10f * boostSustainMod * boostSustainShakerScale * bgDuckFactor
                    : 0f;

                // Full-swing alias-free 16.5 Hz wave for Drift & High-G Buffet (replaces flat DC stripped by SimHub!)
                float driftWave = 0.50f + 0.50f * MathF.Sin(_hapticClock * 104f);
                float driftRumble = (raw.DriftActive ? 0.95f : 0f) * driftWave * driftBuffetScale;
                float jetBuffet = raw.OffRoadIntensity * 1.15f * driftWave * driftBuffetScale;

                if (kick > 0.01f)
                    activeEffects |= ActiveOutputEffects.ButtKickerBoostShaker;
                if (boostSustainRumble > 0.01f)
                    activeEffects |= ActiveOutputEffects.ButtKickerBoostSustain;
                if ((raw.DriftActive || raw.OffRoadIntensity > 0.05f) && driftBuffetScale > 0.005f)
                    activeEffects |= ActiveOutputEffects.ButtKickerDriftSkid;

                float rearMag = (kick + boostSustainRumble + driftRumble + jetBuffet) * hScale;
                if (isSingleUnderSeat)
                {
                    suspFL += rearMag;
                    suspFR += rearMag;
                    suspRL += rearMag;
                    suspRR += rearMag;
                }
                else
                {
                    suspFL += (jetBuffet * 0.5f + boostSustainRumble * 0.45f) * hScale;
                    suspFR += (jetBuffet * 0.5f + boostSustainRumble * 0.45f) * hScale;
                    suspRL += rearMag;
                    suspRR += rearMag;
                }
            }
        }

        // Hybrid Incoming Hit Impact on ButtKicker / ShakeIt (symmetric in SingleUnderSeat, directional 4-corner in MultiCorner)
        if (hitEnv > 0.02f && hitBkStr > 0.01f && hScale > 0.001f)
        {
            if (hitEnv > 0.45f && tuning.EnableWeaponAbsHaptics && hitBkStr >= 0.25f && hScale >= 0.15f)
                absPulse = true;

            if (tuning.EnableSuspensionHaptics)
            {
                float hitShakerBase = hitEnv * 1.10f * hitBkStr * hScale;
                if (isSingleUnderSeat)
                {
                    suspFL += hitShakerBase;
                    suspFR += hitShakerBase;
                    suspRL += hitShakerBase;
                    suspRR += hitShakerBase;
                }
                else
                {
                    // Positive HitDirectionX = hit came from left -> punch FL/RL harder; negative -> punch FR/RR harder
                    float leftBias = System.Math.Clamp(1.0f + combinedHitDirX * 0.45f, 0.55f, 1.45f);
                    float rightBias = System.Math.Clamp(1.0f - combinedHitDirX * 0.45f, 0.55f, 1.45f);
                    suspFL += hitShakerBase * leftBias;
                    suspRL += hitShakerBase * leftBias;
                    suspFR += hitShakerBase * rightBias;
                    suspRR += hitShakerBase * rightBias;
                }
            }
            if (tuning.EnableSuspensionHaptics || tuning.EnableWeaponAbsHaptics)
                activeEffects |= ActiveOutputEffects.ButtKickerHitImpact;
        }

        // ButtKicker / ShakeIt Engine RPM Vibration:
        // Synthesizes an alias-free, amplitude-linear 12.5..17.5 Hz pulsing wave directly onto SuspVelFL/FR/RL/RR
        // (matching Afterburner Sustain's proven linear path!) so:
        //   1) 0% -> 100% throttle increases smoothly & monotonically (ZERO halfway dip, NEVER stops at max throttle!)
        //   2) EngineRpmIntensity (0.00x -> 2.00x) scales amplitude 100% linearly (ZERO SimHub RPM-curve/resonance pitch shifts!)
        //   3) In Flight/Space with Suspension Haptics enabled, SimHubEngineRpm is zeroed so SimHub's own non-linear
        //      RPMs / Engine Vibration (Parametric) curve & redline cutoff never interfere, while processed.EngineRpm
        //      still reports the clean live RPM for Motion Forge's cockpit HUD!
        float rpmScale = System.Math.Clamp(tuning.EngineRpmIntensity, 0f, 2f);
        float displayRpmMax = raw.EngineMaxRpm > 0f ? raw.EngineMaxRpm : 10000f;
        float displayRpm = active && raw.EngineRpm > 0f
            ? System.Math.Clamp(raw.EngineRpm * smoothFade, 0f, displayRpmMax)
            : 0f;

        bool bkEngineEnabled = active && tuning.EnableEngineRpmVibration && rpmScale > 0.005f && hScale > 0.005f;
        float simHubRpmOut = 0f;

        if (bkEngineEnabled && tuning.EnableSuspensionHaptics && raw.EngineRpm > 50f && baseEngineLevel > 0.01f && rumbleSmooth > 0.01f)
        {
            float bkWaveMod = 0.50f + 0.50f * MathF.Sin(_bkEnginePhase);
            float bkChannelGain = isRacing ? 0.45f : 0.78f;
            float bkEngineWave = engineRumbleScale * rumbleSmooth * rpmScale * bkChannelGain * hScale * bkWaveMod * bgDuckFactor;
            if (isSingleUnderSeat)
            {
                suspFL += bkEngineWave;
                suspFR += bkEngineWave;
                suspRL += bkEngineWave;
                suspRR += bkEngineWave;
            }
            else
            {
                suspRL += bkEngineWave;
                suspRR += bkEngineWave;
                suspFL += bkEngineWave * 0.55f;
                suspFR += bkEngineWave * 0.55f;
            }
            activeEffects |= ActiveOutputEffects.ButtKickerEngineRpm;

            // Keep clean real car RPM in Arcade Racing for SimHub tachometers/shift lights;
            // keep SimHubEngineRpm = 0 in Flight/Space so SimHub's car RPMs/Parametric cutoff never distorts or drops out!
            if (isRacing && displayRpm > 50f)
                simHubRpmOut = System.Math.Clamp(displayRpm, 0f, displayRpmMax * 0.88f);
        }
        else if (bkEngineEnabled && !tuning.EnableSuspensionHaptics && displayRpm > 50f)
        {
            // Fallback when user explicitly turns off Suspension Haptics: safe non-redline SimHub EngineRpm (<=78% MaxRpm)
            simHubRpmOut = System.Math.Clamp(displayRpm, 0f, displayRpmMax * 0.78f);
            activeEffects |= ActiveOutputEffects.ButtKickerEngineRpm;
        }

        // Smooth C1-continuous soft-knee tanh headroom limiter on final SuspVel* output:
        // Strictly 1:1 linear below ButtKickerKnee (2.20) so single-effect 0.5x/1.0x/1.5x/2.0x scaling stays exact,
        // and smoothly asymptotically approaches ButtKickerCeiling (2.80) so stacking multiple 2.00x sliders never clips an amp.
        suspFL = SoftLimitButtKicker(suspFL);
        suspFR = SoftLimitButtKicker(suspFR);
        suspRL = SoftLimitButtKicker(suspRL);
        suspRR = SoftLimitButtKicker(suspRR);

        string gearOut = isRacing
            ? (string.IsNullOrWhiteSpace(raw.Gear) ? "1" : raw.Gear)
            : (tuning.EnableBoostGearKick && tuning.BoostShakerIntensity > 0.01f && raw.BoostActive && active ? "2" : "1");

        string statusMsg = stoppingToFlat
            ? "Parking platform smoothly to flat level..."
            : (_emergencyParked
                ? "SOFT E-STOP ACTIVE — Rig Parked at Neutral"
                : (isOutputGatedPaused ? outputGateStatus : raw.StatusMessage));

        var processedFrame = raw with
        {
            StatusMessage = statusMsg,
            OutputGateStatus = outputGateStatus,
            IsOutputGatedPaused = isOutputGatedPaused,
            IsSessionRunning = stoppingToFlat || raw.IsSessionRunning,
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
            Gear = gearOut,
            AbsPulse = absPulse,
            SuspVelFL = suspFL,
            SuspVelFR = suspFR,
            SuspVelRL = suspRL,
            SuspVelRR = suspRR,
            HitImpactIntensity = combinedHitEnv,
            HitDirectionX = combinedHitDirX,
            IsMissileLaunching = _missileLaunchTimer > 0.01f,
            IsFlightRumbleActive = rumbleSmooth > 0.05f && engineRumbleScale > 0.01f,
            ActiveEffects = activeEffects,
            SafetyLimiterEngaged = safetyEngaged,
            IsEmergencyParked = _emergencyParked
        };

        RecordDiagnosticTrace(raw, processedFrame, LatestFfbCommand);
        return processedFrame;
    }

    private static float SoftLimitButtKicker(float value)
    {
        if (!float.IsFinite(value))
            return 0f;

        float abs = MathF.Abs(value);
        if (abs <= ButtKickerKnee)
            return value;

        const float headroom = ButtKickerCeiling - ButtKickerKnee;
        float limited = ButtKickerKnee + headroom * MathF.Tanh((abs - ButtKickerKnee) / headroom);
        return MathF.CopySign(limited, value);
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

        switch (activeKind)
        {
            case InlineTestBurstKind.EngineSweep:
            {
                // Smooth 2.0s sine sweep 0% -> 100% -> 0% throttle & RPM
                float tNorm = System.Math.Clamp(elapsed / System.Math.Max(0.1f, duration), 0f, 1f);
                float level = MathF.Sin(tNorm * MathF.PI);
                return raw with
                {
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
                    Throttle = level,
                    EngineRpm = level * maxRpm * 0.90f,
                    EngineMaxRpm = maxRpm,
                    SpeedKmh = System.Math.Max(raw.SpeedKmh, level * 180f),
                    StatusMessage = "Test Preview — Engine RPM Sweep"
                };
            }

            case InlineTestBurstKind.GunBurst:
            {
                bool firing = elapsed < System.Math.Max(0.2f, duration - 0.30f);
                return raw with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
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
                return raw with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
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
                return raw with
                {
                    Genre = isRacing ? GameGenre.SpaceFlight : raw.Genre,
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
                    BoostActive = boostOn,
                    BoostLevel = boostOn ? 1.0f : 0f,
                    StatusMessage = "Test Preview — Afterburner Kick & Sustain"
                };
            }

            case InlineTestBurstKind.DriftSkidBurst:
            {
                bool buffetOn = elapsed < System.Math.Max(0.3f, duration - 0.30f);
                return raw with
                {
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
                    DriftActive = buffetOn,
                    SkidIntensity = isRacing && buffetOn ? 0.85f : raw.SkidIntensity,
                    OffRoadIntensity = buffetOn ? (isRacing ? 0.25f : 0.45f) : 0f,
                    SpeedKmh = System.Math.Max(raw.SpeedKmh, buffetOn ? 180f : raw.SpeedKmh),
                    StatusMessage = "Test Preview — Drift / Skid Buffet"
                };
            }

            case InlineTestBurstKind.HitImpact:
            {
                return raw with
                {
                    IsSessionRunning = true,
                    IsSessionPaused = false,
                    IsDataValid = true,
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
            bool motionEnabled = _outputState == TelemetryOutputState.Transmitting && !_emergencyParked;

            TelemetryFrame effectiveRaw;
            lock (_stateLock)
                effectiveRaw = _lastEffectiveRaw;

            // Synthesize & send MOZA AB9 / DirectInput Force Feedback ONLY when Motion is enabled and not gated-paused
            // (or during an explicit inline / UI test burst)
            StickFfbCommand ffbCmd = _stickFfbSynthesizer.Synthesize(
                effectiveRaw,
                processed,
                Config.StickFfb,
                _emergencyParked,
                dt,
                Config.Impact.StickFfbHitStrength,
                motionEnabled);

            UpdateLatestTraceStickFfb(ffbCmd);

            if ((!motionEnabled || processed.IsOutputGatedPaused) && !ffbCmd.IsActive)
            {
                _stickFfbService?.StopAll();
            }
            else
            {
                _stickFfbService?.ApplyCommand(ffbCmd, Config.StickFfb);
            }

            // Transmit during Transmitting AND StoppingToFlat (including the final flat frame)
            if (stateBefore != TelemetryOutputState.Standby)
            {
                _udpSender.Send(processed, Config.SimHub);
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
        _prevBoostActive = false;
        _boostKickTimer = 0f;
        _boostElapsedSec = 0f;
        _boostSustainFade = 0f;
        _missileLaunchTimer = 0f;
        _missileCooldownTimer = 0f;
        _activeFade = 0f;
        _flatSettleTimer = 0f;
        _ambientRumbleFade = 0f;
        _idleStandbyTimer = 0f;
        _singleSeatDuckAmount = 0f;
        _throttleDynamicMod = 0f;
        _hasPrevThrottleForRumble = false;
        _bkEnginePhase = 0f;
        _roadPhase = 0f;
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
        _singleSeatDuckAmount = 0f;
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
