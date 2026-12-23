using System;
using System.Management;
using System.Threading;

namespace iDisplaySender
{
    /// <summary>
    /// 有线连接模式下的 USB 自动识别：
    /// 通过 WMI 监听 Apple Mobile Device（USB\VID_05AC*）的插入/拔出，
    /// 一旦检测到 USB 数据线连接的 iPhone/iPad，即通知发现服务立即广播/探测，
    /// 与接收端 mode="wired" 的 UDP peer 报文关联，实现「插线即自动识别、无需输入 IP」。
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

        public int CountAppleDevices()
        {
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_05AC%'"))
                {
                    int n = 0;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string id = obj["DeviceID"] as string;
                        if (!string.IsNullOrEmpty(id) &&
                            id.IndexOf(AppleVendorMatch, StringComparison.OrdinalIgnoreCase) >= 0)
                            n++;
                        if (obj != null) obj.Dispose();
                    }
                    return n;
                }
            }
            catch { return 0; }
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
                if (string.IsNullOrEmpty(id) ||
                    id.IndexOf(AppleVendorMatch, StringComparison.OrdinalIgnoreCase) < 0)
                    return;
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
