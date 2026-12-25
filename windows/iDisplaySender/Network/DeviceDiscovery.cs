using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace iDisplaySender
{
    /// <summary>
    /// Windows 端发现服务：监听 iPad 的 probe 并单播 beacon 应答；同时周期性广播 beacon。
    /// 这样 iPad 既能主动探测，也能被动监听。 wired/wireless 同网段均可工作。
    /// </summary>
    internal class DeviceDiscovery : IDisposable
    {
        private UdpClient _listener;
        private UdpClient _broadcaster;
        private Thread _listenThread;
        private Thread _beaconThread;
        private volatile bool _running;
        private readonly AppSettings _settings;
        private readonly string _hostDesc;

        public event Action<string> OnLog;
        /// <summary>收到接收端广播：name, ip, os, mode(wireless/wired), tcpPort。</summary>
        public event Action<string, string, string, string, int> OnPeerFound;

        public DeviceDiscovery(AppSettings settings, string hostDescription)
        {
            _settings = settings;
            _hostDesc = hostDescription;
        }

        public void Start()
        {
            _running = true;
            try
            {
                _listener = new UdpClient();
                _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Client.Bind(new IPEndPoint(IPAddress.Any, Protocol.UdpPort));
                _listener.EnableBroadcast = true;
            }
            catch (Exception ex)
            {
                Log("UDP 监听失败: " + ex.Message);
                return;
            }

            _listenThread = new Thread(ListenLoop) { IsBackground = true, Name = "DiscoveryListen" };
            _listenThread.Start();
            _beaconThread = new Thread(BeaconLoop) { IsBackground = true, Name = "DiscoveryBeacon" };
            _beaconThread.Start();
        }

        private string BuildBeacon()
        {
            // 手写 JSON 避免对 System.Web 的依赖
            // 有线模式下只有 USB 网络共享就绪才标 usb:true，避免无线 beacon 被误认为有线设备
            bool wiredMode = _settings.ConnectMode == ConnectionMode.WiredDirect;
            bool usbReady = wiredMode &&
                            UsbDeviceMonitor.Instance.IsAppleDeviceConnected &&
                            UsbDeviceMonitor.IsUsbNetworkReady;
            return "{\"m\":\"beacon\",\"v\":1,\"name\":" + Json(_settings.DeviceName) +
                   ",\"host\":" + Json(_hostDesc) +
                   ",\"tcp\":" + _settings.TcpPort +
                   ",\"usb\":" + (usbReady ? "true" : "false") +
                   ",\"codecs\":[\"h264\",\"mjpeg\"],\"ver\":" + Json(Protocol.AppVersion) + "}";
        }

        /// <summary>从扁平 JSON 中提取字符串字段（避免对 System.Web 的依赖）。</summary>
        private static string ExtractJsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            string token = "\"" + key + "\"";
            int p = json.IndexOf(token, StringComparison.Ordinal);
            if (p < 0) return "";
            p += token.Length;
            while (p < json.Length && (json[p] == ' ' || json[p] == ':')) p++;
            if (p >= json.Length || json[p] != '"') return "";
            p++;
            StringBuilder sb = new StringBuilder();
            while (p < json.Length)
            {
                char c = json[p++];
                if (c == '"') break;
                if (c == '\\' && p < json.Length) c = json[p++];
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static int ExtractJsonInt(string json, string key, int fallback)
        {
            if (string.IsNullOrEmpty(json)) return fallback;
            string token = "\"" + key + "\"";
            int p = json.IndexOf(token, StringComparison.Ordinal);
            if (p < 0) return fallback;
            p += token.Length;
            while (p < json.Length && (json[p] == ' ' || json[p] == ':')) p++;
            int start = p;
            while (p < json.Length && json[p] >= '0' && json[p] <= '9') p++;
            int val;
            if (p > start && int.TryParse(json.Substring(start, p - start), out val)) return val;
            return fallback;
        }

        private static string Json(string s)
        {
            if (s == null) s = "";
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.Append("\"").ToString();
        }

        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _listener.Receive(ref remote);
                    string msg = Encoding.UTF8.GetString(data);
                    if (msg.Contains("\"probe\""))
                    {
                        // 有线模式只通过 USB 网卡应答，避免 iPad 在无线模式下把本机误认成有线设备
                        if (_settings.ConnectMode == ConnectionMode.WiredDirect &&
                            !IsUsbNetworkEndpoint(remote.Address))
                            continue;
                        byte[] reply = Encoding.UTF8.GetBytes(BuildBeacon());
                        _listener.Send(reply, reply.Length, remote);
                        Log("发现请求来自 " + remote.Address);
                    }
                    else if (msg.Contains("\"peer\""))
                    {
                        // 有线模式只接受来自 USB 网络共享网卡的接收端公告
                        if (_settings.ConnectMode == ConnectionMode.WiredDirect &&
                            !IsUsbNetworkEndpoint(remote.Address))
                            continue;
                        string name = ExtractJsonString(msg, "name");
                        string os = ExtractJsonString(msg, "os");
                        string mode = ExtractJsonString(msg, "mode");
                        int port = ExtractJsonInt(msg, "tcp", Protocol.TcpPort);
                        if (string.IsNullOrEmpty(mode)) mode = "wireless";
                        Action<string, string, string, string, int> h = OnPeerFound;
                        if (h != null) h(name, remote.Address.ToString(), os, mode, port);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Log("发现监听异常: " + ex.Message); }
            }
        }

        /// <summary>USB 设备插入或切换有线模式时立即在 USB 网卡上广播 beacon + probe。</summary>
        public void NotifyUsbAttached()
        {
            try
            {
                if (_broadcaster == null) _broadcaster = new UdpClient { EnableBroadcast = true };
                byte[] beacon = Encoding.UTF8.GetBytes(BuildBeacon());
                byte[] probe = Encoding.UTF8.GetBytes("{\"m\":\"probe\",\"v\":1,\"mode\":\"wired\"}");
                List<IPEndPoint> eps = _settings.ConnectMode == ConnectionMode.WiredDirect
                    ? UsbBroadcastEndpoints() : BroadcastEndpoints();
                foreach (IPEndPoint ep in eps)
                {
                    try
                    {
                        _broadcaster.Send(beacon, beacon.Length, ep);
                        _broadcaster.Send(probe, probe.Length, ep);
                    }
                    catch { }
                }
                Log(eps.Count > 0
                    ? "已向 USB 网络共享网卡发送有线探测（自动识别，无需输入 IP）"
                    : "USB 网络共享网卡未就绪：请在 iPad 上点「信任此电脑」并确认已安装 Apple Mobile Device USB 驱动");
            }
            catch (Exception ex) { Log("有线探测异常: " + ex.Message); }
        }

        /// <summary>所有本机 IPv4 网卡的定向广播地址（含无线局域网、USB 热点虚拟网卡等）。</summary>
        private static List<IPEndPoint> BroadcastEndpoints()
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            list.Add(new IPEndPoint(IPAddress.Broadcast, Protocol.UdpPort));
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != AddressFamily.InterNetwork ||
                            ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        byte[] bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)((ip[i] & mask[i]) | (~mask[i] & 0xFF));
                        IPEndPoint ep = new IPEndPoint(new IPAddress(bc), Protocol.UdpPort);
                        bool dup = false;
                        foreach (IPEndPoint old in list) if (old.Equals(ep)) { dup = true; break; }
                        if (!dup) list.Add(ep);
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>只返回 USB 网络共享网卡（Apple Mobile Device Ethernet）的子网广播地址。</summary>
        private static List<IPEndPoint> UsbBroadcastEndpoints()
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            IPAddress usb = UsbDeviceMonitor.UsbNetworkAddress;
            if (usb == null) return list;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address == null || !ua.Address.Equals(usb) || ua.IPv4Mask == null) continue;
                        byte[] ip = usb.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        byte[] bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)((ip[i] & mask[i]) | (~mask[i] & 0xFF));
                        list.Add(new IPEndPoint(new IPAddress(bc), Protocol.UdpPort));
                        break;
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>判断远端 IP 是否属于 USB 网络共享网卡所在子网。</summary>
        private static bool IsUsbNetworkEndpoint(IPAddress remote)
        {
            IPAddress usb = UsbDeviceMonitor.UsbNetworkAddress;
            if (usb == null || remote == null) return false;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address == null || !ua.Address.Equals(usb) || ua.IPv4Mask == null) continue;
                        byte[] ip = usb.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes(), r = remote.GetAddressBytes();
                        if (r.Length != 4) return false;
                        for (int i = 0; i < 4; i++)
                            if ((ip[i] & mask[i]) != (r[i] & mask[i])) return false;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private void BeaconLoop()
        {
            while (_running)
            {
                try
                {
                    if (_broadcaster == null)
                    {
                        _broadcaster = new UdpClient { EnableBroadcast = true };
                    }
                    byte[] data = Encoding.UTF8.GetBytes(BuildBeacon());
                    List<IPEndPoint> eps = _settings.ConnectMode == ConnectionMode.WiredDirect
                        ? UsbBroadcastEndpoints() : BroadcastEndpoints();
                    foreach (IPEndPoint ep in eps)
                    {
                        try { _broadcaster.Send(data, data.Length, ep); }
                        catch { }
                    }
                }
                catch (Exception ex) { Log("广播 beacon 异常: " + ex.Message); }
                Thread.Sleep(3000);
            }
        }

        private void Log(string msg)
        {
            Action<string> h = OnLog;
            if (h != null) h(msg);
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Close(); } catch { }
            try { if (_broadcaster != null) _broadcaster.Close(); } catch { }
        }
    }
}
