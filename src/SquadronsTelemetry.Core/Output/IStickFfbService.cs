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
    /// <summary>Monotonically increments every time the hardware FFB stick connects/reconnects so soft-start fade resets.</summary>
    int ConnectGeneration => 0;

    IReadOnlyList<string> EnumerateFfbDevices();
    void SetWindowHandle(IntPtr hwnd);
    /// <summary>Latches hardware-level E-Stop inhibit so no stale background command can re-acquire or fire torque after E-Stop.</summary>
    void SetEmergencyInhibit(bool inhibited) { }
    void ApplyCommand(StickFfbCommand command, StickFfbSettings settings);
    /// <summary>
    /// Stops all playing FFB effects immediately while keeping the DirectInput device acquired
    /// so focus return / unpause resumes with zero reconnect latency.
    /// </summary>
    void PauseEffects() => StopAll();
    void StopAll();
}
