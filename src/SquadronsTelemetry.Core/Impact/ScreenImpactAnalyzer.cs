namespace SquadronsTelemetry.Core.Impact;

public readonly record struct ScreenImpactReading(
    float EdgeFlashScore01,
    float DirectionX,
    float DirectionY,
    bool HasShieldBarReading,
    float ShieldFill01,
    float ShieldDropAmount01);

/// <summary>
/// Pure, zero-dependency visual hit detector analyzing two lightweight signals:
/// 1) Screen-Edge Damage Flash (red/amber damage vignettes &amp; cyan/white shield flashes around all 4 screen borders,
///    providing directional left/right/top/bottom hit vectors while ignoring steady cockpit lighting via adaptive baseline).
/// 2) Optional Shield / Hull Bar Fill Watcher (tracks a user-drawn bar region and emits exact proportional drop hits
///    whenever bar fill drops abruptly while rejecting black-screen transitions and smooth recharging).
/// </summary>
public sealed class ScreenImpactAnalyzer
{
    private readonly object _lock = new();

    // Rolling slow baselines for the 4 edges (L, R, T, B)
    private bool _edgeInitialized;
    private float _baseRedL, _baseRedR, _baseRedT, _baseRedB;
    private float _baseLumaL, _baseLumaR, _baseLumaT, _baseLumaB;

    private float _heldFlashScore;
    private float _lastDirX;
    private float _lastDirY;

    // Shield/Hull bar tracking state
    private bool _shieldInitialized;
    private bool _hasShieldReading;
    private float _smoothedShieldFill;
    private float _referenceShieldFill;
    private float _heldShieldDrop;

    public void Reset()
    {
        lock (_lock)
        {
            _edgeInitialized = false;
            _baseRedL = _baseRedR = _baseRedT = _baseRedB = 0f;
            _baseLumaL = _baseLumaR = _baseLumaT = _baseLumaB = 0f;
            _heldFlashScore = 0f;
            _lastDirX = 0f;
            _lastDirY = 0f;
            ResetShieldTrackerLocked();
        }
    }

    public void ResetShieldTracker()
    {
        lock (_lock)
        {
            ResetShieldTrackerLocked();
        }
    }

    private void ResetShieldTrackerLocked()
    {
        _shieldInitialized = false;
        _hasShieldReading = false;
        _smoothedShieldFill = 0f;
        _referenceShieldFill = 0f;
        _heldShieldDrop = 0f;
    }

    /// <summary>
    /// Analyzes a downscaled BGRA32 screen frame (e.g. 64x36) for sudden red/amber/bright damage flashes along the 4 edges.
    /// </summary>
    public void AnalyzeEdgeGrid(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 8 || height < 8 || bgra.Length < width * height * 4)
            return;

        int edgeX = System.Math.Max(2, width / 7);  // ~14% left & right borders
        int edgeY = System.Math.Max(2, height / 7); // ~14% top & bottom borders

        float redL = 0, redR = 0, redT = 0, redB = 0;
        float lumL = 0, lumR = 0, lumT = 0, lumB = 0;
        int cntL = 0, cntR = 0, cntT = 0, cntB = 0;

