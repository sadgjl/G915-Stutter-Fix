using System;
using System.Collections.Generic;

namespace KeyboardRepeatFilter
{
    // What the hook wrapper should do with one input event.
    internal enum DebounceDecision
    {
        // Let the event through to the OS untouched.
        Pass,
        // Drop the event (a bounce, or the key-up paired with a dropped bounce).
        Swallow,
        // BlockRelease only: withhold this key-up and start its release timer;
        // the wrapper re-emits it if no bounce down cancels it first.
        DeferUp,
    }

    internal struct DebounceResult
    {
        public DebounceDecision Decision;
        // True when a previously deferred key-up was cancelled by this event,
        // so the wrapper must disarm that key's release timer.
        public bool CancelReleaseTimer;
        // True when this event was filtered as chatter and should be logged
        // at Trace level ("filtered" in BlockRepress, "release-held" in
        // BlockRelease).
        public bool LogFiltered;
        // For a key-down that followed this key's key-up within 200 ms: the
        // up->down gap in milliseconds, else -1. Diagnostics only (threshold
        // calibration); it never influences the decision.
        public double GapMs;

        public static DebounceResult Pass(bool cancelTimer = false, double gapMs = -1) =>
            new DebounceResult { Decision = DebounceDecision.Pass, CancelReleaseTimer = cancelTimer, GapMs = gapMs };

        public static DebounceResult Swallow(bool logFiltered = false, bool cancelTimer = false, double gapMs = -1) =>
            new DebounceResult
            {
                Decision = DebounceDecision.Swallow,
                LogFiltered = logFiltered,
                CancelReleaseTimer = cancelTimer,
                GapMs = gapMs,
            };

        public static DebounceResult DeferUp() =>
            new DebounceResult { Decision = DebounceDecision.DeferUp, GapMs = -1 };
    }

    // The pure keyboard debounce state machine, extracted from
    // KeyboardHookFilter so it can be unit-tested without Windows: no hook, no
    // timers, no SendInput, no clock of its own. The wrapper feeds it events
    // with a timestamp (in ticks, at the frequency given to the constructor)
    // and acts on the returned decision; deferred key-ups are claimed back
    // through TryClaimPendingUp / ClaimAllPendingUps when the wrapper's timer
    // fires or the filter stops.
    //
    // Threading: Process is called from the single hook thread. The claim
    // methods may run on timer/UI threads, so BlockRelease state is guarded
    // by _sync exactly as it was inside the hook filter; BlockRepress state
    // is hook-thread-only and stays lock-free.
    internal sealed class KeyboardDebounceEngine
    {
        // CapsLock virtual-key code. CapsLock is a toggle key: withholding or
        // swallowing one of its events (which either filter mode can do) leaves
        // the OS toggle state and the keyboard LED out of sync until the app
        // restarts. It is never a key you "repeat", so it is excluded from
        // filtering outright, unconditionally and with no config switch.
        private const int VkCapital = 0x14;

        // Burst-bypass tuning (only consulted when FilterConfig.BurstBypass is
        // on). A gap shorter than this between consecutive key-downs of any key
        // counts as machine-speed; this many such gaps in a row switches the
        // bypass on. Three keys inside ~50ms (two sub-25ms gaps) is roughly
        // 3600 WPM, far beyond any human yet comfortably slower than a hardware
        // token, so a normal keyboard never trips it while a YubiKey engages it
        // within the first few characters.
        private const double BurstGapMs = 25.0;
        private const int BurstMinStreak = 2;

        private readonly long _ticksPerSecond;
        private readonly bool _blockRelease;
        private readonly bool _filterSynthetic;
        private readonly long[] _lastUpTicks = new long[256];
        private readonly bool[] _isPressed = new bool[256];
        // BlockRepress-mode state: when a bounce key-down is swallowed, its
        // matching key-up must be swallowed too, otherwise the OS is left with
        // an unmatched key-up. For modifiers (Shift especially) that
        // unbalanced stream can arm Windows accessibility shortcuts such as
        // Sticky Keys.
        private readonly bool[] _swallowNextUp = new bool[256];
        private readonly bool[] _excludedKeys = new bool[256];
        private readonly double[] _thresholdTicksByVk = new double[256];
        private readonly int[] _thresholdMsByVk = new int[256];

        // BlockRelease-mode state. A deferred key-up is withheld until either a
        // bounce key-down cancels it or its timer fires and re-emits the up.
        private readonly object _sync = new object();
        private readonly bool[] _pendingUp = new bool[256];
        private readonly bool[] _pendingExtended = new bool[256];
        private readonly uint[] _pendingScan = new uint[256];
        private readonly long[] _pendingUpTicks = new long[256];

