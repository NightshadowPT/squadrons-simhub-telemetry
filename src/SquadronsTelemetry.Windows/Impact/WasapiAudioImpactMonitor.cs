using System.Runtime.InteropServices;
using NAudio.Wave;
using SquadronsTelemetry.Core.Impact;

namespace SquadronsTelemetry.Windows.Impact;

/// <summary>
/// Zero-allocation Windows WASAPI Loopback audio capture monitor feeding <see cref="AudioTransientAnalyzer"/>.
/// Listens passively to the default Windows speakers/headset output (zero virtual audio cables needed!)
/// and auto-recovers if the user switches audio output devices.
/// </summary>
public sealed class WasapiAudioImpactMonitor : IDisposable
{
    private readonly AudioTransientAnalyzer _analyzer;
    private readonly object _lock = new();
    private WasapiLoopbackCapture? _capture;
    private float[] _pcm16Scratch = new float[4096];
    private string _statusText = "Idle";
    private DateTime _lastStartAttemptUtc = DateTime.MinValue;
    private bool _disposed;

    public WasapiAudioImpactMonitor(AudioTransientAnalyzer analyzer)
    {
        _analyzer = analyzer;
    }

    public bool IsCapturing { get { lock (_lock) return _capture != null; } }
    public string StatusText { get { lock (_lock) return _statusText; } }

    public void SyncEnabled(bool shouldRun)
    {
        lock (_lock)
        {
            if (_disposed)
                return;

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

    private void TryStartLocked()
    {
        try
        {
            var cap = new WasapiLoopbackCapture();
            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += OnRecordingStopped;
            cap.StartRecording();
            _capture = cap;
            _statusText = $"Listening ({cap.WaveFormat.SampleRate / 1000.0:F1} kHz, {cap.WaveFormat.Channels}ch Loopback)";
        }
        catch (Exception ex)
        {
            StopLocked();
            _statusText = $"Audio unavailable ({ex.Message})";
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
        lock (_lock)
        {
            if (ReferenceEquals(_capture, sender))
            {
                StopLocked();
                _statusText = e.Exception != null
                    ? $"Audio device changed — reconnecting..."
                    : "Stopped";
            }
        }
    }

    private void StopLocked()
    {
        if (_capture == null)
            return;

        try
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.StopRecording();
        }
        catch
        {
            // Ignore stop errors
        }

        try { _capture.Dispose(); } catch { }
        _capture = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            StopLocked();
        }
    }
}
