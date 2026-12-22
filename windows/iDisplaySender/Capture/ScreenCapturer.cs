using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// 屏幕/窗口采集：支持主屏、扩展屏、所有已打开窗口、整个虚拟桌面（仅投屏）。
    /// 兼容 Win7/8/10/11 与多显示器；窗口用 PrintWindow，失败自动回退到屏幕区域抓取。
    /// </summary>
    internal class ScreenCapturer
    {
        private readonly bool _showCursor;
        private readonly CaptureMode _mode;
        private readonly int _index;
        private readonly string _targetTitle;
        private Rectangle _region;          // 当前采集区域（虚拟屏幕坐标系）
        private IntPtr _windowHandle = IntPtr.Zero;

        public ScreenCapturer(bool showCursor)
            : this(CaptureMode.PrimaryScreen, 0, "", showCursor)
        {
        }

        public ScreenCapturer(CaptureMode mode, int index, string targetTitle, bool showCursor)
        {
            _mode = mode;
            _index = index;
            _targetTitle = targetTitle ?? "";
            _showCursor = showCursor;
            RefreshBounds();
        }

        #region Win32
        [StructLayout(LayoutKind.Sequential)]
        private struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern bool GetCursorInfo(out CURSORINFO pci);
        [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y,
            IntPtr hIcon, int cx, int cy, int iStepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);
        [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint nFlags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        #endregion

        private const int CURSOR_SHOWING = 0x00000001;
        private const int DI_NORMAL = 0x0003;
        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

        /// <summary>可选窗口项（句柄 + 标题），供界面下拉使用。</summary>
        internal class WindowItem
        {
            public IntPtr Handle;
            public string Title;
            public override string ToString() { return Title; }
        }

        /// <summary>枚举所有已打开的可见顶层窗口（排除自身程序、隐藏窗、无标题窗）。</summary>
        public static List<WindowItem> ListWindows()
        {
            List<WindowItem> list = new List<WindowItem>();
            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == selfPid) return true;
                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();
                if (string.IsNullOrEmpty(title)) return true;
                RECT r;
                if (!GetWindowRect(hWnd, out r)) return true;
                if ((r.Right - r.Left) < 40 || (r.Bottom - r.Top) < 40) return true;
                list.Add(new WindowItem { Handle = hWnd, Title = title });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>可用显示器描述列表（供界面下拉：仅主屏幕 / 各扩展屏）。</summary>
        public static List<string> ListScreens()
        {
            List<string> items = new List<string>();
            foreach (Screen s in Screen.AllScreens)
            {
                items.Add((s.Primary ? "主屏 - " : "扩展屏 - ") +
                          s.Bounds.Width + "x" + s.Bounds.Height +
                          " @" + s.Bounds.X + "," + s.Bounds.Y);
            }
            return items;
        }

        public void RefreshBounds()
        {
            _windowHandle = IntPtr.Zero;
            switch (_mode)
            {
                case CaptureMode.PrimaryScreen:
                {
                    Screen primary = Screen.PrimaryScreen;
                    _region = primary != null ? primary.Bounds : SystemInformation.VirtualScreen;
                    break;
                }
                case CaptureMode.ExtendedScreen:
                {
                    List<Screen> secondaries = new List<Screen>();
                    foreach (Screen s in Screen.AllScreens) if (!s.Primary) secondaries.Add(s);
                    if (secondaries.Count > 0)
                    {
                        Screen target = secondaries[_index % secondaries.Count];
                        _region = target.Bounds;
                    }
                    else
                    {
                        _region = SystemInformation.VirtualScreen; // 无扩展屏则退回整个桌面
                    }
                    break;
                }
                case CaptureMode.Window:
                {
                    List<WindowItem> wins = ListWindows();
                    WindowItem chosen = null;
                    if (!string.IsNullOrEmpty(_targetTitle))
                    {
                        foreach (WindowItem w in wins)
                            if (w.Title == _targetTitle) { chosen = w; break; }
                    }
                    if (chosen == null && wins.Count > 0)
                        chosen = wins[_index % wins.Count];
                    if (chosen != null)
                    {
                        _windowHandle = chosen.Handle;
                        RECT r;
                        if (GetWindowRect(chosen.Handle, out r))
                            _region = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                        else
                            _region = SystemInformation.VirtualScreen;
                    }
                    else
                    {
                        _region = SystemInformation.VirtualScreen;
                    }
                    break;
                }
                default:
                    _region = SystemInformation.VirtualScreen;
                    break;
            }
        }

        public Size NativeSize { get { return _region.Size; } }

        /// <summary>采集当前来源，返回 32bpp 位图。</summary>
        public Bitmap Capture()
        {
            int w = Math.Max(1, _region.Width), h = Math.Max(1, _region.Height);
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                bool windowOk = false;
                if (_mode == CaptureMode.Window && _windowHandle != IntPtr.Zero && IsWindow(_windowHandle))
                {
                    try
                    {
                        IntPtr hdc = g.GetHdc();
                        try { windowOk = PrintWindow(_windowHandle, hdc, PW_RENDERFULLCONTENT); }
                        finally { g.ReleaseHdc(hdc); }
                    }
                    catch { windowOk = false; }
                }
                if (!windowOk)
                {
                    g.CopyFromScreen(_region.X, _region.Y, 0, 0, new Size(w, h),
                                     CopyPixelOperation.SourceCopy);
                }
                if (_showCursor && _mode != CaptureMode.Window) DrawCursor(g);
            }
            return bmp;
        }

        /// <summary>采集并缩放到指定分辨率（用于匹配设定分辨率）。</summary>
        public Bitmap Capture(int targetW, int targetH)
        {
            Bitmap raw = Capture();
            if (targetW <= 0 || targetH <= 0 || (targetW == raw.Width && targetH == raw.Height))
                return raw;
            Bitmap scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(raw, new Rectangle(0, 0, targetW, targetH));
            }
            raw.Dispose();
            return scaled;
        }

        private void DrawCursor(Graphics g)
        {
            CURSORINFO ci = new CURSORINFO();
            ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
            if (!GetCursorInfo(out ci) || ci.flags != CURSOR_SHOWING || ci.hCursor == IntPtr.Zero) return;

            // 光标不在采集区域内则不绘制
            if (ci.ptScreenPos.x < _region.X || ci.ptScreenPos.x > _region.Right ||
                ci.ptScreenPos.y < _region.Y || ci.ptScreenPos.y > _region.Bottom) return;

            IntPtr hIcon = CopyIcon(ci.hCursor);
            if (hIcon == IntPtr.Zero) return;
            ICONINFO ii;
            if (GetIconInfo(hIcon, out ii))
            {
                int x = ci.ptScreenPos.x - _region.X - ii.xHotspot;
                int y = ci.ptScreenPos.y - _region.Y - ii.yHotspot;
                IntPtr hdc = g.GetHdc();
                try { DrawIconEx(hdc, x, y, hIcon, 0, 0, 0, IntPtr.Zero, DI_NORMAL); }
                finally { g.ReleaseHdc(hdc); }
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }
            DestroyIcon(hIcon);
        }
    }
}
