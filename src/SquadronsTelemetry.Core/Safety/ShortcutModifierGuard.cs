namespace SquadronsTelemetry.Core.Safety;

/// <summary>
/// Stateful keyboard OS-shortcut guard with independent 250 ms post-modifier holdoffs and key-release re-arm latch (HIGH-7, MED-10).
/// Prevents staggered human key releases (e.g. lifting Alt 20 ms before Shift on Alt+Shift+Tab, lifting Ctrl before F
/// on Ctrl+F, or pressing Shift+Tab for Steam Overlay) from accidentally firing Boost, Drift, Missiles, or Guns,
/// while still allowing explicit Ctrl- or Alt-bound action keys when no OTHER OS shortcut modifier/Tab is held.
/// Pure and deterministic for direct unit testing.
/// </summary>
public sealed class ShortcutModifierGuard
{
    public const double PostModifierHoldoffSeconds = 0.25;

    private readonly HashSet<int> _latchedKeys = new();
    private double _altHoldoffUntilSec = double.NegativeInfinity;
    private double _ctrlHoldoffUntilSec = double.NegativeInfinity;
    private double _winHoldoffUntilSec = double.NegativeInfinity;
    private double _tabChordHoldoffUntilSec = double.NegativeInfinity;

    public bool IsHoldoffActive(double nowSeconds) =>
        nowSeconds < _altHoldoffUntilSec ||
        nowSeconds < _ctrlHoldoffUntilSec ||
        nowSeconds < _winHoldoffUntilSec ||
        nowSeconds < _tabChordHoldoffUntilSec;

    public void Reset()
    {
        _latchedKeys.Clear();
        _altHoldoffUntilSec = double.NegativeInfinity;
        _ctrlHoldoffUntilSec = double.NegativeInfinity;
        _winHoldoffUntilSec = double.NegativeInfinity;
        _tabChordHoldoffUntilSec = double.NegativeInfinity;
    }

    /// <summary>
    /// Updates per-modifier holdoff timers for the current polling frame.
    /// Returns true if any OS shortcut modifier or Shift+Tab chord is active or within the 250 ms release holdoff.
    /// </summary>
    public bool UpdateFrame(bool altDown, bool ctrlDown, bool winDown, bool shiftDown, bool tabDown, double nowSeconds)
    {
        double until = nowSeconds + PostModifierHoldoffSeconds;
        if (altDown) _altHoldoffUntilSec = System.Math.Max(_altHoldoffUntilSec, until);
        if (ctrlDown) _ctrlHoldoffUntilSec = System.Math.Max(_ctrlHoldoffUntilSec, until);
        if (winDown) _winHoldoffUntilSec = System.Math.Max(_winHoldoffUntilSec, until);
        if (tabDown && (altDown || ctrlDown || winDown || shiftDown))
            _tabChordHoldoffUntilSec = System.Math.Max(_tabChordHoldoffUntilSec, until);

        bool anyShortcut = altDown || ctrlDown || winDown || (shiftDown && tabDown);
        return anyShortcut || IsHoldoffActive(nowSeconds);
    }

    /// <summary>
    /// Evaluates whether an action key is legitimately pressed (not part of an OS shortcut chord,
    /// not inside a relevant 250 ms post-modifier release holdoff, and not still held from a prior shortcut chord).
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
            (targetIsCtrl && tabDown) ||
            (targetIsShift && tabDown);

        double until = nowSeconds + PostModifierHoldoffSeconds;
        if (winDown) _winHoldoffUntilSec = System.Math.Max(_winHoldoffUntilSec, until);
        if (!targetIsAlt && altDown) _altHoldoffUntilSec = System.Math.Max(_altHoldoffUntilSec, until);
        if (!targetIsCtrl && ctrlDown) _ctrlHoldoffUntilSec = System.Math.Max(_ctrlHoldoffUntilSec, until);
        if (tabDown && (altDown || ctrlDown || winDown || shiftDown))
            _tabChordHoldoffUntilSec = System.Math.Max(_tabChordHoldoffUntilSec, until);

        bool holdoffApplies =
            nowSeconds < _winHoldoffUntilSec ||
            nowSeconds < _tabChordHoldoffUntilSec ||
            (!targetIsAlt && nowSeconds < _altHoldoffUntilSec) ||
            (!targetIsCtrl && nowSeconds < _ctrlHoldoffUntilSec);

        if (chordActive || holdoffApplies)
        {
            _latchedKeys.Add(keyVk);
            return false;
        }

        if (_latchedKeys.Contains(keyVk))
            return false;

        return true;
    }
}
