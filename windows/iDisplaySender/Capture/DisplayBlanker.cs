using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// 「仅第二屏幕投屏」的电脑端熄屏实现，保证接收端仍能看到完整桌面：
    ///  1) 首选 Win10 2004+ 的 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)：
    ///     覆盖整个虚拟桌面的置顶黑色透明输入层，用户看到的是黑屏（熄屏），
    ///     但 Windows 屏幕捕获 API 会跳过该层，因此 GDI 仍能采集到实时桌面；
    ///     触摸回传穿透覆盖层，且不会唤醒显示器，不影响熄屏效果。
    ///  2) 旧系统回退 WM_SYSCOMMAND/SC_MONITORPOWER 真实关闭显示器电源，
    ///     并在每次触摸输入后重新下发熄屏指令，避免输入唤醒屏幕。
    /// </summary>
    internal sealed class DisplayBlanker : IDisposable
    {
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const uint WS_EX_TOPMOST = 0x00000008;
        private const uint WS_EX_TRANSPARENT = 0x00000020;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int BLACK_BRUSH = 5;
        private const int HWND_BROADCAST = -1;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const uint SC_MONITORPOWER = 0xF170;
        private const string ClassName = "iDisplayBlankOverlay";

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        // 静态持有委托，防止被 GC 回收后回调崩溃
        private static readonly WndProc _wndProc = OnWindowMessage;
        private static bool _classRegistered;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg,
            IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int ShowCursor(bool bShow);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg,
            IntPtr wParam, IntPtr lParam);
        [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int fnObject);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint esFlags);
        private const uint ES_CONTINUOUS = 0x80000000;
        private const uint ES_DISPLAY_REQUIRED = 0x00000002;
        private const uint ES_SYSTEM_REQUIRED = 0x00000001;

        private static IntPtr OnWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private readonly object _sync = new object();
        private IntPtr _overlay = IntPtr.Zero;
        private int _cursorHideCount;
        private bool _powerOff;
        private bool _active;
        private string _method = "";

        public bool Active { get { lock (_sync) return _active; } }
        /// <summary>"overlay" = 排除捕获的黑屏覆盖层；"power" = 关闭显示器电源；"" = 未启用。</summary>
        public string Method { get { lock (_sync) return _method; } }

        /// <summary>启用熄屏，返回实际采用的方式："overlay" 或 "power"。</summary>
        public string Start()
        {
            lock (_sync)
            {
                if (_active) return _method;
                if (TryCreateOverlay())
                {
                    // 覆盖层模式下阻止 Windows 因空闲自动关闭显示器/锁屏，确保接收端画面持续
                    SetThreadExecutionState(ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED);
                    _method = "overlay";
                    _active = true;
                    return _method;
                }
                SetMonitorPower(false);
                _powerOff = true;
                _method = "power";
                _active = true;
                return _method;
            }
        }

        /// <summary>触摸回传后调用：电源熄屏回退模式下防止输入唤醒电脑屏幕。</summary>
        public void ReapplyAfterInput()
        {
            string method;
            lock (_sync) { method = _method; }
            if (!_active || method != "power") return;
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                Thread.Sleep(80);
                lock (_sync)
                {
                    if (_active && _method == "power") SetMonitorPower(false);
                }
            });
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (_overlay != IntPtr.Zero)
                {
                    DestroyWindow(_overlay);
                    _overlay = IntPtr.Zero;
                }
                while (_cursorHideCount > 0) { ShowCursor(true); _cursorHideCount--; }
                if (_method == "overlay") SetThreadExecutionState(ES_CONTINUOUS);
                if (_powerOff) { SetMonitorPower(true); _powerOff = false; }
                _active = false;
                _method = "";
            }
        }

        public void Dispose() { Stop(); }

        private bool TryCreateOverlay()
        {
            try
            {
                if (!_classRegistered)
                {
                    WNDCLASSEX wc = new WNDCLASSEX();
                    wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
                    wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc);
                    wc.hInstance = GetModuleHandle(null);
                    wc.hbrBackground = GetStockObject(BLACK_BRUSH);
                    wc.lpszClassName = ClassName;
                    _classRegistered = RegisterClassEx(ref wc) != 0;
                }
                if (!_classRegistered) return false;

                Rectangle v = SystemInformation.VirtualScreen;
                IntPtr hwnd = CreateWindowEx(
                    WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW,
                    ClassName, "", WS_POPUP | WS_VISIBLE,
                    v.X, v.Y, Math.Max(1, v.Width), Math.Max(1, v.Height),
                    IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return false;

                // Win10 2004+：该窗口对屏幕捕获不可见，因此可在黑屏状态下继续采集底层桌面
                if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
                {
                    DestroyWindow(hwnd);
                    return false;
                }
                SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */,
                             v.X, v.Y, Math.Max(1, v.Width), Math.Max(1, v.Height), SWP_SHOWWINDOW);
                _overlay = hwnd;
                _cursorHideCount = 0;
                for (int i = 0; i < 10; i++)
                {
                    if (ShowCursor(false) < 0) break;
                    _cursorHideCount++;
                }
                return true;
            }
            catch
            {
                if (_overlay != IntPtr.Zero) { DestroyWindow(_overlay); _overlay = IntPtr.Zero; }
                return false;
            }
        }

        /// <summary>控制显示器电源：on=true 唤醒，on=false 熄屏。</summary>
        public static void SetMonitorPower(bool on)
        {
            try
            {
                IntPtr state = on ? new IntPtr(-1) : new IntPtr(2); // -1=开启, 2=关闭
                SendMessage(new IntPtr(HWND_BROADCAST), WM_SYSCOMMAND,
                            new IntPtr((int)SC_MONITORPOWER), state);
            }
            catch { }
        }
    }
}
