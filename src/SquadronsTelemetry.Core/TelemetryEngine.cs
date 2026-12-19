using System.Diagnostics;
using SquadronsTelemetry.Core.Math;
using SquadronsTelemetry.Core.Models;
using SquadronsTelemetry.Core.Protocol;
using SquadronsTelemetry.Core.Sources;

namespace SquadronsTelemetry.Core;

/// <summary>
/// High-frequency (60-120 Hz) telemetry orchestrator with a 6-layer motion rig safety pipeline:
///   1) Watchdog & teleport/discontinuity rejection
///   2) Space-flight roll folding (eliminates +/-180 deg barrel-roll snaps) + angle washout
///   3) Low-pass EMA smoothing
///   4) Asymptotic soft-knee tanh clamping (angles, angular rates, linear G-forces)
///   5) Hard per-axis slew-rate limiters (deg/s and G/s) preventing violent kicks
///   6) Soft-start ramp-in & Soft E-STOP gentle return-to-neutral park
/// </summary>
public sealed class TelemetryEngine : IDisposable
{
    public const int HistoryCapacity = 300;
    private const float GravityMs2 = 9.80665f;

    private readonly Dictionary<TelemetrySourceMode, ITelemetrySource> _sources = new();
    private readonly SimHubUdpSender _udpSender = new();
    private readonly object _stateLock = new();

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

    private CancellationTokenSource? _cts;
    private Thread? _workerThread;
    private TelemetrySourceMode _activeMode;
    private TelemetryFrame _latestRaw = new();
    private TelemetryFrame _latestProcessed = new();

    private float _weaponPulseTimer;
    private bool _weaponSideToggle;
    private bool _prevBoostActive;
    private float _boostKickTimer;
    private float _activeFade;
    private volatile bool _emergencyParked;
    private long _safetyInterventionCount;

    public TelemetryEngine(AppConfig config)
    {
        Config = config;
        _activeMode = config.ActiveSource;
    }

    public AppConfig Config { get; }
    public bool IsRunning => _workerThread != null && _workerThread.IsAlive;
    public bool IsEmergencyParked => _emergencyParked;
    public long SafetyInterventionCount => Interlocked.Read(ref _safetyInterventionCount);

    public void TriggerEmergencyPark()
    {
        _emergencyParked = true;
        _udpSender.SignalDiscontinuity();
    }

    public void ClearEmergencyPark()
    {
        lock (_stateLock)
        {
            _emergencyParked = false;
            _activeFade = 0f; // Force soft-start ramp when resuming from park
            _udpSender.SignalDiscontinuity();
        }
    }