        // Burst-bypass state (opt-in). While a machine-speed stream of
        // key-downs is in progress, filtering is suspended so a hardware
        // token's repeated characters are not dropped. All inert when
        // _burstBypass is false.
        private readonly bool _burstBypass;
        private readonly long _burstGapTicks;
        private long _lastDownTicks;
        private int _rapidStreak;
        private bool _inBurst;

        // Resolves thresholds and exclusions from config. Unrecognized key
        // names are collected into unresolved for the caller to log; they are
        // ignored, as before.
        public KeyboardDebounceEngine(FilterConfig config, long ticksPerSecond, out List<string> unresolved)
        {
            _ticksPerSecond = ticksPerSecond;
            _blockRelease = string.Equals(config.FilterMode, "BlockRelease", StringComparison.OrdinalIgnoreCase);
            _filterSynthetic = config.FilterSyntheticKeys;

            _burstBypass = config.BurstBypass;
            _burstGapTicks = (long)(ticksPerSecond * BurstGapMs / 1000.0);

            var defaultThresholdTicks = ticksPerSecond * config.MinRepeatIntervalMs / 1000.0;
            var defaultThresholdMs = Math.Max(1, (int)Math.Ceiling(config.MinRepeatIntervalMs));
            for (var i = 0; i < _thresholdTicksByVk.Length; i++)
            {
                _thresholdTicksByVk[i] = defaultThresholdTicks;
                _thresholdMsByVk[i] = defaultThresholdMs;
            }

            unresolved = new List<string>();

            if (config.PerKeyMinRepeatIntervalMs != null)
            {
                foreach (var kvp in config.PerKeyMinRepeatIntervalMs)
                {
                    if (kvp.Value < 0)
                    {
                        continue;
                    }

                    var codes = KeyTokenResolver.Resolve(kvp.Key);
                    if (codes.Count == 0)
                    {
                        unresolved.Add(kvp.Key);
                        continue;
                    }

                    foreach (var vk in codes)
                    {
                        if (vk >= 0 && vk < _thresholdTicksByVk.Length)
                        {
                            _thresholdTicksByVk[vk] = ticksPerSecond * kvp.Value / 1000.0;
                            _thresholdMsByVk[vk] = Math.Max(1, (int)Math.Ceiling(kvp.Value));
                        }
                    }
                }
            }

            // Legacy numeric exclusions.
            if (config.ExcludedVkCodes != null)
            {
                foreach (var vkCode in config.ExcludedVkCodes)
                {
                    if (vkCode >= 0 && vkCode < _excludedKeys.Length)
                    {
                        _excludedKeys[vkCode] = true;
                    }
                }
            }

            // Name- or number-based exclusions.
            if (config.ExcludedKeys != null)
            {
                foreach (var token in config.ExcludedKeys)
                {
                    var codes = KeyTokenResolver.Resolve(token);
                    if (codes.Count == 0)
                    {
                        unresolved.Add(token);
                        continue;
                    }

                    foreach (var vk in codes)
                    {
                        if (vk >= 0 && vk < _excludedKeys.Length)
                        {
                            _excludedKeys[vk] = true;
                        }
                    }
                }
            }

            // CapsLock is always excluded, regardless of config, so its toggle
            // state can never be desynced by a swallowed or deferred event.
            _excludedKeys[VkCapital] = true;
        }

        public bool BlockRelease => _blockRelease;

        // Release-timer delay for a deferred key-up of this key.
        public int ThresholdMs(int vk) => _thresholdMsByVk[vk];

        // Decides one keyboard event. isOwnInjection marks key-ups this app
        // re-injected itself; isSynthetic marks any SendInput-originated
        // event. extended/scanCode are remembered for a deferred key-up so
        // the wrapper can re-emit it faithfully.
        public DebounceResult Process(int vk, bool isDown, long nowTicks,
            bool isSynthetic, bool isOwnInjection, bool extended, uint scanCode)
        {
            // Pass through key-ups we re-injected ourselves; never re-filter them.
            if (isOwnInjection)
            {
                return DebounceResult.Pass();
            }

            // Pass through any synthetic keystroke, ours or another process's,
            // untouched and without feeding it into burst-rate tracking: it is
            // not hardware, so it can never be hardware chatter.
            // FilterSyntheticKeys opts out of this for the one case where the
            // assumption breaks, a remote-desktop session where the real
            // keyboard's events arrive injected; see FilterConfig.
            if (!_filterSynthetic && isSynthetic)
            {
                return DebounceResult.Pass();
            }

            if (vk < 0 || vk >= 256)
            {
                return DebounceResult.Pass();
            }

            // Track input rate first (across all keys, even excluded ones) so
            // the burst decision reflects the real device speed.
            if (_burstBypass && isDown)
            {
                UpdateBurstState(nowTicks);
            }

            if (_excludedKeys[vk])
            {
                return DebounceResult.Pass();
            }

            return _blockRelease
                ? HandleBlockRelease(vk, isDown, nowTicks, extended, scanCode)
                : HandleBlockRepress(vk, isDown, nowTicks);
        }

