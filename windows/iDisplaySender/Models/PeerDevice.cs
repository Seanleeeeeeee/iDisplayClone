using System;

namespace iDisplaySender
{
    /// <summary>UDP 发现到的 iPad 接收端。</summary>
    public class PeerDevice
    {
        public string Name { get; set; }
        public string Ip { get; set; }
        public string Os { get; set; }
        public string[] Codecs { get; set; }
        public DateTime LastSeen { get; set; }
        public bool IsManual { get; set; }
        /// <summary>设备来源：lan(局域网无线) / usb(有线USB) / manual(手动IP)。</summary>
        public string Source { get; set; }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Name) ? Ip : (Name + "  (" + Ip + ")");
        }
    }
}
