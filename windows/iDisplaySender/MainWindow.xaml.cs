using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace iDisplaySender
{
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly ObservableCollection<PeerDevice> _allDevices = new ObservableCollection<PeerDevice>();
        private readonly ObservableCollection<PeerDevice> _devices = new ObservableCollection<PeerDevice>();
        private readonly object _devicesLock = new object();
        private DeviceDiscovery _discovery;
        private StreamServer _server;
        private DispatcherTimer _deviceSweepTimer;
        private string _manualIp = "";
        private bool _initialized; // InitializeComponent 期间屏蔽设置事件，避免 _settings 未就绪时空引用
        private bool _waitingForDevice;

        public MainWindow()
        {
            InitializeComponent();
            _settings = AppSettings.Load();
            DeviceNameBox.Text = _settings.DeviceName;
            DeviceList.ItemsSource = _devices;
            LoadSettingsToUi();
            ApplyTheme();
            _initialized = true;

            _server = new StreamServer(_settings);
            _server.OnLog += OnLog;
            _server.OnStateChanged += OnStateChanged;
            _server.OnStats += OnStats;
            _server.OnSessionInfo += OnSessionInfo;
            _server.Start();

            _discovery = new DeviceDiscovery(_settings, Environment.OSVersion.VersionString);
            _discovery.OnLog += OnLog;
            _discovery.OnPeerFound += OnPeerFound;
            _discovery.Start();

            _deviceSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _deviceSweepTimer.Tick += DeviceSweep;
            _deviceSweepTimer.Start();
            OnLog("服务已启动，等待 iPhone/iPad 接收端...");
        }

        // ---------- 外观主题 ----------
        private void LoadSettingsToUi()
        {
            ThemeCombo.SelectedIndex = ThemeIndex(_settings.Theme);
            CodecCombo.SelectedIndex = (int)_settings.Codec;
            QualityCombo.SelectedIndex = (int)_settings.Quality;
            FpsCombo.SelectedIndex = FpsIndex(_settings.Fps);
            CursorCheck.IsChecked = _settings.ShowCursor;
            AllowInputCheck.IsChecked = _settings.AllowInput;
            ReconnectCheck.IsChecked = _settings.AutoReconnect;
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
            UpdateAdaptiveBadge();
            UpdateAudioInfo();
        }

        private static int ThemeIndex(ThemeMode mode)
        {
            switch (mode)
            {
                case ThemeMode.Light: return 0;
                case ThemeMode.Dark: return 1;
                default: return 2;
            }
        }

        private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            switch (ThemeCombo.SelectedIndex)
            {
                case 0: _settings.Theme = ThemeMode.Light; break;
                case 1: _settings.Theme = ThemeMode.Dark; break;
                default: _settings.Theme = ThemeMode.System; break;
            }
            _settings.Save();
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            bool light = _settings.Theme == ThemeMode.Light;
            if (_settings.Theme == ThemeMode.System)
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        object v = key != null ? key.GetValue("AppsUseLightTheme") : null;
                        light = v != null && Convert.ToInt32(v) != 0;
                    }
                }
                catch { light = false; }
            }
            SetBrush("BgBrush", light ? 0xFFF5F5F7 : 0xFF1E1F22);
            SetBrush("PanelBrush", light ? 0xFFFFFFFF : 0xFF2B2D31);
            SetBrush("CardBrush", light ? 0xFFF2F2F7 : 0xFF232428);
            SetBrush("PreviewBrush", light ? 0xFFECECF1 : 0xFF17181A);
            SetBrush("ButtonBrush", light ? 0xFFE5E5EA : 0xFF3A3C42);
            SetBrush("InputBrush", light ? 0xFFFFFFFF : 0xFF1E1F22);
            SetBrush("DividerBrush", light ? 0xFFD1D1D6 : 0xFF3A3C42);
            SetBrush("AccentBrush", light ? 0xFF007AFF : 0xFF0A84FF);
            SetBrush("TextBrush", light ? 0xFF1C1C1E : 0xFFF2F2F7);
            SetBrush("MutedBrush", light ? 0xFF6E6E73 : 0xFF98989F);
            SetBrush("IdleBrush", 0xFF8E8E93);
            SetBrush("OkBrush", light ? 0xFF28A745 : 0xFF30D158);
            SetBrush("ErrBrush", light ? 0xFFFF3B30 : 0xFFFF453A);

            if (_initialized && ConnectButton != null && _waitingForDevice)
            {
                ConnectButton.Background = Application.Current.Resources[_waitingForDevice ? "ButtonBrush" : "AccentBrush"] as Brush;
            }
        }

        private static void SetBrush(string key, uint argb)
        {
            Color c = Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            SolidColorBrush old = Application.Current.Resources[key] as SolidColorBrush;
            if (old != null && old.Color == c) return;
            Application.Current.Resources[key] = new SolidColorBrush(c);
        }

        // ---------- 设备列表（按当前模式实时过滤） ----------
        private void DeviceSweep(object sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            lock (_devicesLock)
            {
                for (int i = _allDevices.Count - 1; i >= 0; i--)
                {
                    if (!_allDevices[i].IsManual && (now - _allDevices[i].LastSeen).TotalSeconds > 9)
                        _allDevices.RemoveAt(i);
                }
            }
            if (!string.IsNullOrEmpty(_manualIp) && !ContainsIp(_allDevices, _manualIp))
            {
                _allDevices.Add(new PeerDevice
                {
                    Name = "手动设备",
                    Ip = _manualIp,
                    Os = "手动添加",
                    Source = _settings.ConnectMode == ConnectionMode.WiredDirect ? "有线" : "手动",
                    IsManual = true,
                    LastSeen = now
                });
            }
            Dispatcher.Invoke(() => RefreshVisibleDevices());
        }

        private void OnPeerFound(string name, string ip, string os, string mode)
        {
            Dispatcher.Invoke(() =>
            {
                if (ContainsIp(_allDevices, ip)) return;
                bool isWired = string.Equals(mode, "wired", StringComparison.OrdinalIgnoreCase);
                _allDevices.Add(new PeerDevice
                {
                    Name = string.IsNullOrEmpty(name) ? "iPhone/iPad" : name,
                    Ip = ip,
                    Os = string.IsNullOrEmpty(os) ? "iOS/iPadOS" : ("iOS " + os),
                    Source = isWired ? "有线" : "无线",
                    LastSeen = DateTime.UtcNow
                });
                RefreshVisibleDevices();
            });
        }

        private void RefreshVisibleDevices()
        {
            bool wired = _settings != null && _settings.ConnectMode == ConnectionMode.WiredDirect;
            lock (_devicesLock)
            {
                List<PeerDevice> visible = new List<PeerDevice>();
                foreach (PeerDevice d in _allDevices)
                {
                    bool match;
                    if (d.IsManual)
                        match = true;
                    else if (wired)
                        match = d.Source == "有线" || d.Source == "USB";
                    else
                        match = d.Source != "有线" && d.Source != "USB";
                    if (match) visible.Add(d);
                }
                _devices.Clear();
                foreach (PeerDevice d in visible) _devices.Add(d);
            }
            NoDevicesText.Visibility = _devices.Count == 0 ? Visibility.Visible :Visibility.Collapsed;
        }

        private static bool ContainsIp(ObservableCollection<PeerDevice> list, string ip)
        {
            foreach (PeerDevice d in list) if (d.Ip == ip) return true;
            return false;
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
            OnLog("已添加手动目标: " + ip + "（设备端需连接本机 IP）");
            RefreshVisibleDevices();
        }

        private static bool IsValidIp(string ip)
        {
            IPAddress addr;
            return IPAddress.TryParse(ip, out addr) && addr.AddressFamily == AddressFamily.InterNetwork;
        }

        // ---------- 连接模式（无线 / 有线） ----------
        private void ConnMode_Click(object sender, RoutedEventArgs e)
        {
            if (!_initialized) return;
            _settings.ConnectMode = WiredRadio.IsChecked == true ? ConnectionMode.WiredDirect : ConnectionMode.AutoDiscover;
            _settings.Save();
            ApplyConnectModeUi();
            OnLog(_settings.ConnectMode == ConnectionMode.WiredDirect
                ? "有线连接模式：用 USB 数据线连接设备，在设备端选「有线连接」填本机 IP"
                : "无线连接模式：同一局域网自动发现，或在设备端输入本机 IP");
        }

        private void ApplyConnectModeUi()
        {
            bool wired = WiredRadio.IsChecked == true;
            WiredPanel.Visibility = wired ? Visibility.Visible : Visibility.Collapsed;
            DeviceList.Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
            AvailableDevicesTitle.Visibility = wired ? Visibility.Collapsed : Visibility.Visible;
            AvailableDevicesTitle.Text = wired ? "可用设备（有线 · USB）" : "可用设备（无线 · 局域网）";
            RefreshVisibleDevices();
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

        // ---------- 等待设备连接（可取消） ----------
        private void Connect_Click(object sender, RoutedEventArgs e)
        {
            if (_waitingForDevice)
            {
                _waitingForDevice = false;
                ConnectButton.Content = "等待设备连接";
                ConnectButton.Background = Application.Current.Resources["AccentBrush"] as Brush;
                ConnectButton.Foreground = Brushes.White;
                OnLog("已取消等待；服务仍在后台监听，设备随时可连接");
            }
            else
            {
                _waitingForDevice = true;
                ConnectButton.Content = "取消等待";
                ConnectButton.Background = Application.Current.Resources["ButtonBrush"] as Brush;
                ConnectButton.Foreground = Application.Current.Resources["TextBrush"] as Brush;
                OnLog("等待设备连接本机 TCP 端口 " + _settings.TcpPort +
                      "；请在 iPhone/iPad 接收端选择本机（IP: " + (_settings.BindIp ?? LocalIpAddresses()[0]) + "）");
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            _server.Disconnect();
            OnLog("已手动断开投屏，接收端将返回主界面");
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
            bool needTarget = mode == CaptureMode.ExtendedScreen || mode == CaptureMode.Window;
            CaptureTargetLabel.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            CaptureTargetCombo.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            RefreshTargetsBtn.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            if (!needTarget) return;

            CaptureTargetCombo.Items.Clear();
            if (mode == CaptureMode.Window)
            {
                List<ScreenCapturer.WindowItem> wins = ScreenCapturer.ListWindows();
                foreach (ScreenCapturer.WindowItem w in wins) CaptureTargetCombo.Items.Add(w.Title);
                CaptureTargetLabel.Text = "选择窗口（共 " + wins.Count + " 个已打开窗口）";
                if (!string.IsNullOrEmpty(_settings.TargetTitle))
                {
                    for (int i = 0; i < CaptureTargetCombo.Items.Count; i++)
                        if ((string)CaptureTargetCombo.Items[i] == _settings.TargetTitle)
                        {
                            CaptureTargetCombo.SelectedIndex = i;
                            break;
                        }
                }
                if (CaptureTargetCombo.SelectedIndex < 0 && CaptureTargetCombo.Items.Count > 0)
                    CaptureTargetCombo.SelectedIndex = 0;
            }
            else
            {
                List<string> screens = ScreenCapturer.ListScreens();
                foreach (string s in screens)
                    if (s.StartsWith("扩展屏")) CaptureTargetCombo.Items.Add(s);
                CaptureTargetLabel.Text = CaptureTargetCombo.Items.Count > 0
                    ? "选择扩展屏（主屏之外的 " + CaptureTargetCombo.Items.Count + " 个副屏）"
                    : "未检测到扩展屏（请连接副屏后刷新）";
                if (CaptureTargetCombo.Items.Count > 0)
                    CaptureTargetCombo.SelectedIndex = Math.Min(_settings.CaptureIndex, CaptureTargetCombo.Items.Count - 1);
            }
        }

        private void CaptureTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (_settings.CaptureSource == CaptureMode.Window)
            {
                _settings.TargetTitle = CaptureTargetCombo.SelectedItem as string ?? "";
            }
            else if (CaptureTargetCombo.SelectedIndex >= 0)
            {
                _settings.CaptureIndex = CaptureTargetCombo.SelectedIndex;
            }
            _settings.Save();
            UpdateCaptureInfo();
        }

        private void UpdateCaptureInfo()
        {
            if (CaptureInfo == null) return;
            string name, desc;
            switch (_settings.CaptureSource)
            {
                case CaptureMode.PrimaryScreen:
                    name = "仅主屏幕"; desc = "完整投屏整个主屏幕，尺寸随分辨率与缩放比率自适应"; break;
                case CaptureMode.ExtendedScreen:
                    name = "仅扩展屏 #" + (_settings.CaptureIndex + 1);
                    desc = "仅投屏主屏之外的扩展屏（副屏），尺寸随副屏自适应"; break;
                case CaptureMode.Window:
                    name = string.IsNullOrEmpty(_settings.TargetTitle) ? "窗口" : ("窗口: " + _settings.TargetTitle);
                    desc = "仅投屏选定的已打开窗口，尺寸随窗口大小自适应"; break;
                case CaptureMode.ViewOnly:
                    name = "仅投屏"; desc = "开始投屏后主屏熄屏，仅在接收端显示；触摸控制由更多设置决定"; break;
                default:
                    name = "仅主屏幕"; desc = "完整投屏整个主屏幕，尺寸随分辨率与缩放比率自适应"; break;
            }
            ScreenCapturer probe = new ScreenCapturer(_settings.CaptureSource, _settings.CaptureIndex,
                                                      _settings.TargetTitle, false);
            var src = probe.NativeSize;
            string sizeInfo = probe.HasValidSource
                ? (src.Width + " x " + src.Height + " · 缩放 " + ScreenCapturer.DpiScale.ToString("0%"))
                : "无可用源";
            CaptureInfo.Text = "投屏源: " + name + " · " + sizeInfo + "（自适应）";
            CaptureDescText.Text = desc;
            ModeBadgeText.Text = name.Length > 12 ? name.Substring(0, 12) + "…" : name;
        }

        // ---------- 画质 / 帧率 / 更多设置 ----------
        private static int FpsIndex(int fps)
        {
            if (fps <= 0) return 1;
            switch (fps) { case 15: return 2; case 20: return 3; case 24: return 4; case 60: return 5; default: return 0; }
        }
        private static int FpsFromIndex(int idx)
        {
            switch (idx) { case 1: return 0; case 2: return 15; case 3: return 20; case 4: return 24; case 5: return 60; default: return 30; }
        }

        private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (QualityCombo.SelectedIndex < 0) return;
            _settings.ApplyPreset((QualityPreset)QualityCombo.SelectedIndex);
            _settings.Save();
            UpdateAdaptiveBadge();
            if (_server != null && _server.IsConnected) OnLog("画质变更将在下次连接/切换后生效");
        }

        private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (FpsCombo.SelectedIndex < 0) return;
            _settings.Fps = FpsFromIndex(FpsCombo.SelectedIndex);
            _settings.Save();
            UpdateAdaptiveBadge();
        }

        private void UpdateAdaptiveBadge()
        {
            if (AdaptiveBadgeText == null) return;
            bool adaptive = _settings.AdaptiveQuality;
            AdaptiveBadgeText.Text = adaptive ? "网络自适应" : "固定画质";
            RunFpsText.Text = adaptive ? "自适应 · 基准 " + (_settings.Fps > 0 ? _settings.Fps : 30) + " fps"
                                       : (_settings.Fps > 0 ? _settings.Fps + " fps" : "自适应");
        }

        private void CodecCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            _settings.Codec = (CodecPreference)Math.Max(0, CodecCombo.SelectedIndex);
            _settings.Save();
        }

        private void OptionCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            _settings.ShowCursor = CursorCheck.IsChecked == true;
            _settings.AllowInput = AllowInputCheck.IsChecked == true;
            _settings.AutoReconnect = ReconnectCheck.IsChecked == true;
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
                        StatusDot.Fill = Application.Current.Resources["OkBrush"] as Brush;
                        StatusText.Text = "投屏运行中";
                        DisconnectButton.IsEnabled = true;
                        HintText.Text = _settings.CaptureSource == CaptureMode.ViewOnly
                            ? "主屏已熄屏，仅在接收端显示投屏；断开后自动恢复主屏"
                            : "投屏中，可在 iPhone/iPad 上全屏观看与控制";
                        break;
                    case "listening":
                        StatusDot.Fill = Application.Current.Resources["IdleBrush"] as Brush;
                        StatusText.Text = "等待设备连接";
                        DisconnectButton.IsEnabled = false;
                        ResolutionText.Text = "自适应";
                        RunCodecText.Text = "编码: --";
                        RunFpsText.Text = "自适应 · 基准 " + (_settings.Fps > 0 ? _settings.Fps : 30) + " fps";
                        HintText.Text = "在 iPhone/iPad 打开接收端，等待发现本机后连接";
                        break;
                    case "error":
                        StatusDot.Fill = Application.Current.Resources["ErrBrush"] as Brush;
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
                RunCodecText.Text = "编码: " + codec;
            });
        }

        private void OnStats(int fps, int kbps)
        {
            Dispatcher.Invoke(() =>
            {
                StatsText.Text = "FPS: " + fps + "    码率: " + kbps + " kbps";
                if (fps > 0)
                {
                    RunFpsText.Text = (_settings.AdaptiveQuality ? "自适应 · 当前 " : "") + fps + " fps";
                    HintText.Text = "投屏中 · " + fps + " FPS / " + kbps + " kbps";
                }
            });
        }

        private void OnLog(string msg)
        {
            Dispatcher.Invoke(() => LogText.Text = msg);
        }

        private void WinMin_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void WinMax_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void WinClose_Click(object sender, RoutedEventArgs e) { Close(); }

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
