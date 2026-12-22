using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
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
            AdaptiveFpsCheck.IsChecked = _settings.AdaptiveFps;
            AudioCheck.IsChecked = _settings.EnableAudio;
            ManualIpBox.Text = _settings.LastTargetIp;

            CaptureSourceCombo.SelectedIndex = (int)_settings.CaptureSource;
            BindIpCombo.ItemsSource = LocalIpAddresses();
            if (!string.IsNullOrEmpty(_settings.BindIp))
            {
                for (int i = 0; i < BindIpCombo.Items.Count; i++)
                    if ((string)BindIpCombo.Items[i] == _settings.BindIp) { BindIpCombo.SelectedIndex = i; break; }
            }
            else if (BindIpCombo.Items.Count > 0) BindIpCombo.SelectedIndex = 0;

            bool wired = _settings.ConnectMode == ConnectionMode.WiredDirect;
            WiredRadio.IsChecked = wired;
            WirelessRadio.IsChecked = !wired;
            ApplyConnectModeUi();

            RefreshCaptureTargets();
            UpdateCaptureInfo();
            UpdateAudioInfo();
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

        /// <summary>供发现层回调注入设备。</summary>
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
            PeerDevice d = DeviceList.SelectedItem as PeerDevice;
            if (d != null) TargetInfo.Text = "目标: " + d.Ip;
        }

        private void AddManual_Click(object sender, RoutedEventArgs e)
        {
            string ip = ManualIpBox.Text.Trim();
            if (!IsValidIp(ip)) { OnLog("请输入有效 IP 地址"); return; }
            _manualIp = ip;
            _settings.LastTargetIp = ip;
            _settings.Save();
            OnLog("已添加手动目标: " + ip + "（iPad 端需连接本机 IP）");
        }

        private static bool IsValidIp(string ip)
        {
            IPAddress addr;
            return IPAddress.TryParse(ip, out addr) && addr.AddressFamily == AddressFamily.InterNetwork;
        }

        // ---------- 连接模式（无线发现 / 有线直连） ----------
        private void ConnMode_Click(object sender, RoutedEventArgs e)
        {
            if (!_initialized) return;
            ApplyConnectModeUi();
            _settings.ConnectMode = WiredRadio.IsChecked == true ? ConnectionMode.WiredDirect : ConnectionMode.AutoDiscover;
            _settings.Save();
            OnLog(_settings.ConnectMode == ConnectionMode.WiredDirect
                ? "有线直连模式：用网线/USB 连接 iPad，在 iPad 手动连接里填本机 IP"
                : "无线发现模式：等待 iPad 通过局域网发现本机");
        }

        private void ApplyConnectModeUi()
        {
            bool wired = WiredRadio.IsChecked == true;
            WiredPanel.Visibility = wired ? Visibility.Visible : Visibility.Collapsed;
            DeviceList.Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
            AvailableDevicesTitle.Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
        }

        private static List<string> LocalIpAddresses()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (IPAddress a in Dns.GetHostAddresses(Dns.GetHostName()))
                    if (a.AddressFamily == AddressFamily.InterNetwork) list.Add(a.ToString());
            }
            catch { }
            if (list.Count == 0) list.Add("127.0.0.1");
            return list;
        }

        private void BindIpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized) return;
            _settings.BindIp = BindIpCombo.SelectedItem as string ?? "";
            _settings.Save();
        }

        // ---------- 连接控制 ----------
        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            OnLog("等待 iPad 连接本机 TCP 端口 " + _settings.TcpPort +
                  "；请在 iPad 接收端选择本机（IP: " + (_settings.BindIp ?? LocalIpAddresses()[0]) + "）");
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            _server.Disconnect();
        }

        // ---------- 投屏源 ----------
        private void CaptureSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (CaptureSourceCombo.SelectedIndex < 0) return;
            _settings.CaptureSource = (CaptureMode)CaptureSourceCombo.SelectedIndex;
            _settings.Save();
            RefreshCaptureTargets();
            UpdateCaptureInfo();
        }

        private void RefreshTargets_Click(object sender, RoutedEventArgs e)
        {
            RefreshCaptureTargets();
            OnLog("已刷新投屏目标列表");
        }

        private void RefreshCaptureTargets()
        {
            CaptureMode mode = _settings.CaptureSource;
            bool needTarget = mode == CaptureMode.SecondaryScreen || mode == CaptureMode.Window;
            CaptureTargetLabel.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            CaptureTargetCombo.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            RefreshTargetsBtn.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            if (!needTarget) return;

            CaptureTargetCombo.Items.Clear();
            if (mode == CaptureMode.Window)
            {
                List<ScreenCapturer.WindowItem> wins = ScreenCapturer.ListWindows();
                foreach (ScreenCapturer.WindowItem w in wins) CaptureTargetCombo.Items.Add(w.Title);
                CaptureTargetLabel.Text = "选择窗口（" + wins.Count + " 个）";
            }
            else
            {
                List<string> screens = ScreenCapturer.ListScreens();
                for (int i = 1; i < screens.Count; i++) // 跳过第 0 项「整个桌面」
                    if (!screens[i].StartsWith("主屏")) CaptureTargetCombo.Items.Add(screens[i]);
                CaptureTargetLabel.Text = "选择副屏（" + CaptureTargetCombo.Items.Count + " 个）";
            }
            if (CaptureTargetCombo.Items.Count > 0)
                CaptureTargetCombo.SelectedIndex = Math.Min(_settings.CaptureIndex, CaptureTargetCombo.Items.Count - 1);
        }

        private void CaptureTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (CaptureTargetCombo.SelectedIndex >= 0)
            {
                _settings.CaptureIndex = CaptureTargetCombo.SelectedIndex;
                _settings.Save();
                UpdateCaptureInfo();
            }
        }

        private void UpdateCaptureInfo()
        {
            if (CaptureInfo == null) return;
            string name;
            switch (_settings.CaptureSource)
            {
                case CaptureMode.PrimaryScreen: name = "主屏"; break;
                case CaptureMode.SecondaryScreen: name = "副屏 #" + (_settings.CaptureIndex + 1); break;
                case CaptureMode.Window: name = "窗口 #" + (_settings.CaptureIndex + 1); break;
                default: name = "整个桌面"; break;
            }
            CaptureInfo.Text = "投屏源: " + name + "（下次连接生效）";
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
            if (!_initialized || _settings == null) return;
            _settings.ShowCursor = CursorCheck.IsChecked == true;
            _settings.AllowInput = AllowInputCheck.IsChecked == true;
            _settings.AutoReconnect = ReconnectCheck.IsChecked == true;
            _settings.AdaptiveFps = AdaptiveFpsCheck.IsChecked == true;
            _settings.EnableAudio = AudioCheck.IsChecked == true;
            _settings.Save();
            UpdateAudioInfo();
        }

        private void UpdateAudioInfo()
        {
            if (AudioInfo == null) return;
            AudioInfo.Text = _settings.EnableAudio ? "声音: 已开启（需接收端支持）" : "声音: 关闭";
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
