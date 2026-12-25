using System;
using System.IO;
using System.Text;
using System.Xml.Serialization;

namespace iDisplaySender
{
    public enum CodecPreference { Auto, H264, Mjpeg }
    /// <summary>画质档位：自适应(按网络环境) / 流畅720p / 标准900p / 高清1080p / 超清1440p / 原画。</summary>
    public enum QualityPreset { Auto, Smooth, Standard, HD, Ultra, Original }
    /// <summary>投屏模式（参考 Win10 投影）：仅电脑屏幕 / 扩展 / 窗口 / 仅第二屏幕投屏。</summary>
    public enum CaptureMode { PcOnly, Extend, Window, SecondScreenOnly }
    /// <summary>连接方式：无线连接（局域网发现+手动IP） / 有线连接（USB数据线）。</summary>
    public enum ConnectionMode { AutoDiscover, WiredDirect }
    /// <summary>界面外观：跟随系统 / 浅色 / 深色。</summary>
    public enum ThemeMode { System, Light, Dark }

    [Serializable]
    public class AppSettings
    {
        public string DeviceName = Environment.MachineName;
        public int TcpPort = Protocol.TcpPort;
        public CodecPreference Codec = CodecPreference.Auto;
        public QualityPreset Quality = QualityPreset.Auto; // 默认自适应（按网络环境）
        public int Width = 1920;   // 默认 1920x1080
        public int Height = 1080;
        public int Fps = 30;       // 默认 30fps（自适应时的基准帧率）
        public int BitrateKbps = 5000;
        public int MjpegQuality = 82;
        public bool AutoReconnect = true;
        public bool ShowCursor = true;
        public bool MinimizeToTray = true;
        public bool AllowInput = true;
        public string LastTargetIp = "";

        // ---- 投屏源 / 声音 / 连接 / 外观 ----
        public CaptureMode CaptureSource = CaptureMode.PcOnly; // 投屏模式
        public int CaptureIndex = 0;                                 // 扩展屏序号
        public string TargetTitle = "";                              // 选定窗口标题（支持所有已打开窗口）
        public bool EnableAudio = false;                             // 声音投屏开关
        public ConnectionMode ConnectMode = ConnectionMode.AutoDiscover; // 连接模式（无线/有线）
        public string BindIp = "";                                   // 有线连接时绑定的本机网卡 IP
        public ThemeMode Theme = ThemeMode.Dark;                     // 界面外观

        /// <summary>是否启用网络自适应（画质档位=自适应 或 帧率=0自适应）。</summary>
        public bool AdaptiveQuality { get { return Quality == QualityPreset.Auto || Fps <= 0; } }

        private static string SettingsPath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iDisplayClone");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return Path.Combine(dir, "settings.xml");
            }
        }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return new AppSettings();
                // 兼容旧版本保存的投屏模式枚举名
                string xml = File.ReadAllText(SettingsPath, Encoding.UTF8);
                xml = xml.Replace("<CaptureSource>PrimaryScreen</CaptureSource>", "<CaptureSource>PcOnly</CaptureSource>")
                         .Replace("<CaptureSource>ExtendedScreen</CaptureSource>", "<CaptureSource>Extend</CaptureSource>")
                         .Replace("<CaptureSource>ViewOnly</CaptureSource>", "<CaptureSource>SecondScreenOnly</CaptureSource>");
                XmlSerializer ser = new XmlSerializer(typeof(AppSettings));
                using (MemoryStream ms = new MemoryStream(Encoding.UTF8.GetBytes(xml)))
                {
                    AppSettings s = ser.Deserialize(ms) as AppSettings;
                    return s ?? new AppSettings();
                }
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save()
        {
            try
            {
                XmlSerializer ser = new XmlSerializer(typeof(AppSettings));
                using (FileStream fs = new FileStream(SettingsPath, FileMode.Create, FileAccess.Write))
                    ser.Serialize(fs, this);
            }
            catch
            {
                // 设置保存失败不应影响主流程
            }
        }

        /// <summary>根据档位返回推荐参数；手动设定的 Width/Height 优先。</summary>
        public void ApplyPreset(QualityPreset preset)
        {
            Quality = preset;
            switch (preset)
            {
                case QualityPreset.Auto:
                    Width = 1920; Height = 1080; BitrateKbps = 5000; MjpegQuality = 82;
                    break;
                case QualityPreset.Smooth:
                    Width = 1280; Height = 720; BitrateKbps = 1800; MjpegQuality = 65; break;
                case QualityPreset.Standard:
                    Width = 1600; Height = 900; BitrateKbps = 3000; MjpegQuality = 75; break;
                case QualityPreset.HD:
                    Width = 1920; Height = 1080; BitrateKbps = 5000; MjpegQuality = 82; break;
                case QualityPreset.Ultra:
                    Width = 2560; Height = 1440; BitrateKbps = 9000; MjpegQuality = 90; break;
                case QualityPreset.Original:
                    Width = 0; Height = 0; BitrateKbps = 6000; MjpegQuality = 85; break;
            }
        }

        public int EffectiveWidth(int fallback) { return Width > 0 ? Width : fallback; }
        public int EffectiveHeight(int fallback) { return Height > 0 ? Height : fallback; }

        /// <summary>帧率档位与下拉框索引一一对应（与接收端 IDSettings 完全一致）。</summary>
        public static int FpsFromIndex(int idx)
        {
            switch (idx) { case 1: return 0; case 2: return 15; case 3: return 20; case 4: return 24; case 5: return 60; default: return 30; }
        }
        public static int FpsToIndex(int fps)
        {
            switch (fps) { case 0: return 1; case 15: return 2; case 20: return 3; case 24: return 4; case 60: return 5; default: return 0; }
        }
        public static bool IsValidQuality(int q) { return q >= 0 && q <= 5; }
        public static bool IsValidFps(int fps)
        {
            return fps == 0 || fps == 15 || fps == 20 || fps == 24 || fps == 30 || fps == 60;
        }
    }
}
