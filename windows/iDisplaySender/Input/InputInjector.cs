using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace iDisplaySender
{
    /// <summary>把 iPad 回传的归一化触摸坐标映射为 Windows 鼠标事件。</summary>
    internal static class InputInjector
    {
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy,
                                                                         uint dwData, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private static bool _leftDown;

        /// <summary>x,y 为 0..1 归一化坐标，映射到当前投屏源区域（主屏/扩展屏/窗口）物理像素。</summary>
        public static void Apply(double x, double y, string action, double dx, double dy, Rectangle region)
        {
            if (x < 0) x = 0; if (x > 1) x = 1;
            if (y < 0) y = 0; if (y > 1) y = 1;
            int vx, vy, vw, vh;
            if (region.Width >= 8 && region.Height >= 8)
            {
                vx = region.X; vy = region.Y; vw = region.Width; vh = region.Height;
            }
            else
            {
                vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
                vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
                vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
                vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            }
            int px = vx + (int)(x * vw);
            int py = vy + (int)(y * vh);

            switch (action)
            {
                case "down":
                    SetCursorPos(px, py);
                    if (!_leftDown) { mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero); _leftDown = true; }
                    break;
                case "move":
                    SetCursorPos(px, py);
                    break;
                case "up":
                    SetCursorPos(px, py);
                    if (_leftDown) { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); _leftDown = false; }
                    break;
                case "right":
                    SetCursorPos(px, py);
                    mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
                case "scroll":
                    int wheel = dy > 0 ? -120 : 120; // iPad 下滑 => 页面向下滚动
                    mouse_event(MOUSEEVENTF_WHEEL, 0, 0, (uint)wheel, UIntPtr.Zero);
                    break;
                case "click":
                    SetCursorPos(px, py);
                    mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    break;
            }
        }

        public static void ReleaseAll()
        {
            if (_leftDown) { mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero); _leftDown = false; }
        }
    }
}
