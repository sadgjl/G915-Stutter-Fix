using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace KeyboardRepeatFilter
{
    // Low-level mouse-button debouncer. A chattering switch turns one physical
    // click into a rapid down-up-down-up burst; this drops the bounce button-down
    // that arrives within the threshold of that button's previous button-up,
    // mirroring the keyboard filter's "BlockRepress" behaviour. The trailing
    // bounce button-up is harmless (a stray up with no matching down) so it is
    // left to flow through, exactly as the keyboard filter does.
    public sealed class MouseHookFilter
    {
        private const int WhMouseLl = 14;
        private const int HcAction = 0;
        private const uint WmQuit = 0x0012;
        // WM_APP + 1: posted by the watchdog timer to the hook's own message
        // thread, which is the only thread allowed to (re)install the hook.
        private const uint WmReinstallHook = 0x8001;
        private const int WatchdogIntervalMs = 60000;

        private const int WmLButtonDown = 0x0201;
        private const int WmLButtonUp = 0x0202;
        private const int WmRButtonDown = 0x0204;
        private const int WmRButtonUp = 0x0205;
        private const int WmMButtonDown = 0x0207;
        private const int WmMButtonUp = 0x0208;
        private const int WmXButtonDown = 0x020B;
        private const int WmXButtonUp = 0x020C;

        // High word of mouseData for the two extra buttons on WM_XBUTTON* events.
        private const int Xbutton1 = 0x0001;
        private const int Xbutton2 = 0x0002;

        // Button slots: Left, Right, Middle, X1, X2.
        private const int ButtonCount = 5;
        private static readonly string[] ButtonNames = { "Left", "Right", "Middle", "X1", "X2" };

        private readonly FilterConfig _config;
        private readonly long[] _lastUpTicks = new long[ButtonCount];
        private readonly bool[] _isPressed = new bool[ButtonCount];
        private readonly bool[] _excluded = new bool[ButtonCount];
        private readonly ManualResetEventSlim _startedSignal = new ManualResetEventSlim(false);

        private long _thresholdTicks;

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

        public MouseHookFilter(FilterConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            _thresholdTicks = (long)(Stopwatch.Frequency * _config.MouseMinRepeatIntervalMs / 1000.0);

            Array.Clear(_excluded, 0, _excluded.Length);
            var unresolved = new List<string>();
            if (_config.ExcludedMouseButtons != null)
            {
                foreach (var token in _config.ExcludedMouseButtons)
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

            if (unresolved.Count > 0)
            {
                LogConfigWarning("Unrecognized mouse button name(s) in config (ignored): " + string.Join(", ", unresolved));
            }

            _messageThread = new Thread(MessageThreadMain)
            {
                IsBackground = true,
                Name = "KeyboardRepeatFilter.MouseMessageLoop"
            };
            _messageThread.Start();

            if (!_startedSignal.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("Timed out waiting for mouse hook to start.");
            }

            // Same contract as the keyboard filter: a failed initial install
            // leaves the message thread up for watchdog retries, with
            // IsHookAlive reporting the failure to the tray.
            _watchdog = new Timer(OnWatchdogTick, null, WatchdogIntervalMs, WatchdogIntervalMs);

            if (_hookAlive)
            {
                Console.WriteLine("Mouse hook active with threshold {0}ms.", _config.MouseMinRepeatIntervalMs);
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
            _hookId = SetWindowsHookEx(WhMouseLl, _hookProc, IntPtr.Zero, 0);
            _hookAlive = _hookId != IntPtr.Zero;
            if (!_hookAlive)
            {
                _startException = new Win32Exception(Marshal.GetLastWin32Error(),
                    "SetWindowsHookEx (mouse) failed.");
                FilterLog.Write("HookInstallError: mouse hook could not be installed " +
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
                FilterLog.Write("HookRecovered: mouse hook reinstalled by watchdog; filtering is active again.");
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
                FilterLog.Write("HookWatchdogError: mouse hook message thread is unreachable; filtering is inactive.");
            }
        }

        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode == HcAction)
            {
                var message = unchecked((int)wParam.ToInt64());
                if (TryClassify(message, lParam, out int button, out bool isDown)
                    && !_excluded[button])
                {
                    if (Handle(button, isDown))
                    {
                        return new IntPtr(1);
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        // Maps a mouse message to a button slot and whether it is a press. Returns
        // false for messages we do not debounce (moves, wheel, etc.).
        private bool TryClassify(int message, IntPtr lParam, out int button, out bool isDown)
        {
            switch (message)
            {
                case WmLButtonDown: button = 0; isDown = true; return true;
                case WmLButtonUp: button = 0; isDown = false; return true;
                case WmRButtonDown: button = 1; isDown = true; return true;
                case WmRButtonUp: button = 1; isDown = false; return true;
                case WmMButtonDown: button = 2; isDown = true; return true;
                case WmMButtonUp: button = 2; isDown = false; return true;
                case WmXButtonDown:
                case WmXButtonUp:
                    var hook = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    int which = (int)((hook.mouseData >> 16) & 0xFFFF);
                    if (which == Xbutton1) { button = 3; }
                    else if (which == Xbutton2) { button = 4; }
                    else { button = -1; isDown = false; return false; }
                    isDown = message == WmXButtonDown;
                    return true;
                default:
                    button = -1;
                    isDown = false;
                    return false;
            }
        }

        // Returns true when the event should be swallowed.
        private bool Handle(int button, bool isDown)
        {
            var now = Stopwatch.GetTimestamp();

            if (isDown)
            {
                if (!_isPressed[button] && (now - _lastUpTicks[button]) < _thresholdTicks)
                {
                    LogFiltered(button, "filtered");
                    return true;
                }

                _isPressed[button] = true;
            }
            else
            {
                _lastUpTicks[button] = now;
                _isPressed[button] = false;
            }

            return false;
        }

        // Accepts "Left"/"L"/"LBUTTON", "Right"/"R"/"RBUTTON", "Middle"/"M"/
        // "MBUTTON", "X1"/"XBUTTON1", "X2"/"XBUTTON2"; case-insensitive. Returns
        // the button slot index, or -1 if the token is not recognized.
        private static int ResolveButton(string token)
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

        private void LogConfigWarning(string message)
        {
            Console.WriteLine(message);
            FilterLog.Write("ConfigWarning: " + message);
        }

        // Runs on the hook thread; FilterLog.Write never touches the disk. See the
        // header of FilterLog for why a synchronous write here was a problem.
        private void LogFiltered(int button, string action)
        {
            if (_config.LogLevel != "Trace")
            {
                return;
            }

            FilterLog.Write($"Mouse_{ButtonNames[button]} {action}");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsLlHookStruct
        {
            public Point pt;
            public uint mouseData;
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
    }
}