        // Claims a deferred key-up for re-emission (release timer fired).
        // Returns false when a bounce down already cancelled it.
        public bool TryClaimPendingUp(int vk, out bool extended, out uint scanCode)
        {
            lock (_sync)
            {
                if (!_pendingUp[vk])
                {
                    extended = false;
                    scanCode = 0;
                    return false;
                }

                _pendingUp[vk] = false;
                _isPressed[vk] = false;
                extended = _pendingExtended[vk];
                scanCode = _pendingScan[vk];
                return true;
            }
        }

        // Claims every deferred key-up at once (filter stopping). The caller
        // must inject each claimed release, or those keys stay logically
        // pressed for the OS.
        public List<(int Vk, bool Extended, uint Scan)> ClaimAllPendingUps()
        {
            var claimed = new List<(int Vk, bool Extended, uint Scan)>();
            lock (_sync)
            {
                for (var i = 0; i < _pendingUp.Length; i++)
                {
                    if (_pendingUp[i])
                    {
                        _pendingUp[i] = false;
                        _isPressed[i] = false;
                        claimed.Add((i, _pendingExtended[i], _pendingScan[i]));
                    }
                }
            }
            return claimed;
        }

        // Recognises machine-speed input (hardware tokens such as a YubiKey)
        // by the rate of incoming key-downs. _inBurst is set while keystrokes
        // arrive far faster than a human can type and cleared as soon as the
        // pace drops back to human speed. Only called when burst bypass is on.
        private void UpdateBurstState(long nowTicks)
        {
            long gap = nowTicks - _lastDownTicks;

            // A single fast gap is exactly what a lone stutter looks like, so
            // the streak must build over several consecutive fast gaps before
            // we treat the stream as a machine burst; one slow gap ends it.
            if (_lastDownTicks != 0 && gap < _burstGapTicks)
            {
                if (_rapidStreak < BurstMinStreak)
                {
                    _rapidStreak++;
                }
            }
            else
            {
                _rapidStreak = 0;
            }

            _lastDownTicks = nowTicks;
            _inBurst = _rapidStreak >= BurstMinStreak;
        }

        // True while an opt-in burst bypass is active: filtering is suspended
        // so a hardware token's repeated characters are not dropped.
        private bool BurstActive() => _burstBypass && _inBurst;

        // Up->down gap in ms when it is calibration-relevant (0..200 ms),
        // else -1. A zero fromTicks means no up was ever observed.
        private double GapMs(long fromTicks, long nowTicks)
        {
            if (fromTicks == 0 || nowTicks <= fromTicks)
            {
                return -1;
            }

            double ms = (nowTicks - fromTicks) * 1000.0 / _ticksPerSecond;
            return ms <= 200.0 ? ms : -1;
        }

        // Original behaviour: let the spurious key-up through and block the
        // duplicate key-down that follows it within the threshold.
        private DebounceResult HandleBlockRepress(int vk, bool isDown, long nowTicks)
        {
            if (isDown)
            {
                if (!_isPressed[vk] && (nowTicks - _lastUpTicks[vk]) < _thresholdTicksByVk[vk] && !BurstActive())
                {
                    // Bounce key-down: swallow it, and remember to swallow the
                    // matching key-up too so the OS does not receive an
                    // unbalanced (down, up, up) stream that can arm Sticky Keys
                    // for modifiers.
                    _swallowNextUp[vk] = true;
                    return DebounceResult.Swallow(logFiltered: true,
                        gapMs: GapMs(_lastUpTicks[vk], nowTicks));
                }

                // Either a genuine press, or a fast repeat during a
                // machine-speed burst that we deliberately let through: record
                // it as pressed. A genuine press also cancels any pending
                // up-swallow so its own release is never mistaken for a bounce
                // key-up.
                bool repeat = !_isPressed[vk];
                _isPressed[vk] = true;
                _swallowNextUp[vk] = false;
                if (repeat)
                {
                    return DebounceResult.Pass(gapMs: GapMs(_lastUpTicks[vk], nowTicks));
                }
            }
            else
            {
                if (_swallowNextUp[vk])
                {
                    // This is the key-up that pairs with a bounce key-down we
                    // already dropped; swallow it to keep the event stream
                    // balanced.
                    _swallowNextUp[vk] = false;
                    return DebounceResult.Swallow();
                }

                // Always update the last-up time on a key-up event. This is
                // crucial for the filter to work correctly after a key-down
                // was filtered.
                _lastUpTicks[vk] = nowTicks;
                _isPressed[vk] = false;
            }

            return DebounceResult.Pass();
        }

