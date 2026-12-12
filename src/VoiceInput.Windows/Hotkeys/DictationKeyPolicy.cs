namespace VoiceInput.Windows.Hotkeys;

public enum DictationKeyDecision
{
    /// <summary>Not a dictation key gesture: let Windows and the foreground application handle it.</summary>
    PassThrough,

    /// <summary>Key repeat or matching key-up of an already intercepted Win+H: swallow without re-triggering.</summary>
    SwallowOnly,

    /// <summary>First Win+H key-down: swallow H, send a harmless mask key to suppress Start Menu, and toggle dictation.</summary>
    SwallowAndTriggerWithMask,
}

/// <summary>
/// Pure state machine for intercepting the standard Windows dictation shortcut (Win+H / dedicated keyboard
/// dictation key) inside a low-level keyboard hook. Tracks modifier state directly from hook events so
/// single-packet hardware chords (LWin+H sent microseconds apart) are caught reliably, while cross-checking
/// live OS key state for older timestamps so a missed Win-up (UAC, Lock screen) can never get stuck.
/// </summary>
public sealed class DictationKeyPolicy
{
    public const int VirtualKeyLWin = 0x5B;
    public const int VirtualKeyRWin = 0x5C;
    public const int VirtualKeyShift = 0x10;
    public const int VirtualKeyControl = 0x11;
    public const int VirtualKeyAlt = 0x12;
    public const int VirtualKeyLShift = 0xA0;
    public const int VirtualKeyRShift = 0xA1;
    public const int VirtualKeyLControl = 0xA2;
    public const int VirtualKeyRControl = 0xA3;
    public const int VirtualKeyLAlt = 0xA4;
    public const int VirtualKeyRAlt = 0xA5;
    public const int VirtualKeyH = 0x48;

    /// <summary>Unassigned VK used to tell Windows shell that Win was part of a chord, preventing Start Menu on Win-up.</summary>
    public const ushort MaskVirtualKey = 0xE8;

    /// <summary>Marker written to dwExtraInfo on our synthetic mask key so our own hook passes it straight through.</summary>
    public static readonly nuint MaskKeyExtraInfo = 0x56494D4B;

    private static readonly TimeSpan FreshModifierWindow = TimeSpan.FromMilliseconds(250);

    private readonly Func<int, bool> isKeyDownNow;
    private readonly Func<TimeSpan> clock;
    private readonly object sync = new();

    private bool enabled;
    private bool hSwallowed;
    private TimeSpan? leftWinDownAt;
    private TimeSpan? rightWinDownAt;
    private TimeSpan? leftCtrlDownAt;
    private TimeSpan? rightCtrlDownAt;
    private TimeSpan? leftShiftDownAt;
    private TimeSpan? rightShiftDownAt;
    private TimeSpan? leftAltDownAt;
    private TimeSpan? rightAltDownAt;

    public DictationKeyPolicy(
        Func<int, bool> isKeyDownNow,
        Func<TimeSpan> clock,
        bool enabled = true)
    {
        this.isKeyDownNow = isKeyDownNow ?? throw new ArgumentNullException(nameof(isKeyDownNow));
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        this.enabled = enabled;
    }

    public bool Enabled
    {
        get
        {
            lock (sync)
            {
                return enabled;
            }
        }
        set
        {
            lock (sync)
            {
                enabled = value;
                if (!value)
                {
                    ClearModifiers();
                }
            }
        }
    }

    /// <summary>Clears tracked modifier state after power resume, session unlock, or hook reinstall.</summary>
    public void Reset()
    {
        lock (sync)
        {
            ClearModifiers();
            hSwallowed = false;
        }
    }

