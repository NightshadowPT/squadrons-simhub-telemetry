namespace SquadronsTelemetry.Core.Sources;

/// <summary>
/// Pure DirectInput 8-slot (X, Y, Z, Rx, Ry, Rz, Slider0, Slider1) pedal auto-calibration and
/// axis auto-discovery helper shared between <c>WindowsInputReader</c> and cross-platform unit tests.
/// Handles standalone USB pedal sets (e.g., Simagic P1000 / P2000 exposing Gas/Brake on X/Y, Z/Y, or Rx/Ry/Rz)
/// as well as pedals routed through a combined steering wheelbase (e.g., Simagic Alpha CAN-bus) without
/// ever confusing DirectInput's <c>Capabilities.AxeCount</c> with a slot index limit.
/// </summary>
public sealed class DirectInputPedalResolver
{
    public const int AxisSlotCount = 8;

    private static readonly int[] SeparateGasFallbackOrder = [0, 2, 3, 5, 4, 6, 7, 1];
    private static readonly int[] SeparateBrakeFallbackOrder = [1, 4, 2, 3, 5, 6, 7, 0];
    private static readonly int[] CombinedFallbackOrder = [2, 4, 1, 3, 5, 6, 7, 0];

    private string _deviceName = string.Empty;
    private readonly int[] _restBaseline = new int[AxisSlotCount];
    private readonly bool[] _slotEverMoved = new bool[AxisSlotCount];
    private bool _baselineValid;
    private int _autoGasSlot = -1;
    private int _autoBrakeSlot = -1;

    public int ResolvedGasSlot => _autoGasSlot;
    public int ResolvedBrakeSlot => _autoBrakeSlot;

    public void Reset()
    {
        _deviceName = string.Empty;
        Array.Clear(_restBaseline, 0, AxisSlotCount);
        Array.Clear(_slotEverMoved, 0, AxisSlotCount);
        _baselineValid = false;
        _autoGasSlot = -1;
        _autoBrakeSlot = -1;
    }

    /// <summary>
    /// Normalizes a DirectInput 0..65535 pedal axis cleanly to [0, 1] using its observed rest baseline:
    /// - Rest near 0 (normal Simagic/USB pedal): 0 -> 0.0, 65535 -> 1.0
    /// - Rest near 65535 (inverted SimPro/USB pedal): 65535 -> 0.0, 0 -> 1.0
    /// - Rest near 32767 (unused or combined axis): returns 0 until clearly deflected from rest
    /// </summary>
    public static float NormalizePedalWithAutoRestPolarity(int rawAxis, int restBaseline, bool userInvert)
    {
        float raw = System.Math.Clamp(rawAxis, 0, 65535);
        float val01;

        if (restBaseline >= 58000)
        {
            val01 = (65535f - raw) / 65535f;
        }
        else if (restBaseline <= 7500)
        {
            val01 = raw / 65535f;
        }
        else
        {
            float delta = MathF.Abs(raw - restBaseline);
            float maxSpan = System.Math.Max(12000f, System.Math.Max(restBaseline, 65535f - restBaseline));
            val01 = delta < 2200f ? 0f : System.Math.Clamp((delta - 2200f) / (maxSpan - 2200f), 0f, 1f);
        }

        if (userInvert)
            val01 = 1f - val01;

        if (val01 <= 0.02f)
            return 0f;
        return System.Math.Clamp((val01 - 0.02f) / 0.98f, 0f, 1f);
    }

