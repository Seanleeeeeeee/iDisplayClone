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

        public override string ToString()
        {
            return string.IsNullOrEmpty(Name) ? Ip : (Name + "  (" + Ip + ")");
        }
    }
}
