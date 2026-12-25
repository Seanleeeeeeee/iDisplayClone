using System;

namespace iDisplaySender
{
    /// <summary>UDP 发现到的 iPad 接收端。</summary>
    public class PeerDevice
    {
        public string Name { get; set; }
        public string Ip { get; set; }
        public string Os { get; set; }
        public int Port { get; set; }
        public string[] Codecs { get; set; }
        public DateTime LastSeen { get; set; }
        public bool IsManual { get; set; }
        /// <summary>设备来源：无线 / USB / 手动。</summary>
        public string Source { get; set; }
        /// <summary>true 表示通过 usbmux 直连的 USB 设备，点击时走控制通道发起投屏。</summary>
        public bool IsUsb { get; set; }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Name) ? Ip : (Name + "  (" + Ip + ")");
        }
    }
}