        for (int y = 0; y < height; y++)
        {
            bool isTop = y < edgeY;
            bool isBottom = y >= height - edgeY;
            int row = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                bool isLeft = x < edgeX;
                bool isRight = x >= width - edgeX;
                if (!isLeft && !isRight && !isTop && !isBottom)
                    continue;

                int o = row + x * 4;
                float b = bgra[o] / 255f;
                float g = bgra[o + 1] / 255f;
                float r = bgra[o + 2] / 255f;

                float luma = (r + g + b) / 3f;
                // Damage redness highlights true red/orange/amber vignette flashes while scoring strictly 0 on neutral gray/white
                float redness = r > System.Math.Max(g, b)
                    ? System.Math.Max(0f, r - (g * 0.65f + b * 0.35f))
                    : 0f;

                if (isLeft)   { redL += redness; lumL += luma; cntL++; }
                if (isRight)  { redR += redness; lumR += luma; cntR++; }
                if (isTop)    { redT += redness; lumT += luma; cntT++; }
                if (isBottom) { redB += redness; lumB += luma; cntB++; }
            }
        }

        if (cntL == 0 || cntR == 0 || cntT == 0 || cntB == 0)
            return;

        redL /= cntL; redR /= cntR; redT /= cntT; redB /= cntB;
        lumL /= cntL; lumR /= cntR; lumT /= cntT; lumB /= cntB;

        lock (_lock)
        {
            if (!_edgeInitialized)
            {
                _baseRedL = redL; _baseRedR = redR; _baseRedT = redT; _baseRedB = redB;
                _baseLumaL = lumL; _baseLumaR = lumR; _baseLumaT = lumT; _baseLumaB = lumB;
                _edgeInitialized = true;
                return;
            }

            // Compute sudden positive jump over slow edge baseline
            float dL = System.Math.Max(0f, redL - _baseRedL) * 4.2f + System.Math.Max(0f, lumL - _baseLumaL) * 1.45f;
            float dR = System.Math.Max(0f, redR - _baseRedR) * 4.2f + System.Math.Max(0f, lumR - _baseLumaR) * 1.45f;
            float dT = System.Math.Max(0f, redT - _baseRedT) * 4.2f + System.Math.Max(0f, lumT - _baseLumaT) * 1.45f;
            float dB = System.Math.Max(0f, redB - _baseRedB) * 4.2f + System.Math.Max(0f, lumB - _baseLumaB) * 1.45f;

            // Reject whole-screen scene cuts (e.g. Alt+Tab to a bright desktop/browser window, WITH OR WITHOUT a dark Windows taskbar at the bottom!)
            // Evaluate uniformity across the top-3 highest-delta edges so a dark bottom taskbar does not defeat cut rejection.
            float maxDelta = System.Math.Max(System.Math.Max(dL, dR), System.Math.Max(dT, dB));
            float minDelta = System.Math.Min(System.Math.Min(dL, dR), System.Math.Min(dT, dB));
            float meanDelta = 0.25f * (dL + dR + dT + dB);
            float redMean = 0.25f * (
                System.Math.Max(0f, redL - _baseRedL) +
                System.Math.Max(0f, redR - _baseRedR) +
                System.Math.Max(0f, redT - _baseRedT) +
                System.Math.Max(0f, redB - _baseRedB));

            // Sort the 4 edge deltas descending to inspect the 3 brightest edges (ignoring e.g. a dark taskbar edge)
            float thirdHighestDelta;
            {
                Span<float> sorted = [dL, dR, dT, dB];
                sorted.Sort();
                thirdHighestDelta = sorted[1]; // 2nd smallest == 3rd highest of 4 edges
            }

            // Reject whole-screen & browser scene cuts (e.g. Alt+Tab to bright desktop/browser, with dark bottom taskbar
            // OR with BOTH a dark title/tab bar at top AND a dark taskbar at bottom leaving symmetric left/right bright edges!)
            bool symmetricHorizontalBrightCut = dL > 0.45f && dR > 0.45f && MathF.Abs(dL - dR) < 0.28f;
            bool symmetricVerticalBrightCut = dT > 0.45f && dB > 0.45f && MathF.Abs(dT - dB) < 0.28f;

            bool isUniformBrightCut =
                redMean <= 0.045f &&
                ((minDelta > 0.35f && (maxDelta - minDelta) < 0.28f) ||
                 (thirdHighestDelta > 0.45f && (maxDelta - thirdHighestDelta) < 0.28f) ||
                 symmetricHorizontalBrightCut ||
                 symmetricVerticalBrightCut);

            if (isUniformBrightCut)
            {
                // Snap baselines immediately to the new window luminance so slow adaptation cannot
                // cross thresholds ~640 ms later and emit a delayed phantom flash!
                _baseRedL = redL; _baseRedR = redR; _baseRedT = redT; _baseRedB = redB;
                _baseLumaL = lumL; _baseLumaR = lumR; _baseLumaT = lumT; _baseLumaB = lumB;
                return;
            }

            // Strong red vignette can be uniform all around the border; non-red flashes require directional spike
            float score = redMean > 0.045f
                ? System.Math.Clamp(meanDelta * 0.75f + maxDelta * 0.55f, 0f, 1f)
                : System.Math.Clamp(maxDelta * 0.72f, 0f, 1f);

            // Slowly adapt baselines (~0.8s at 25 Hz) so persistent red nebulae/cockpits settle cleanly
            const float baseAlpha = 0.08f;
            _baseRedL += (redL - _baseRedL) * baseAlpha;
            _baseRedR += (redR - _baseRedR) * baseAlpha;
            _baseRedT += (redT - _baseRedT) * baseAlpha;
            _baseRedB += (redB - _baseRedB) * baseAlpha;
            _baseLumaL += (lumL - _baseLumaL) * baseAlpha;
            _baseLumaR += (lumR - _baseLumaR) * baseAlpha;
            _baseLumaT += (lumT - _baseLumaT) * baseAlpha;
            _baseLumaB += (lumB - _baseLumaB) * baseAlpha;

            if (score > _heldFlashScore)
            {
                _heldFlashScore = score;
                // Left edge flash -> push rig/stick right (+X); Right edge flash -> push left (-X)
                float horizSum = dL + dR + 0.05f;
                float vertSum = dT + dB + 0.05f;
                _lastDirX = System.Math.Clamp((dL - dR) / horizSum, -1f, 1f);
                _lastDirY = System.Math.Clamp((dT - dB) / vertSum, -1f, 1f);
            }
        }
    }

    /// <summary>
    /// Analyzes a BGRA32 capture of the user's selected Shield or Hull Bar region and tracks live fill ratio (0..1).
    /// Automatically supports horizontal or vertical bars of any bright/colored HUD hue (cyan, blue, green, yellow, red).
    /// </summary>
    public void AnalyzeShieldBar(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width < 4 || height < 2 || bgra.Length < width * height * 4)
            return;

        bool horizontal = width >= height;
        int primaryLen = horizontal ? width : height;
        int secondaryLen = horizontal ? height : width;

        // Compute average luminance/saturation along the bar axis to count "lit" slices
        int litSlices = 0;
        float totalLuma = 0f;
        float totalSat = 0f;

        for (int i = 0; i < primaryLen; i++)
        {
            float sliceScore = 0f;
            for (int j = 0; j < secondaryLen; j++)
            {
                int x = horizontal ? i : j;
                int y = horizontal ? j : i;
                int o = (y * width + x) * 4;
                float b = bgra[o] / 255f;
                float g = bgra[o + 1] / 255f;
                float r = bgra[o + 2] / 255f;

                float maxC = System.Math.Max(r, System.Math.Max(g, b));
                float minC = System.Math.Min(r, System.Math.Min(g, b));
                float sat = maxC - minC;
                float luma = (r + g + b) / 3f;
                totalLuma += luma;
                totalSat += sat;

                // Lit HUD bar pixels are either reasonably bright OR noticeably colorful (saturated)
                float pixelLit = System.Math.Max(luma, maxC * 0.70f + sat * 0.55f);
                sliceScore += pixelLit;
            }

            sliceScore /= secondaryLen;
            if (sliceScore >= 0.32f)
                litSlices++;
        }

        float avgLuma = totalLuma / (primaryLen * secondaryLen);
        float avgSat = totalSat / (primaryLen * secondaryLen);
        float fill = (float)litSlices / primaryLen;

        lock (_lock)
        {
            // Reject pitch-black loading screens AND dark-mode desktop/IDE/Discord Alt-Tab cutouts
            // (where an active HUD bar collapses straight to ~0% with low luminance & low color saturation)
            if (_shieldInitialized && _smoothedShieldFill > 0.15f &&
                (avgLuma < 0.015f || (fill < 0.02f && avgLuma < 0.22f && avgSat < 0.08f)))
            {
                return;
            }

            _hasShieldReading = true;

            if (!_shieldInitialized)
            {
                _smoothedShieldFill = fill;
                _referenceShieldFill = fill;
                _shieldInitialized = true;
                return;
            }

            // Fast smoothing eliminates single-frame HUD flicker while remaining responsive (< 60 ms)
            _smoothedShieldFill += (fill - _smoothedShieldFill) * 0.55f;

            // Detect sudden drop below reference fill
            float drop = _referenceShieldFill - _smoothedShieldFill;
            if (drop > 0.01f)
            {
                _heldShieldDrop = System.Math.Max(_heldShieldDrop, drop);
                // Slowly pull reference down toward new post-hit level so a second hit registers cleanly too!
                _referenceShieldFill += (_smoothedShieldFill - _referenceShieldFill) * 0.35f;
            }
            else
            {
                // Shield recharging or stable -> track upward cleanly without triggering
                _referenceShieldFill += (_smoothedShieldFill - _referenceShieldFill) * 0.40f;
            }
        }
    }

    public ScreenImpactReading SampleAndDecay(float dt)
    {
        lock (_lock)
        {
            float flash = _heldFlashScore;
            float drop = _heldShieldDrop;
            _heldFlashScore *= MathF.Exp(-dt * 9f);
            _heldShieldDrop = 0f; // Consume discrete shield drop once per step

            return new ScreenImpactReading(
                EdgeFlashScore01: flash,
                DirectionX: _lastDirX,
                DirectionY: _lastDirY,
                HasShieldBarReading: _hasShieldReading,
                ShieldFill01: _smoothedShieldFill,
                ShieldDropAmount01: drop);
        }
    }
}