    /// <summary>
    /// Samples normalized Gas and Brake pedal values from a DirectInput device's 8-axis array.
    /// Automatically discovers non-default pedal slots (e.g., Z / Rx / Ry / Rz on Simagic P1000/P2000)
    /// the moment the driver presses the pedal, while excluding the steering wheel axis on combined bases.
    /// </summary>
    public void Sample(
        string deviceName,
        ReadOnlySpan<int> rawAxes,
        int reportedAxisCount,
        bool isSeparatePedalsDevice,
        int excludedWheelAxisSlot,
        int configuredGasSlot,
        int configuredBrakeSlot,
        bool invertGas,
        bool invertBrake,
        bool needGas,
        bool needBrake,
        out bool hasGas,
        out float gasOut,
        out bool hasBrake,
        out float brakeOut)
    {
        hasGas = false;
        gasOut = 0f;
        hasBrake = false;
        brakeOut = 0f;

        if (reportedAxisCount <= 0 || rawAxes.Length < AxisSlotCount)
            return;

        if (!string.Equals(_deviceName, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            Reset();
            _deviceName = deviceName ?? string.Empty;
            for (int i = 0; i < AxisSlotCount; i++)
                _restBaseline[i] = rawAxes[i];
            _baselineValid = true;
        }

        int excludedSlot = isSeparatePedalsDevice ? -1 : System.Math.Clamp(excludedWheelAxisSlot, 0, AxisSlotCount - 1);

        // Compute deflection (without user invert) across all 8 DirectInput slots to detect active physical pedals
        Span<float> deflections = stackalloc float[AxisSlotCount];
        for (int i = 0; i < AxisSlotCount; i++)
        {
            if (i == excludedSlot)
            {
                deflections[i] = 0f;
                continue;
            }

            float d = NormalizePedalWithAutoRestPolarity(rawAxes[i], _baselineValid ? _restBaseline[i] : 0, userInvert: false);
            deflections[i] = d;
            if (d > 0.08f)
                _slotEverMoved[i] = true;
        }

        int defaultGasSlot = isSeparatePedalsDevice
            ? 0
            : System.Math.Clamp(configuredGasSlot, 0, AxisSlotCount - 1);
        int defaultBrakeSlot = isSeparatePedalsDevice
            ? 1
            : System.Math.Clamp(configuredBrakeSlot, 0, AxisSlotCount - 1);

        if (defaultGasSlot == excludedSlot)
            defaultGasSlot = 2;
        if (defaultBrakeSlot == excludedSlot)
            defaultBrakeSlot = 4;

        // Latch default slots immediately if they show physical pedal movement
        if (needGas && _autoGasSlot < 0 && _slotEverMoved[defaultGasSlot] && defaultGasSlot != _autoBrakeSlot)
            _autoGasSlot = defaultGasSlot;

        if (needBrake && _autoBrakeSlot < 0 && _slotEverMoved[defaultBrakeSlot] && defaultBrakeSlot != _autoGasSlot)
            _autoBrakeSlot = defaultBrakeSlot;

        // Auto-discover alternative DirectInput slots (e.g. Z=2, Rx=3, Ry=4, Rz=5 on Simagic P1000/P2000)
        // when the default slot has never moved and another pedal axis clearly deflects!
        if (needGas && _autoGasSlot < 0)
        {
            int[] order = isSeparatePedalsDevice ? SeparateGasFallbackOrder : CombinedFallbackOrder;
            int candidate = FindMostDeflectedSlot(order, deflections, excludedSlot, _autoBrakeSlot);
            if (candidate >= 0)
                _autoGasSlot = candidate;
        }

        if (needBrake && _autoBrakeSlot < 0)
        {
            int[] order = isSeparatePedalsDevice ? SeparateBrakeFallbackOrder : CombinedFallbackOrder;
            int candidate = FindMostDeflectedSlot(order, deflections, excludedSlot, _autoGasSlot);
            if (candidate >= 0)
                _autoBrakeSlot = candidate;
        }

        int effectiveGasSlot = _autoGasSlot >= 0 ? _autoGasSlot : defaultGasSlot;
        int effectiveBrakeSlot = _autoBrakeSlot >= 0 ? _autoBrakeSlot : defaultBrakeSlot;

        if (needGas && effectiveGasSlot >= 0 && effectiveGasSlot < AxisSlotCount && effectiveGasSlot != excludedSlot)
        {
            hasGas = true;
            gasOut = NormalizePedalWithAutoRestPolarity(
                rawAxes[effectiveGasSlot],
                _baselineValid ? _restBaseline[effectiveGasSlot] : 0,
                invertGas);
        }

        if (needBrake && effectiveBrakeSlot >= 0 && effectiveBrakeSlot < AxisSlotCount && effectiveBrakeSlot != excludedSlot && effectiveBrakeSlot != effectiveGasSlot)
        {
            hasBrake = true;
            brakeOut = NormalizePedalWithAutoRestPolarity(
                rawAxes[effectiveBrakeSlot],
                _baselineValid ? _restBaseline[effectiveBrakeSlot] : 0,
                invertBrake);
        }
    }

    private static int FindMostDeflectedSlot(int[] searchOrder, ReadOnlySpan<float> deflections, int excludedA, int excludedB)
    {
        int bestSlot = -1;
        float bestVal = 0.08f;
        foreach (int slot in searchOrder)
        {
            if (slot == excludedA || slot == excludedB || slot < 0 || slot >= AxisSlotCount)
                continue;
            if (deflections[slot] > bestVal)
            {
                bestVal = deflections[slot];
                bestSlot = slot;
            }
        }
        return bestSlot;
    }
}
