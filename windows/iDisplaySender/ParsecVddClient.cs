using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace iDisplaySender
{
    /// <summary>
    /// Parsec Virtual Display Driver (WHQL 签名，IddCx 1.4/1.5，Win10 19045 原生可用) 控制器。
    /// 通过 IOCTL 插入虚拟显示器，并按驱动约定每 60ms 发送 UPDATE 保活
    /// （停止 ping 后驱动会自动拔出所有虚拟显示器）。
    /// </summary>
    internal static class ParsecVddClient
    {
        private const uint VDD_IOCTL_ADD = 0x0022e004;
        private const uint VDD_IOCTL_REMOVE = 0x0022a008;
        private const uint VDD_IOCTL_UPDATE = 0x0022a00c;
        private const uint VDD_IOCTL_VERSION = 0x0022e010;

        private static Guid VddAdapterGuid = new Guid("00b41627-04c4-429e-a26e-0265cf50c8fa");
        private static Guid DisplayClassGuid = new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");
        private const string HardwareId = @"Root\Parsec\VDA";

        private static IntPtr _handle = IntPtr.Zero;
        private static Thread _keepAlive;
        private static readonly object _lock = new object();
        private static readonly List<int> _addedIndices = new List<int>();

        /// <summary>安装 Parsec VDD 驱动、插入一块虚拟显示器并启动保活线程。</summary>
        public static bool InstallAndActivate(string driverDir, Action<string> log, int clientW, int clientH)
        {
            string nefconw = Path.Combine(driverDir, "nefconw.exe");
            string devcon = Path.Combine(driverDir, "devcon.exe");
            string inf = Path.Combine(driverDir, "mm.inf");
            if (!File.Exists(inf) || (!File.Exists(nefconw) && !File.Exists(devcon)))
            {
                log("Parsec VDD 驱动文件缺失: " + driverDir);
                return false;
            }

            // 驱动从 HKLM\SOFTWARE\Parsec\vdd\<0..4> 逐项读取预设分辨率（width/height/hz），
            // 不是根键下直接放 width/height；写错层级会导致扩展屏退回默认 1920x1080。
            try
            {
                int w = clientW > 128 ? clientW : 1280;
                int h = clientH > 128 ? clientH : 960;
                double aspect = (double)w / h;
                int vw = aspect > 1.3 ? 1920 : 1600;
                int vh = (int)Math.Round(vw / aspect / 2.0) * 2;
                if (vh < 720) vh = 720;
                if (vh > 1440) { vh = 1440; vw = (int)Math.Round(vh * aspect / 2.0) * 2; }
                vw -= vw % 2;
                using (RegistryKey root = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Parsec\vdd"))
                {
                    if (root != null)
                    {
                        for (int i = 0; i < 5; i++)
                        {
                            using (RegistryKey key = root.CreateSubKey(i.ToString()))
                            {
                                if (key == null) continue;
                                key.SetValue("width", vw, RegistryValueKind.DWord);
                                key.SetValue("height", vh, RegistryValueKind.DWord);
                                key.SetValue("hz", 60, RegistryValueKind.DWord);
                            }
                        }
                        log("Parsec VDD 预设分辨率(0..4): " + vw + "x" + vh + "@60");
                    }
                }
            }
            catch (Exception ex) { log("写入 Parsec VDD 分辨率注册表失败: " + ex.Message); }

            if (File.Exists(devcon))
            {
                // 0.41 版：devcon install <inf> Root\Parsec\VDA 一步完成根节点创建与驱动绑定
                RunProcess(devcon, "remove " + HardwareId, 15000);
                int cr = RunProcess(devcon, "install \"" + inf + "\" " + HardwareId, 30000);
                log("devcon 安装 Root\\Parsec\\VDA 返回 " + cr);
            }
            else
            {
                string clsGuid = DisplayClassGuid.ToString("D").ToUpperInvariant();
                RunProcess(nefconw, "--remove-device-node --hardware-id " + HardwareId +
                           " --class-guid \"" + clsGuid + "\"", 15000);
                int cr = RunProcess(nefconw, "--create-device-node --class-name Display --class-guid \"" +
                                    clsGuid + "\" --hardware-id " + HardwareId, 20000);
                log("创建 Root\\Parsec\\VDA 设备返回 " + cr);
                string pnputil = FindPnpUtil();
                if (!string.IsNullOrEmpty(pnputil))
                    RunProcess(pnputil, "/add-driver \"" + inf + "\" /install", 30000);
                bool reboot;
                bool bound = UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf,
                                                              INSTALLFLAG_FORCE, out reboot);
                log("绑定 Parsec VDD 驱动返回 " + bound);
            }
            Thread.Sleep(800);

            IntPtr handle = OpenDeviceHandle();
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                log("无法打开 Parsec VDD 设备接口");
                return false;
            }
            int ver = IoControl(handle, VDD_IOCTL_VERSION, null, 0);
            log("Parsec VDD 版本: " + ver);
            int idx = IoControl(handle, VDD_IOCTL_ADD, null, 0);
            log("Parsec VDD 插入虚拟显示器返回索引 " + idx);
            IoControl(handle, VDD_IOCTL_UPDATE, null, 0);

            lock (_lock)
            {
                _addedIndices.Clear();
                if (idx >= 0) _addedIndices.Add(idx);
                if (_handle != IntPtr.Zero && _handle != new IntPtr(-1)) CloseHandle(_handle);
                _handle = handle;
                if (_keepAlive == null || !_keepAlive.IsAlive)
                {
                    _keepAlive = new Thread(KeepAliveLoop) { IsBackground = true, Name = "ParsecVddKeepAlive" };
                    _keepAlive.Start();
                }
            }
            return idx >= 0;
        }

        /// <summary>拔出 Parsec VDD 虚拟显示器并停止保活；切回「仅电脑屏幕」时必须调用。</summary>
        public static void Deactivate(Action<string> log = null)
        {
            lock (_lock)
            {
                IntPtr h = _handle;
                _handle = IntPtr.Zero; // 保活线程下一轮立即退出
                _keepAlive = null;
                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    _addedIndices.Clear();
                    return;
                }
                foreach (int idx in _addedIndices)
                {
                    // 16-bit 大端索引，与官方 VddRemoveDisplay 一致
                    byte[] data = new byte[] { (byte)((idx >> 8) & 0xFF), (byte)(idx & 0xFF) };
                    IoControl(h, VDD_IOCTL_REMOVE, data, 2);
                }
                _addedIndices.Clear();
                IoControl(h, VDD_IOCTL_UPDATE, null, 0);
                CloseHandle(h);
                if (log != null) log("已拔出 Parsec 虚拟扩展屏并停止保活");
            }
        }

        private static void KeepAliveLoop()
        {
            while (true)
            {
                try
                {
                    IntPtr h;
                    lock (_lock) { h = _handle; }
                    if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                    IoControl(h, VDD_IOCTL_UPDATE, null, 0);
                }
                catch { }
                Thread.Sleep(60);
            }
        }

        /// <summary>
        /// 由主进程（非提权）持续向 Parsec VDD 发送 UPDATE 保活。
        /// 提权安装子进程退出后，若无保活，驱动会在约 1 秒内自动拔出所有虚拟显示器（表现为扩展屏黑屏）。
        /// INF 授权 Everyone 读写设备接口，因此普通权限主进程也能直接打开设备。
        /// </summary>
        public static bool StartKeepAlive(Action<string> log = null)
        {
            lock (_lock)
            {
                if (_keepAlive != null && _keepAlive.IsAlive &&
                    _handle != IntPtr.Zero && _handle != new IntPtr(-1))
                    return true;
                IntPtr h = OpenDeviceHandle();
                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    if (log != null) log("Parsec VDD 保活：设备接口尚未就绪");
                    return false;
                }
                if (_handle != IntPtr.Zero && _handle != new IntPtr(-1)) CloseHandle(_handle);
                _handle = h;
                IoControl(h, VDD_IOCTL_UPDATE, null, 0);
                if (_keepAlive == null || !_keepAlive.IsAlive)
                {
                    _keepAlive = new Thread(KeepAliveLoop) { IsBackground = true, Name = "ParsecVddKeepAlive" };
                    _keepAlive.Start();
                    if (log != null) log("Parsec VDD 保活线程已启动（主进程维持虚拟扩展屏）");
                }
                return true;
            }
        }

        /// <summary>查询 Parsec VDD 设备接口是否已安装。</summary>
        public static bool IsInstalled()
        {
            IntPtr h = OpenDeviceHandle();
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            CloseHandle(h);
            return true;
        }

        private static IntPtr OpenDeviceHandle()
        {
            IntPtr set = SetupDiGetClassDevs(ref VddAdapterGuid, IntPtr.Zero, IntPtr.Zero,
                                             DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return IntPtr.Zero;
            try
            {
                for (uint i = 0; ; i++)
                {
                    SP_DEVICE_INTERFACE_DATA iface = new SP_DEVICE_INTERFACE_DATA();
                    iface.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref VddAdapterGuid, i, ref iface))
                        break;
                    uint required = 0;
                    SetupDiGetDeviceInterfaceDetail(set, ref iface, IntPtr.Zero, 0, out required, IntPtr.Zero);
                    if (required == 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        SP_DEVICE_INTERFACE_DETAIL_DATA detail = new SP_DEVICE_INTERFACE_DETAIL_DATA();
                        detail.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DETAIL_DATA));
                        Marshal.StructureToPtr(detail, buf, false);
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref iface, buf, required, out required, IntPtr.Zero))
                            continue;
                        string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                        if (string.IsNullOrEmpty(path)) continue;
                        return CreateFile(path, GENERIC_READ | GENERIC_WRITE,
                                          FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
                                          OPEN_EXISTING,
                                          FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED | FILE_FLAG_WRITE_THROUGH,
                                          IntPtr.Zero);
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return IntPtr.Zero;
        }

        private static int IoControl(IntPtr handle, uint code, byte[] data, int size)
        {
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return -1;
            byte[] input = new byte[32];
            if (data != null && size > 0) Buffer.BlockCopy(data, 0, input, 0, Math.Min(size, 32));
            byte[] output = new byte[4];
            OVERLAPPED ov = new OVERLAPPED();
            ov.hEvent = CreateEvent(IntPtr.Zero, true, false, IntPtr.Zero);
            if (ov.hEvent == IntPtr.Zero) return -1;
            try
            {
                uint returned;
                bool ok = DeviceIoControl(handle, code, input, 32, output, 4, out returned, ref ov);
                if (!ok && Marshal.GetLastWin32Error() == ERROR_IO_PENDING)
                {
                    uint transferred;
                    ok = GetOverlappedResultEx(handle, ref ov, out transferred, 5000, false);
                }
                if (!ok) return -1;
                return BitConverter.ToInt32(output, 0);
            }
            finally { CloseHandle(ov.hEvent); }
        }

        private static string FindPnpUtil()
        {
            string[] c = new string[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", "pnputil.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "pnputil.exe")
            };
            foreach (string s in c) if (File.Exists(s)) return s;
            return null;
        }

        private static int RunProcess(string file, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    string output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return -2; }
                    if (!string.IsNullOrEmpty(output))
                        AppLog.Write("Parsec VDD 安装命令: " + output.Replace("\r", " ").Replace("\n", " ").Trim());
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { AppLog.Write("执行 Parsec VDD 安装命令失败: " + ex.Message); return -3; }
        }

        #region Win32 P/Invoke

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
        private const uint INSTALLFLAG_FORCE = 0x00000001;
        private const int ERROR_IO_PENDING = 997;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SP_DEVICE_INTERFACE_DETAIL_DATA
        {
            public uint cbSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 1)]
            public string DevicePath;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator,
                                                         IntPtr hwndParent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
                                                               ref Guid interfaceClassGuid, uint memberIndex,
                                                               ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
                                                                   ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
                                                                   IntPtr deviceInterfaceDetailData,
                                                                   uint deviceInterfaceDetailDataSize,
                                                                   out uint requiredSize, IntPtr deviceInfoData);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string hardwareId,
                                                                     string fullInfPath, uint installFlags,
                                                                     out bool rebootRequired);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
                                                IntPtr lpSecurityAttributes, uint dwCreationDisposition,
                                                uint dwFlagsAndAttributes, IntPtr hTemplateFile);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode,
                                                   byte[] lpInBuffer, uint nInBufferSize,
                                                   byte[] lpOutBuffer, uint nOutBufferSize,
                                                   out uint lpBytesReturned, ref OVERLAPPED lpOverlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResultEx(IntPtr hFile, ref OVERLAPPED lpOverlapped,
                                                         out uint lpNumberOfBytesTransferred,
                                                         uint dwMilliseconds, bool bContinueOnEvent);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset,
                                                 bool bInitialState, IntPtr lpName);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        #endregion
    }
}
