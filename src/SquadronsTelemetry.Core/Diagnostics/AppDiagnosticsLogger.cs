using System.Globalization;
using System.Text;

namespace SquadronsTelemetry.Core.Diagnostics;

/// <summary>
/// Thread-safe, lock-minimized rotating file logger for Motion Forge diagnostics, crash triage,
/// UI-thread hang watchdog reports, MAME/SimHub bridge telemetry events, and DirectInput FFB tracing.
/// Never throws on I/O failures so logging can never disrupt the 100 Hz telemetry loop or UI thread.
/// </summary>
public static class AppDiagnosticsLogger
{
    public const long DefaultMaxFileBytes = 2 * 1024 * 1024; // 2 MB per log file (keeps last 3 rotations)
    public const int DefaultMaxRotatedFiles = 3;

    private static readonly object FileLock = new();
    private static string _logDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MotionForge",
        "logs");
    private static string _logFilePath = Path.Combine(_logDirectory, "motionforge.log");
    private static long _maxFileBytes = DefaultMaxFileBytes;
    private static int _maxRotatedFiles = DefaultMaxRotatedFiles;
    private static volatile bool _initialized;

    public static string LogDirectory => _logDirectory;
    public static string LogFilePath => _logFilePath;

    /// <summary>
    /// Configures the target log directory (primarily for deterministic unit tests or custom startup).
    /// </summary>
    public static void Configure(string logDirectory, long maxFileBytes = DefaultMaxFileBytes, int maxRotatedFiles = DefaultMaxRotatedFiles)
    {
        if (string.IsNullOrWhiteSpace(logDirectory))
            return;

        lock (FileLock)
        {
            _logDirectory = logDirectory;
            _logFilePath = Path.Combine(_logDirectory, "motionforge.log");
            _maxFileBytes = System.Math.Max(4096, maxFileBytes);
            _maxRotatedFiles = System.Math.Clamp(maxRotatedFiles, 1, 10);
            _initialized = false;
        }
    }

    public static void Info(string category, string message) => Write("INFO", category, message);
    public static void Warn(string category, string message) => Write("WARN", category, message);
    public static void Error(string category, string message, Exception? ex = null)
    {
        string body = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex}";
        Write("ERROR", category, body);
    }

    public static void Write(string level, string category, string message)
    {
        try
        {
            string line = string.Format(
                CultureInfo.InvariantCulture,
                "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] [{2}] [T{3}] {4}{5}",
                DateTime.Now,
                string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant(),
                string.IsNullOrWhiteSpace(category) ? "APP" : category.Trim(),
                Environment.CurrentManagedThreadId,
                message ?? string.Empty,
                Environment.NewLine);

            lock (FileLock)
            {
                if (!_initialized)
                {
                    Directory.CreateDirectory(_logDirectory);
                    _initialized = true;
                }

                RotateIfNeededLocked();
                File.AppendAllText(_logFilePath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Never propagate logging errors into live telemetry or UI
        }
    }

    private static void RotateIfNeededLocked()
    {
        if (!File.Exists(_logFilePath))
            return;

        var info = new FileInfo(_logFilePath);
        if (info.Length < _maxFileBytes)
            return;

        for (int i = _maxRotatedFiles; i >= 1; i--)
        {
            string dst = Path.Combine(_logDirectory, $"motionforge.{i}.log");
            string src = i == 1
                ? _logFilePath
                : Path.Combine(_logDirectory, $"motionforge.{i - 1}.log");

            if (File.Exists(dst))
                File.Delete(dst);
            if (File.Exists(src))
                File.Move(src, dst);
        }
    }
}