        // Alternative behaviour: withhold the spurious key-up. If a bounce
        // key-down follows within the threshold, drop both so the key stays
        // logically held; otherwise the wrapper's timer re-emits the genuine
        // key-up.
        private DebounceResult HandleBlockRelease(int vk, bool isDown, long nowTicks, bool extended, uint scanCode)
        {
            lock (_sync)
            {
                if (BurstActive())
                {
                    // Machine-speed burst (e.g. a hardware token): defer and
                    // swallow nothing so every character, repeats included,
                    // passes through.
                    bool cancelTimer = _pendingUp[vk];
                    if (cancelTimer)
                    {
                        _pendingUp[vk] = false;
                    }
                    _isPressed[vk] = isDown;
                    return DebounceResult.Pass(cancelTimer);
                }

                if (isDown)
                {
                    if (_pendingUp[vk])
                    {
                        // A key-up was deferred and a key-down arrived within
                        // the window: classic bounce. Cancel the pending
                        // release and swallow this duplicate down so the key
                        // stays held.
                        _pendingUp[vk] = false;
                        return DebounceResult.Swallow(logFiltered: true, cancelTimer: true,
                            gapMs: GapMs(_pendingUpTicks[vk], nowTicks));
                    }

                    _isPressed[vk] = true;
                    return DebounceResult.Pass();
                }

                // Key-up.
                if (_pendingUp[vk])
                {
                    // Already deferring an up for this key; keep withholding.
                    return DebounceResult.Swallow();
                }

                if (!_isPressed[vk])
                {
                    // We never observed the matching key-down (e.g. the key was
                    // held across a filter restart or an elevated-window
                    // bypass). Let the up pass untouched rather than deferring
                    // and later injecting an unmatched key-up.
                    return DebounceResult.Pass();
                }

                // Defer the key-up and wait to see whether a bounce down
                // follows within the threshold.
                _pendingUp[vk] = true;
                _pendingUpTicks[vk] = nowTicks;
                _pendingExtended[vk] = extended;
                _pendingScan[vk] = scanCode;
                return DebounceResult.DeferUp();
            }
        }
    }

    // The pure mouse-button debounce state machine, extracted from
    // MouseHookFilter on the same terms as the keyboard engine: events in
    // with a timestamp, swallow-or-pass out, no Windows calls.
    internal sealed class MouseDebounceEngine
    {
        // Button slots: Left, Right, Middle, X1, X2.
        public const int ButtonCount = 5;
        public static readonly string[] ButtonNames = { "Left", "Right", "Middle", "X1", "X2" };

        private readonly long[] _lastUpTicks = new long[ButtonCount];
        private readonly bool[] _isPressed = new bool[ButtonCount];
        private readonly bool[] _excluded = new bool[ButtonCount];
        private readonly long _thresholdTicks;

        public MouseDebounceEngine(FilterConfig config, long ticksPerSecond, out List<string> unresolved)
        {
            _thresholdTicks = (long)(ticksPerSecond * config.MouseMinRepeatIntervalMs / 1000.0);

            unresolved = new List<string>();
            if (config.ExcludedMouseButtons != null)
            {
                foreach (var token in config.ExcludedMouseButtons)
                {
                    var index = ResolveButton(token);
                    if (index < 0)
                    {
                        unresolved.Add(token);
                        continue;
                    }

                    _excluded[index] = true;
                }
            }
        }

        // Returns true when the event should be swallowed. Note the trailing
        // bounce button-up is deliberately left to flow through (a stray up
        // with no matching down is harmless), exactly as the original mouse
        // filter behaved; the tests pin this as a conscious decision.
        public bool Process(int button, bool isDown, long nowTicks)
        {
            if (button < 0 || button >= ButtonCount || _excluded[button])
            {
                return false;
            }

            if (isDown)
            {
                if (!_isPressed[button] && (nowTicks - _lastUpTicks[button]) < _thresholdTicks)
                {
                    return true;
                }

                _isPressed[button] = true;
            }
            else
            {
                _lastUpTicks[button] = nowTicks;
                _isPressed[button] = false;
            }

            return false;
        }

        // Accepts "Left"/"L"/"LBUTTON", "Right"/"R"/"RBUTTON",
        // "Middle"/"M"/"MBUTTON", "X1"/"XBUTTON1", "X2"/"XBUTTON2";
        // case-insensitive. Returns the button slot index, or -1 if the token
        // is not recognized.
        public static int ResolveButton(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return -1;
            }

            switch (token.Trim().ToUpperInvariant())
            {
                case "LEFT":
                case "L":
                case "LBUTTON":
                    return 0;
                case "RIGHT":
                case "R":
                case "RBUTTON":
                    return 1;
                case "MIDDLE":
                case "M":
                case "MBUTTON":
                    return 2;
                case "X1":
                case "XBUTTON1":
                    return 3;
                case "X2":
                case "XBUTTON2":
                    return 4;
                default:
                    return -1;
            }
        }
    }
}
