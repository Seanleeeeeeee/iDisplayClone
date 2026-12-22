using System;
using System.IO;
using System.Xml.Serialization;

namespace iDisplaySender
{
    public enum CodecPreference { Auto, H264, Mjpeg }
    public enum QualityPreset { Smooth, Standard, HD, Ultra }

    [Serializable]
    public class AppSettings
    {
        public string DeviceName = Environment.MachineName;
        public int TcpPort = Protocol.TcpPort;
        public CodecPreference Codec = CodecPreference.Auto;
        public QualityPreset Quality = QualityPreset.HD;
        public int Width = 0;   // 0 = 跟随接收端屏幕
        public int Height = 0;
        public int Fps = 30;
        public int BitrateKbps = 5000;
        public int MjpegQuality = 82;
        public bool AutoReconnect = true;
        public bool ShowCursor = true;
        public bool MinimizeToTray = true;
        public bool AllowInput = true;
        public string LastTargetIp = "";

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
                XmlSerializer ser = new XmlSerializer(typeof(AppSettings));
                using (FileStream fs = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read))
                {
                    AppSettings s = ser.Deserialize(fs) as AppSettings;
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
                case QualityPreset.Smooth:   Fps = 20; BitrateKbps = 1500; MjpegQuality = 65; break;
                case QualityPreset.Standard: Fps = 30; BitrateKbps = 3000; MjpegQuality = 75; break;
                case QualityPreset.HD:       Fps = 30; BitrateKbps = 5000; MjpegQuality = 82; break;
                case QualityPreset.Ultra:    Fps = 30; BitrateKbps = 8000; MjpegQuality = 88; break;
            }
        }

        public int EffectiveWidth(int fallback) { return Width > 0 ? Width : fallback; }
        public int EffectiveHeight(int fallback) { return Height > 0 ? Height : fallback; }
    }
}
