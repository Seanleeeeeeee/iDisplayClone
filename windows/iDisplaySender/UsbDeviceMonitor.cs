using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Management;
using System.Threading;

namespace iDisplaySender
{
    /// <summary>
    /// 有线连接模式下的 USB 自动识别：
    /// 仅统计 Apple Mobile Device（USB\VID_05AC&amp;PID_12xx，即 iPhone/iPad/iPod 的 USB 复合设备），
    /// 排除 Mac 内置键盘/触控板/蓝牙/SD 读卡器（同为 VID_05AC 但不是 iOS 设备），
    /// 并排除状态非 OK 的历史残留幽灵设备，避免「已识别 5 台」误报。
    /// 同时检测 Apple Mobile Device Ethernet（USB 网络共享）网卡是否就绪。
    /// </summary>
    internal sealed class UsbDeviceMonitor : IDisposable
    {
        public const string AppleVendorMatch = "VID_05AC";

        private static readonly UsbDeviceMonitor _instance = new UsbDeviceMonitor();
        public static UsbDeviceMonitor Instance { get { return _instance; } }

        /// <summary>插入/拔出时触发，参数为 "attached" 或 "detached"。</summary>
        public event Action<string> OnUsbChanged;

        private readonly object _sync = new object();
        private ManagementEventWatcher _arrival;
        private ManagementEventWatcher _removal;
        private bool _started;
        private int _lastCount = -1;
        private int _lastCheckMs;

        public bool IsAppleDeviceConnected { get { return CountAppleDevices() > 0; } }

        /// <summary>USB 网络共享网卡（Apple Mobile Device Ethernet）的 IPv4 地址，未就绪返回 null。</summary>
        public static IPAddress UsbNetworkAddress
        {
            get
            {
                try
                {
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                        bool appleNet = desc.IndexOf("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        desc.IndexOf("Apple Mobile Device", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                        desc.IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!appleNet) continue;
                        IPInterfaceProperties props = ni.GetIPProperties();
                        foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                            if (ua.Address != null && ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                                return ua.Address;
                    }
                }
                catch { }
                return null;
            }
        }

        public static bool IsUsbNetworkReady { get { return UsbNetworkAddress != null; } }

        /// <summary>判断一个 PnP 实例 ID 是否为真实 USB 连接的 iPhone/iPad（PID_12xx）。</summary>
        public static bool IsIosUsbDeviceId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (!id.StartsWith("USB\\VID_05AC&PID_12", StringComparison.OrdinalIgnoreCase)) return false;
            int p = id.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
            if (p < 0 || p + 8 > id.Length) return false;
            ushort pid;
            if (!ushort.TryParse(id.Substring(p + 4, 4), System.Globalization.NumberStyles.HexNumber,
                                 System.Globalization.CultureInfo.InvariantCulture, out pid))
                return false;
            return pid >= 0x1200 && pid <= 0x12FF;
        }

        /// <summary>当前通过 USB 数据线连接且状态正常的 iPhone/iPad 数量（每台只计一次）。</summary>
        public int CountAppleDevices()
        {
            return ConnectedDeviceNames().Count;
        }

