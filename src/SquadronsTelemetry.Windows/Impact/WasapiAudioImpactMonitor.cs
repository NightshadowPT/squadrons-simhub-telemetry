using System.Runtime.InteropServices;
using NAudio.Wave;
using SquadronsTelemetry.Core.Diagnostics;
using SquadronsTelemetry.Core.Impact;

namespace SquadronsTelemetry.Windows.Impact;

/// <summary>
/// Zero-allocation Windows WASAPI Loopback audio capture monitor feeding <see cref="AudioTransientAnalyzer"/>.
/// Listens passively to the default Windows speakers/headset output (zero virtual audio cables needed!)
/// and auto-recovers if the user switches audio output devices.
/// All WASAPI COM initialization and teardown executes on background MTA threads (never on the WPF UI thread)
/// so NAudio cannot capture DispatcherSynchronizationContext or deadlock the UI.
/// </summary>
public sealed class WasapiAudioImpactMonitor : IDisposable
{
    private readonly AudioTransientAnalyzer _analyzer;
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private float[] _pcm16Scratch = new float[4096];
    private volatile string _statusText = "Idle";
    private volatile bool _isCapturing;
    private volatile bool _desiredRun;
    private int _syncInFlight;
    private DateTime _lastStartAttemptUtc = DateTime.MinValue;
    private bool _disposed;

    public WasapiAudioImpactMonitor(AudioTransientAnalyzer analyzer)
    {
        _analyzer = analyzer;
    }

    public bool IsCapturing => _isCapturing;
    public string StatusText => _statusText;

    /// <summary>
    /// Non-blocking state sync safe to call at 30 Hz from the WPF UI thread.
    /// Schedules any needed WASAPI start/stop transition on a background thread pool worker.
    /// </summary>
    public void SyncEnabled(bool shouldRun)
    {
        if (_disposed)
            return;

        _desiredRun = shouldRun;

        // Fast lock-free exit when already in the desired state
        if (!shouldRun && !_isCapturing)
        {
            _statusText = "Off (Screen-Only or Disabled)";
            return;
        }
        if (shouldRun && _isCapturing)
            return;

        if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(RunBackgroundSync);
    }

    private void RunBackgroundSync()
    {
        try
        {
            // Ensure no UI SynchronizationContext is inherited by NAudio WasapiLoopbackCapture
            SynchronizationContext.SetSynchronizationContext(null);

            lock (_lock)
            {
                if (_disposed)
                    return;

                bool shouldRun = _desiredRun;
                if (!shouldRun)
                {
                    if (_capture != null)
                    {
                        StopLocked();
                        _analyzer.Reset();
                    }
                    _statusText = "Off (Screen-Only or Disabled)";
                    return;
                }

                if (_capture != null)
                    return;

                if ((DateTime.UtcNow - _lastStartAttemptUtc).TotalSeconds < 2.5)
                    return;

                _lastStartAttemptUtc = DateTime.UtcNow;
                TryStartLocked();
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("AUDIO", $"WASAPI sync error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _syncInFlight, 0);
        }
    }

    private void TryStartLocked()
    {
        try
        {
            var cap = new WasapiLoopbackCapture();
            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += OnRecordingStopped;
            cap.StartRecording();
            _capture = cap;
            _isCapturing = true;
            _statusText = $"Listening ({cap.WaveFormat.SampleRate / 1000.0:F1} kHz, {cap.WaveFormat.Channels}ch Loopback)";
            AppDiagnosticsLogger.Info("AUDIO", $"WASAPI loopback started: {_statusText}");
        }
        catch (Exception ex)
        {
            StopLocked();
            _statusText = $"Audio unavailable ({ex.Message})";
            AppDiagnosticsLogger.Warn("AUDIO", $"WASAPI loopback start failed: {ex.Message}");
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || sender is not WasapiLoopbackCapture cap)
            return;

        var fmt = cap.WaveFormat;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            var floats = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
            _analyzer.ProcessPcmSamples(floats, fmt.Channels, fmt.SampleRate);
        }
        else if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
        {
            var shorts = MemoryMarshal.Cast<byte, short>(e.Buffer.AsSpan(0, e.BytesRecorded));
            if (_pcm16Scratch.Length < shorts.Length)
                _pcm16Scratch = new float[shorts.Length];
            for (int i = 0; i < shorts.Length; i++)
                _pcm16Scratch[i] = shorts[i] / 32768f;
            _analyzer.ProcessPcmSamples(_pcm16Scratch.AsSpan(0, shorts.Length), fmt.Channels, fmt.SampleRate);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Offload cleanup so NAudio's capture thread never deadlocks re-entering Dispose() while holding _lock
        _ = Task.Run(() =>
        {
            lock (_lock)
            {
                if (ReferenceEquals(_capture, sender))
                {
                    StopLocked();
                    _statusText = e.Exception != null
                        ? "Audio device changed — reconnecting..."
                        : "Stopped";
                    if (e.Exception != null)
                        AppDiagnosticsLogger.Warn("AUDIO", $"WASAPI loopback stopped with exception: {e.Exception.Message}");
                }
            }
        });
    }

    private void StopLocked()
    {
        _isCapturing = false;
        if (_capture == null)
            return;

        var cap = _capture;
        _capture = null;

        try
        {
            cap.DataAvailable -= OnDataAvailable;
            cap.RecordingStopped -= OnRecordingStopped;
            cap.StopRecording();
        }
        catch
        {
            // Ignore stop errors
        }

        try { cap.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _desiredRun = false;
            StopLocked();
        }
    }
}
