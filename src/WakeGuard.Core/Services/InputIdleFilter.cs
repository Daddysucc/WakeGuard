namespace WakeGuard.Core.Services;

/// <summary>
/// Hardens supplemental keyboard/mouse polling against phantom input from toggle/lock keys,
/// IME/Kana keys, unassigned/reserved VK codes, and unrelated-process volatile LSB flags.
/// Primary idle truth remains <c>GetLastInputInfo</c> + XInput.
/// </summary>
public static class InputIdleFilter
{
    public const short KeyCurrentlyDownMask = unchecked((short)0x8000);

    public static bool IsKeyCurrentlyDown(short asyncKeyState) =>
        (asyncKeyState & KeyCurrentlyDownMask) != 0;

    /// <summary>
    /// Allows ONLY standard physical keyboard virtual-key codes, excluding toggle/lock keys
    /// (<c>VK_CAPITAL</c>, <c>VK_NUMLOCK</c>, <c>VK_SCROLL</c>), IME/Kana/Process keys, mouse VKs,
    /// media/browser/app-launch keys, and reserved/unassigned VK ranges.
    /// </summary>
    public static bool IsStandardPhysicalInputVirtualKey(int vk) => vk switch
    {
        0x08 => true, // Backspace
        0x09 => true, // Tab
        0x0D => true, // Enter
        >= 0x10 and <= 0x12 => true, // Shift, Ctrl, Alt (generic)
        0x13 => true, // Pause
        0x1B => true, // Esc
        0x20 => true, // Space
        >= 0x21 and <= 0x28 => true, // PageUp..Down arrow
        >= 0x2C and <= 0x2E => true, // PrintScreen, Insert, Delete
        >= 0x30 and <= 0x39 => true, // 0-9
        >= 0x41 and <= 0x5A => true, // A-Z
        0x5B or 0x5C => true, // Left/Right Windows
        >= 0x60 and <= 0x6F => true, // Numpad 0..Divide
        >= 0x70 and <= 0x87 => true, // F1..F24
        >= 0xA0 and <= 0xA5 => true, // Left/Right Shift, Ctrl, Alt
        >= 0xBA and <= 0xC0 => true, // OEM 1..3
        >= 0xDB and <= 0xDF => true, // OEM 4..8
        0xE2 => true, // OEM 102
        _ => false
    };

    /// <summary>
    /// Tracks edge-triggered key-down transitions (<c>false -> true</c>) on standard physical keys
    /// using strictly the <c>0x8000</c> down bit so stuck/synthetic state or background toggles never
    /// pin Effective Idle at 00:00.
    /// </summary>
    public sealed class PhysicalKeyTransitionTracker
    {
        private static readonly int[] PhysicalVks = Enumerable
            .Range(0, 256)
            .Where(IsStandardPhysicalInputVirtualKey)
            .ToArray();

        private readonly bool[] _wasDown = new bool[256];
        private bool _primed;

        public void Reset()
        {
            Array.Clear(_wasDown);
            _primed = false;
        }

        public bool DetectNewKeyDownTransition(Func<int, short> getAsyncKeyState)
        {
            var newDown = false;
            foreach (var vk in PhysicalVks)
            {
                var isDown = IsKeyCurrentlyDown(getAsyncKeyState(vk));
                if (_primed && isDown && !_wasDown[vk])
                {
                    newDown = true;
                }
                _wasDown[vk] = isDown;
            }

            _primed = true;
            return newDown;
        }

        public static bool DetectActiveMouseButton(Func<int, short> getAsyncKeyState) =>
            IsKeyCurrentlyDown(getAsyncKeyState(0x01))
            || IsKeyCurrentlyDown(getAsyncKeyState(0x02))
            || IsKeyCurrentlyDown(getAsyncKeyState(0x04))
            || IsKeyCurrentlyDown(getAsyncKeyState(0x05))
            || IsKeyCurrentlyDown(getAsyncKeyState(0x06));
    }

    /// <summary>
    /// Tracks XInput gamepad state deltas so real play resets controller idle cleanly,
    /// while stuck/drifting thumbsticks or resting controllers stop pinning idle past a bounded hold window.
    /// </summary>
    public sealed class XInputActivityTracker
    {
        public readonly record struct PadState(
            uint PacketNumber,
            ushort Buttons,
            byte LeftTrigger,
            byte RightTrigger,
            short ThumbLX,
            short ThumbLY,
            short ThumbRX,
            short ThumbRY);

        private const int StickDeadzone = 6000;
        private const int StickMovementDeltaThreshold = 2500;
        private const int TriggerDeadzone = 30;
        private const int TriggerDeltaThreshold = 15;
        private static readonly TimeSpan MaxStaticHoldWindow = TimeSpan.FromSeconds(20);

        private readonly PadState?[] _prevStates = new PadState?[4];
        private DateTimeOffset _lastDeltaActivityUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastControllerActivityUtc = DateTimeOffset.MinValue;

        public void Reset()
        {
            Array.Clear(_prevStates);
            _lastDeltaActivityUtc = DateTimeOffset.MinValue;
            _lastControllerActivityUtc = DateTimeOffset.MinValue;
        }