    public void NotifyOutputEngaged()
    {
        lock (_stateLock)
        {
            _activeFade = 0f; // Guarantee soft-start ramp whenever SimHub output is toggled ON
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
            ResetFiltersInternal();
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
            ResetFiltersInternal();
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
    /// Processes a single raw telemetry frame through all 6 safety layers, filters, and haptic synthesis.
    /// Public for deterministic unit testing.
    /// </summary>
    public TelemetryFrame ProcessFrame(TelemetryFrame raw, float dt)
    {
        var tuning = Config.Tuning;
        dt = System.Math.Clamp(dt, 0.001f, 0.25f);
        bool safetyEngaged = false;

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

        bool active = !_emergencyParked && finiteInputs && raw.IsSessionRunning && raw.IsDataValid && !raw.IsSessionPaused;

        // Layer 6: Soft-start ramp-in / gentle Soft E-STOP ramp-out (never cuts instantaneously)
        float softStartDur = System.Math.Clamp(tuning.SoftStartSeconds, 0.1f, 5.0f);
        float fadeTarget = active ? 1f : 0f;
        float rampRate = active ? (1.0f / softStartDur) : (1.0f / 0.8f);
        _activeFade += System.Math.Clamp(fadeTarget - _activeFade, -rampRate * dt, rampRate * dt);
        _activeFade = System.Math.Clamp(_activeFade, 0f, 1f);

        // Smoothstep S-curve on fade envelope for jerk-free transitions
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

        // Layer 2: Space-flight roll folding (eliminates +/-180 deg wrap snaps during barrel rolls)
        float maxPitchDeg = System.Math.Clamp(tuning.MaxPitchAngleDeg, 5f, 60f);
        float maxRollDeg = System.Math.Clamp(tuning.MaxRollAngleDeg, 5f, 60f);

        float rawPitch = finiteInputs ? raw.PitchDegrees : 0f;
        float rawRoll = finiteInputs
            ? (tuning.UseSpaceRollFolding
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
            _surgeLp.Update(raw.LocalSurgeMs2, dt, cutoff) * tuning.SurgeGain * gain, maxAccelMs2, out bool sClamp);
        float swayTarget = SlewRateLimiter.SoftClamp(
            _swayLp.Update(raw.LocalSwayMs2, dt, cutoff) * tuning.SwayGain * gain, maxAccelMs2, out bool wClamp);
        float heaveTarget = SlewRateLimiter.SoftClamp(
            _heaveLp.Update(raw.LocalHeaveMs2, dt, cutoff) * tuning.HeaveGain * gain, maxAccelMs2, out bool hClamp);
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

        bool slewEngaged =
            _pitchSlew.WasClamped || _rollSlew.WasClamped ||
            _surgeSlew.WasClamped || _swaySlew.WasClamped || _heaveSlew.WasClamped;

        if (safetyEngaged || slewEngaged)
        {
            safetyEngaged = true;
            Interlocked.Increment(ref _safetyInterventionCount);
        }

        // ── Cockpit Haptics / ShakeIt Synthesis ───────────────────────────────
        float hScale = System.Math.Clamp(tuning.HapticsStrength, 0f, 2f) * smoothFade;

        if (raw.BoostActive && !_prevBoostActive && active)
            _boostKickTimer = 0.25f;
        _prevBoostActive = raw.BoostActive && active;
        if (_boostKickTimer > 0f)
            _boostKickTimer = System.Math.Max(0f, _boostKickTimer - dt);

        bool absPulse = false;
        float suspFL = 0f, suspFR = 0f, suspRL = 0f, suspRR = 0f;

        if (raw.WeaponsFiring && active)
        {
            _weaponPulseTimer += dt;
            if (_weaponPulseTimer >= 0.11f)
            {
                _weaponPulseTimer = 0f;
                _weaponSideToggle = !_weaponSideToggle;
            }

            if (_weaponPulseTimer < 0.035f)
            {
                absPulse = tuning.EnableWeaponAbsHaptics;
                if (tuning.EnableSuspensionHaptics)
                {
                    if (_weaponSideToggle) suspFL = 0.75f * hScale;
                    else suspFR = 0.75f * hScale;
                }
            }
        }
        else
        {
            _weaponPulseTimer = 0.11f;
        }

        if (tuning.EnableSuspensionHaptics && active)
        {
            float boostRumble = raw.BoostActive ? 0.65f : 0f;
            float kick = _boostKickTimer > 0f ? 0.9f : 0f;
            float driftRumble = raw.DriftActive ? 0.45f : 0f;
            float rearMag = (boostRumble + kick + driftRumble) * hScale;
            suspRL = rearMag;
            suspRR = rearMag;
        }

        float rpmOut = tuning.EnableEngineRpmVibration
            ? System.Math.Clamp(raw.EngineRpm * smoothFade, 0f, raw.EngineMaxRpm)
            : 0f;

        string gearOut = tuning.EnableBoostGearKick && raw.BoostActive && active ? "2" : "1";

        return raw with
        {
            StatusMessage = _emergencyParked ? "SOFT E-STOP ACTIVE — Rig Parked at Neutral" : raw.StatusMessage,
            IsSessionPaused = raw.IsSessionPaused || _emergencyParked,
            YawDegrees = yawOut,
            PitchDegrees = pitchOut,
            RollDegrees = rollOut,
            YawRateDegPerSec = yawRateOut,
            PitchRateDegPerSec = pitchRateOut,
            RollRateDegPerSec = rollRateOut,
            LocalSurgeMs2 = surgeOut,
            LocalSwayMs2 = swayOut,
            LocalHeaveMs2 = heaveOut,
            EngineRpm = rpmOut,
            Gear = gearOut,
            AbsPulse = absPulse,
            SuspVelFL = suspFL,
            SuspVelFR = suspFR,
            SuspVelRL = suspRL,
            SuspVelRR = suspRR,
            SafetyLimiterEngaged = safetyEngaged,
            IsEmergencyParked = _emergencyParked
        };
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

            TelemetryFrame processed = ProcessFrame(raw, dt);
            _udpSender.Send(processed, Config.SimHub);

            lock (_stateLock)
            {
                _latestRaw = raw;
                _latestProcessed = processed;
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

    private void ResetFiltersInternal()
    {
        _pitchLp.Reset();
        _rollLp.Reset();
        _yawRateLp.Reset();
        _pitchRateLp.Reset();
        _rollRateLp.Reset();
        _surgeLp.Reset();
        _swayLp.Reset();
        _heaveLp.Reset();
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
        _activeFade = 0f;
    }

    public void Dispose()
    {
        Stop();
        foreach (var src in _sources.Values)
            src.Dispose();
        _udpSender.Dispose();
    }
}
