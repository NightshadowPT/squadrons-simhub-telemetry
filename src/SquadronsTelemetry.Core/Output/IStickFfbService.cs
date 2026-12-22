using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Output;

/// <summary>
/// Hardware output abstraction for DirectInput Force Feedback flight sticks (MOZA AB9 / AB6 / Rhino / G940 / FFB2).
/// Implemented on Windows via DirectInput8 and safely mocked/no-oped in headless unit tests.
/// </summary>
public interface IStickFfbService : IDisposable
{
    bool IsConnected { get; }
    string ConnectedDeviceName { get; }
    string StatusText { get; }

    IReadOnlyList<string> EnumerateFfbDevices();
    void SetWindowHandle(IntPtr hwnd);
    void ApplyCommand(StickFfbCommand command, StickFfbSettings settings);
    /// <summary>
    /// Stops all playing FFB effects immediately while keeping the DirectInput device acquired
    /// so focus return / unpause resumes with zero reconnect latency.
    /// </summary>
    void PauseEffects() => StopAll();
    void StopAll();
}
