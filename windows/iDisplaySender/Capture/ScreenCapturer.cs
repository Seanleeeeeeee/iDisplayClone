using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>基于 GDI CopyFromScreen 的屏幕采集，兼容 Win7/8/10/11 与多显示器。</summary>
    internal class ScreenCapturer
    {
        private readonly bool _showCursor;
        private Rectangle _virtualScreen;

        public ScreenCapturer(bool showCursor)
        {
            _showCursor = showCursor;
            RefreshBounds();
        }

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

        [DllImport("user32.dll")] private static extern bool GetCursorInfo(out CURSORINFO pci);
        [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y,
            IntPtr hIcon, int cx, int cy, int iStepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);
        [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

        private const int CURSOR_SHOWING = 0x00000001;
        private const int DI_NORMAL = 0x0003;

        public void RefreshBounds()
        {
            _virtualScreen = SystemInformation.VirtualScreen;
        }

        public Size NativeSize { get { return _virtualScreen.Size; } }

        /// <summary>采集整个虚拟屏幕，返回 32bpp 位图。</summary>
        public Bitmap Capture()
        {
            int w = _virtualScreen.Width, h = _virtualScreen.Height;
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(_virtualScreen.X, _virtualScreen.Y, 0, 0, new Size(w, h),
                                 CopyPixelOperation.SourceCopy);
                if (_showCursor) DrawCursor(g);
            }
            return bmp;
        }

        /// <summary>采集并缩放到指定分辨率（用于匹配 iPad 屏幕比例）。</summary>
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

            IntPtr hIcon = CopyIcon(ci.hCursor);
            if (hIcon == IntPtr.Zero) return;
            ICONINFO ii;
            if (GetIconInfo(hIcon, out ii))
            {
                int x = ci.ptScreenPos.x - _virtualScreen.X - ii.xHotspot;
                int y = ci.ptScreenPos.y - _virtualScreen.Y - ii.yHotspot;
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