        /// <summary>当前通过 USB 连接的 iPhone/iPad 名称列表（如 Apple iPhone / Apple iPad）。</summary>
        public List<string> ConnectedDeviceNames()
        {
            // 先收集所有在线候选，再按物理设备去重，避免 PnP 枚举顺序影响结果
            List<KeyValuePair<string, string>> primary = new List<KeyValuePair<string, string>>();
            List<KeyValuePair<string, string>> composite = new List<KeyValuePair<string, string>>();
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID, Name, Status FROM Win32_PnPEntity WHERE DeviceID LIKE '%VID_05AC&PID_12%'"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        try
                        {
                            string id = obj["DeviceID"] as string;
                            string status = obj["Status"] as string;
                            if (!IsIosUsbDeviceId(id)) continue;
                            // 只统计正常在线的设备，排除历史残留的 Unknown/Error 幽灵节点
                            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase)) continue;
                            string name = obj["Name"] as string;
                            if (string.IsNullOrEmpty(name)) name = "iPhone/iPad";
                            bool isPrimary = id.IndexOf("&MI_00\\", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool isComposite = id.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0;
                            if (isPrimary) primary.Add(new KeyValuePair<string, string>(DeviceKey(id), name));
                            else if (isComposite) composite.Add(new KeyValuePair<string, string>(DeviceKey(id), name));
                        }
                        finally { if (obj != null) obj.Dispose(); }
                    }
                }
            }
            catch { }

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> names = new List<string>();
            foreach (var item in primary)
                if (seen.Add(item.Key)) names.Add(item.Value);
            foreach (var item in composite)
            {
                // MI_00 已覆盖的硬件不再重复统计其复合父节点
                string hw = item.Key.Split('\\')[0];
                bool covered = false;
                foreach (string k in seen) if (k.StartsWith(hw + "\\", StringComparison.OrdinalIgnoreCase)) { covered = true; break; }
                if (!covered && seen.Add(item.Key)) names.Add(item.Value);
            }
            return names;
        }

        /// <summary>提取同一物理 USB 设备的去重键：硬件 ID 前缀 + 实例路径首段。</summary>
        private static string DeviceKey(string id)
        {
            string[] parts = id.Split('\\');
            if (parts.Length < 3) return id;
            string hw = parts[1]; // VID_05AC&PID_12AB&MI_00
            int mi = hw.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase);
            if (mi >= 0) hw = hw.Substring(0, mi);
            string inst = parts[2]; // 6&1C6EC7EF&0&0000
            string[] iparts = inst.Split('&');
            string instKey = iparts.Length >= 3 ? iparts[0] + "&" + iparts[1] + "&" + iparts[2] : inst;
            return hw + "\\" + instKey;
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_started) return;
                _started = true;
                try
                {
                    _arrival = new ManagementEventWatcher(
                        new WqlEventQuery("SELECT * FROM __InstanceCreationEvent WITHIN 1 " +
                                          "WHERE TargetInstance ISA 'Win32_PnPEntity'"));
                    _removal = new ManagementEventWatcher(
                        new WqlEventQuery("SELECT * FROM __InstanceDeletionEvent WITHIN 1 " +
                                          "WHERE TargetInstance ISA 'Win32_PnPEntity'"));
                    _arrival.EventArrived += OnEvent;
                    _removal.EventArrived += OnEvent;
                    _arrival.Start();
                    _removal.Start();
                }
                catch
                {
                    // WMI 不可用时仅影响 USB 热插拔即时通知，不影响网络发现与手动连接
                }
                _lastCount = CountAppleDevices();
            }
        }

        private void OnEvent(object sender, EventArrivedEventArgs e)
        {
            try
            {
                ManagementBaseObject target = e.NewEvent.Properties["TargetInstance"].Value as ManagementBaseObject;
                if (target == null) return;
                string id = target.Properties["DeviceID"].Value as string;
                if (!IsIosUsbDeviceId(id)) return;
                bool attached = sender == _arrival;
                Action<string> h = OnUsbChanged;
                if (h != null) ThreadPool.QueueUserWorkItem(delegate(object s) { h(attached ? "attached" : "detached"); });
            }
            catch { }
        }

        /// <summary>定期核对 USB 设备数量，弥补 WMI 事件丢失的情况。</summary>
        public void CheckChanges()
        {
            int ms = Environment.TickCount;
            if (_lastCheckMs != 0 && ms - _lastCheckMs < 5000) return;
            _lastCheckMs = ms;
            int now = CountAppleDevices();
            int prev = Interlocked.Exchange(ref _lastCount, now);
            if (prev < 0 || prev == now) return;
            Action<string> h = OnUsbChanged;
            if (h != null) h(now > prev ? "attached" : "detached");
        }

        public void Dispose()
        {
            lock (_sync)
            {
                try { if (_arrival != null) { _arrival.Stop(); _arrival.Dispose(); } } catch { }
                try { if (_removal != null) { _removal.Stop(); _removal.Dispose(); } } catch { }
                _arrival = null;
                _removal = null;
                _started = false;
            }
        }
    }
}
