using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace KeyboardRepeatFilter
{
    // Thin Windows wrapper around KeyboardDebounceEngine: owns the
    // WH_KEYBOARD_LL hook, its message thread, the release timers and
    // SendInput re-emission. Every filtering decision lives in the engine.
    public sealed class KeyboardHookFilter
    {
        private const int WhKeyboardLl = 13;
        private const int HcAction = 0;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const uint WmQuit = 0x0012;
        // WM_APP + 1: posted by the watchdog timer to the hook's own message
        // thread, which is the only thread allowed to (re)install the hook.
        private const uint WmReinstallHook = 0x8001;
        private const int WatchdogIntervalMs = 60000;


        // Low-level keyboard hook flag: the key is an extended key (right Ctrl/Alt,
        // arrows, etc.). Preserved when we re-inject a deferred key-up.
        private const uint LlkhfExtended = 0x01;

        // Low-level keyboard hook flag Windows sets on any event that came from
        // SendInput rather than a physical keypress, from any process (this one
        // included). Text expanders, Grammarly's inline corrections, and similar
        // tools retype text this way, often faster than a human and sometimes with
        // doubled letters, which looks exactly like the stutter this app exists to
        // remove. There is no legitimate reason to debounce synthetic input, so it
        // is unconditionally passed through, the same way CapsLock is.
        private const uint LlkhfInjected = 0x10;

        // SendInput plumbing for re-emitting a deferred key-up in BlockRelease mode.
        private const uint InputKeyboard = 1;
        private const uint KeyeventfExtendedkey = 0x0001;
        private const uint KeyeventfKeyup = 0x0002;
        // MapVirtualKey translation: virtual key -> scan code. Used as a fallback
        // when the captured hardware scan code is unexpectedly 0.
        private const uint MapvkVkToVsc = 0;

        // Marker stamped into dwExtraInfo on key-ups we inject ourselves, so the
        // hook can recognise and ignore its own synthetic events ("RFLT").
        private const long InjectedMarkerValue = 0x52464C54;
        private static readonly UIntPtr InjectedMarker = (UIntPtr)InjectedMarkerValue;


        private readonly FilterConfig _config;
        private readonly ManualResetEventSlim _startedSignal = new ManualResetEventSlim(false);
        private readonly Timer[] _releaseTimers = new Timer[256];
        // When each deferred key-up is due (Stopwatch ticks), for measuring
        // how late the release timer actually re-emits it.
        private readonly long[] _releaseDueTicks = new long[256];
        private KeyboardDebounceEngine _engine;

        private Thread _messageThread;
        private HookProcDelegate _hookProc;
        private IntPtr _hookId = IntPtr.Zero;
        private int _messageThreadId;
        private Exception _startException;

        // Watchdog state. Windows silently removes a low-level hook whose
        // callback ever runs past LowLevelHooksTimeout; nothing notifies the
        // process, so the only reliable recovery is to reinstall the hook
        // periodically. _hookAlive is what the tray status reads: it goes
        // false when an install attempt fails and true again once a watchdog
        // reinstall succeeds, so a dead filter is never shown as active.
        private Timer _watchdog;
        private volatile bool _hookAlive;
        private volatile bool _stopping;

        public bool IsHookAlive => _hookAlive;

        public KeyboardHookFilter(FilterConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            _engine = new KeyboardDebounceEngine(_config, Stopwatch.Frequency, out var unresolved);
            if (unresolved.Count > 0)
            {
                LogConfigWarning("Unrecognized key name(s) in config (ignored): " + string.Join(", ", unresolved));
            }

            _messageThread = new Thread(MessageThreadMain)
            {
                IsBackground = true,
                Name = "KeyboardRepeatFilter.MessageLoop"
            };
            _messageThread.Start();

            if (!_startedSignal.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for keyboard hook to start.");
            }

            // A failed initial install is not fatal: the message thread stays
            // up, the watchdog retries every minute, and IsHookAlive keeps the
            // tray honest in the meantime. _startException is kept for the log
            // line InstallHook already wrote.
            _watchdog = new Timer(OnWatchdogTick, null, WatchdogIntervalMs, WatchdogIntervalMs);

            if (_hookAlive)
            {
                Console.WriteLine("Keyboard hook active with threshold {0}ms (mode: {1}).",
                    _config.MinRepeatIntervalMs, _engine.BlockRelease ? "BlockRelease" : "BlockRepress");
            }
        }

        public void Stop()
        {
            _stopping = true;
            _watchdog?.Dispose();
            _watchdog = null;

            if (_messageThreadId != 0)
            {
                PostThreadMessage(_messageThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }

            if (_messageThread != null)
            {
                _messageThread.Join(TimeSpan.FromSeconds(5));
                _messageThread = null;
            }

            // BlockRelease may be withholding key-ups right now: the physical
            // release was swallowed and only the timer was going to re-emit it.
            // Disposing the timers without flushing would leave those keys
            // logically pressed for the OS until the next physical press, so
            // claim every pending release from the engine (a timer firing at
            // the same moment either wins the claim or sees it gone) and inject
            // the key-ups synchronously before returning.
            for (var i = 0; i < _releaseTimers.Length; i++)
            {
                _releaseTimers[i]?.Dispose();
                _releaseTimers[i] = null;
            }

            if (_engine != null)
            {
                foreach (var pending in _engine.ClaimAllPendingUps())
                {
                    InjectKeyUp(pending.Vk, pending.Extended, pending.Scan);
                }
            }
        }

        private void MessageThreadMain()
        {
            _messageThreadId = GetCurrentThreadId();
            _hookProc = HookProc;
            InstallHook();
            _startedSignal.Set();

            try
            {
                Msg msg;
                while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WmReinstallHook)
                    {
                        if (!_stopping)
                        {
                            ReinstallHook();
                        }
                        continue;
                    }

                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            finally
            {
                if (_hookId != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookId);
                    _hookId = IntPtr.Zero;
                }
                _hookAlive = false;
            }
        }


        // Runs only on the message thread. Installs the hook and records the
        // outcome in _hookAlive; a failure is logged, never thrown, because the
        // watchdog will retry and the tray reads IsHookAlive meanwhile.
        private void InstallHook()
        {
            _hookId = SetWindowsHookEx(WhKeyboardLl, _hookProc, IntPtr.Zero, 0);
            _hookAlive = _hookId != IntPtr.Zero;
            if (!_hookAlive)
            {
                _startException = new Win32Exception(Marshal.GetLastWin32Error(),
                    "SetWindowsHookEx failed.");
                FilterLog.Write("HookInstallError: keyboard hook could not be installed " +
                    $"(Win32 error {Marshal.GetLastWin32Error()}); watchdog will retry.");
            }
        }

        // Periodic reinstall, on the message thread. The old hook is removed
        // before the new one is installed so an event can never be processed
        // twice; the gap between the two calls is sub-millisecond. If Windows
        // had already removed the hook silently, this is what brings filtering
        // back without the user noticing anything but a log line.
        private void ReinstallHook()
        {
            bool wasAlive = _hookAlive;
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
            InstallHook();
            if (_hookAlive && !wasAlive)
            {
                FilterLog.Write("HookRecovered: keyboard hook reinstalled by watchdog; filtering is active again.");
            }
        }

        // Timer thread: only posts to the message thread, never touches the
        // hook directly (a low-level hook's callbacks run on the thread that
        // installed it, and that thread must pump messages).
        private void OnWatchdogTick(object state)
        {
            if (_stopping)
            {
                return;
            }

            if (_messageThreadId == 0 ||
                !PostThreadMessage(_messageThreadId, WmReinstallHook, IntPtr.Zero, IntPtr.Zero))
            {
                _hookAlive = false;
                FilterLog.Write("HookWatchdogError: keyboard hook message thread is unreachable; filtering is inactive.");
            }
        }

        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode == HcAction)
            {
                var kb = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                var vk = unchecked((int)kb.vkCode);
                var message = unchecked((int)wParam.ToInt64());
                bool isDown = message == WmKeyDown || message == WmSysKeyDown;
                bool isUp = message == WmKeyUp || message == WmSysKeyUp;

                if (isDown || isUp)
                {
                    long startedTicks = Stopwatch.GetTimestamp();
                    var result = _engine.Process(
                        vk, isDown, startedTicks,
                        isSynthetic: (kb.flags & LlkhfInjected) != 0,
                        isOwnInjection: kb.dwExtraInfo == InjectedMarker,
                        extended: (kb.flags & LlkhfExtended) != 0,
                        scanCode: kb.scanCode);

                    if (result.CancelReleaseTimer)
                    {
                        _releaseTimers[vk]?.Change(Timeout.Infinite, Timeout.Infinite);
                    }

                    if (result.Decision == DebounceDecision.DeferUp)
                    {
                        int thresholdMs = _engine.ThresholdMs(vk);
                        _releaseDueTicks[vk] = startedTicks +
                            (long)(Stopwatch.Frequency * thresholdMs / 1000.0);
                        EnsureTimer(vk).Change(thresholdMs, Timeout.Infinite);
                    }

                    if (result.GapMs >= 0)
                    {
                        string keyName = VirtualKeys.ResourceManager.GetString(vk.ToString("X2"));
                        FilterStats.RecordGap($"{keyName}={vk}", result.GapMs, result.LogFiltered);
                    }

                    FilterStats.RecordCallback(
                        _engine.BlockRelease ? "BlockRelease" : "BlockRepress",
                        (Stopwatch.GetTimestamp() - startedTicks) * 1000000.0 / Stopwatch.Frequency);

                    if (result.LogFiltered)
                    {
                        LogFiltered(vk, _engine.BlockRelease ? "release-held" : "filtered");
                    }

                    if (result.Decision != DebounceDecision.Pass)
                    {
                        return new IntPtr(1);
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private Timer EnsureTimer(int vk)
        {
            if (_releaseTimers[vk] == null)
            {
                _releaseTimers[vk] = new Timer(OnReleaseTimer, vk, Timeout.Infinite, Timeout.Infinite);
            }

            return _releaseTimers[vk];
        }

        private void OnReleaseTimer(object state)
        {
            var vk = (int)state;

            // No bounce arrived within the window: emit the genuine key-up
            // now. TryClaimPendingUp returns false when a bounce down already
            // cancelled this release.
            if (_engine.TryClaimPendingUp(vk, out bool extended, out uint scanCode))
            {
                double overshootMs = (Stopwatch.GetTimestamp() - _releaseDueTicks[vk])
                    * 1000.0 / Stopwatch.Frequency;
                FilterStats.RecordReleaseOvershoot(_engine.ThresholdMs(vk), overshootMs);
                InjectKeyUp(vk, extended, scanCode);
            }
        }

        private void InjectKeyUp(int vk, bool extended, uint scanCode)
        {
            // Re-emit the release by virtual key so the OS releases exactly the key
            // that was pressed. Injecting by scan code alone (wVk = 0) makes Windows
            // re-derive the VK from the scan code + NumLock + layout, which does not
            // reliably reproduce the original key: numpad keys share base scan codes
            // with the arrow cluster, and modifiers (Shift/Alt) can stick down,
            // breaking Alt+Tab/Escape and the numpad.
            //
            // We still populate wScan with the captured hardware scan code (the field
            // the previous version left at 0) so scan-code readers used by games
            // (DirectInput / Raw Input, including World of Warcraft) see a clean
            // release matched to their key-down. The extended-key bit accompanies it
            // so keys such as right Ctrl/Alt and the arrow cluster release correctly.
            ushort scan = (ushort)scanCode;
            if (scan == 0)
            {
                scan = (ushort)MapVirtualKey((uint)vk, MapvkVkToVsc);
            }

            uint flags = KeyeventfKeyup | (extended ? KeyeventfExtendedkey : 0u);

            var input = new Input
            {
                type = InputKeyboard,
                u = new InputUnion
                {
                    ki = new KeybdInput
                    {
                        wVk = (ushort)vk,
                        wScan = scan,
                        dwFlags = flags,
                        time = 0,
                        dwExtraInfo = (IntPtr)InjectedMarkerValue
                    }
                }
            };

            SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input)));
        }

        private void LogConfigWarning(string message)
        {
            Console.WriteLine(message);
            FilterLog.Write("ConfigWarning: " + message);
        }

        // Called from the hook thread on every filtered event. FilterLog.Write only
        // stamps and enqueues, so nothing here can block the hook on disk I/O; see
        // the header of FilterLog for why that matters beyond this app.
        private void LogFiltered(int vk, string action)
        {
            string keyName = VirtualKeys.ResourceManager.GetString(vk.ToString("X2"));
            // Aggregate stats always (heatmap without Trace); the per-event
            // log line only at Trace.
            FilterStats.Record($"{keyName}={vk}");
            if (_config.LogLevel == "Trace")
            {
                FilterLog.Write($"{keyName}={vk} {action}");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdLlHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Msg
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public Point pt;
            public uint lPrivate;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion u;
        }

        // Union sized to the largest member (MouseInput) so the struct marshals
        // correctly on both x86 and x64, even though we only populate the keyboard
        // member.
        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput mi;
            [FieldOffset(0)] public KeybdInput ki;
            [FieldOffset(0)] public HardwareInput hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HardwareInput
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        private delegate IntPtr HookProcDelegate(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProcDelegate lpfn, IntPtr hmod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern sbyte GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref Msg lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(int idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern int GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    }
}
