using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Impact;

public readonly record struct ImpactTelemetryState(
    float HitEnvelope01,
    float HitDirectionX,
    float HitDirectionY,
    float AudioTransientPct,
    float ScreenFlashPct,
    bool HasShieldBar,
    float ShieldFillPct,
    bool IsSelfFireSuppressed,
    string LastHitReason,
    int TotalHitsDetected);

/// <summary>
/// Fuses Gated WASAPI Audio Transient Detection + Screen Edge Damage Flash + Shield/Hull Bar Drops
/// with automatic Self-Fire Sidechain Suppression and Game-Focus Gating.
/// Outputs a smooth safety-bounded hit envelope + directional vector for the Motion Rig, ButtKicker, and MOZA AB9.
/// </summary>
public sealed class HybridImpactDetector
{
    private const float HitDurationSec = 0.28f;
    private const float MinRefractorySec = 0.16f;
    private const float FusionWindowSec = 0.22f;
    public const float FocusTransitionBlankSec = 0.40f;

    private readonly object _lock = new();
    private float _selfFireSuppressTimer;
    private float _voiceCueSuppressTimer;
    private bool _prevBoost;
    private bool _hasFocusState;
    private bool _prevGameFocused;
    private float _focusChangeBlankTimer;
    private float _hitTimer;
    private float _refractoryTimer;
    private float _hitMagnitude;
    private float _hitDirX;
    private float _hitDirY;

    // Cross-modal fusion memory (allows Audio & Screen to arrive within ±220 ms of each other and confirm!)
    private float _recentAudioWindow;
    private float _recentAudioScore;
    private float _recentAudioDirX;
    private float _recentScreenWindow;
    private float _recentScreenScore;
    private float _recentScreenDirX;
    private float _recentScreenDirY;

    private string _lastHitReason = "Monitoring — no impacts yet";
    private int _totalHits;
    private volatile bool _testHitRequested;
    private int _testHitSide = 1;

    public AudioTransientAnalyzer Audio { get; } = new();
    public ScreenImpactAnalyzer Screen { get; } = new();

    public void TriggerTestHitImpact() => _testHitRequested = true;

    /// <summary>
    /// Temporarily suppresses audio-band impact triggers (while keeping visual screen-damage detection active)
    /// whenever Motion Forge plays an audible voice cue (e.g. "Motion Activated" / "Motion Deactivated"),
    /// preventing WASAPI desktop loopback from mistaking our own cockpit voice for an incoming weapon hit.
    /// </summary>
    public void SuppressAudioForVoiceCue(float durationSeconds = 2.2f)
    {
        if (!float.IsFinite(durationSeconds) || durationSeconds <= 0f)
            return;
        lock (_lock)
        {
            _voiceCueSuppressTimer = System.Math.Max(_voiceCueSuppressTimer, System.Math.Clamp(durationSeconds, 0.05f, 5.0f));
            _recentAudioWindow = 0f;
            _recentAudioScore = 0f;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            Audio.Reset();
            Screen.Reset();
            _selfFireSuppressTimer = 0f;
            _voiceCueSuppressTimer = 0f;
            _prevBoost = false;
            _hasFocusState = false;
            _prevGameFocused = false;
            _focusChangeBlankTimer = 0f;
            _hitTimer = 0f;
            _refractoryTimer = 0f;
            _hitMagnitude = 0f;
            _hitDirX = 0f;
            _hitDirY = 0f;
            _recentAudioWindow = 0f;
            _recentScreenWindow = 0f;
            _testHitRequested = false;
        }
    }

