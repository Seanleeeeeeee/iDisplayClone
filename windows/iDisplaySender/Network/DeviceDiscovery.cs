using System;
using System.Net;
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
            return "{\"m\":\"beacon\",\"v\":1,\"name\":" + Json(_settings.DeviceName) +
                   ",\"host\":" + Json(_hostDesc) +
                   ",\"tcp\":" + _settings.TcpPort +
                   ",\"codecs\":[\"h264\",\"mjpeg\"],\"ver\":" + Json(Protocol.AppVersion) + "}";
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
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Log("发现监听异常: " + ex.Message); }
            }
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
                    _broadcaster.Send(data, data.Length, new IPEndPoint(IPAddress.Broadcast, Protocol.UdpPort));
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
