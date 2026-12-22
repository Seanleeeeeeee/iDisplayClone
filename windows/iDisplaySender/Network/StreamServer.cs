using System;
using System.Collections.Generic;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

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
        private volatile bool _running;
        private ClientSession _session;
        private readonly object _sessionLock = new object();

        public event Action<string> OnLog;
        public event Action<string> OnStateChanged; // "idle" / "listening" / "connected" / "error"
        public event Action<int, int> OnStats;      // fps, kbps
        public event Action<string, int, int> OnSessionInfo; // codec, width, height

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
        }

        public bool IsConnected { get { return _session != null && _session.Connected; } }

        public void Disconnect()
        {
            ClientSession s;
            lock (_sessionLock) { s = _session; _session = null; }
            if (s != null) s.Close();
            InputInjector.ReleaseAll();
            SetState("listening");
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    Log("接受到连接 " + client.Client.RemoteEndPoint);
                    ClientSession newSession = new ClientSession(client, _settings);
                    newSession.OnLog += Log;
                    newSession.OnStats += (f, k) => { Action<int, int> h = OnStats; if (h != null) h(f, k); };
                    newSession.OnSessionInfo += (c, w, h) => { Action<string, int, int> eh = OnSessionInfo; if (eh != null) eh(c, w, h); };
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
                    SetState("connected");
                    newSession.Start();
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { Log("Accept 异常: " + ex.Message); }
            }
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
            private readonly TcpClient _client;
            private readonly NetworkStream _stream;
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
            private uint _frameId;
            private long _lastPongTicks;
            private int _width, _height, _fps, _bitrateKbps;
            private bool _allowInput;
            private volatile int _adaptiveFps; // 自适应后的实际帧率

            public event Action<string> OnLog;
            public event Action<int, int> OnStats;
            public event Action<string, int, int> OnSessionInfo;
            public event Action OnDisconnected;
            public bool Connected { get { return _running; } }

            public ClientSession(TcpClient client, AppSettings settings)
            {
                _client = client;
                _client.NoDelay = true; // TCP_NODELAY 降延迟
                _stream = client.GetStream();
                _settings = settings;
                _allowInput = settings.AllowInput;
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
                        byte[] payload = new byte[fh.PayloadLen];
                        if (!ReadExact(payload, 0, payload.Length)) break;
                        if (fh.Type == Protocol.TypeControl)
                        {
                            ControlMessage msg = Protocol.DeserializeControl(payload, 0, payload.Length);
                            if (msg != null) HandleControl(msg);
                        }
                    }
                    catch (Exception ex) { Log("读取异常: " + ex.Message); break; }
                }
                if (_running) CloseFromRemote();
            }

            private bool ReadExact(byte[] buf, int offset, int count)
            {
                int read = 0;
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
                if (msg.Cmd == "hello")
                {
                    int sw = msg.ScreenW ?? 1920;
                    int sh = msg.ScreenH ?? 1080;
                    _width = _settings.EffectiveWidth(sw);
                    _height = _settings.EffectiveHeight(sh);
                    if (_width % 2 != 0) _width--;
                    if (_height % 2 != 0) _height--;
                    _fps = _settings.Fps;
                    _adaptiveFps = _fps;
                    _bitrateKbps = _settings.BitrateKbps;
                    string codec = ChooseCodec(msg.Codecs);
                    InitEncoder(codec);

                    ControlMessage ack = new ControlMessage();
                    ack.Cmd = "hello_ack";
                    ack.Ok = true;
                    ack.Codec = _encoder != null ? _encoder.Name : "NONE";
                    ack.Width = _width; ack.Height = _height;
                    ack.Fps = _fps; ack.Bitrate = _bitrateKbps * 1000;
                    ack.Session = Guid.NewGuid().ToString("N").Substring(0, 8);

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
                    Action<string, int, int> si = OnSessionInfo;
                    if (si != null) si(ack.Codec, _width, _height);
                    Log("握手完成: " + ack.Codec + " " + _width + "x" + _height + " @" + _fps + "fps");
                }
                else if (msg.Cmd == "pong")
                {
                    _lastPongTicks = DateTime.UtcNow.Ticks;
                }
                else if (msg.Cmd == "input" && _allowInput)
                {
                    InputInjector.Apply(msg.X ?? 0, msg.Y ?? 0, msg.Action ?? "move",
                                        msg.Dx ?? 0, msg.Dy ?? 0);
                }
                else if (msg.Cmd == "set_quality")
                {
                    if (msg.Width.HasValue && msg.Height.HasValue)
                    {
                        _width = msg.Width.Value - msg.Width.Value % 2;
                        _height = msg.Height.Value - msg.Height.Value % 2;
                        if (_encoder != null) _encoder.Dispose();
                        _encoder = null;
                        InitEncoder(_settings.Codec == CodecPreference.H264 ? "h264" : "mjpeg");
                        Log("画质切换: " + _width + "x" + _height);
                    }
                }
                else if (msg.Cmd == "bye")
                {
                    Log("对端主动断开: " + (msg.Reason ?? ""));
                    CloseFromRemote();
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
                _capturer = new ScreenCapturer(_settings.CaptureSource, _settings.CaptureIndex, _settings.ShowCursor);
                Log("投屏源: " + CaptureSourceName(_settings.CaptureSource));
                if (codec == "h264")
                {
                    try
                    {
                        _encoder = new H264Encoder(_width, _height, _fps, _bitrateKbps);
                        Log("H.264 硬编码已启用");
                        return;
                    }
                    catch (Exception ex)
                    {
                        Log("H.264 不可用，回退 MJPEG: " + ex.Message);
                    }
                }
                _encoder = new MjpegEncoder(_settings.MjpegQuality);
            }

            // ---- 采集编码写循环：帧队列深度 1 ----
            private void WriteLoop()
            {
                int frames = 0, kbps = 0;
                DateTime lastStat = DateTime.UtcNow;
                int slowSamples = 0, fastSamples = 0; // 帧率自适应统计
                while (_running)
                {
                    if (_encoder == null) { Thread.Sleep(20); continue; }
                    long interval = 10000000L / Math.Max(1, _adaptiveFps);
                    long t0 = DateTime.UtcNow.Ticks;
                    try
                    {
                        using (Bitmap bmp = _capturer.Capture(_width, _height))
                        {
                            byte[] data; bool key;
                            if (_encoder.Encode(bmp, out data, out key) && data != null)
                            {
                                lock (_frameLock)
                                {
                                    _pendingFrame = data;
                                    _pendingType = _encoder.FrameType;
                                    _pendingFlags = key ? Protocol.FlagKeyframe : (byte)0;
                                }
                            }
                        }
                    }
                    catch (Exception ex) { Log("采集/编码异常: " + ex.Message); }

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

                    // 帧率自适应：连续编码超时则降帧保流畅；持续宽裕则逐步回升到目标帧率
                    if (_settings.AdaptiveFps)
                    {
                        if (elapsed > interval * 12 / 10) { slowSamples++; fastSamples = 0; }
                        else if (elapsed < interval * 6 / 10) { fastSamples++; slowSamples = 0; }
                        else { slowSamples = 0; fastSamples = 0; }
                        if (slowSamples >= 5 && _adaptiveFps > 15)
                        {
                            _adaptiveFps = Math.Max(15, _adaptiveFps - 5);
                            slowSamples = 0;
                            Log("网络/编码吃紧，帧率自适应降至 " + _adaptiveFps + "fps");
                        }
                        else if (fastSamples >= 40 && _adaptiveFps < _fps)
                        {
                            _adaptiveFps = Math.Min(_fps, _adaptiveFps + 5);
                            fastSamples = 0;
                        }
                    }
                    else
                    {
                        _adaptiveFps = _fps;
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

            private static string CaptureSourceName(CaptureMode mode)
            {
                switch (mode)
                {
                    case CaptureMode.PrimaryScreen: return "主屏";
                    case CaptureMode.SecondaryScreen: return "副屏";
                    case CaptureMode.Window: return "窗口";
                    default: return "整个桌面";
                }
            }

            public void Close()
            {
                _running = false;
                if (_audio != null) { try { _audio.Dispose(); } catch { } _audio = null; }
                try { _stream.Close(); } catch { }
                try { _client.Close(); } catch { }
                if (_encoder != null) { try { _encoder.Dispose(); } catch { } _encoder = null; }
            }

            public void Dispose() { Close(); }
        }
    }
}