    public ImpactTelemetryState Step(
        TelemetryFrame raw,
        ImpactDetectionSettings settings,
        bool isGameFocused,
        bool isEmergencyParked,
        float dt)
    {
        dt = System.Math.Clamp(dt, 0.001f, 0.1f);

        var audioReading = Audio.SampleAndDecay(dt);
        var screenReading = Screen.SampleAndDecay(dt);

        lock (_lock)
        {
            if (_hitTimer > 0f)
                _hitTimer = System.Math.Max(0f, _hitTimer - dt);
            if (_refractoryTimer > 0f)
                _refractoryTimer = System.Math.Max(0f, _refractoryTimer - dt);
            if (_selfFireSuppressTimer > 0f)
                _selfFireSuppressTimer = System.Math.Max(0f, _selfFireSuppressTimer - dt);
            if (_voiceCueSuppressTimer > 0f)
                _voiceCueSuppressTimer = System.Math.Max(0f, _voiceCueSuppressTimer - dt);
            if (_focusChangeBlankTimer > 0f)
                _focusChangeBlankTimer = System.Math.Max(0f, _focusChangeBlankTimer - dt);
            if (_recentAudioWindow > 0f)
                _recentAudioWindow = System.Math.Max(0f, _recentAudioWindow - dt);
            if (_recentScreenWindow > 0f)
                _recentScreenWindow = System.Math.Max(0f, _recentScreenWindow - dt);

            if (isEmergencyParked)
            {
                _hitTimer = 0f;
                _testHitRequested = false;
                return BuildStateLocked(audioReading, screenReading, suppressed: false);
            }

            // 1. Check UI Test Hit button (works even while game is unfocused so user can test rig + AB9 immediately!)
            if (_testHitRequested)
            {
                _testHitRequested = false;
                _testHitSide = -_testHitSide;
                TriggerHitLocked(0.88f, _testHitSide * 0.7f, -0.35f, "TEST HIT IMPACT");
                return BuildStateLocked(audioReading, screenReading, suppressed: false);
            }

            if (!settings.Enabled)
                return BuildStateLocked(audioReading, screenReading, suppressed: false);

            // Detect foreground focus transitions (e.g. Alt+Tab out/in), reset stale screen baselines,
            // cancel any in-flight false hit on focus loss, and blank automatic triggers for 400 ms!
            if (_hasFocusState && isGameFocused != _prevGameFocused)
            {
                _focusChangeBlankTimer = FocusTransitionBlankSec;
                _recentAudioWindow = 0f;
                _recentScreenWindow = 0f;
                Screen.Reset();
                if (!isGameFocused)
                    _hitTimer = 0f;
            }
            _prevGameFocused = isGameFocused;
            _hasFocusState = true;

            // 2. Self-Fire Sidechain Ducking (prevents your own guns, missiles & boost from false-triggering audio hits!)
            bool boostRising = raw.BoostActive && !_prevBoost;
            _prevBoost = raw.BoostActive;

            if (settings.SuppressDuringSelfFire)
            {
                if (raw.WeaponsFiring)
                    _selfFireSuppressTimer = System.Math.Max(_selfFireSuppressTimer, 0.26f);
                if (raw.MissileFired)
                    _selfFireSuppressTimer = System.Math.Max(_selfFireSuppressTimer, 0.48f);
                if (raw.BoostActive || boostRising)
                    _selfFireSuppressTimer = System.Math.Max(_selfFireSuppressTimer, 0.28f);
            }

            bool voiceCueSuppressed = _voiceCueSuppressTimer > 0.001f;
            bool suppressed = (settings.SuppressDuringSelfFire && _selfFireSuppressTimer > 0.001f) || voiceCueSuppressed;

            // 3. Focus Gate + Focus-Transition Blanking (keeps Alt+Tab / desktop flashes from ever jolting the rig)
            if ((settings.RequireGameFocus && !isGameFocused) || _focusChangeBlankTimer > 0.001f)
                return BuildStateLocked(audioReading, screenReading, suppressed);

            // Convert user 0.1..1.0 sensitivity sliders into detection thresholds (higher sensitivity -> lower threshold)
            float audioThresh = System.Math.Clamp(0.82f - System.Math.Clamp(settings.AudioSensitivity, 0.1f, 1.0f) * 0.62f, 0.16f, 0.78f);
            float screenThresh = System.Math.Clamp(0.76f - System.Math.Clamp(settings.ScreenFlashSensitivity, 0.1f, 1.0f) * 0.56f, 0.14f, 0.72f);
            float shieldDropThresh = System.Math.Clamp(settings.ShieldDropThresholdPct / 100f, 0.015f, 0.25f);

            bool allowAudio = settings.Mode is ImpactDetectionMode.HybridConfirmed or ImpactDetectionMode.HybridEither or ImpactDetectionMode.AudioOnly;
            bool allowScreen = settings.Mode is ImpactDetectionMode.HybridConfirmed or ImpactDetectionMode.HybridEither or ImpactDetectionMode.ScreenOnly;

            bool audioHit = allowAudio && !suppressed && audioReading.TransientScore01 >= audioThresh;
            bool shieldDropHit = allowScreen && screenReading.HasShieldBarReading && screenReading.ShieldDropAmount01 >= shieldDropThresh;
            bool screenFlashHit = allowScreen && screenReading.EdgeFlashScore01 >= screenThresh;
            bool screenConfirm = allowScreen && screenReading.EdgeFlashScore01 >= screenThresh * 0.65f;

            if (audioHit)
            {
                _recentAudioWindow = FusionWindowSec;
                _recentAudioScore = System.Math.Max(_recentAudioScore * 0.5f, audioReading.TransientScore01);
                _recentAudioDirX = audioReading.StereoDirectionX;
            }
            if (screenConfirm)
            {
                _recentScreenWindow = FusionWindowSec;
                _recentScreenScore = System.Math.Max(_recentScreenScore * 0.5f, screenReading.EdgeFlashScore01);
                _recentScreenDirX = screenReading.DirectionX;
                _recentScreenDirY = screenReading.DirectionY;
            }

            if (_refractoryTimer <= 0f)
            {
                switch (settings.Mode)
                {
                    case ImpactDetectionMode.HybridConfirmed:
                        if (shieldDropHit)
                        {
                            float mag = System.Math.Clamp(0.45f + screenReading.ShieldDropAmount01 * 2.4f, 0.45f, 1.0f);
                            float dirX = _recentAudioWindow > 0f ? _recentAudioDirX : screenReading.DirectionX;
                            TriggerHitLocked(mag, dirX, screenReading.DirectionY, $"SHIELD DROP (-{screenReading.ShieldDropAmount01 * 100f:F0}%)");
                        }
                        else if (_recentAudioWindow > 0f && _recentScreenWindow > 0f)
                        {
                            float mag = System.Math.Clamp(0.45f + 0.55f * System.Math.Max(_recentAudioScore, _recentScreenScore), 0.45f, 1.0f);
                            float dirX = MathF.Abs(_recentScreenDirX) > 0.15f ? _recentScreenDirX : _recentAudioDirX;
                            TriggerHitLocked(mag, dirX, _recentScreenDirY, "HYBRID HIT (AUDIO + SCREEN)");
                            _recentAudioWindow = 0f;
                            _recentScreenWindow = 0f;
                        }
                        else if (allowScreen && screenReading.EdgeFlashScore01 >= System.Math.Min(0.92f, screenThresh * 1.35f))
                        {
                            float mag = System.Math.Clamp(0.40f + screenReading.EdgeFlashScore01 * 0.60f, 0.40f, 1.0f);
                            TriggerHitLocked(mag, screenReading.DirectionX, screenReading.DirectionY, "SCREEN DAMAGE FLASH");
                            _recentScreenWindow = 0f;
                        }
                        break;

                    case ImpactDetectionMode.HybridEither:
                        if (shieldDropHit)
                        {
                            float mag = System.Math.Clamp(0.45f + screenReading.ShieldDropAmount01 * 2.4f, 0.45f, 1.0f);
                            TriggerHitLocked(mag, screenReading.DirectionX, screenReading.DirectionY, $"SHIELD DROP (-{screenReading.ShieldDropAmount01 * 100f:F0}%)");
                        }
                        else if (screenFlashHit)
                        {
                            float mag = System.Math.Clamp(0.40f + screenReading.EdgeFlashScore01 * 0.60f, 0.40f, 1.0f);
                            TriggerHitLocked(mag, screenReading.DirectionX, screenReading.DirectionY, "SCREEN DAMAGE FLASH");
                        }
                        else if (audioHit)
                        {
                            float mag = System.Math.Clamp(0.38f + audioReading.TransientScore01 * 0.62f, 0.38f, 1.0f);
                            TriggerHitLocked(mag, audioReading.StereoDirectionX, -0.25f, "AUDIO IMPACT TRANSIENT");
                        }
                        break;

                    case ImpactDetectionMode.AudioOnly:
                        if (audioHit)
                        {
                            float mag = System.Math.Clamp(0.38f + audioReading.TransientScore01 * 0.62f, 0.38f, 1.0f);
                            TriggerHitLocked(mag, audioReading.StereoDirectionX, -0.25f, "AUDIO IMPACT TRANSIENT");
                        }
                        break;

                    case ImpactDetectionMode.ScreenOnly:
                        if (shieldDropHit)
                        {
                            float mag = System.Math.Clamp(0.45f + screenReading.ShieldDropAmount01 * 2.4f, 0.45f, 1.0f);
                            TriggerHitLocked(mag, screenReading.DirectionX, screenReading.DirectionY, $"SHIELD DROP (-{screenReading.ShieldDropAmount01 * 100f:F0}%)");
                        }
                        else if (screenFlashHit)
                        {
                            float mag = System.Math.Clamp(0.40f + screenReading.EdgeFlashScore01 * 0.60f, 0.40f, 1.0f);
                            TriggerHitLocked(mag, screenReading.DirectionX, screenReading.DirectionY, "SCREEN DAMAGE FLASH");
                        }
                        break;
                }
            }

            return BuildStateLocked(audioReading, screenReading, suppressed);
        }
    }

