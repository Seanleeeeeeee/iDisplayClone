using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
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
        private bool _syncingSettings; // 由接收端同步设置到 UI 时避免回写循环
        private bool _waitingForDevice;
        private PeerDevice _usbPeer; // usbmux 自动识别的 USB 设备（不经过 UDP 发现）
        private string _currentTransport = "wireless";
        private string _currentPeerLabel = "";
        private const int HotkeyId = 0x5A01;
        private const uint WM_HOTKEY = 0x0312;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_SHIFT = 0x0004;
        private const uint VK_D = 0x44;
        private IntPtr _hotkeyHwnd = IntPtr.Zero;
        private HwndSource _hwndSource;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public MainWindow()
        {
            InitializeComponent();
            _settings = AppSettings.Load();
            DeviceNameBox.Text = _settings.DeviceName;
            DeviceList.ItemsSource = _devices;
            LoadSettingsToUi();
            ApplyTheme();
            _initialized = true;

            AppLog.OnMessage = delegate(string line)
            {
                Dispatcher.Invoke(delegate() { LogText.Text = line; });
            };

            _server = new StreamServer(_settings);
            _server.OnLog += OnLog;
            _server.OnStateChanged += OnStateChanged;
            _server.OnStats += OnStats;
            _server.OnSessionInfo += OnSessionInfo;
            _server.OnUsbDevice += OnUsbDevice;
            _server.OnTransport += OnTransport;
            _server.OnRemoteQuality += OnRemoteQuality;
            _server.Start();

            _discovery = new DeviceDiscovery(_settings, Environment.OSVersion.VersionString);
            _discovery.OnLog += OnLog;
            _discovery.OnPeerFound += OnPeerFound;
            _discovery.Start();

            _deviceSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _deviceSweepTimer.Tick += DeviceSweep;
            _deviceSweepTimer.Start();

            UsbDeviceMonitor.Instance.OnUsbChanged += OnUsbChanged;
            UsbDeviceMonitor.Instance.Start();

            OnLog("服务已启动，等待 iPhone/iPad 接收端...");
            VirtualDisplayManager.EnsureFirewallRule(_settings.TcpPort);
            if (_settings.CaptureSource == CaptureMode.Extend) EnsureExtendDisplayAsync();
            else RemoveExtendDisplayAsync();
        }

        // ---------- 外观主题 ----------
        private void LoadSettingsToUi()
        {
            _syncingSettings = true;
            try
            {
                ThemeCombo.SelectedIndex = ThemeIndex(_settings.Theme);
                CodecCombo.SelectedIndex = (int)_settings.Codec;
                QualityCombo.SelectedIndex = (int)_settings.Quality;
                FpsCombo.SelectedIndex = AppSettings.FpsToIndex(_settings.Fps);
                CursorCheck.IsChecked = _settings.ShowCursor;
                AllowInputCheck.IsChecked = _settings.AllowInput;
                ReconnectCheck.IsChecked = _settings.AutoReconnect;
                AudioCheck.IsChecked = _settings.EnableAudio;
                ManualIpBox.Text = _settings.LastTargetIp;

                CaptureSourceCombo.SelectedIndex = (int)_settings.CaptureSource;

                bool wired = _settings.ConnectMode == ConnectionMode.WiredDirect;
                WiredRadio.IsChecked = wired;
                WirelessRadio.IsChecked = !wired;
                ApplyConnectModeUi();

                RefreshCaptureTargets();
                UpdateCaptureInfo();
                UpdateAdaptiveBadge();
                UpdateAudioInfo();
            }
            finally { _syncingSettings = false; }
        }

        /// <summary>接收端改动画质/帧率后同步下拉框，不触发回写。</summary>
        private void SyncQualityFpsToUi()
        {
            _syncingSettings = true;
            try
            {
                QualityCombo.SelectedIndex = Math.Max(0, Math.Min(5, (int)_settings.Quality));
                FpsCombo.SelectedIndex = AppSettings.FpsToIndex(_settings.Fps);
                UpdateAdaptiveBadge();
            }
            finally { _syncingSettings = false; }
        }

        private void OnRemoteQuality(int quality, int fps)
        {
            Dispatcher.Invoke(() =>
            {
                SyncQualityFpsToUi();
                OnLog("已同步接收端画质/帧率: " + QualityCombo.Text + " · " + FpsCombo.Text);
            });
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
            if (_settings != null && _settings.CaptureSource == CaptureMode.Extend)
                VirtualDisplayManager.EnsureKeepAlive();
            UsbDeviceMonitor.Instance.CheckChanges();
            DateTime now = DateTime.UtcNow;
            bool changed = false;
            lock (_devicesLock)
            {
                if (_usbPeer != null) _usbPeer.LastSeen = now;
                for (int i = _allDevices.Count - 1; i >= 0; i--)
                {
                    if (_allDevices[i] == _usbPeer) continue;
                    if (!_allDevices[i].IsManual && (now - _allDevices[i].LastSeen).TotalSeconds > 9)
                    {
                        _allDevices.RemoveAt(i);
                        changed = true;
                    }
                }
            }
            if (!string.IsNullOrEmpty(_manualIp) && !ContainsIp(_allDevices, _manualIp))
            {
                _allDevices.Add(new PeerDevice
                {
                    Name = "手动设备",
                    Ip = _manualIp,
                    Os = "手动添加",
                    Source = "手动",
                    IsManual = true,
                    LastSeen = now
                });
                changed = true;
            }
            Dispatcher.Invoke(() =>
            {
                // 仅在列表成员实际变化时刷新，避免每秒 Clear/Add 导致频闪与选中项丢失
                if (changed) RefreshVisibleDevices();
                UpdateConnectionHint();
            });
        }

        private void OnUsbChanged(string action)
        {
            Dispatcher.Invoke(() =>
            {
                List<string> names = UsbDeviceMonitor.Instance.ConnectedDeviceNames();
                if (action == "attached")
                {
                    OnLog("检测到 USB 数据线连接的 " + string.Join("、", names.ToArray()) +
                          "，正在自动识别投屏设备...");
                    if (_discovery != null) _discovery.NotifyUsbAttached();
                }
                else
                {
                    OnLog("USB 连接的 iPhone/iPad 已拔出");
                }
                UpdateUsbStatus();
                RefreshVisibleDevices();
            });
        }

        private void UpdateUsbStatus()
        {
            if (UsbStatusText == null) return;
            List<string> names = UsbDeviceMonitor.Instance.ConnectedDeviceNames();
            if (names.Count == 0)
            {
                UsbStatusText.Text = "等待 USB 数据线连接 iPhone/iPad...";
                return;
            }
            string joined = string.Join("、", names.ToArray());
            try
            {
                if (!UsbMuxClient.IsServiceAvailable())
                {
                    UsbStatusText.Text = "已连接 " + joined + "，但未找到 Apple Mobile Device Service（请安装 iTunes / Apple Mobile Device Support）";
                    return;
                }
                List<UsbMuxClient.UsbDevice> devs = UsbMuxClient.ListDevices();
                UsbStatusText.Text = devs.Count > 0
                    ? "已识别 " + joined + "（USB 直连就绪），等待设备端进入「有线连接」"
                    : "已连接 " + joined + "，请解锁设备并点「信任此电脑」";
            }
            catch
            {
                UsbStatusText.Text = "已连接 " + joined + "，等待设备端授权";
            }
        }

        /// <summary>usbmux 探测到 USB 设备：登记到设备列表，使有线投屏时列表可见。</summary>
        private void OnUsbDevice(string serial, int deviceId, bool present)
        {
            Dispatcher.Invoke(() =>
            {
                lock (_devicesLock)
                {
                    if (_usbPeer != null)
                    {
                        _allDevices.Remove(_usbPeer);
                        _usbPeer = null;
                    }
                    if (present && !string.IsNullOrEmpty(serial))
                    {
                        string shortId = serial.Length > 10 ? serial.Substring(0, 10) : serial;
                        _usbPeer = new PeerDevice
                        {
                            Name = "iPhone/iPad（USB 直连）",
                            Ip = "USB · " + shortId,
                            Os = "iOS/iPadOS · DeviceID=" + deviceId,
                            Source = "USB",
                            IsUsb = true,
                            Port = Protocol.TcpPort,
                            IsManual = false,
                            LastSeen = DateTime.UtcNow
                        };
                        _allDevices.Add(_usbPeer);
                    }
                }
                RefreshVisibleDevices();
                UpdateUsbStatus();
                UpdateConnectionHint();
            });
        }

        private void OnTransport(string transport, string label)
        {
            Dispatcher.Invoke(() =>
            {
                _currentTransport = transport ?? "wireless";
                _currentPeerLabel = label ?? "";
                TargetInfo.Text = "目标: " + (_currentPeerLabel.Length > 0 ? _currentPeerLabel : "--");
                UpdateConnectionHint();
            });
        }

        private void OnPeerFound(string name, string ip, string os, string mode, int tcpPort)
        {
            if (string.IsNullOrEmpty(ip)) return;
            Dispatcher.Invoke(() =>
            {
                bool wiredMode = _settings.ConnectMode == ConnectionMode.WiredDirect;
                bool isWired = wiredMode &&
                               (string.Equals(mode, "wired", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(mode, "usb", StringComparison.OrdinalIgnoreCase));
                string newName = string.IsNullOrEmpty(name) ? "iPhone/iPad" : name;
                string newOs = string.IsNullOrEmpty(os) ? "iOS/iPadOS" : ("iOS " + os);
                int newPort = tcpPort > 0 ? tcpPort : Protocol.TcpPort;
                string newSource = isWired ? "USB" : "无线";
                bool changed = false;
                lock (_devicesLock)
                {
                    PeerDevice existing = null;
                    foreach (PeerDevice d in _allDevices)
                    {
                        if (d.Ip == ip && !d.IsManual && d != _usbPeer) { existing = d; break; }
                    }
                    if (existing != null)
                    {
                        // 心跳只刷新活跃时间，绝不移除再重建，避免列表频闪与选中项丢失
                        existing.LastSeen = DateTime.UtcNow;
                        if (existing.Name != newName || existing.Os != newOs || existing.Port != newPort ||
                            existing.Source != newSource || existing.IsUsb != isWired)
                        {
                            existing.Name = newName;
                            existing.Os = newOs;
                            existing.Port = newPort;
                            existing.Source = newSource;
                            existing.IsUsb = isWired;
                            changed = true;
                        }
                    }
                    else if (!ContainsIp(_allDevices, ip))
                    {
                        _allDevices.Add(new PeerDevice
                        {
                            Name = newName,
                            Ip = ip,
                            Os = newOs,
                            Port = newPort,
                            Source = newSource,
                            IsUsb = isWired,
                            LastSeen = DateTime.UtcNow
                        });
                        if (isWired) OnLog("USB 网络识别到接收端: " + newName + " (" + ip + ")");
                        changed = true;
                    }
                }
                if (changed) RefreshVisibleDevices();
            });
        }

        /// <summary>增量同步设备列表：复用现有对象、稳定排序并保留选中项，避免 Clear/Add 造成的频闪与无法选中。</summary>
        private void RefreshVisibleDevices()
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(new Action(RefreshVisibleDevices)); return; }
            bool wired = _settings != null && _settings.ConnectMode == ConnectionMode.WiredDirect;
            List<PeerDevice> visible = new List<PeerDevice>();
            lock (_devicesLock)
            {
                foreach (PeerDevice d in _allDevices)
                {
                    bool match = d.IsManual || (wired
                        ? (d.Source == "USB" || d.Source == "有线")
                        : (d.Source != "USB" && d.Source != "有线"));
                    if (match) visible.Add(d);
                }
            }
            visible.Sort(delegate(PeerDevice a, PeerDevice b)
            {
                int c = string.Compare(a.Source, b.Source, StringComparison.Ordinal);
                if (c != 0) return c;
                c = string.Compare(a.Ip, b.Ip, StringComparison.Ordinal);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });

            PeerDevice selected = DeviceList.SelectedItem as PeerDevice;
            for (int i = _devices.Count - 1; i >= 0; i--)
                if (!visible.Contains(_devices[i])) _devices.RemoveAt(i);
            for (int i = 0; i < visible.Count; i++)
            {
                if (!_devices.Contains(visible[i])) _devices.Insert(i, visible[i]);
                else if (!ReferenceEquals(_devices[i], visible[i]))
                    _devices.Move(i, _devices.IndexOf(visible[i]));
            }

            if (selected != null && _devices.Contains(selected))
            {
                if (!ReferenceEquals(DeviceList.SelectedItem, selected)) DeviceList.SelectedItem = selected;
            }
            else if (_devices.Count > 0)
            {
                if (DeviceList.SelectedIndex < 0) DeviceList.SelectedIndex = 0;
            }
            else DeviceList.SelectedItem = null;

            PeerDevice active = DeviceList.SelectedItem as PeerDevice;
            if (ConnectDeviceBtn != null) ConnectDeviceBtn.IsEnabled = active != null;
            if (TargetInfo != null && active != null) TargetInfo.Text = "目标: " + active.Name + " (" + active.Ip + ")";
            NoDevicesText.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool ContainsIp(ObservableCollection<PeerDevice> list, string ip)
        {
            foreach (PeerDevice d in list) if (d.Ip == ip) return true;
            return false;
        }

        private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            PeerDevice d = DeviceList.SelectedItem as PeerDevice;
            if (d != null) TargetInfo.Text = "目标: " + d.Name + " (" + d.Ip + ")";
            if (ConnectDeviceBtn != null) ConnectDeviceBtn.IsEnabled = d != null;
        }

        private void DeviceList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            DependencyObject hit = e.OriginalSource as DependencyObject;
            while (hit != null && !(hit is ListBoxItem)) hit = VisualTreeHelper.GetParent(hit);
            ListBoxItem container = hit as ListBoxItem;
            if (container != null)
            {
                object data = DeviceList.ItemContainerGenerator.ItemFromContainer(container);
                if (data is PeerDevice) DeviceList.SelectedItem = data;
            }
            ConnectDevice_Click(sender, new RoutedEventArgs());
        }

        /// <summary>Windows 端主动选中设备发起投屏：无线直连接收端 TCP 端口；有线经 usbmux 控制通道发起。</summary>
        private void ConnectDevice_Click(object sender, RoutedEventArgs e)
        {
            PeerDevice d = DeviceList.SelectedItem as PeerDevice;
            if (d == null && _devices.Count > 0)
            {
                d = _devices[0];
                DeviceList.SelectedItem = d;
            }
            if (d == null || _server == null) { OnLog("请先在列表中选中一台 iPhone/iPad 设备"); return; }
            if (_server.ConnectToPeer(d))
                OnLog("已向 " + d.Name + " 发起投屏请求（" + (d.IsUsb ? "USB 直连" : d.Ip + ":" + (d.Port > 0 ? d.Port : _settings.TcpPort)) + "）");
            else
                OnLog("发起投屏失败，请确认设备在线且接收端已打开；若跨网段请使用手动 IP");
        }

        private void AddManual_Click(object sender, RoutedEventArgs e)
        {
            string ip = ManualIpBox.Text.Trim();
            if (!IsValidIp(ip)) { OnLog("请输入有效 IP 地址"); return; }
            _manualIp = ip;
            _settings.LastTargetIp = ip;
            _settings.Save();
            OnLog("已添加手动目标: " + ip + "（备用，通常无需手动输入 IP）");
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
            if (_server != null) _server.NotifyConnectionModeChanged();
            ApplyConnectModeUi();
            if (_settings.ConnectMode == ConnectionMode.WiredDirect)
            {
                OnLog("有线连接模式：USB 数据线直连（usbmux）自动识别设备，无需输入 IP 或 USB 网络共享");
                if (_discovery != null) _discovery.NotifyUsbAttached();
            }
            else
            {
                OnLog("无线连接模式：同一网络自动发现；不同网络可在设备端输入本机 IP");
            }
            UpdateConnectionHint();
        }

        private void ApplyConnectModeUi()
        {
            bool wired = WiredRadio.IsChecked == true;
            WiredPanel.Visibility = wired ? Visibility.Visible : Visibility.Collapsed;
            AvailableDevicesTitle.Text = wired ? "可用设备（USB 自动识别）" : "可用设备（无线 · 局域网）";
            if (wired) UpdateUsbStatus();
            RefreshVisibleDevices();
            UpdateConnectionHint();
        }

        /// <summary>中间区域按当前无线/有线模式与实时链路显示对应连接提示。</summary>
        private void UpdateConnectionHint()
        {
            if (HintText == null || _settings == null) return;
            bool wired = _settings.ConnectMode == ConnectionMode.WiredDirect;
            bool running = _server != null && _server.IsConnected;
            SetText(TransportBadgeText, wired ? "有线连接" : "无线连接");

            if (running)
            {
                string link = wired
                    ? "USB 有线直连" + (_currentPeerLabel.Contains("·") ? "（" + _currentPeerLabel.Substring(_currentPeerLabel.IndexOf('·') + 1).Trim() + "）" : "")
                    : "无线 · " + (_currentPeerLabel.Length > 0 ? _currentPeerLabel : "TCP " + _settings.TcpPort);
                string mode = _settings.CaptureSource == CaptureMode.SecondScreenOnly
                    ? "主屏已熄屏，接收端触控/外接键鼠不唤醒；仅电脑本机键鼠唤醒，Ctrl+Alt+Shift+D 退出"
                    : "投屏中，可在 iPhone/iPad 上全屏观看与控制";
                SetText(HintText, link + "\n" + mode);
                return;
            }
            if (_server != null && _server.AutoConnectSuppressed)
            {
                SetText(HintText, wired
                    ? "已手动断开，自动重连已暂停（不重新拉起投屏）\n重新插拔 USB 数据线或切换连接模式可再次自动投屏"
                    : "已手动断开，自动重连已暂停\n在 iPhone/iPad 重新选择电脑即可再次连接");
                return;
            }
            if (wired)
            {
                SetText(HintText, "有线连接：USB 数据线连接并信任此电脑\n双方先在列表读取到设备，再由您点击设备发起投屏\n（不自动开始投屏；iPad 也可点击本电脑发起）");
            }
            else
            {
                List<string> ips = LocalIpAddresses();
                string first = ips.Count > 0 ? ips[0] : "本机 IP";
                SetText(HintText, "无线连接：先读取设备列表，点击设备发起投屏；iPad 端也可点击本电脑发起\n" +
                                  "非同一 WiFi 请在 iPad 点「输入 IP」填写 " + first + ":" + _settings.TcpPort);
            }
        }

        private static void SetText(TextBlock block, string text)
        {
            if (block != null && block.Text != text) block.Text = text;
        }

        private static List<string> LocalIpAddresses()
        {
            List<string> list = new List<string>();
            try
            {
                // 优先列出已启用、非回环的真实网卡 IPv4（WLAN / 以太网优先于虚拟网卡）
                foreach (System.Net.NetworkInformation.NetworkInterface ni in
                         System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (System.Net.NetworkInformation.IPAddressInformation ip in
                             ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ip.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !list.Contains(ip.Address.ToString()))
                            list.Add(ip.Address.ToString());
                    }
                }
            }
            catch { }
            try
            {
                foreach (IPAddress a in Dns.GetHostAddresses(Dns.GetHostName()))
                    if (a.AddressFamily == AddressFamily.InterNetwork && !list.Contains(a.ToString()))
                        list.Add(a.ToString());
            }
            catch { }
            if (list.Count == 0) list.Add("127.0.0.1");
            return list;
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
                string ip = !string.IsNullOrEmpty(_settings.BindIp) ? _settings.BindIp : LocalIpAddresses()[0];
                OnLog("等待设备连接本机 TCP 端口 " + _settings.TcpPort +
                      "；请在 iPhone/iPad 接收端选择本机（IP: " + ip + "）");
            }
        }

        private void Disconnect_Click(object sender, RoutedEventArgs e)
        {
            _server.Disconnect(true); // 暂停自动重连，避免 USB 插着时无限循环重新开启投屏
            OnLog("已手动断开投屏，接收端将返回主界面；自动重连已暂停，重新插拔 USB 或切换连接模式可再次自动投屏");
            UpdateConnectionHint();
        }

        // ---------- 投屏源 ----------
        private void CaptureSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (CaptureSourceCombo.SelectedIndex < 0) return;
            _settings.CaptureSource = (CaptureMode)CaptureSourceCombo.SelectedIndex;
            _settings.Save();
            bool extend = _settings.CaptureSource == CaptureMode.Extend;
            if (extend) EnsureExtendDisplayAsync();
            else RemoveExtendDisplayAsync();
            RefreshCaptureTargets();
            UpdateCaptureInfo();
        }

        private void RefreshTargets_Click(object sender, RoutedEventArgs e)
        {
            RefreshCaptureTargets();
            if (_settings != null && _settings.CaptureSource == CaptureMode.Extend)
                EnsureExtendDisplayAsync();
            else
                OnLog("已刷新投屏目标列表");
        }

        /// <summary>选择扩展模式时自动创建/启用 Windows 虚拟扩展显示器，无需手动安装或额外按钮。</summary>
        private void EnsureExtendDisplayAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                System.Windows.Forms.Screen screen = VirtualDisplayManager.EnsureExtendDisplay(OnLog, 2048, 1536);
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    RefreshCaptureTargets();
                    UpdateCaptureInfo();
                    if (screen != null)
                        OnLog("扩展屏已就绪：" + screen.Bounds.Width + "x" + screen.Bounds.Height +
                              "，可将窗口拖到接收端显示，触摸直接操作扩展桌面");
                    else
                        OnLog("虚拟扩展屏未就绪：" + VirtualDisplayManager.LastStatus + "（UAC 授权后重新选择「扩展」即可）");
                }));
            });
        }

        /// <summary>离开扩展模式时拔出虚拟扩展屏并刷新采集源，防止仅电脑屏幕出现双屏画面。</summary>
        private void RemoveExtendDisplayAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                VirtualDisplayManager.RemoveExtendDisplay(OnLog);
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    RefreshCaptureTargets();
                    UpdateCaptureInfo();
                    OnLog("已移除虚拟扩展屏，仅电脑屏幕只显示主屏");
                }));
            });
        }

        private void RefreshCaptureTargets()
        {
            CaptureMode mode = _settings.CaptureSource;
            bool needTarget = mode == CaptureMode.Window;
            bool isExtend = mode == CaptureMode.Extend;
            CaptureTargetCombo.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            RefreshTargetsBtn.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            if (isExtend)
            {
                ScreenCapturer.ExtendSourceKind kind;
                System.Drawing.Rectangle region = ScreenCapturer.ExtendRegion(out kind);
                CaptureTargetLabel.Visibility = Visibility.Visible;
                CaptureTargetLabel.Text = kind == ScreenCapturer.ExtendSourceKind.RightMonitor
                    ? "Windows 扩展屏已就绪：" + region.Width + "x" + region.Height + "（可把窗口拖到接收端）"
                    : (kind == ScreenCapturer.ExtendSourceKind.OtherMonitor
                        ? "检测到副屏：" + region.Width + "x" + region.Height + "（独立桌面延伸）"
                        : "扩展桌面尚未就绪（需批准一次 UAC 并重启虚拟显示设备），就绪后即可把窗口拖到接收端；不会裁切放大主屏区域");
                return;
            }
            CaptureTargetLabel.Visibility = needTarget ? Visibility.Visible : Visibility.Collapsed;
            if (!needTarget) return;

            CaptureTargetCombo.Items.Clear();
            List<ScreenCapturer.WindowItem> wins = ScreenCapturer.ListWindows();
            foreach (ScreenCapturer.WindowItem w in wins) CaptureTargetCombo.Items.Add(w);
            int minimized = 0;
            foreach (ScreenCapturer.WindowItem w in wins) if (w.IsMinimized) minimized++;
            CaptureTargetLabel.Text = "选择窗口（共 " + wins.Count + " 个已打开窗口，含 " + minimized + " 个最小化）";
            if (!string.IsNullOrEmpty(_settings.TargetTitle))
            {
                for (int i = 0; i < CaptureTargetCombo.Items.Count; i++)
                {
                    ScreenCapturer.WindowItem item = CaptureTargetCombo.Items[i] as ScreenCapturer.WindowItem;
                    if (item != null && item.Title == _settings.TargetTitle)
                    {
                        CaptureTargetCombo.SelectedIndex = i;
                        break;
                    }
                }
            }
            if (CaptureTargetCombo.SelectedIndex < 0 && CaptureTargetCombo.Items.Count > 0)
                CaptureTargetCombo.SelectedIndex = 0;
        }

        private void CaptureTargetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _settings == null) return;
            if (_settings.CaptureSource == CaptureMode.Window)
            {
                ScreenCapturer.WindowItem item = CaptureTargetCombo.SelectedItem as ScreenCapturer.WindowItem;
                _settings.TargetTitle = item != null ? item.Title : "";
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
                case CaptureMode.PcOnly:
                    name = "仅电脑屏幕";
                    desc = "整个屏幕投屏（主屏与所有扩展区域），尺寸随分辨率与缩放比率自适应"; break;
                case CaptureMode.Extend:
                    name = "扩展";
                    desc = "Win10 扩展桌面：把接收端拼接到主屏右侧组成更大虚拟桌面，鼠标与窗口可跨屏移动，触摸可跨回主屏"; break;
                case CaptureMode.Window:
                    name = string.IsNullOrEmpty(_settings.TargetTitle) ? "窗口" : ("窗口: " + _settings.TargetTitle);
                    desc = "所有已打开的窗口（包括最小化的程序窗口），尺寸随窗口大小自适应"; break;
                case CaptureMode.SecondScreenOnly:
                    name = "仅第二屏幕投屏";
                    desc = "投屏后主屏熄屏；接收端触控与外接键鼠均不唤醒主屏，仅电脑本机键鼠唤醒，Ctrl+Alt+Shift+D 退出"; break;
                default:
                    name = "仅电脑屏幕";
                    desc = "整个屏幕投屏（主屏与所有扩展区域），尺寸随分辨率与缩放比率自适应"; break;
            }
            using (ScreenCapturer probe = new ScreenCapturer(_settings.CaptureSource, _settings.CaptureIndex,
                                                             _settings.TargetTitle, false))
            {
                var src = probe.NativeSize;
                string sizeInfo = probe.HasValidSource
                    ? (src.Width + " x " + src.Height + " · 缩放 " + ScreenCapturer.DpiScale.ToString("0%"))
                    : "无可用源";
                CaptureInfo.Text = "投屏源: " + name + " · " + sizeInfo + "（自适应）";
            }
            CaptureDescText.Text = desc;
            ModeBadgeText.Text = name.Length > 12 ? name.Substring(0, 12) + "…" : name;
        }

        // ---------- 画质 / 帧率 / 更多设置 ----------
        private void QualityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _syncingSettings || _settings == null) return;
            if (QualityCombo.SelectedIndex < 0) return;
            _settings.ApplyPreset((QualityPreset)QualityCombo.SelectedIndex);
            _settings.Save();
            UpdateAdaptiveBadge();
            if (_server != null && _server.IsConnected)
            {
                _server.SendQualityToPeer();
                OnLog("画质已切换: " + QualityCombo.Text + "（已同步接收端）");
            }
        }

        private void FpsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || _syncingSettings || _settings == null) return;
            if (FpsCombo.SelectedIndex < 0) return;
            _settings.Fps = AppSettings.FpsFromIndex(FpsCombo.SelectedIndex);
            _settings.Save();
            UpdateAdaptiveBadge();
            if (_server != null && _server.IsConnected)
            {
                _server.SendQualityToPeer();
                OnLog("帧率已切换: " + FpsCombo.Text + "（已同步接收端）");
            }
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
                        UpdateConnectionHint();
                        break;
                    case "listening":
                        StatusDot.Fill = Application.Current.Resources["IdleBrush"] as Brush;
                        StatusText.Text = "等待设备连接";
                        DisconnectButton.IsEnabled = false;
                        ResolutionText.Text = "自适应";
                        RunCodecText.Text = "编码: --";
                        RunFpsText.Text = "自适应 · 基准 " + (_settings.Fps > 0 ? _settings.Fps : 30) + " fps";
                        UpdateConnectionHint();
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
                }
            });
        }

        private void OnLog(string msg)
        {
            AppLog.Write(msg);
        }

        private void WinMin_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void WinMax_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void WinClose_Click(object sender, RoutedEventArgs e) { Close(); }

        private void Exit_Click(object sender, RoutedEventArgs e) { Close(); }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 「仅第二屏幕投屏」时电脑端为黑屏覆盖层，用快捷键退出并恢复显示
            _hotkeyHwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(_hotkeyHwnd);
            if (_hwndSource != null) _hwndSource.AddHook(HotkeyHook);
            bool ok = RegisterHotKey(_hotkeyHwnd, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_SHIFT, VK_D);
            if (!ok) OnLog("提示：全局退出快捷键注册失败，可在接收端点击「断开」退出投屏");
        }

        private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                if (_server != null && _server.IsConnected)
                {
                    _server.Disconnect();
                    OnLog("已通过 Ctrl+Alt+Shift+D 退出投屏，电脑屏幕已恢复");
                }
            }
            return IntPtr.Zero;
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            try { _deviceSweepTimer.Stop(); } catch { }
            if (_hotkeyHwnd != IntPtr.Zero)
            {
                try { UnregisterHotKey(_hotkeyHwnd, HotkeyId); } catch { }
                if (_hwndSource != null) _hwndSource.RemoveHook(HotkeyHook);
            }
            if (_discovery != null) _discovery.Dispose();
            if (_server != null) _server.Dispose();
            UsbDeviceMonitor.Instance.OnUsbChanged -= OnUsbChanged;
            UsbDeviceMonitor.Instance.Dispose();
            VirtualDisplayManager.RemoveExtendDisplay();
            DisplayBlanker.ShutdownHooks();
            AppLog.OnMessage = null;
            _settings.Save();
        }
    }
}
