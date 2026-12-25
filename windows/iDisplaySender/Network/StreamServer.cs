using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// TCP 推流服务：单一客户端会话，握手协商 -> 采集编码 -> 推流 -> 心跳 -> 输入回传。
    /// 关键稳定性设计：
    ///  1) 帧队列深度=1，只发最新帧，网络慢时丢弃过期帧避免延迟累积；
    ///  2) 心跳超时（6 秒无 pong）自动断开并释放资源；
    ///  3) 按 Hello 中的屏幕尺寸协商编码分辨率，保持 iPad 满屏比例；
    ///  4) H.264 初始化失败自动回退 MJPEG。
    /// </summary>
    internal class StreamServer : IDisposable
    {
        private readonly AppSettings _settings;
        private TcpListener _listener;
        private Thread _acceptThread;
        private Thread _usbThread;
        private volatile bool _running;
        private ClientSession _session;
        private readonly object _sessionLock = new object();
        private volatile bool _suppressAutoConnect; // 手动断开后暂停自动连接（直到切换模式或重新插拔 USB）
        private DateTime _usbNextTryAt = DateTime.MinValue;
        private string _usbLastError = "";
        private bool _usbWasEmpty = true;

        public event Action<string> OnLog;
        public event Action<string> OnStateChanged; // "idle" / "listening" / "connected" / "error"
        public event Action<int, int> OnStats;      // fps, kbps
        public event Action<string, int, int> OnSessionInfo; // codec, width, height
        /// <summary>USB 设备状态变化：serial, deviceId, present。</summary>
        public event Action<string, int, bool> OnUsbDevice;
        /// <summary>当前链路信息：transport(wireless/usb), label。</summary>
        public event Action<string, string> OnTransport;
        /// <summary>接收端修改画质/帧率后同步给 Windows UI：quality(0..5), fps(0/15/20/24/30/60)。</summary>
        public event Action<int, int> OnRemoteQuality;

        public bool AutoConnectSuppressed { get { return _suppressAutoConnect; } }

        /// <summary>Windows 端改动画质/帧率后同步给接收端，双端下拉框保持一致。</summary>
        public void SendQualityToPeer()
        {
            ClientSession s;
            lock (_sessionLock) { s = _session; }
            if (s != null && s.Connected) s.SendQuality((int)_settings.Quality, _settings.Fps);
        }

        public StreamServer(AppSettings settings)
        {
            _settings = settings;
        }

        public void Start()
        {
            _running = true;
            try
            {
                _listener = new TcpListener(IPAddress.Any, _settings.TcpPort);
                _listener.Start(4);
                SetState("listening");
                Log("TCP 监听端口 " + _settings.TcpPort);
            }
            catch (Exception ex)
            {
                SetState("error");
                Log("TCP 监听失败: " + ex.Message);
                return;
            }
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "TcpAccept" };
            _acceptThread.Start();
            _usbThread = new Thread(UsbMuxWatchLoop) { IsBackground = true, Name = "UsbMuxWatch" };
            _usbThread.Start();
        }

        public bool IsConnected { get { return _session != null && _session.Connected; } }

        /// <summary>手动断开：暂停 USB 自动重连，防止插着线时无限循环重新开启投屏。</summary>
        public void Disconnect() { Disconnect(true); }

        public void Disconnect(bool manual)
        {
            if (manual)
            {
                _suppressAutoConnect = true;
                _usbNextTryAt = DateTime.UtcNow.AddSeconds(10);
            }
            ClientSession s;
            lock (_sessionLock) { s = _session; _session = null; }
            if (s != null)
            {
                s.SendBye("server_closed"); // 通知接收端主动返回主界面
                s.Close();
            }
            InputInjector.ReleaseAll();
            SetState("listening");
        }

        /// <summary>切换无线/有线模式或重新插拔 USB 时解除自动连接抑制。</summary>
        public void NotifyConnectionModeChanged()
        {
            _suppressAutoConnect = false;
            _usbNextTryAt = DateTime.MinValue;
            _usbLastError = "";
        }

        /// <summary>
        /// Windows 端用户在设备列表点击设备后主动发起投屏：
        /// - USB 设备：通过已建立的 usbmux 控制通道发 cast_request，接收端立即进入投屏；
        /// - 无线设备：主动连接接收端监听的 TCP 端口（默认 8900），握手后由本机推流。
        /// </summary>
        public bool ConnectToPeer(PeerDevice peer)
        {
            if (peer == null || !_running) return false;
            _suppressAutoConnect = true; // 用户已明确选择设备，暂停后台自动连接抢占
            if (peer.IsUsb)
            {
                ClientSession s;
                lock (_sessionLock) { s = _session; }
                if (s == null || s.Transport != "usb" || s.Streaming) return false;
                ControlMessage req = new ControlMessage();
                req.Cmd = "cast_request";
                req.T = Protocol.NowMs();
                return s.SendControlFrame(req);
            }
            if (string.IsNullOrEmpty(peer.Ip) || peer.Ip.StartsWith("USB")) return false;
            int port = peer.Port > 0 ? peer.Port : Protocol.TcpPort;
            try
            {
                TcpClient client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(peer.Ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(3000, false) || !client.Connected)
                {
                    client.Close();
                    Log("连接 " + peer.Ip + ":" + port + " 超时");
                    return false;
                }
                client.EndConnect(ar);
                Log("主动连接接收端 " + peer.Ip + ":" + port);
                RegisterSession(client.Client, null, "wireless", peer.Name + " · " + peer.Ip);
                return true;
            }
            catch (Exception ex)
            {
                Log("连接 " + peer.Ip + ":" + port + " 失败: " + ex.Message);
                return false;
            }
        }

        private void FireUsbDevice(string serial, int deviceId, bool present)
        {
            Action<string, int, bool> h = OnUsbDevice;
            if (h != null) h(serial, deviceId, present);
        }

        private void FireTransport(string transport, string label)
        {
            Action<string, string> h = OnTransport;
            if (h != null) h(transport, label);
        }

        private void FireRemoteQuality(int quality, int fps)
        {
            Action<int, int> h = OnRemoteQuality;
            if (h != null) h(quality, fps);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    string ep = "";
                    try { ep = client.Client.RemoteEndPoint.ToString(); } catch { }
                    Log("接受到无线连接 " + ep);
                    // 已有无线会话时暂停 USB 自动连接，避免 usbmux 抢占并踢掉手动 IP 连接
                    _suppressAutoConnect = true;
                    RegisterSession(client.Client, null, "wireless", ep);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Log("Accept 异常: " + ex.Message); }
            }
        }

        /// <summary>
        /// 有线模式后台看护：通过 Apple usbmux 直接探测 USB 上的 iPhone/iPad，
        /// 并连接接收端 App 监听的本地 8901 端口，实现插线+信任即投屏，无需 USB 网络共享或输入 IP。
        /// 严格遵守「自动重连」开关与手动断开状态：断开后不再反复拉起接收端画面。
        /// </summary>
        private void UsbMuxWatchLoop()
        {
            DateTime lastLog = DateTime.MinValue;
            string lastNotifiedSerial = "";
            int lastNotifiedId = -1;
            while (_running)
            {
                try
                {
                    List<UsbMuxClient.UsbDevice> devs = UsbMuxClient.ListDevices();
                    if (devs.Count == 0)
                    {
                        if (!_usbWasEmpty)
                        {
                            _usbWasEmpty = true;
                            _usbLastError = "";
                            lastNotifiedSerial = "";
                            FireUsbDevice("", -1, false);
                            // 重新插拔 USB 设备视为新的连接意图，允许再次自动投屏
                            _suppressAutoConnect = false;
                            _usbNextTryAt = DateTime.MinValue;
                        }
                        if (_settings.ConnectMode == ConnectionMode.WiredDirect &&
                            (DateTime.UtcNow - lastLog).TotalSeconds > 10)
                        {
                            lastLog = DateTime.UtcNow;
                            Log("USB 直连：等待设备用数据线连接并点「信任此电脑」" +
                                (UsbMuxClient.IsServiceAvailable() ? "" : "（Apple Mobile Device Service 未运行）"));
                        }
                    }
                    else if (_settings.ConnectMode == ConnectionMode.WiredDirect)
                    {
                        if (_usbWasEmpty)
                        {
                            _usbWasEmpty = false;
                            _suppressAutoConnect = false; // 新插入设备解除手动断开抑制
                            _usbNextTryAt = DateTime.MinValue;
                        }
                        UsbMuxClient.UsbDevice dev = devs[0];
                        string serial = dev.SerialNumber ?? ("DeviceID=" + dev.DeviceId);
                        if (serial != lastNotifiedSerial || dev.DeviceId != lastNotifiedId)
                        {
                            lastNotifiedSerial = serial;
                            lastNotifiedId = dev.DeviceId;
                            FireUsbDevice(serial, dev.DeviceId, true);
                        }

                        // 即使未勾选「自动重连」，也建立 usbmux 控制通道发送 host_info，
                        // 让 iPad 有线列表能自动显示电脑并支持点击连接；是否自动开投屏由 host_info.auto 决定。
                        bool allowed = !IsConnected && !_suppressAutoConnect &&
                                       DateTime.UtcNow >= _usbNextTryAt;
                        if (allowed)
                        {
                            byte[] extra;
                            string err;
                            Socket sock = UsbMuxClient.Connect(dev.DeviceId, UsbMuxClient.IosUsbPort, out extra, out err);
                            if (sock != null)
                            {
                                _usbLastError = "";
                                lastLog = DateTime.UtcNow;
                                Log("USB 直连已建立: " + serial);
                                ControlMessage hostInfo = new ControlMessage();
                                hostInfo.Cmd = "host_info";
                                hostInfo.T = Protocol.NowMs();
                                hostInfo.Name = Environment.MachineName;
                                hostInfo.Ip = LocalIpAddress();
                                hostInfo.Port = _settings.TcpPort;
                                hostInfo.Serial = serial;
                                // 始终先显示列表由用户决定点击哪台设备；不自动开始投屏
                                hostInfo.Auto = false;
                                byte[] infoFrame = Protocol.BuildControlFrame(hostInfo, 0);
                                if (extra != null && extra.Length > 0)
                                {
                                    byte[] merged = new byte[infoFrame.Length + extra.Length];
                                    Buffer.BlockCopy(infoFrame, 0, merged, 0, infoFrame.Length);
                                    Buffer.BlockCopy(extra, 0, merged, infoFrame.Length, extra.Length);
                                    infoFrame = merged;
                                }
                                RegisterSession(sock, infoFrame, "usb", "USB 直连 · " + serial);
                            }
                            else
                            {
                                // 失败后冷却 8 秒，避免每 1.2 秒重复 Connect 造成接收端反复弹出投屏页
                                _usbNextTryAt = DateTime.UtcNow.AddSeconds(8);
                                if (err != _usbLastError && (DateTime.UtcNow - lastLog).TotalSeconds > 4)
                                {
                                    _usbLastError = err;
                                    lastLog = DateTime.UtcNow;
                                    Log("USB 直连等待接收端: " + err);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if ((DateTime.UtcNow - lastLog).TotalSeconds > 10)
                    {
                        lastLog = DateTime.UtcNow;
                        Log("USB 直连探测异常: " + ex.Message);
                    }
                }
                Thread.Sleep(1500);
            }
        }

        private void RegisterSession(Socket socket, byte[] initialData, string transport, string peerLabel)
        {
            ClientSession newSession = new ClientSession(this, socket, _settings, initialData, transport, peerLabel);
            newSession.OnLog += Log;
            newSession.OnStats += (f, k) => { Action<int, int> h = OnStats; if (h != null) h(f, k); };
            newSession.OnSessionInfo += (c, w, h) => { Action<string, int, int> eh = OnSessionInfo; if (eh != null) eh(c, w, h); };
            newSession.OnStreaming += () =>
            {
                FireTransport(transport, peerLabel);
                SetState("connected");
            };
            newSession.OnDisconnected += () =>
            {
                lock (_sessionLock)
                {
                    if (_session == newSession) _session = null;
                }
                InputInjector.ReleaseAll();
                SetState("listening");
            };
            lock (_sessionLock)
            {
                if (_session != null && _session.Connected) _session.Close(); // 单客户端：踢掉旧连接
                _session = newSession;
            }
            newSession.Start();
        }

        private static string LocalIpAddress()
        {
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface ni in
                         System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (System.Net.NetworkInformation.IPAddressInformation u in
                             ni.GetIPProperties().UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            return u.Address.ToString();
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }

        private void SetState(string s)
        {
            Action<string> h = OnStateChanged;
            if (h != null) h(s);
        }

        private void Log(string msg)
        {
            Action<string> h = OnLog;
            if (h != null) h(msg);
        }

        public void Dispose()
        {
            _running = false;
            Disconnect();
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        // ---------------- 单个客户端会话 ----------------
        private class ClientSession : IDisposable
        {
            private readonly StreamServer _owner;
            private readonly Socket _socket;
            private readonly NetworkStream _stream;
            private byte[] _preBuffer;
            private int _preOffset;
            private readonly AppSettings _settings;
            private volatile bool _running;
            private Thread _readThread, _writeThread, _heartbeatThread;
            private IFrameEncoder _encoder;
            private ScreenCapturer _capturer;
            private AudioCapturer _audio;
            private byte[] _pendingFrame;
            private byte _pendingType, _pendingFlags;
            private readonly object _frameLock = new object();
            private readonly object _streamLock = new object(); // 视频帧与音频帧统一写锁，避免交错
            private readonly object _codecLock = new object();  // 编码器/采集器生命周期锁，避免读写线程竞态
            private double _adaptiveScale = 1.0;               // 自适应分辨率倍率（网络慢时降分辨率）
            private int _activeQuality;                        // 自适应后的 MJPEG 质量
            private uint _frameId;
            private long _lastPongTicks;
            private int _width, _height, _fps, _bitrateKbps;
            private int _clientScreenW, _clientScreenH;
            private bool _allowInput;
            private int _warmupFrames;             // 编码器重建后的预热帧数，避免启动瞬态误降档
            private DeviceProfile _profile = DeviceProfile.FromHello(null); // 接收端硬件能力档位
            private volatile int _activeFps;       // 自适应后的实际帧率
            private volatile int _activeBitrate;   // 自适应后的实际码率
            private string _captureKey = "";       // 投屏源设置指纹，用于实时切换
            private string _qualityKey = "";       // 画质/帧率指纹，独立于显示器拓扑变化
            private readonly DisplayBlanker _blanker = new DisplayBlanker(); // 仅第二屏幕投屏：电脑熄屏
            private int _blackWarnings;            // 熄屏后采集全黑的提示次数（不唤醒屏幕）
            private Bitmap _lastGoodBitmap;        // 熄屏后显卡断电抓黑时的保底画面，避免接收端闪黑
            private readonly object _goodBmpLock = new object();
            private readonly string _transport;    // "wireless" / "usb"
            private readonly string _peerLabel;

            public string Transport { get { return _transport; } }
            public string PeerLabel { get { return _peerLabel; } }

            public event Action<string> OnLog;
            public event Action<int, int> OnStats;
            public event Action<string, int, int> OnSessionInfo;
            public event Action OnDisconnected;
            public event Action OnStreaming; // 收到 hello、真正开始推流时触发
            public bool Connected { get { return _running; } }
            public bool Streaming { get { return _helloReceived; } }
            private volatile bool _helloReceived;

            /// <summary>向已建立的控制通道发送控制消息（如 cast_request）。</summary>
            public bool SendControlFrame(ControlMessage msg)
            {
                if (!_running) return false;
                try
                {
                    byte[] payload = Protocol.SerializeControl(msg);
                    byte[] header = Protocol.BuildHeader(Protocol.TypeControl, 0, Protocol.NowMs(), 0, payload.Length);
                    lock (_streamLock)
                    {
                        _stream.Write(header, 0, header.Length);
                        _stream.Write(payload, 0, payload.Length);
                        _stream.Flush();
                    }
                    return true;
                }
                catch { return false; }
            }

            /// <summary>把当前画质/帧率同步到接收端（用于双端设置一致）。</summary>
            public void SendQuality(int quality, int fps)
            {
                ControlMessage q = new ControlMessage();
                q.Cmd = "set_quality";
                q.T = Protocol.NowMs();
                q.Quality = quality;
                q.Fps = fps;
                q.Adaptive = _settings.AdaptiveQuality;
                SendControl(q);
            }

            public ClientSession(StreamServer owner, Socket socket, AppSettings settings, byte[] initialData,
                                 string transport, string peerLabel)
            {
                _owner = owner;
                _socket = socket;
                try { _socket.NoDelay = true; } catch { } // TCP_NODELAY 降延迟
                _stream = new NetworkStream(socket, true);
                _preBuffer = initialData;
                _preOffset = 0;
                _settings = settings;
                _allowInput = settings.AllowInput;
                _activeQuality = settings.MjpegQuality;
                _transport = transport ?? "wireless";
                _peerLabel = peerLabel ?? "";
            }

            public void Start()
            {
                _running = true;
                _lastPongTicks = DateTime.UtcNow.Ticks;
                _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "ClientRead" };
                _writeThread = new Thread(WriteLoop) { IsBackground = true, Name = "ClientWrite" };
                _heartbeatThread = new Thread(HeartbeatLoop) { IsBackground = true, Name = "ClientHeartbeat" };
                _readThread.Start();
                _writeThread.Start();
                _heartbeatThread.Start();
            }

            private void Log(string m) { Action<string> h = OnLog; if (h != null) h(m); }

            private static string FirstStackFrame(Exception ex)
            {
                try
                {
                    string st = ex.StackTrace;
                    if (string.IsNullOrEmpty(st)) return "";
                    string[] lines = st.Split('\n');
                    return lines.Length > 0 ? lines[0].Trim() : "";
                }
                catch { return ""; }
            }

            // ---- 读取控制消息（hello / pong / input / bye）----
            private void ReadLoop()
            {
                byte[] header = new byte[Protocol.HeaderSize];
                while (_running)
                {
                    try
                    {
                        if (!ReadExact(header, 0, header.Length)) break;
                        FrameHeader fh;
                        if (!Protocol.TryReadHeader(header, 0, out fh)) { Log("收到非法帧头"); break; }
                        // 防止异常帧头里的 uint 长度转成 int 数组长度时抛出 OverflowException
                        if (fh.PayloadLen > 32 * 1024 * 1024)
                        {
                            Log("帧长度异常(" + fh.PayloadLen + ")，断开连接");
                            break;
                        }
                        byte[] payload = new byte[(int)fh.PayloadLen];
                        if (!ReadExact(payload, 0, payload.Length)) break;
                        if (fh.Type == Protocol.TypeControl)
                        {
                            ControlMessage msg = Protocol.DeserializeControl(payload, 0, payload.Length);
                            if (msg != null) HandleControl(msg);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("读取异常: " + ex.GetType().Name + ": " + ex.Message +
                            " @" + FirstStackFrame(ex));
                        break;
                    }
                }
                if (_running) CloseFromRemote();
            }

            private bool ReadExact(byte[] buf, int offset, int count)
            {
                int read = 0;
                if (_preBuffer != null && _preOffset < _preBuffer.Length)
                {
                    int avail = Math.Min(count, _preBuffer.Length - _preOffset);
                    Buffer.BlockCopy(_preBuffer, _preOffset, buf, offset, avail);
                    _preOffset += avail;
                    read += avail;
                    if (_preOffset >= _preBuffer.Length) { _preBuffer = null; _preOffset = 0; }
                }
                while (read < count && _running)
                {
                    int n = _stream.Read(buf, offset + read, count - read);
                    if (n <= 0) return false;
                    read += n;
                }
                return read == count;
            }

            private void HandleControl(ControlMessage msg)
            {
                try
                {
                if (msg.Cmd == "hello")
                {
                    _helloReceived = true;
                    _clientScreenW = Clamp(msg.ScreenW ?? 1920, 320, 7680);
                    _clientScreenH = Clamp(msg.ScreenH ?? 1080, 320, 4320);
                    _profile = DeviceProfile.FromHello(msg);
                    bool wired = string.Equals(msg.Transport, "wired", StringComparison.OrdinalIgnoreCase);
                    Log("接收端硬件: " + (string.IsNullOrEmpty(msg.Model) ? (msg.Device ?? "未知设备") : msg.Model) +
                        " · " + _profile.ToString() + " · 屏幕 " + _clientScreenW + "x" + _clientScreenH +
                        " · " + (wired ? "USB 有线自动识别" : "无线连接"));
                    if (_settings.CaptureSource == CaptureMode.Extend)
                    {
                        // 异步准备虚拟扩展屏，避免 UAC 等待阻塞读线程导致心跳超时；
                        // 显示器拓扑变化会被 CaptureKey() 捕获并自动重建采集器。
                        ThreadPool.QueueUserWorkItem(delegate(object s)
                        {
                            System.Windows.Forms.Screen ext = VirtualDisplayManager.EnsureExtendDisplay(
                                Log, _clientScreenW, _clientScreenH);
                            if (ext != null)
                                Log("扩展屏已就绪：" + ext.Bounds.Width + "x" + ext.Bounds.Height +
                                    "，已与 Windows 主屏拼接为统一虚拟桌面，鼠标与窗口可跨屏移动");
                            else
                                Log("扩展屏未就绪：" + VirtualDisplayManager.LastStatus);
                        });
                    }
                    // 接收端「画质/帧率」选项随 hello 同步，双端以接收端偏好为准并保持 UI 一致
                    bool remoteQuality = false;
                    if (msg.Quality.HasValue && AppSettings.IsValidQuality(msg.Quality.Value))
                    {
                        _settings.ApplyPreset((QualityPreset)msg.Quality.Value);
                        remoteQuality = true;
                    }
                    if (msg.Fps.HasValue && AppSettings.IsValidFps(msg.Fps.Value))
                    {
                        _settings.Fps = msg.Fps.Value;
                        remoteQuality = true;
                    }
                    if (remoteQuality)
                    {
                        _settings.Save();
                        _owner.FireRemoteQuality((int)_settings.Quality, _settings.Fps);
                        Log("接收端画质/帧率已同步: " + (int)_settings.Quality + " 档 · " +
                            (_settings.Fps > 0 ? _settings.Fps + " fps" : "自适应"));
                    }
                    _fps = _settings.Fps > 0
                        ? Math.Min(_settings.Fps, _profile.MaxFps)
                        : Math.Min(30, _profile.MaxFps);
                    _bitrateKbps = _settings.BitrateKbps;
                    _activeFps = _fps;
                    _activeBitrate = _bitrateKbps;
                    _adaptiveScale = 1.0;
                    _activeQuality = Math.Max(_settings.MjpegQuality, _profile.MinMjpegQuality);
                    string codec = ChooseCodec(msg.Codecs);
                    lock (_codecLock) { InitEncoder(codec); }

                    ControlMessage ack = new ControlMessage();
                    ack.Cmd = "hello_ack";
                    ack.Ok = true;
                    ack.Codec = _encoder != null ? _encoder.Name : "NONE";
                    ack.Width = _width; ack.Height = _height;
                    ack.Fps = _activeFps; ack.Bitrate = _activeBitrate * 1000;
                    ack.Quality = (int)_settings.Quality;
                    ack.Session = Guid.NewGuid().ToString("N").Substring(0, 8);
                    ack.Mode = CaptureSourceName(_settings.CaptureSource);
                    ack.Adaptive = _settings.AdaptiveQuality;
                    ack.Input = _allowInput;
                    if (_settings.CaptureSource == CaptureMode.Extend &&
                        VirtualDisplayManager.FindTargetScreen() == null)
                    {
                        ack.Msg = "扩展桌面尚未就绪：" + VirtualDisplayManager.LastStatus +
                                  "；接收端暂不显示画面，请在电脑端完成 UAC 授权或重启电脑后重选「扩展」";
                    }

                    // 「仅第二屏幕投屏」：电脑显示器真实熄屏，接收端显示整个屏幕；触摸不唤醒，仅硬件键鼠唤醒
                    if (_settings.CaptureSource == CaptureMode.SecondScreenOnly)
                    {
                        _blanker.Start();
                        Log("仅第二屏幕投屏：主屏已熄屏，接收端显示整个屏幕；接收端触控及外接键鼠均不唤醒主屏，仅电脑本机硬件键鼠唤醒，30 秒无操作后自动熄屏");
                    }

                    // 声音投屏：客户端声明支持 audio 且本机开启了开关才启动
                    bool clientAudio = msg.Audio ?? false;
                    if (_settings.EnableAudio && clientAudio)
                    {
                        _audio = new AudioCapturer();
                        _audio.OnPcmData += SendAudioPcm;
                        _audio.OnError += (m) => Log(m);
                        if (_audio.Start())
                        {
                            ack.Audio = true;
                            ack.AudioRate = AudioCapturer.TargetRate;
                            ack.AudioChannels = AudioCapturer.TargetChannels;
                            Log("声音投屏已启用: 16kHz/单声道/16bit PCM");
                        }
                        else
                        {
                            _audio.Dispose();
                            _audio = null;
                            ack.Audio = false;
                        }
                    }

                    SendControl(ack);
                    Action streaming = OnStreaming;
                    if (streaming != null) streaming();
                    Action<string, int, int> si = OnSessionInfo;
                    if (si != null) si(ack.Codec, _width, _height);
                    Log("握手完成: " + ack.Codec + " " + _width + "x" + _height + " @" + _fps +
                        "fps · 缩放 " + ScreenCapturer.DpiScale.ToString("0%") +
                        " · 触摸控制" + (_allowInput ? "开" : "关"));
                }
                else if (msg.Cmd == "pong")
                {
                    _lastPongTicks = DateTime.UtcNow.Ticks;
                }
                else if (msg.Cmd == "input")
                {
                    // 接收端触控/外接键鼠回传一律取消待唤醒，保证非发射端 Windows 的操作不唤醒主屏
                    _blanker.AfterTouchInput();
                    if (_allowInput)
                        InputInjector.Apply(msg.X ?? 0, msg.Y ?? 0, msg.Action ?? "move",
                                            msg.Dx ?? 0, msg.Dy ?? 0,
                                            _capturer != null ? _capturer.Region : Rectangle.Empty,
                                            _settings.CaptureSource == CaptureMode.Extend);
                }
                else if (msg.Cmd == "set_quality")
                {
                    bool changed = false;
                    if (msg.Quality.HasValue && AppSettings.IsValidQuality(msg.Quality.Value))
                    {
                        _settings.ApplyPreset((QualityPreset)msg.Quality.Value);
                        changed = true;
                    }
                    if (msg.Fps.HasValue && AppSettings.IsValidFps(msg.Fps.Value))
                    {
                        _settings.Fps = msg.Fps.Value;
                        changed = true;
                    }
                    if (changed)
                    {
                        _settings.Save();
                        _adaptiveScale = 1.0;
                        _fps = _settings.Fps > 0
                            ? Math.Min(_settings.Fps, _profile.MaxFps)
                            : Math.Min(30, _profile.MaxFps);
                        _activeFps = _fps;
                        _activeBitrate = Math.Min(_profile.MaxBitrateKbps,
                            Math.Max(_profile.RecommendBitrateKbps(_width, _height, _activeFps),
                                     Math.Min(_settings.BitrateKbps, _profile.MaxBitrateKbps)));
                        _activeQuality = Math.Max(_settings.MjpegQuality, _profile.MinMjpegQuality);
                        _qualityKey = QualityKey();
                        lock (_codecLock)
                        {
                            RebuildEncoder();
                            _captureKey = CaptureKey();
                            Action<string, int, int> si = OnSessionInfo;
                            if (si != null) si(_encoder != null ? _encoder.Name : "NONE", _width, _height);
                        }
                        _owner.FireRemoteQuality((int)_settings.Quality, _settings.Fps);
                        Log("接收端实时切换画质/帧率: " + (int)_settings.Quality + " 档 · " +
                            (_settings.Fps > 0 ? _settings.Fps + " fps" : "自适应") +
                            " · " + _width + "x" + _height);
                    }
                    else if (msg.Width.HasValue && msg.Height.HasValue)
                    {
                        lock (_codecLock)
                        {
                            _adaptiveScale = 1.0;
                            _activeQuality = Math.Max(_settings.MjpegQuality, _profile.MinMjpegQuality);
                            if (_encoder != null) { try { _encoder.Dispose(); } catch { } _encoder = null; }
                            InitEncoder(_settings.Codec == CodecPreference.H264 ? "h264" : "mjpeg");
                            _captureKey = CaptureKey();
                            _qualityKey = QualityKey();
                            Action<string, int, int> si = OnSessionInfo;
                            if (si != null) si(_encoder != null ? _encoder.Name : "NONE", _width, _height);
                            Log("画质切换: " + _width + "x" + _height);
                        }
                    }
                }
                else if (msg.Cmd == "bye")
                {
                    Log("对端主动断开: " + (msg.Reason ?? ""));
                    CloseFromRemote();
                }
                }
                catch (Exception ex)
                {
                    Log("控制消息处理异常(" + (msg.Cmd ?? "?") + "): " + ex.GetType().Name +
                        ": " + ex.Message + " @" + FirstStackFrame(ex));
                }
            }

            private string ChooseCodec(string[] clientCodecs)
            {
                bool clientH264 = clientCodecs == null || Array.IndexOf(clientCodecs, "h264") >= 0;
                if (clientH264 && _settings.Codec == CodecPreference.H264) return "h264";
                if (clientH264 && _settings.Codec == CodecPreference.Auto) return "h264";
                return "mjpeg";
            }

            private void InitEncoder(string codec)
            {
                if (_capturer != null) _capturer.Dispose();
                _capturer = new ScreenCapturer(_settings.CaptureSource, _settings.CaptureIndex,
                                               _settings.TargetTitle, _settings.ShowCursor);
                _captureKey = CaptureKey();
                _qualityKey = QualityKey();
                // 投屏尺寸按采集源实际分辨率 + DPI + 画质档位 + 接收端硬件能力 + 自适应倍率
                Size outSize = ScreenCapturer.ComputeOutputSize(_capturer.NativeSize, _settings,
                                                                _clientScreenW, _clientScreenH);
                double cap = Math.Min(1.0, Math.Min((double)_profile.MaxWidth / Math.Max(1, outSize.Width),
                                                    (double)_profile.MaxHeight / Math.Max(1, outSize.Height)));
                outSize = new Size(Math.Max(2, (int)Math.Round(outSize.Width * cap / 2.0) * 2),
                                   Math.Max(2, (int)Math.Round(outSize.Height * cap / 2.0) * 2));
                _adaptiveScale = Math.Max(_profile.MinResolutionScale, Math.Min(1.0, _adaptiveScale));
                _width = Math.Max(2, (int)Math.Round(outSize.Width * _adaptiveScale / 2.0) * 2);
                _height = Math.Max(2, (int)Math.Round(outSize.Height * _adaptiveScale / 2.0) * 2);
                _activeBitrate = Math.Min(_profile.MaxBitrateKbps,
                    Math.Max(_profile.RecommendBitrateKbps(_width, _height, _activeFps),
                             Math.Min(_settings.BitrateKbps, _profile.MaxBitrateKbps) / 2));
                // 触摸控制权限完全由「更多设置 - 允许触摸控制电脑」决定（含熄屏「仅第二屏幕投屏」模式）
                _allowInput = _settings.AllowInput;
                _warmupFrames = 30;
                Log("投屏源: " + CaptureSourceName(_settings.CaptureSource) +
                    " · 源尺寸 " + _capturer.NativeSize.Width + "x" + _capturer.NativeSize.Height +
                    " · 缩放 " + ScreenCapturer.DpiScale.ToString("0%") +
                    " · 输出 " + _width + "x" + _height + " · " + _activeBitrate + " kbps");
                if (_settings.CaptureSource == CaptureMode.Extend)
                {
                    ScreenCapturer.ExtendSourceKind kind;
                    ScreenCapturer.ExtendRegion(out kind);
                    if (kind == ScreenCapturer.ExtendSourceKind.RightMonitor)
                        Log("扩展模式：已投屏主屏右侧独立扩展屏（与主屏拼接为统一桌面，窗口可跨屏拖动）");
                    else if (kind == ScreenCapturer.ExtendSourceKind.OtherMonitor)
                        Log("扩展模式：已投屏副屏（独立桌面延伸，窗口可跨屏拖动）");
                    else
                        Log("扩展模式：Windows 独立扩展桌面尚未就绪（" + VirtualDisplayManager.LastStatus +
                            "）；已停止画面发送而非放大裁切主屏，请批准 UAC 或重启虚拟显示设备后重选「扩展」");
                }
                if (!_capturer.HasValidSource && _settings.CaptureSource == CaptureMode.Window)
                    Log("未检测到已打开的窗口，请打开程序后刷新列表");
                if (codec == "h264")
                {
                    try
                    {
                        _encoder = new H264Encoder(_width, _height, _activeFps, _activeBitrate);
                        Log("H.264 硬编码已启用");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log("H.264 不可用，回退 MJPEG: " + ex.Message);
                    }
                }
                _encoder = new MjpegEncoder(_activeQuality);
            }

            private string QualityKey()
            {
                return (int)_settings.Quality + "|" + _settings.Fps + "|" +
                       _settings.BitrateKbps + "|" + _settings.MjpegQuality;
            }

            private string CaptureKey()
            {
                // 显示器拓扑（新增/移除虚拟扩展屏）变化时也触发重建，使扩展桌面自动生效
                StringBuilder topo = new StringBuilder();
                try
                {
                    foreach (Screen s in Screen.AllScreens)
                        topo.Append(s.DeviceName).Append(':').Append(s.Bounds.X).Append(',').Append(s.Bounds.Y)
                            .Append(',').Append(s.Bounds.Width).Append('x').Append(s.Bounds.Height).Append(';');
                }
                catch { }
                return _settings.CaptureSource + "|" + _settings.CaptureIndex + "|" +
                       _settings.TargetTitle + "|" + _settings.ShowCursor + "|" +
                       _settings.AllowInput + "|" + QualityKey() + "|" + topo;
            }

            // ---- 采集编码写循环：帧队列深度 1 ----
            private void WriteLoop()
            {
                int frames = 0, kbps = 0;
                DateTime lastStat = DateTime.UtcNow;
                int slowSamples = 0, fastSamples = 0;
                int[] fpsSteps = { 15, 20, 24, 30, 60 };
                while (_running)
                {
                    lock (_codecLock)
                    {
                        if (_encoder == null || _capturer == null) { Thread.Sleep(20); continue; }
                    }

                    // 投屏源/窗口/触摸权限/画质档位/帧率变更即时生效，无需重新连接
                    string curCaptureKey = CaptureKey();
                    string curQualityKey = QualityKey();
                    if (_captureKey != curCaptureKey || _qualityKey != curQualityKey)
                    {
                        try
                        {
                            lock (_codecLock)
                            {
                                int oldW = _width, oldH = _height;
                                bool oldInput = _allowInput;
                                bool qualityChanged = _qualityKey != curQualityKey;
                                if (qualityChanged)
                                {
                                    _adaptiveScale = 1.0;
                                    _activeQuality = Math.Max(_settings.MjpegQuality, _profile.MinMjpegQuality);
                                    _fps = _settings.Fps > 0
                                        ? Math.Min(_settings.Fps, _profile.MaxFps)
                                        : Math.Min(30, _profile.MaxFps);
                                    _activeFps = _fps;
                                    _activeBitrate = Math.Min(_profile.MaxBitrateKbps,
                                        Math.Max(_profile.RecommendBitrateKbps(_width, _height, _activeFps),
                                                 Math.Min(_settings.BitrateKbps, _profile.MaxBitrateKbps)));
                                    _qualityKey = curQualityKey;
                                }
                                if (_capturer != null) _capturer.Dispose();
                                _capturer = new ScreenCapturer(_settings.CaptureSource, _settings.CaptureIndex,
                                                               _settings.TargetTitle, _settings.ShowCursor);
                                Size outSize = ScreenCapturer.ComputeOutputSize(_capturer.NativeSize, _settings,
                                                                                _clientScreenW, _clientScreenH);
                                _adaptiveScale = Math.Max(0.5, Math.Min(1.0, _adaptiveScale));
                                _width = Math.Max(2, (int)Math.Round(outSize.Width * _adaptiveScale / 2.0) * 2);
                                _height = Math.Max(2, (int)Math.Round(outSize.Height * _adaptiveScale / 2.0) * 2);
                                _captureKey = curCaptureKey;
                                _allowInput = _settings.AllowInput;
                                _blackWarnings = 0;
                                lock (_goodBmpLock)
                                {
                                    if (_lastGoodBitmap != null) { _lastGoodBitmap.Dispose(); _lastGoodBitmap = null; }
                                }
                                if (oldInput != _allowInput)
                                {
                                    ControlMessage im = new ControlMessage();
                                    im.Cmd = "input_state"; im.Input = _allowInput;
                                    SendControl(im);
                                    Log("触摸控制已" + (_allowInput ? "开启" : "关闭"));
                                }
                                if (_width != oldW || _height != oldH || qualityChanged)
                                {
                                    RebuildEncoder();
                                    Action<string, int, int> si = OnSessionInfo;
                                    if (si != null) si(_encoder != null ? _encoder.Name : "NONE", _width, _height);
                                    Log("投屏尺寸自适应: " + _width + "x" + _height);
                                }
                                if (_settings.CaptureSource == CaptureMode.SecondScreenOnly && !_blanker.Active)
                                {
                                    _blanker.Start();
                                    Log("切换到仅第二屏幕投屏：电脑已熄屏，触摸不唤醒，硬件键鼠唤醒");
                                }
                                else if (_settings.CaptureSource != CaptureMode.SecondScreenOnly && _blanker.Active)
                                {
                                    _blanker.Stop();
                                    Log("已退出仅第二屏幕投屏，电脑屏幕恢复显示");
                                }
                                Log("投屏模式已切换: " + CaptureSourceName(_settings.CaptureSource));
                            }
                        }
                        catch (Exception ex) { Log("切换投屏源失败: " + ex.Message); }
                    }

                    if (_warmupFrames > 0) _warmupFrames--;
                    long interval = 10000000L / Math.Max(1, _activeFps);
                    long t0 = DateTime.UtcNow.Ticks;
                    try
                    {
                        lock (_codecLock)
                        {
                            if (!_running || _capturer == null || _encoder == null) continue;
                            using (Bitmap bmp = _capturer.Capture(_width, _height))
                            {
                                // 熄屏后部分显卡断电导致采集全黑：保持最后有效画面编码发送，绝不唤醒屏幕也不闪黑
                                bool mostlyBlack = _blanker.Active && IsMostlyBlack(bmp);
                                if (mostlyBlack && _blackWarnings == 0)
                                {
                                    _blackWarnings = 1;
                                    Log("当前显卡在熄屏后无法采集桌面，已保持最后画面；接收端仍正常显示，触摸控制不会唤醒屏幕");
                                }
                                Bitmap frameBmp = bmp;
                                if (mostlyBlack)
                                {
                                    lock (_goodBmpLock) { if (_lastGoodBitmap != null) frameBmp = _lastGoodBitmap; }
                                }
                                else if (_blanker.Active)
                                {
                                    lock (_goodBmpLock)
                                    {
                                        if (_lastGoodBitmap != null) _lastGoodBitmap.Dispose();
                                        _lastGoodBitmap = new Bitmap(bmp);
                                    }
                                }
                                byte[] data; bool key;
                                byte frameType = _encoder.FrameType;
                                if (_encoder.Encode(frameBmp, out data, out key) && data != null)
                                {
                                    lock (_frameLock)
                                    {
                                        _pendingFrame = data;
                                        _pendingType = frameType;
                                        _pendingFlags = key ? Protocol.FlagKeyframe : (byte)0;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (_running)
                            Log("采集/编码异常: " + ex.GetType().Name + ": " + ex.Message +
                                " @" + FirstStackFrame(ex));
                    }

                    byte[] frame; byte type, flags;
                    lock (_frameLock)
                    {
                        frame = _pendingFrame; type = _pendingType; flags = _pendingFlags;
                        _pendingFrame = null;
                    }
                    if (frame != null)
                    {
                        try
                        {
                            byte[] header = Protocol.BuildHeader(type, flags, Protocol.NowMs(),
                                                                 _frameId++, frame.Length);
                            lock (_streamLock)
                            {
                                _stream.Write(header, 0, header.Length);
                                _stream.Write(frame, 0, frame.Length);
                            }
                            frames++;
                            kbps += frame.Length;
                        }
                        catch (Exception ex) { Log("发送异常: " + ex.Message); break; }
                    }

                    long elapsed = DateTime.UtcNow.Ticks - t0;
                    long sleep = interval - elapsed;

                    // 清晰度优先的自适应：先降帧率保清晰度，分辨率下限受接收端硬件档位约束，
                    // 码率始终按 分辨率×帧率×bpp 维持文字与线条锐度，避免画面发糊。
                    if (_settings.AdaptiveQuality && _warmupFrames <= 0)
                    {
                        if (elapsed > interval * 12 / 10) { slowSamples++; fastSamples = 0; }
                        else if (elapsed < interval * 6 / 10) { fastSamples++; slowSamples = 0; }
                        else { slowSamples = 0; fastSamples = 0; }

                        if (slowSamples >= 25)
                        {
                            int nextFps = _activeFps;
                            foreach (int step in fpsSteps) if (step < _activeFps && step >= 15) nextFps = step;
                            double nextScale = _adaptiveScale;
                            if (nextFps == _activeFps)
                                nextScale = Math.Max(_profile.MinResolutionScale, _adaptiveScale - 0.08);
                            bool changed = nextFps != _activeFps || nextScale != _adaptiveScale;
                            _activeFps = nextFps;
                            _adaptiveScale = nextScale;
                            if (changed)
                                _activeQuality = Math.Max(_profile.MinMjpegQuality, _activeQuality - 4);
                            _activeBitrate = _profile.RecommendBitrateKbps(_width, _height, _activeFps);
                            slowSamples = 0; fastSamples = 0;
                            if (changed)
                            {
                                try { RebuildEncoder(); } catch (Exception ex) { Log("自适应重建编码器失败: " + ex.Message); }
                                Log("自适应降档(保清晰度)：" + _activeFps + " fps · " + _width + "x" + _height +
                                    " · 质量 " + _activeQuality + " · " + _activeBitrate + " kbps");
                            }
                        }
                        else if (fastSamples >= 100)
                        {
                            int ceiling = _fps;
                            int nextFps = _activeFps;
                            foreach (int step in fpsSteps)
                                if (step > _activeFps && step <= ceiling) { nextFps = step; break; }
                            double nextScale = nextFps == _activeFps
                                ? Math.Min(1.0, _adaptiveScale + 0.05) : _adaptiveScale;
                            bool changed = nextFps != _activeFps || nextScale != _adaptiveScale;
                            _activeFps = nextFps;
                            _adaptiveScale = nextScale;
                            _activeQuality = Math.Min(Math.Max(_settings.MjpegQuality, _profile.MinMjpegQuality),
                                                      _activeQuality + 3);
                            _activeBitrate = _profile.RecommendBitrateKbps(_width, _height, _activeFps);
                            fastSamples = 0; slowSamples = 0;
                            if (changed)
                            {
                                try { RebuildEncoder(); } catch (Exception ex) { Log("自适应重建编码器失败: " + ex.Message); }
                                Log("自适应升档：" + _activeFps + " fps · " + _width + "x" + _height +
                                    " · 质量 " + _activeQuality + " · " + _activeBitrate + " kbps");
                            }
                        }
                    }
                    else if (!_settings.AdaptiveQuality)
                    {
                        // 预热期（_warmupFrames > 0）绝不能重置 _activeFps，
                        // 否则每次重建编码器后都会把降档后的帧率改回初始值，导致每隔几秒无限重建、接收端画面卡顿/停帧。
                        _activeFps = _fps;
                        _activeBitrate = _settings.BitrateKbps;
                    }

                    if (sleep > 0) Thread.Sleep((int)(sleep / 10000));

                    if ((DateTime.UtcNow - lastStat).TotalSeconds >= 1)
                    {
                        int f = frames; int k = (int)(kbps * 8 / 1024);
                        Action<int, int> h = OnStats; if (h != null) h(f, k);
                        frames = 0; kbps = 0; lastStat = DateTime.UtcNow;
                    }
                }
            }

            private void RebuildEncoder()
            {
                lock (_codecLock)
                {
                    string codec = _encoder is H264Encoder ? "h264" : "mjpeg";
                    if (_encoder != null) { try { _encoder.Dispose(); } catch { } _encoder = null; }
                    lock (_frameLock) { _pendingFrame = null; }
                    InitEncoder(codec);
                }
            }

            /// <summary>抽样判断是否几乎全黑（用于熄屏采集降级保护）。</summary>
            private static bool IsMostlyBlack(Bitmap bmp)
            {
                try
                {
                    int w = bmp.Width, h = bmp.Height;
                    int stepX = Math.Max(1, w / 16), stepY = Math.Max(1, h / 12);
                    int count = 0, dark = 0;
                    for (int y = stepY / 2; y < h; y += stepY)
                        for (int x = stepX / 2; x < w; x += stepX)
                        {
                            System.Drawing.Color c = bmp.GetPixel(x, y);
                            count++;
                            if (c.R < 24 && c.G < 24 && c.B < 24) dark++;
                        }
                    // 熄屏后部分显卡残留任务栏/光标像素，阈值过严会误判为正常画面导致接收端闪黑
                    return count > 0 && dark * 100 / count >= 90;
                }
                catch { return false; }
            }

            /// <summary>音频采集回调：把 PCM 数据以 TypeAudio 帧推给接收端。</summary>
            private void SendAudioPcm(byte[] pcm)
            {
                if (!_running || pcm == null || pcm.Length == 0) return;
                try
                {
                    byte[] header = Protocol.BuildHeader(Protocol.TypeAudio, 0, Protocol.NowMs(),
                                                         _frameId++, pcm.Length);
                    lock (_streamLock)
                    {
                        _stream.Write(header, 0, header.Length);
                        _stream.Write(pcm, 0, pcm.Length);
                    }
                }
                catch { /* 音频发送失败不影响视频 */ }
            }

            private void SendControl(ControlMessage msg)
            {
                try
                {
                    byte[] payload = Protocol.SerializeControl(msg);
                    byte[] header = Protocol.BuildHeader(Protocol.TypeControl, 0, Protocol.NowMs(), 0, payload.Length);
                    lock (_streamLock)
                    {
                        _stream.Write(header, 0, header.Length);
                        _stream.Write(payload, 0, payload.Length);
                        _stream.Flush();
                    }
                }
                catch { }
            }

            /// <summary>主动断开前通知接收端返回主界面。</summary>
            public void SendBye(string reason)
            {
                ControlMessage bye = new ControlMessage();
                bye.Cmd = "bye";
                bye.Reason = reason;
                SendControl(bye);
            }

            // ---- 心跳：每 2 秒 ping，6 秒无 pong 断开 ----
            private void HeartbeatLoop()
            {
                while (_running)
                {
                    Thread.Sleep(2000);
                    if (!_running) break;
                    long idle = DateTime.UtcNow.Ticks - _lastPongTicks;
                    if (idle > TimeSpan.TicksPerSecond * 6)
                    {
                        Log("心跳超时，断开连接");
                        CloseFromRemote();
                        break;
                    }
                    ControlMessage ping = new ControlMessage();
                    ping.Cmd = "ping"; ping.T = Protocol.NowMs();
                    SendControl(ping);
                }
            }

            private void CloseFromRemote()
            {
                if (!_running) return;
                _running = false;
                Action h = OnDisconnected; if (h != null) h();
                Close();
            }

            private static int Clamp(int v, int lo, int hi)
            {
                return v < lo ? lo : (v > hi ? hi : v);
            }

            private static string CaptureSourceName(CaptureMode mode)
            {
                switch (mode)
                {
                    case CaptureMode.PcOnly: return "仅电脑屏幕";
                    case CaptureMode.Extend: return "扩展";
                    case CaptureMode.Window: return "窗口";
                    case CaptureMode.SecondScreenOnly: return "仅第二屏幕投屏";
                    default: return "仅电脑屏幕";
                }
            }

            public void Close()
            {
                _running = false;
                // 先等采集编码线程退出，避免正在 Encode 时释放编码器/采集器触发 NullReferenceException
                try { if (_writeThread != null && _writeThread.IsAlive) _writeThread.Join(800); } catch { }
                _blanker.Stop();
                lock (_goodBmpLock)
                {
                    if (_lastGoodBitmap != null) { _lastGoodBitmap.Dispose(); _lastGoodBitmap = null; }
                }
                lock (_codecLock)
                {
                    if (_capturer != null) { try { _capturer.Dispose(); } catch { } _capturer = null; }
                    if (_encoder != null) { try { _encoder.Dispose(); } catch { } _encoder = null; }
                }
                if (_audio != null) { try { _audio.Dispose(); } catch { } _audio = null; }
                try { _stream.Close(); } catch { }
                try { _socket.Close(); } catch { }
            }

            public void Dispose() { Close(); }
        }
    }
}
