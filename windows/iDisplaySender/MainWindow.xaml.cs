using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace iDisplaySender
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly ObservableCollection<PeerDevice> _devices = new ObservableCollection<PeerDevice>();
        private readonly object _devicesLock = new object();
        private DeviceDiscovery _discovery;
        private StreamServer _server;
        private DispatcherTimer _deviceSweepTimer;
        private string _manualIp = "";
        private bool _initialized; // InitializeComponent 期间屏蔽设置事件，避免 _settings 未就绪时空引用

        public MainWindow()
        {
            InitializeComponent();
            _settings = AppSettings.Load();
            DeviceNameBox.Text = _settings.DeviceName;
            DeviceList.ItemsSource = _devices;
            LoadSettingsToUi();
            _initialized = true;

            _server = new StreamServer(_settings);
            _server.OnLog += OnLog;
            _server.OnStateChanged += OnStateChanged;
            _server.OnStats += OnStats;
            _server.OnSessionInfo += OnSessionInfo;
            _server.Start();

            _discovery = new DeviceDiscovery(_settings, Environment.OSVersion.VersionString);
            _discovery.OnLog += OnLog;
            _discovery.Start();

            _deviceSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _deviceSweepTimer.Tick += DeviceSweep;
            _deviceSweepTimer.Start();
            OnLog("服务已启动，等待 iPad 接收端...");
        }

        private void LoadSettingsToUi()
        {
            CodecCombo.SelectedIndex = (int)_settings.Codec;
            QualityCombo.SelectedIndex = (int)_settings.Quality;
            FpsCombo.SelectedIndex = FpsIndex(_settings.Fps);
            CursorCheck.IsChecked = _settings.ShowCursor;
            AllowInputCheck.IsChecked = _settings.AllowInput;
            ReconnectCheck.IsChecked = _settings.AutoReconnect;
            ManualIpBox.Text = _settings.LastTargetIp;
        }

        private static int FpsIndex(int fps)
        {
            switch (fps) { case 15: return 0; case 20: return 1; case 60: return 3; default: return 2; }
        }

        // ---------- 设备列表 ----------
        private void DeviceSweep(object sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            lock (_devicesLock)
            {
                for (int i = _devices.Count - 1; i >= 0; i--)
                {
                    if (!_devices[i].IsManual && (now - _devices[i].LastSeen).TotalSeconds > 9)
                        _devices.RemoveAt(i);
                }
            }
            if (!string.IsNullOrEmpty(_manualIp) && !ContainsIp(_manualIp))
            {
                _devices.Add(new PeerDevice { Name = "手动设备", Ip = _manualIp, IsManual = true, LastSeen = now });
            }
        }

        private bool ContainsIp(string ip)
        {
            foreach (PeerDevice d in _devices) if (d.Ip == ip) return true;
            return false;
        }

        /// <summary>供发现层回调注入设备；UDP 发现目前主要面向 iPad 端，这里保留手动与直连入口。</summary>
        public void AddDiscoveredDevice(string name, string ip, string os, string[] codecs)
        {
            Dispatcher.Invoke(() =>
            {
                if (ContainsIp(ip)) return;
                _devices.Add(new PeerDevice { Name = name, Ip = ip, Os = os, Codecs = codecs, LastSeen = DateTime.UtcNow });
            });
        }

        private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 连接由 iPad 端发起，此列表仅展示状态，按钮不依赖选择
        }

        private void AddManual_Click(object sender, RoutedEventArgs e)
        {
            string ip = ManualIpBox.Text.Trim();
            if (!IsValidIp(ip)) { OnLog("请输入有效 IP 地址"); return; }
            _manualIp = ip;
            _settings.LastTargetIp = ip;
            OnLog("已添加手动目标: " + ip + "（iPad 端需连接本机 IP）");
        }

        private static bool IsValidIp(string ip)
        {
            System.Net.IPAddress addr;
            return System.Net.IPAddress.TryParse(ip, out addr) && addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        }

        // ---------- 连接控制 ----------
        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            PeerDevice d = DeviceList.SelectedItem as PeerDevice;
            if (d != null) TargetInfo.Text = "目标: " + d.Ip;
            OnLog("等待 iPad 连接本机 TCP 端口 " + _settings.TcpPort +
                  "；请在 iPad 接收端选择本机（IP: " + LocalIP() + "）");
            // 架构：iPad 主动连接 Windows。IP 直连场景在 iPad 端用「手动连接」输入本机 IP。
        }

        private static string LocalIP()
        {
            try
            {
                foreach (var a in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return a.ToString();
            }
            catch { }
            return "本机局域网 IP";
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            _server.Disconnect();
        }

        // ---------- 设置 ----------
        private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (QualityCombo.SelectedIndex < 0) return;
            _settings.ApplyPreset((QualityPreset)QualityCombo.SelectedIndex);
            FpsCombo.SelectedIndex = FpsIndex(_settings.Fps);
            _settings.Save();
            if (_server.IsConnected) OnLog("画质变更将在下次连接/切换后生效");
        }

        private void CodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            _settings.Codec = (CodecPreference)Math.Max(0, CodecCombo.SelectedIndex);
            _settings.Save();
        }

        private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            int[] vals = { 15, 20, 30, 60 };
            if (FpsCombo.SelectedIndex >= 0 && FpsCombo.SelectedIndex < vals.Length)
            {
                _settings.Fps = vals[FpsCombo.SelectedIndex];
                _settings.Save();
            }
        }

        private void OptionCheck_Click(object sender, RoutedEventArgs e)
        {
            _settings.ShowCursor = CursorCheck.IsChecked == true;
            _settings.AllowInput = AllowInputCheck.IsChecked == true;
            _settings.AutoReconnect = ReconnectCheck.IsChecked == true;
            _settings.Save();
        }

        private void DeviceNameBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            _settings.DeviceName = DeviceNameBox.Text;
        }

        // ---------- 状态回调 ----------
        private void OnStateChanged(string state)
        {
            Dispatcher.Invoke(() =>
            {
                switch (state)
                {
                    case "connected":
                        StatusDot.Fill = System.Windows.Media.Brushes.LimeGreen;
                        StatusText.Text = "已连接 - 正在投屏";
                        DisconnectButton.IsEnabled = true;
                        HintText.Text = "投屏中，可在 iPad 上全屏观看";
                        break;
                    case "listening":
                        StatusDot.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8E, 0x8E, 0x93));
                        StatusText.Text = "正在等待 iPad 连接...";
                        DisconnectButton.IsEnabled = false;
                        ResolutionText.Text = "-- x --";
                        CodecInfo.Text = "编码: --";
                        HintText.Text = "在 iPad 打开接收端，等待发现本机后点击连接";
                        break;
                    case "error":
                        StatusDot.Fill = System.Windows.Media.Brushes.OrangeRed;
                        StatusText.Text = "服务异常 - 请检查端口占用";
                        break;
                }
            });
        }

        private void OnSessionInfo(string codec, int width, int height)
        {
            Dispatcher.Invoke(() =>
            {
                ResolutionText.Text = width + " x " + height;
                CodecInfo.Text = "编码: " + codec;
            });
        }

        private void OnStats(int fps, int kbps)
        {
            Dispatcher.Invoke(() =>
            {
                StatsText.Text = "FPS: " + fps + "    码率: " + kbps + " kbps";
                if (fps > 0) HintText.Text = "投屏中 - " + fps + " FPS / " + kbps + " kbps";
            });
        }

        private void OnLog(string msg)
        {
            Dispatcher.Invoke(() => LogText.Text = msg);
        }

        private void Exit_Click(object sender, RoutedEventArgs e) { Close(); }

        private void Window_Closed(object sender, EventArgs e)
        {
            try { _deviceSweepTimer.Stop(); } catch { }
            if (_discovery != null) _discovery.Dispose();
            if (_server != null) _server.Dispose();
            _settings.Save();
        }
    }
}
