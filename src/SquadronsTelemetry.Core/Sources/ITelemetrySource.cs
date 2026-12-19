using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Pluggable telemetry source polled at high frequency (60-120 Hz) by TelemetryEngine.
/// </summary>
public interface ITelemetrySource : IDisposable
{
    TelemetrySourceMode Mode { get; }
    string DisplayName { get; }
    void Start();
    void Stop();
    TelemetryFrame Sample(float dt);
}

/// <summary>
/// Platform-specific hardware input reader (HOTAS, joystick, XInput gamepad, keyboard)
/// injected into FlightModelTelemetrySource.
/// </summary>
public interface IFlightInputProvider
{
    FlightControlInput ReadInput(HotasBindingSettings bindings);
    IReadOnlyList<string> EnumerateDevices();
}
