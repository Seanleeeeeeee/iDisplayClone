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
        /// <summary>收到接收端广播：name, ip, os, mode(wireless/wired)。</summary>
        public event Action<string, string, string, string> OnPeerFound;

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
            bool usbReady = UsbDeviceMonitor.Instance.IsAppleDeviceConnected;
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
                        byte[] reply = Encoding.UTF8.GetBytes(BuildBeacon());
                        _listener.Send(reply, reply.Length, remote);
                        Log("发现请求来自 " + remote.Address);
                    }
                    else if (msg.Contains("\"peer\""))
                    {
                        string name = ExtractJsonString(msg, "name");
                        string os = ExtractJsonString(msg, "os");
                        string mode = ExtractJsonString(msg, "mode");
                        if (string.IsNullOrEmpty(mode)) mode = "wireless";
                        Action<string, string, string, string> h = OnPeerFound;
                        if (h != null) h(name, remote.Address.ToString(), os, mode);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Log("发现监听异常: " + ex.Message); }
            }
        }

        /// <summary>USB 设备插入或切换有线模式时立即在全部网卡上广播 beacon + probe，无需等待下个周期。</summary>
        public void NotifyUsbAttached()
        {
            try
            {
                if (_broadcaster == null) _broadcaster = new UdpClient { EnableBroadcast = true };
                byte[] beacon = Encoding.UTF8.GetBytes(BuildBeacon());
                byte[] probe = Encoding.UTF8.GetBytes("{\"m\":\"probe\",\"v\":1,\"mode\":\"wired\"}");
                foreach (IPEndPoint ep in BroadcastEndpoints())
                {
                    try
                    {
                        _broadcaster.Send(beacon, beacon.Length, ep);
                        _broadcaster.Send(probe, probe.Length, ep);
                    }
                    catch { }
                }
                Log("已向所有网卡发送有线设备探测（自动识别，无需输入 IP）");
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
                    foreach (IPEndPoint ep in BroadcastEndpoints())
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