        public TimeSpan Update(ReadOnlySpan<PadState?> slots, DateTimeOffset nowUtc, out bool anyConnected)
        {
            anyConnected = false;
            var anyStateChanged = false;
            var anyHeldPastDeadzone = false;

            for (var i = 0; i < 4 && i < slots.Length; i++)
            {
                if (slots[i] is not { } cur)
                {
                    _prevStates[i] = null;
                    continue;
                }

                anyConnected = true;
                var prev = _prevStates[i];
                _prevStates[i] = cur;

                var significantNow = IsSignificant(cur);
                if (significantNow)
                {
                    anyHeldPastDeadzone = true;
                }

                if (prev is null)
                {
                    // Initial plug/poll with non-zero displacement: treat as neutral baseline rather than infinite hold
                    continue;
                }

                if (cur.PacketNumber != prev.Value.PacketNumber && HasMeaningfulChange(prev.Value, cur))
                {
                    anyStateChanged = true;
                }
            }

            if (!anyConnected)
            {
                return TimeSpan.MaxValue;
            }

            if (_lastControllerActivityUtc == DateTimeOffset.MinValue)
            {
                _lastControllerActivityUtc = nowUtc;
                _lastDeltaActivityUtc = nowUtc;
            }

            if (anyStateChanged)
            {
                _lastDeltaActivityUtc = nowUtc;
                _lastControllerActivityUtc = nowUtc;
            }
            else if (anyHeldPastDeadzone
                     && _lastDeltaActivityUtc != DateTimeOffset.MinValue
                     && nowUtc - _lastDeltaActivityUtc <= MaxStaticHoldWindow)
            {
                // Bounded continuous hold for deliberate held input (e.g. holding trigger/stick),
                // stopping after MaxStaticHoldWindow if state freezes completely (drift/couch rest).
                _lastControllerActivityUtc = nowUtc;
            }

            return nowUtc >= _lastControllerActivityUtc
                ? nowUtc - _lastControllerActivityUtc
                : TimeSpan.Zero;
        }

        public static bool IsSignificant(PadState pad) =>
            pad.Buttons != 0
            || pad.LeftTrigger > TriggerDeadzone
            || pad.RightTrigger > TriggerDeadzone
            || Math.Abs((int)pad.ThumbLX) > StickDeadzone
            || Math.Abs((int)pad.ThumbLY) > StickDeadzone
            || Math.Abs((int)pad.ThumbRX) > StickDeadzone
            || Math.Abs((int)pad.ThumbRY) > StickDeadzone;

        private static bool HasMeaningfulChange(PadState prev, PadState cur) =>
            cur.Buttons != prev.Buttons
            || Math.Abs(cur.LeftTrigger - prev.LeftTrigger) >= TriggerDeltaThreshold
            || Math.Abs(cur.RightTrigger - prev.RightTrigger) >= TriggerDeltaThreshold
            || Math.Abs((int)cur.ThumbLX - prev.ThumbLX) >= StickMovementDeltaThreshold
            || Math.Abs((int)cur.ThumbLY - prev.ThumbLY) >= StickMovementDeltaThreshold
            || Math.Abs((int)cur.ThumbRX - prev.ThumbRX) >= StickMovementDeltaThreshold
            || Math.Abs((int)cur.ThumbRY - prev.ThumbRY) >= StickMovementDeltaThreshold;
    }

    public readonly record struct CursorInputEvaluation(
        double AnchorDistancePx,
        bool IsMouseActivity,
        bool IgnoredAsJitter,
        bool IsKeyboardOrWheelActivity);

    /// <summary>
    /// Classifies cursor movement within jitter tolerance vs stationary off-anchor rests so
    /// resting 1–12 px away from anchor never blocks keyboard keystrokes or mouse-wheel scroll resets.
    /// </summary>
    public static CursorInputEvaluation EvaluateCursorAndInput(
        int cx,
        int cy,
        int tolerancePx,
        bool mouseButtonsDown,
        bool keyboardDown,
        bool inputTickAdvanced,
        ref int anchorX,
        ref int anchorY,
        ref int prevX,
        ref int prevY)
    {
        var dx = cx - anchorX;
        var dy = cy - anchorY;
        var distPx = Math.Sqrt(dx * dx + dy * dy);
        var movedSincePrev = cx != prevX || cy != prevY;
        prevX = cx;
        prevY = cy;

        bool isMouseActivity;
        bool ignoredJitter;
        if (mouseButtonsDown || distPx > tolerancePx)
        {
            isMouseActivity = true;
            anchorX = cx;
            anchorY = cy;
            ignoredJitter = false;
        }
        else if (movedSincePrev)
        {
            isMouseActivity = false;
            ignoredJitter = true;
        }
        else
        {
            isMouseActivity = false;
            ignoredJitter = false;
        }

        var isKeyboardOrWheel = keyboardDown || (inputTickAdvanced && !mouseButtonsDown && !ignoredJitter);
        return new CursorInputEvaluation(distPx, isMouseActivity, ignoredJitter, isKeyboardOrWheel);
    }
}
