namespace SquadronsTelemetry.Core.Safety;

/// <summary>
/// Stateful keyboard OS-shortcut guard with a 250 ms post-modifier holdoff and key-release re-arm latch (HIGH-7).
/// Prevents staggered human key releases (e.g. lifting Alt 20 ms before Shift on Alt+Shift+Tab, lifting Ctrl before F
/// on Ctrl+F, or pressing Shift+Tab for Steam Overlay) from accidentally firing Boost, Drift, Missiles, or Guns.
/// Pure and deterministic for direct unit testing.
/// </summary>
public sealed class ShortcutModifierGuard
{
    public const double PostModifierHoldoffSeconds = 0.25;

    private readonly HashSet<int> _latchedKeys = new();
    private double _holdoffUntilSec = double.NegativeInfinity;

    public bool IsHoldoffActive(double nowSeconds) => nowSeconds < _holdoffUntilSec;

    public void Reset()
    {
        _latchedKeys.Clear();
        _holdoffUntilSec = double.NegativeInfinity;
    }

    /// <summary>
    /// Updates the modifier holdoff timer for the current polling frame.
    /// Returns true if any OS shortcut modifier or Shift+Tab chord is active or within the 250 ms release holdoff.
    /// </summary>
    public bool UpdateFrame(bool altDown, bool ctrlDown, bool winDown, bool shiftDown, bool tabDown, double nowSeconds)
    {
        bool anyShortcut = altDown || ctrlDown || winDown || (shiftDown && tabDown);
        if (anyShortcut)
            _holdoffUntilSec = nowSeconds + PostModifierHoldoffSeconds;

        return anyShortcut || nowSeconds < _holdoffUntilSec;
    }

    /// <summary>
    /// Evaluates whether an action key is legitimately pressed (not part of an OS shortcut chord,
    /// not inside the 250 ms post-modifier release holdoff, and not still held from a prior shortcut chord).
    /// </summary>
    public bool EvaluateActionKey(
        int keyVk,
        bool keyIsDown,
        bool altDown,
        bool ctrlDown,
        bool winDown,
        bool shiftDown,
        bool tabDown,
        double nowSeconds)
    {
        if (keyVk <= 0)
            return false;

        if (!keyIsDown)
        {
            _latchedKeys.Remove(keyVk);
            return false;
        }

        bool targetIsAlt = keyVk is 0x12 or 0xA4 or 0xA5;
        bool targetIsCtrl = keyVk is 0x11 or 0xA2 or 0xA3;
        bool targetIsShift = keyVk is 0x10 or 0xA0 or 0xA1;

        bool chordActive =
            winDown ||
            (!targetIsAlt && altDown) ||
            (targetIsAlt && tabDown) ||
            (!targetIsCtrl && ctrlDown) ||
            (targetIsShift && tabDown);

        if (chordActive)
            _holdoffUntilSec = System.Math.Max(_holdoffUntilSec, nowSeconds + PostModifierHoldoffSeconds);

        if (chordActive || nowSeconds < _holdoffUntilSec)
        {
            _latchedKeys.Add(keyVk);
            return false;
        }

        if (_latchedKeys.Contains(keyVk))
            return false;

        return true;
    }
}