    private void TriggerHitLocked(float magnitude, float dirX, float dirY, string reason)
    {
        _hitMagnitude = System.Math.Clamp(magnitude, 0.25f, 1.0f);
        _hitDirX = System.Math.Clamp(dirX, -1f, 1f);
        _hitDirY = System.Math.Clamp(dirY, -1f, 1f);
        _hitTimer = HitDurationSec;
        _refractoryTimer = MinRefractorySec;
        _totalHits++;
        _lastHitReason = $"{reason} (#{_totalHits} @ {DateTime.Now:HH:mm:ss})";
    }

    private ImpactTelemetryState BuildStateLocked(
        AudioTransientReading audioReading,
        ScreenImpactReading screenReading,
        bool suppressed)
    {
        float env = 0f;
        if (_hitTimer > 0.001f)
        {
            float elapsed = System.Math.Max(0.008f, HitDurationSec - _hitTimer);
            const float attackSec = 0.016f;
            if (elapsed < attackSec)
            {
                // Smooth 16 ms raised-cosine attack (eliminates instant 0 -> 1 step shock)
                float u = elapsed / attackSec;
                env = _hitMagnitude * 0.5f * (1f - MathF.Cos(MathF.PI * u));
            }
            else
            {
                // Smooth exponential hull-ring decay over remaining ~264 ms
                env = _hitMagnitude * MathF.Exp(-3.0f * (elapsed - attackSec) / (HitDurationSec - attackSec));
            }
        }

        return new ImpactTelemetryState(
            HitEnvelope01: env,
            HitDirectionX: _hitDirX,
            HitDirectionY: _hitDirY,
            AudioTransientPct: System.Math.Clamp(audioReading.TransientScore01 * 100f, 0f, 100f),
            ScreenFlashPct: System.Math.Clamp(screenReading.EdgeFlashScore01 * 100f, 0f, 100f),
            HasShieldBar: screenReading.HasShieldBarReading,
            ShieldFillPct: System.Math.Clamp(screenReading.ShieldFill01 * 100f, 0f, 100f),
            IsSelfFireSuppressed: suppressed,
            LastHitReason: _lastHitReason,
            TotalHitsDetected: _totalHits);
    }
}