    public DictationKeyDecision HandleKeyEvent(int virtualKey, bool isKeyDown, nuint extraInfo = 0)
    {
        if (extraInfo == MaskKeyExtraInfo)
        {
            return DictationKeyDecision.PassThrough;
        }

        var now = clock();
        lock (sync)
        {
            if (TryUpdateModifier(virtualKey, isKeyDown, now))
            {
                return DictationKeyDecision.PassThrough;
            }

            if (virtualKey != VirtualKeyH)
            {
                return DictationKeyDecision.PassThrough;
            }

            if (!isKeyDown)
            {
                if (!hSwallowed)
                {
                    return DictationKeyDecision.PassThrough;
                }

                hSwallowed = false;
                return DictationKeyDecision.SwallowOnly;
            }

            if (!enabled)
            {
                return DictationKeyDecision.PassThrough;
            }

            if (hSwallowed)
            {
                // Auto-repeat while the user holds Win+H: swallow silently without double-triggering.
                return DictationKeyDecision.SwallowOnly;
            }

            var winHeld = IsModifierHeld(ref leftWinDownAt, VirtualKeyLWin, now)
                || IsModifierHeld(ref rightWinDownAt, VirtualKeyRWin, now);
            if (!winHeld)
            {
                return DictationKeyDecision.PassThrough;
            }

            var otherModifierHeld =
                IsModifierHeld(ref leftCtrlDownAt, VirtualKeyLControl, now) ||
                IsModifierHeld(ref rightCtrlDownAt, VirtualKeyRControl, now) ||
                IsModifierHeld(ref leftShiftDownAt, VirtualKeyLShift, now) ||
                IsModifierHeld(ref rightShiftDownAt, VirtualKeyRShift, now) ||
                IsModifierHeld(ref leftAltDownAt, VirtualKeyLAlt, now) ||
                IsModifierHeld(ref rightAltDownAt, VirtualKeyRAlt, now) ||
                isKeyDownNow(VirtualKeyControl) ||
                isKeyDownNow(VirtualKeyShift) ||
                isKeyDownNow(VirtualKeyAlt);
            if (otherModifierHeld)
            {
                return DictationKeyDecision.PassThrough;
            }

            hSwallowed = true;
            return DictationKeyDecision.SwallowAndTriggerWithMask;
        }
    }

    private bool TryUpdateModifier(int virtualKey, bool isKeyDown, TimeSpan now)
    {
        TimeSpan? stamp = isKeyDown ? now : null;
        switch (virtualKey)
        {
            case VirtualKeyLWin:
                leftWinDownAt = stamp;
                return true;
            case VirtualKeyRWin:
                rightWinDownAt = stamp;
                return true;
            case VirtualKeyLControl:
                leftCtrlDownAt = stamp;
                return true;
            case VirtualKeyRControl:
                rightCtrlDownAt = stamp;
                return true;
            case VirtualKeyLShift:
                leftShiftDownAt = stamp;
                return true;
            case VirtualKeyRShift:
                rightShiftDownAt = stamp;
                return true;
            case VirtualKeyLAlt:
                leftAltDownAt = stamp;
                return true;
            case VirtualKeyRAlt:
                rightAltDownAt = stamp;
                return true;
            default:
                return false;
        }
    }

    private bool IsModifierHeld(ref TimeSpan? downAt, int virtualKey, TimeSpan now)
    {
        if (downAt is { } timestamp)
        {
            // A hardware chord can deliver LWin and H in the same HID report, microseconds before
            // GetAsyncKeyState updates. Trust fresh hook timestamps; cross-check older ones against the OS.
            if (now - timestamp <= FreshModifierWindow && now >= timestamp)
            {
                return true;
            }

            if (isKeyDownNow(virtualKey))
            {
                return true;
            }

            // Missed key-up (for example during UAC or Lock screen): self-heal instead of getting stuck.
            downAt = null;
            return false;
        }

        return isKeyDownNow(virtualKey);
    }

    private void ClearModifiers()
    {
        leftWinDownAt = null;
        rightWinDownAt = null;
        leftCtrlDownAt = null;
        rightCtrlDownAt = null;
        leftShiftDownAt = null;
        rightShiftDownAt = null;
        leftAltDownAt = null;
        rightAltDownAt = null;
    }
}
