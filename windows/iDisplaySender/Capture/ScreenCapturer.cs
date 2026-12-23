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
    /// 屏幕/窗口采集（参考 Win10 投影）：
    /// 仅电脑屏幕=整个虚拟桌面；扩展=主屏右侧区域；窗口=所有已打开窗口（含最小化）；
    /// 仅第二屏幕投屏=电脑熄屏但采集整个虚拟桌面。
    /// 兼容 Win7/8/10/11 与多显示器。
    /// </summary>
    internal class ScreenCapturer : IDisposable
    {
        private readonly bool _showCursor;
        private readonly CaptureMode _mode;
        private readonly int _index;
        private readonly string _targetTitle;
        private Rectangle _region;          // 当前采集区域（虚拟屏幕坐标系）
        private IntPtr _windowHandle = IntPtr.Zero;
        private bool _targetMinimized;
        private Bitmap _minimizedCache;
        private DateTime _lastMinimizedCapture = DateTime.MinValue;
        private readonly object _cacheLock = new object();

        public ScreenCapturer(bool showCursor)
            : this(CaptureMode.PcOnly, 0, "", showCursor)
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
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest,
            int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);
        private const int LOGPIXELSX = 88;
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
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool UpdateWindow(IntPtr hWnd);
        private const int SW_SHOWNOACTIVATE = 4;   // 还原最小化窗口但不抢焦点
        private const int SW_SHOWMINNOACTIVE = 7;  // 重新最小化但不激活其他窗口

        /// <summary>可选窗口项（句柄 + 标题），包含最小化的程序窗口。</summary>
        internal class WindowItem
        {
            public IntPtr Handle;
            public string Title;
            public bool IsMinimized;
            public string DisplayTitle { get { return IsMinimized ? Title + "（已最小化）" : Title; } }
            public override string ToString() { return DisplayTitle; }
        }

        /// <summary>枚举所有已打开的顶层窗口（含最小化的程序窗口；排除自身程序、隐藏窗、无标题窗）。</summary>
        public static List<WindowItem> ListWindows()
        {
            List<WindowItem> list = new List<WindowItem>();
            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hWnd)) return true;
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
                list.Add(new WindowItem { Handle = hWnd, Title = title, IsMinimized = IsIconic(hWnd) });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>可用显示器描述列表（供界面显示当前显示布局）。</summary>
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

        /// <summary>扩展源类型：右侧扩展屏 / 其他位置副屏 / 主屏右侧兼容区域。</summary>
        internal enum ExtendSourceKind { RightMonitor, OtherMonitor, PrimaryRightArea }

        /// <summary>仅主屏右侧的显示器（物理副屏或虚拟扩展屏）。</summary>
        public static List<Screen> RightSideScreens()
        {
            Screen primary = Screen.PrimaryScreen;
            List<Screen> list = new List<Screen>();
            if (primary == null) return list;
            int edge = primary.Bounds.Right;
            foreach (Screen s in Screen.AllScreens)
                if (!s.Primary && s.Bounds.Left >= edge - 4 && s.Bounds.Right > edge + 4)
                    list.Add(s);
            list.Sort(delegate(Screen a, Screen b) { return a.Bounds.Left.CompareTo(b.Bounds.Left); });
            return list;
        }

        /// <summary>按 Win10 扩展投影语义解析扩展区域，永不返回黑屏空区域：
        /// 1) 主屏右侧已接入物理/虚拟扩展屏 → 投屏该区域（真正的桌面延伸）；
        /// 2) 有其他位置的副屏 → 投屏该副屏（并提示调整到主屏右侧）；
        /// 3) 单屏 → 投屏主屏右侧真实区域（兼容模式，不黑屏），安装虚拟扩展屏后可获得独立桌面延伸。</summary>
        public static Rectangle ExtendRegion(out ExtendSourceKind kind)
        {
            List<Screen> right = RightSideScreens();
            if (right.Count > 0)
            {
                Rectangle union = right[0].Bounds;
                for (int i = 1; i < right.Count; i++) union = Rectangle.Union(union, right[i].Bounds);
                kind = ExtendSourceKind.RightMonitor;
                return union;
            }
            Screen primary = Screen.PrimaryScreen;
            foreach (Screen s in Screen.AllScreens)
            {
                if (s.Primary || primary == null) continue;
                kind = ExtendSourceKind.OtherMonitor;
                return s.Bounds;
            }
            kind = ExtendSourceKind.PrimaryRightArea;
            if (primary == null) return SystemInformation.VirtualScreen;
            Rectangle p = primary.Bounds;
            // 取主屏右侧约一半宽度（偶数），保证是真实桌面内容且比例适合平板
            int w = Math.Max(64, Math.Min(p.Width / 2, (int)(p.Height * 1.6)));
            w -= w % 2;
            int h = p.Height - p.Height % 2;
            return Rectangle.FromLTRB(p.Right - w, p.Top, p.Right, p.Top + h);
        }

        /// <summary>系统显示缩放比率（100% = 1.0，150% = 1.5，200% = 2.0）。</summary>
        public static double DpiScale
        {
            get
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    IntPtr hdc = IntPtr.Zero;
                    try
                    {
                        hdc = g.GetHdc();
                        double d = GetDeviceCaps(hdc, LOGPIXELSX) / 96.0;
                        if (d >= 0.5 && d <= 4.0) return d;
                    }
                    catch { }
                    finally { if (hdc != IntPtr.Zero) g.ReleaseHdc(hdc); }
                }
                return 1.0;
            }
        }

        /// <summary>当前采集源是否有效（如扩展屏模式但无副屏时为 false）。</summary>
        public bool HasValidSource { get { return _region.Width >= 8 && _region.Height >= 8; } }

        /// <summary>
        /// 根据采集源物理尺寸、系统 DPI 缩放比率与画质档位计算自适应输出尺寸。
        /// 规则：等比缩放、不放大超过源尺寸、宽高取偶数；窗口模式与扩展屏模式均按各自源尺寸自适应。
        /// </summary>
        public static Size ComputeOutputSize(Size native, AppSettings settings, int clientW, int clientH)
        {
            double scale = DpiScale;
            if (native.Width < 8 || native.Height < 8)
                return new Size(640, 360); // 无有效源（如未接扩展屏）时的占位尺寸

            int maxW, maxH;
            switch (settings.Quality)
            {
                case QualityPreset.Smooth:   maxW = 1280; maxH = 720;  break;
                case QualityPreset.Standard: maxW = 1600; maxH = 900;  break;
                case QualityPreset.HD:       maxW = 1920; maxH = 1080; break;
                case QualityPreset.Ultra:    maxW = 2560; maxH = 1440; break;
                case QualityPreset.Original: maxW = 3840; maxH = 2160; break;
                default:
                    // 自适应：基准 1920x1080 随 DPI 缩放比率提升上限，兼顾清晰度与编码负载
                    maxW = (int)Math.Round(1920 * Math.Min(scale, 2.0));
                    maxH = (int)Math.Round(1080 * Math.Min(scale, 2.0));
                    break;
            }

            // 不超过接收端屏幕能力（留出 1.5 倍余量便于高 DPI 下清晰显示）
            if (clientW > 64 && clientH > 64)
            {
                maxW = Math.Min(maxW, (int)(clientW * 1.5));
                maxH = Math.Min(maxH, (int)(clientH * 1.5));
            }

            double factor = Math.Min(1.0, Math.Min((double)maxW / native.Width, (double)maxH / native.Height));
            int w = (int)Math.Round(native.Width * factor);
            int h = (int)Math.Round(native.Height * factor);
            w = Math.Max(2, w - w % 2);
            h = Math.Max(2, h - h % 2);
            return new Size(w, h);
        }

        public void RefreshBounds()
        {
            _windowHandle = IntPtr.Zero;
            _targetMinimized = false;
            lock (_cacheLock)
            {
                if (_minimizedCache != null) { _minimizedCache.Dispose(); _minimizedCache = null; }
                _lastMinimizedCapture = DateTime.MinValue;
            }
            switch (_mode)
            {
                case CaptureMode.PcOnly:
                case CaptureMode.SecondScreenOnly:
                {
                    // 整个屏幕：完整虚拟桌面（主屏 + 所有扩展区域；单屏时即整块主屏）
                    _region = SystemInformation.VirtualScreen;
                    break;
                }
                case CaptureMode.Extend:
                {
                    ExtendSourceKind kind;
                    _region = ExtendRegion(out kind);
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
                        _targetMinimized = chosen.IsMinimized;
                        RECT r;
                        if (GetWindowRect(chosen.Handle, out r))
                            _region = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                        else
                            _region = Rectangle.Empty;
                    }
                    else
                    {
                        _region = Rectangle.Empty;
                    }
                    break;
                }
                default:
                    _region = SystemInformation.VirtualScreen;
                    break;
            }
        }

        public Size NativeSize { get { return _region.Size; } }
        public Rectangle Region { get { return _region; } }

        /// <summary>采集当前来源，返回 32bpp 位图。</summary>
        public Bitmap Capture()
        {
            if (!HasValidSource)
                return new Bitmap(2, 2, PixelFormat.Format32bppRgb); // 无有效源时返回纯黑占位，避免崩溃

            // 最小化的程序窗口：无激活临时还原 -> PrintWindow -> 复原最小化，并缓存 250ms 避免频繁扰动窗口
            if (_mode == CaptureMode.Window && _targetMinimized &&
                _windowHandle != IntPtr.Zero && IsWindow(_windowHandle) && IsIconic(_windowHandle))
            {
                lock (_cacheLock)
                {
                    if (_minimizedCache != null &&
                        (DateTime.UtcNow - _lastMinimizedCapture).TotalMilliseconds < 250)
                        return new Bitmap(_minimizedCache);
                }
                Bitmap fresh = CaptureMinimizedWindow();
                lock (_cacheLock)
                {
                    if (_minimizedCache != null) _minimizedCache.Dispose();
                    _minimizedCache = fresh != null ? new Bitmap(fresh) : null;
                    _lastMinimizedCapture = DateTime.UtcNow;
                }
                return fresh ?? new Bitmap(2, 2, PixelFormat.Format32bppRgb);
            }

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

        /// <summary>抓取最小化窗口内容：临时无激活还原并 PrintWindow，随后立刻无激活最小化。</summary>
        private Bitmap CaptureMinimizedWindow()
        {
            int w = Math.Max(1, _region.Width), h = Math.Max(1, _region.Height);
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            bool restored = false;
            try
            {
                ShowWindow(_windowHandle, SW_SHOWNOACTIVATE);
                restored = true;
                UpdateWindow(_windowHandle);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    bool ok = false;
                    IntPtr hdc = g.GetHdc();
                    try { ok = PrintWindow(_windowHandle, hdc, PW_RENDERFULLCONTENT); }
                    finally { g.ReleaseHdc(hdc); }
                    if (!ok) { bmp.Dispose(); return null; }
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                return null;
            }
            finally
            {
                if (restored && IsWindow(_windowHandle) && IsIconic(_windowHandle) == false)
                    ShowWindow(_windowHandle, SW_SHOWMINNOACTIVE);
            }
        }

        public void Dispose()
        {
            lock (_cacheLock)
            {
                if (_minimizedCache != null) { _minimizedCache.Dispose(); _minimizedCache = null; }
            }
        }

        /// <summary>采集并缩放到指定分辨率（用于匹配设定分辨率）。
        /// 全屏模式使用 StretchBlt 直接从桌面 DC 缩放到目标位图，避免每帧分配 16MB 原尺寸缓存。</summary>
        public Bitmap Capture(int targetW, int targetH)
        {
            if (targetW > 0 && targetH > 0 && _mode != CaptureMode.Window && HasValidSource)
            {
                Bitmap fast = new Bitmap(targetW, targetH, PixelFormat.Format32bppRgb);
                bool ok = false;
                IntPtr srcDc = IntPtr.Zero;
                try
                {
                    srcDc = GetDC(IntPtr.Zero);
                    if (srcDc != IntPtr.Zero)
                    {
                        using (Graphics g = Graphics.FromImage(fast))
                        {
                            IntPtr dstDc = g.GetHdc();
                            try
                            {
                                SetStretchBltMode(dstDc, 3 /* HALFTONE */);
                                ok = StretchBlt(dstDc, 0, 0, targetW, targetH,
                                                srcDc, _region.X, _region.Y, _region.Width, _region.Height,
                                                0x00CC0020 /* SRCCOPY */ | 0x40000000 /* CAPTUREBLT */);
                            }
                            finally { g.ReleaseHdc(dstDc); }
                            if (ok && _showCursor)
                                DrawCursor(g, (double)targetW / Math.Max(1, _region.Width),
                                                (double)targetH / Math.Max(1, _region.Height));
                        }
                    }
                }
                catch { ok = false; }
                finally
                {
                    if (srcDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, srcDc);
                }
                if (ok) return fast;
                fast.Dispose();
            }
            Bitmap raw = Capture();
            if (targetW <= 0 || targetH <= 0 || (targetW == raw.Width && targetH == raw.Height))
                return raw;
            Bitmap scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(raw, new Rectangle(0, 0, targetW, targetH));
            }
            raw.Dispose();
            return scaled;
        }

        private void DrawCursor(Graphics g, double scaleX = 1.0, double scaleY = 1.0)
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
                int x = (int)Math.Round((ci.ptScreenPos.x - _region.X - ii.xHotspot) * scaleX);
                int y = (int)Math.Round((ci.ptScreenPos.y - _region.Y - ii.yHotspot) * scaleY);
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
