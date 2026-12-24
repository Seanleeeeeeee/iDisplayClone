using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// 「仅第二屏幕投屏 / 仅投屏」的电脑端真实熄屏控制（对齐 Win10 仅第二屏幕投屏）：
    ///  - 投屏开始后通过 WM_SYSCOMMAND/SC_MONITORPOWER 关闭电脑显示器电源，接收端继续显示整个屏幕；
    ///  - 接收端触摸回传全部经 SendInput 注入并带 InputInjector.TouchMagic 标记，低层键鼠钩子识别为
    ///    注入输入，不视为硬件唤醒；注入后立刻（合并节流）补发熄屏指令，避免屏幕闪烁或唤醒；
    ///  - 仅当用户操作电脑真实键鼠硬件时才唤醒显示器，并在 30 秒无硬件操作后自动重新熄屏；
    ///  - 不使用 DWM 排除捕获覆盖层，避免覆盖层与 GDI 采集冲突造成的闪屏。
    /// </summary>
    internal sealed class DisplayBlanker : IDisposable
    {
        private const int HWND_BROADCAST = -1;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const uint SC_MONITORPOWER = 0xF170;
        private const int WH_MOUSE_LL = 14;
        private const int WH_KEYBOARD_LL = 13;
        private const uint LLMHF_INJECTED = 0x00000001;
        private const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
        private const uint LLKHF_INJECTED = 0x00000010;
        private const uint LLKHF_LOWER_IL_INJECTED = 0x00000020;
        private const uint WM_QUIT = 0x0012;
        private const int HoldSeconds = 30;
        private const int HardwareWakeDelayMs = 700; // 硬件输入延迟确认，避免接收端侧键鼠造成亮灭闪屏
        private const int StartupIgnoreMs = 3000;    // 启动/切模式后屏蔽本机鼠标键盘残留事件，避免刚熄屏即被唤醒
        private const int ReblankIntervalMs = 1500;  // 幂等补发熄屏间隔，确保物理屏真正断电且不闪屏

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);
        private static readonly LowLevelHookProc _mouseProc = MouseHookCallback;
        private static readonly LowLevelHookProc _keyProc = KeyboardHookCallback;
        private static DisplayBlanker _current;
        private static IntPtr _mouseHook = IntPtr.Zero;
        private static IntPtr _keyHook = IntPtr.Zero;
        private static Thread _hookThread;
        private static uint _hookThreadId;
        private static readonly object _hookSync = new object();

        [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int idHook,
            LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk,
            int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg,
            IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(
            IntPtr hMonitor, ref MONITORINFOEX lpmi);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint SMTO_NOTIMEOUTIFNOTHUNG = 0x0008;
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint Msg,
            IntPtr wParam, IntPtr lParam);

        private readonly object _sync = new object();
        private bool _active;
        private bool _powerOff;
        private DateTime _holdUntil = DateTime.MinValue;
        private DateTime _pendingWakeAt = DateTime.MinValue;
        private bool _pendingWake;
        private DateTime _confirmOffAt = DateTime.MinValue; // 熄屏后短暂补发，防止个别窗口漏收
        private int _confirmOffCount;
        private DateTime _ignoreHardwareUntil = DateTime.MinValue;
        private DateTime _lastHardwareEvent = DateTime.MinValue;
        private DateTime _lastHardwareWake = DateTime.MinValue;
        private int _hardwareBurst;
        private Thread _watchThread;

        public bool Active { get { lock (_sync) return _active; } }

        /// <summary>启用真实熄屏，并安装全局硬件输入监听（区分硬件键鼠与接收端触摸）。</summary>
        public void Start()
        {
            lock (_sync)
            {
                if (_active) return;
                _current = this;
                _active = true;
                _pendingWake = false;
                _pendingWakeAt = DateTime.MinValue;
                _holdUntil = DateTime.MinValue;
                _ignoreHardwareUntil = DateTime.UtcNow.AddMilliseconds(StartupIgnoreMs);
                _lastHardwareEvent = DateTime.MinValue;
                _lastHardwareWake = DateTime.MinValue;
                _hardwareBurst = 0;
                EnsureHooks();
                // Win10 对 SC_MONITORPOWER 广播有前台线程要求：必须在 WPF UI 线程执行，
                // 否则后台网络线程发出的熄屏广播会被系统忽略（表现为「不能熄屏」）。
                DispatchPower(false);
                _powerOff = true;
                _confirmOffCount = 0;
                _confirmOffAt = DateTime.UtcNow.AddMilliseconds(300);
                if (_watchThread == null || !_watchThread.IsAlive)
                {
                    _watchThread = new Thread(WatchLoop) { IsBackground = true, Name = "DisplayBlankWatch" };
                    _watchThread.Start();
                }
            }
        }

        /// <summary>接收端触摸/键鼠回传后调用：立即取消待唤醒，绝不因接收端侧操作唤醒或闪烁主屏。</summary>
        public void AfterTouchInput()
        {
            lock (_sync)
            {
                if (!_active) return;
                _pendingWake = false; // 接收端活动优先：取消任何尚未生效的硬件唤醒
                if (_powerOff) return; // 已在熄屏状态，不重复发 SC_MONITORPOWER，避免亮灭闪屏
                // 若本机硬件刚刚（1 秒内）主动唤醒则尊重本机操作；否则把保持期收紧并立即重熄，
                // 防止接收端连续触控时屏幕长时间保持常亮（看起来像「仅电脑屏幕」模式）。
                if (DateTime.UtcNow - _lastHardwareWake < TimeSpan.FromSeconds(1)) return;
                _holdUntil = DateTime.UtcNow.AddMilliseconds(250);
                DispatchPower(false);
                _powerOff = true;
                _confirmOffCount = 0;
                _confirmOffAt = DateTime.UtcNow.AddMilliseconds(300);
            }
        }

        /// <summary>
        /// 检测到真实键鼠硬件输入：启动宽限期内忽略，之后需连续硬件活动（去抖）才延迟唤醒，
        /// 避免单次 USB 枚举/系统事件或点击模式切换造成反复亮灭闪屏。
        /// 若期间收到接收端回传输入（AfterTouchInput）则取消唤醒。
        /// </summary>
        private void OnHardwareActivity()
        {
            lock (_sync)
            {
                if (!_active) return;
                DateTime now = DateTime.UtcNow;
                if (now < _ignoreHardwareUntil) return;
                if ((now - _lastHardwareEvent).TotalMilliseconds < 120) return; // 同一输入事件去重
                if ((now - _lastHardwareEvent).TotalMilliseconds > 900) _hardwareBurst = 0;
                _lastHardwareEvent = now;
                _hardwareBurst++;

                if (_powerOff)
                {
                    if (_hardwareBurst < 2) return; // 单次抖动不唤醒
                    _pendingWake = true;
                    _pendingWakeAt = now.AddMilliseconds(HardwareWakeDelayMs);
                }
                else
                {
                    _holdUntil = now.AddSeconds(HoldSeconds);
                }
            }
        }

        private void WatchLoop()
        {
            while (true)
            {
                Thread.Sleep(100);
                lock (_sync)
                {
                    if (!_active) return;
                    if (_pendingWake)
                    {
                        if (DateTime.UtcNow >= _pendingWakeAt)
                        {
                            _pendingWake = false;
                            if (_powerOff) { DispatchPower(true); _powerOff = false; }
                            _lastHardwareWake = DateTime.UtcNow;
                            _holdUntil = DateTime.UtcNow.AddSeconds(HoldSeconds);
                            _confirmOffAt = DateTime.MinValue;
                        }
                    }
                    else if (_powerOff && _confirmOffAt != DateTime.MinValue &&
                             DateTime.UtcNow >= _confirmOffAt)
                    {
                        _confirmOffCount++;
                        DispatchPower(false); // 幂等补发，确保物理屏真实断电且不闪屏
                        // 前两次快速补发防止个别窗口漏收，之后每 1.5 秒幂等补发一次
                        _confirmOffAt = DateTime.UtcNow.AddMilliseconds(_confirmOffCount < 2 ? 600 : ReblankIntervalMs);
                    }
                    else if (!_powerOff && DateTime.UtcNow >= _holdUntil)
                    {
                        DispatchPower(false);
                        _powerOff = true;
                        _confirmOffCount = 0;
                        _confirmOffAt = DateTime.UtcNow.AddMilliseconds(300);
                    }
                }
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!_active) return;
                _active = false;
                if (_powerOff) { DispatchPower(true); _powerOff = false; }
                _pendingWake = false;
                _holdUntil = DateTime.MinValue;
                if (_current == this) _current = null;
            }
        }

        public void Dispose() { Stop(); }

        private static IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                bool injected = (info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0 ||
                                InputInjector.IsTouchMagic(info.dwExtraInfo);
                if (!injected && _current != null)
                    ThreadPool.QueueUserWorkItem(delegate(object s)
                    {
                        DisplayBlanker b = _current;
                        if (b != null) b.OnHardwareActivity();
                    });
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private static IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                bool injected = (info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0 ||
                                InputInjector.IsTouchMagic(info.dwExtraInfo);
                if (!injected && _current != null)
                    ThreadPool.QueueUserWorkItem(delegate(object s)
                    {
                        DisplayBlanker b = _current;
                        if (b != null) b.OnHardwareActivity();
                    });
            }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        /// <summary>全局低层钩子必须在有消息循环的线程上安装；独立后台线程运行 WinForms 消息泵。</summary>
        private static void EnsureHooks()
        {
            lock (_hookSync)
            {
                if (_hookThread != null && _hookThread.IsAlive) return;
                _hookThread = new Thread(delegate()
                {
                    _hookThreadId = GetCurrentThreadId();
                    IntPtr hMod = GetModuleHandle(null);
                    _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
                    _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, hMod, 0);
                    Application.Run();
                }) { IsBackground = true, Name = "DisplayInputWatch" };
                try { _hookThread.SetApartmentState(ApartmentState.STA); } catch { }
                _hookThread.Start();
                // 等待钩子安装完成（最多 2 秒）
                for (int i = 0; i < 40 && (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero); i++)
                    Thread.Sleep(50);
            }
        }

        public static void ShutdownHooks()
        {
            lock (_hookSync)
            {
                if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
                if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
                if (_hookThread != null && _hookThread.IsAlive && _hookThreadId != 0)
                    PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }

        /// <summary>
        /// 控制显示器电源：向所有顶层窗口广播 WM_SYSCOMMAND/SC_MONITORPOWER。
        /// 这是 Windows 标准熄屏方式（由系统默认窗口过程真正执行显示器断电）；
        /// 之前逐个窗口发送的方式会被部分窗口吞掉导致「仅第二屏幕投屏」不熄屏。
        /// 虚拟显示器（IddCx）不受物理显示器电源命令影响，因此接收端画面仍正常采集。
        /// </summary>
        public static void SetMonitorPower(bool on)
        {
            try
            {
                IntPtr state = on ? new IntPtr(-1) : new IntPtr(2); // -1=开启, 2=关闭
                IntPtr msgResult;
                SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SYSCOMMAND,
                                   new IntPtr((int)SC_MONITORPOWER), state,
                                   SMTO_ABORTIFHUNG | SMTO_NOTIMEOUTIFNOTHUNG, 250, out msgResult);
            }
            catch { }
        }

        /// <summary>在 WPF UI 线程执行电源广播；无 UI 线程时降级为直接广播。</summary>
        private static void DispatchPower(bool on)
        {
            try
            {
                System.Windows.Application app = System.Windows.Application.Current;
                if (app != null && app.Dispatcher != null && !app.Dispatcher.CheckAccess())
                {
                    bool done = app.Dispatcher.BeginInvoke(new Action(delegate() { SetMonitorPower(on); })) != null;
                    if (done) return;
                }
            }
            catch { }
            SetMonitorPower(on);
        }
    }
}
