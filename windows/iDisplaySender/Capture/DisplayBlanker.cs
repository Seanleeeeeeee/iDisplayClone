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
        private const int HardwareWakeDelayMs = 350; // 硬件输入延迟确认，避免接收端侧键鼠造成亮灭闪屏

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
                EnsureHooks();
                SetMonitorPower(false);
                _powerOff = true;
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
                if (DateTime.UtcNow < _holdUntil) return; // 本机硬件刚唤醒的保持期内尊重本机操作
                SetMonitorPower(false);
                _powerOff = true;
            }
        }

        /// <summary>
        /// 检测到真实键鼠硬件输入：延迟 350ms 再唤醒。
        /// 若期间收到接收端回传输入（AfterTouchInput）则取消唤醒，
        /// 从而区分「Windows 本机硬件键鼠」与「接收端外接键鼠/触控」，彻底消除闪屏。
        /// </summary>
        private void OnHardwareActivity()
        {
            lock (_sync)
            {
                if (!_active) return;
                if (_powerOff)
                {
                    _pendingWake = true;
                    _pendingWakeAt = DateTime.UtcNow.AddMilliseconds(HardwareWakeDelayMs);
                }
                else
                {
                    _holdUntil = DateTime.UtcNow.AddSeconds(HoldSeconds);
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
                            if (_powerOff) { SetMonitorPower(true); _powerOff = false; }
                            _holdUntil = DateTime.UtcNow.AddSeconds(HoldSeconds);
                        }
                    }
                    else if (!_powerOff && DateTime.UtcNow >= _holdUntil)
                    {
                        SetMonitorPower(false);
                        _powerOff = true;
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
                if (_powerOff) { SetMonitorPower(true); _powerOff = false; }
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
                bool injected = (info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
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
        /// 控制显示器电源：只熄/亮物理显示器，跳过虚拟扩展显示器，
        /// 保证「仅第二屏幕投屏」时主屏真实熄屏而接收端画面与采集不受影响。
        /// </summary>
        public static void SetMonitorPower(bool on)
        {
            try
            {
                IntPtr state = on ? new IntPtr(-1) : new IntPtr(2); // -1=开启, 2=关闭
                IntPtr msgResult;
                int sent = 0;
                List<string> physical = new List<string>();
                foreach (Screen s in Screen.AllScreens)
                {
                    if (!VirtualDisplayManager.IsVirtualMonitor(s.DeviceName))
                        physical.Add(s.DeviceName);
                }
                if (physical.Count == 0)
                {
                    SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SYSCOMMAND,
                                       new IntPtr((int)SC_MONITORPOWER), state,
                                       SMTO_ABORTIFHUNG, 200, out msgResult);
                    return;
                }
                EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    IntPtr monitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                    if (monitor == IntPtr.Zero) return true;
                    MONITORINFOEX mi = new MONITORINFOEX();
                    mi.cbSize = (uint)Marshal.SizeOf(typeof(MONITORINFOEX));
                    if (!GetMonitorInfo(monitor, ref mi)) return true;
                    foreach (string name in physical)
                    {
                        if (string.Equals(name, mi.szDevice, StringComparison.OrdinalIgnoreCase))
                        {
                            SendMessageTimeout(hWnd, WM_SYSCOMMAND, new IntPtr((int)SC_MONITORPOWER),
                                               state, SMTO_ABORTIFHUNG, 200, out msgResult);
                            sent++;
                            break;
                        }
                    }
                    return sent < physical.Count * 3; // 每块物理屏最多找 3 个窗口，避免广播式开销
                }, IntPtr.Zero);
                if (sent == 0)
                {
                    SendMessageTimeout(new IntPtr(HWND_BROADCAST), WM_SYSCOMMAND,
                                       new IntPtr((int)SC_MONITORPOWER), state,
                                       SMTO_ABORTIFHUNG, 200, out msgResult);
                }
            }
            catch { }
        }
    }
}
