namespace AgyClip.Services;

/// <summary>
/// Pure deterministic state machine detecting a clean double-tap of Left/Right Alt
/// while rejecting Alt+Tab, Alt+Key chords, auto-repeat holds, slow taps, and triple-tap bursts.
/// </summary>
public sealed class DoubleTapAltDetector
{
    public const long MaxTapHoldMs = 350;
    public const long MaxInterTapGapMs = 420;
    public const long CooldownMs = 480;

    private const uint VkMenu = 0x12;
    private const uint VkLMenu = 0xA4;
    private const uint VkRMenu = 0xA5;

    private readonly object _lock = new();
    private bool _isAltDown;
    private bool _otherKeyDuringAlt;
    private long _currentAltDownMs;
    private long _firstTapUpMs;
    private long _lastTriggerMs = long.MinValue;

    public static bool IsAltKey(uint vkCode) =>
        vkCode is VkLMenu or VkRMenu or VkMenu;

    public bool ProcessKeyEvent(uint vkCode, bool isKeyDown, long timestampMs)
    {
        lock (_lock)
        {
            if (!IsAltKey(vkCode))
            {
                if (isKeyDown)
                {
                    _otherKeyDuringAlt = true;
                    _firstTapUpMs = 0;
                }
                return false;
            }

            if (isKeyDown)
            {
                // Ignore keyboard auto-repeat while Alt is already held down
                if (_isAltDown)
                    return false;

                _isAltDown = true;
                _otherKeyDuringAlt = false;
                _currentAltDownMs = timestampMs;

                if (_firstTapUpMs > 0 && (timestampMs - _firstTapUpMs) > MaxInterTapGapMs)
                    _firstTapUpMs = 0;

                return false;
            }

            // Alt key-up
            if (!_isAltDown)
                return false;

            _isAltDown = false;
            long holdMs = timestampMs - _currentAltDownMs;
            bool wasCleanTap = !_otherKeyDuringAlt && holdMs >= 0 && holdMs <= MaxTapHoldMs;
            _otherKeyDuringAlt = false;

            if (!wasCleanTap)
            {
                _firstTapUpMs = 0;
                return false;
            }

            if (_firstTapUpMs > 0 && (_currentAltDownMs - _firstTapUpMs) <= MaxInterTapGapMs)
            {
                _firstTapUpMs = 0;
                if (_lastTriggerMs != long.MinValue && (timestampMs - _lastTriggerMs) < CooldownMs)
                    return false;

                _lastTriggerMs = timestampMs;
                return true;
            }

            _firstTapUpMs = timestampMs;
            return false;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _isAltDown = false;
            _otherKeyDuringAlt = false;
            _currentAltDownMs = 0;
            _firstTapUpMs = 0;
        }
    }
}
