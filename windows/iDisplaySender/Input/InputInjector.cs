using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// 把 iPad 回传的归一化触摸坐标映射为 Windows 鼠标事件。
    /// 全部事件经 SendInput 注入并携带 TouchMagic 标记，便于 DisplayBlanker 的全局钩子
    /// 区分「接收端触摸」与「电脑本机键鼠硬件」，从而保证触摸不唤醒熄屏中的主屏。
    /// </summary>
    internal static class InputInjector
    {
        public const ulong TouchMagic = 0x49445350434C4945UL;
        /// <summary>32 位进程无法把 64 位魔数放进 UIntPtr，退回低 32 位避免 OverflowException。</summary>
        public static UIntPtr TouchMagicPtr
        {
            get
            {
                return UIntPtr.Size == 8
                    ? new UIntPtr(TouchMagic)
                    : new UIntPtr(unchecked((uint)TouchMagic));
            }
        }
        public static bool IsTouchMagic(UIntPtr value)
        {
            return UIntPtr.Size == 8
                ? value.ToUInt64() == TouchMagic
                : value.ToUInt32() == unchecked((uint)TouchMagic);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private static bool _leftDown;

        private static void Inject(uint flags, int dx, int dy, uint mouseData = 0)
        {
            INPUT input = new INPUT();
            input.type = INPUT_MOUSE;
            input.mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = mouseData,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = TouchMagicPtr
            };
            SendInput(1, new INPUT[] { input }, Marshal.SizeOf(typeof(INPUT)));
        }

        /// <summary>判断 region 在 dirX/dirY 方向是否紧邻另一块显示器（容差 4px）。</summary>
        private static bool HasNeighbor(Rectangle region, int dirX, int dirY)
        {
            try
            {
                foreach (Screen s in Screen.AllScreens)
                {
                    Rectangle b = s.Bounds;
                    if (b.X == region.X && b.Y == region.Y && b.Width == region.Width && b.Height == region.Height)
                        continue;
                    if (dirX != 0)
                    {
                        int overlap = Math.Min(region.Bottom, b.Bottom) - Math.Max(region.Top, b.Top);
                        if (overlap <= 16) continue;
                        if (dirX < 0 && Math.Abs(b.Right - region.X) <= 4) return true;
                        if (dirX > 0 && Math.Abs(b.Left - region.Right) <= 4) return true;
                    }
                    else
                    {
                        int overlap = Math.Min(region.Right, b.Right) - Math.Max(region.Left, b.Left);
                        if (overlap <= 16) continue;
                        if (dirY < 0 && Math.Abs(b.Bottom - region.Y) <= 4) return true;
                        if (dirY > 0 && Math.Abs(b.Top - region.Bottom) <= 4) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void MoveTo(int px, int py)
        {
            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            int dx = (int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1));
            int dy = (int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1));
            if (dx < 0) dx = 0; if (dx > 65535) dx = 65535;
            if (dy < 0) dy = 0; if (dy > 65535) dy = 65535;
            Inject(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, dx, dy);
        }

        /// <summary>x,y 为 0..1 归一化坐标，映射到当前投屏源区域（主屏/扩展/窗口）物理像素。</summary>
        public static void Apply(double x, double y, string action, double dx, double dy, Rectangle region)
        {
            Apply(x, y, action, dx, dy, region, false);
        }

        /// <summary>
        /// 扩展模式下 allowCrossScreen=true：在与其他显示器相邻的边缘预留一小段跨屏区，
        /// 让接收端触摸可以把鼠标从扩展屏拖回主屏，实现 Win10 扩展桌面的跨屏自由移动。
        /// </summary>
        public static void Apply(double x, double y, string action, double dx, double dy,
                                 Rectangle region, bool allowCrossScreen)
        {
            if (x < 0) x = 0; if (x > 1) x = 1;
            if (y < 0) y = 0; if (y > 1) y = 1;
            int vx, vy, vw, vh;
            int deskX = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int deskY = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int deskW = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int deskH = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            if (region.Width >= 8 && region.Height >= 8)
            {
                vx = region.X; vy = region.Y; vw = region.Width; vh = region.Height;
            }
            else
            {
                vx = deskX; vy = deskY; vw = deskW; vh = deskH;
            }
            if (allowCrossScreen && region.Width >= 8 && region.Height >= 8)
            {
                int marginX = Math.Min(120, Math.Max(48, vw / 10));
                int marginY = Math.Min(120, Math.Max(48, vh / 10));
                if (HasNeighbor(region, -1, 0)) { vx -= marginX; vw += marginX; }
                if (HasNeighbor(region, 1, 0)) vw += marginX;
                if (HasNeighbor(region, 0, -1)) { vy -= marginY; vh += marginY; }
                if (HasNeighbor(region, 0, 1)) vh += marginY;
                if (vx < deskX) { vw -= (deskX - vx); vx = deskX; }
                if (vy < deskY) { vh -= (deskY - vy); vy = deskY; }
                if (vx + vw > deskX + deskW) vw = deskX + deskW - vx;
                if (vy + vh > deskY + deskH) vh = deskY + deskH - vy;
                if (vw < 8) { vx = deskX; vw = deskW; }
                if (vh < 8) { vy = deskY; vh = deskH; }
            }
            int px = vx + (int)(x * vw);
            int py = vy + (int)(y * vh);

            switch (action)
            {
                case "down":
                    MoveTo(px, py);
                    if (!_leftDown) { Inject(MOUSEEVENTF_LEFTDOWN, 0, 0); _leftDown = true; }
                    break;
                case "move":
                    MoveTo(px, py);
                    break;
                case "up":
                    MoveTo(px, py);
                    if (_leftDown) { Inject(MOUSEEVENTF_LEFTUP, 0, 0); _leftDown = false; }
                    break;
                case "right":
                    MoveTo(px, py);
                    Inject(MOUSEEVENTF_RIGHTDOWN, 0, 0);
                    Inject(MOUSEEVENTF_RIGHTUP, 0, 0);
                    break;
                case "scroll":
                    int wheel = dy > 0 ? -120 : 120; // iPad 下滑 => 页面向下滚动
                    Inject(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)wheel));
                    break;
                case "click":
                    MoveTo(px, py);
                    Inject(MOUSEEVENTF_LEFTDOWN, 0, 0);
                    Inject(MOUSEEVENTF_LEFTUP, 0, 0);
                    break;
            }
        }

        public static void ReleaseAll()
        {
            if (_leftDown) { Inject(MOUSEEVENTF_LEFTUP, 0, 0); _leftDown = false; }
        }
    }
}
