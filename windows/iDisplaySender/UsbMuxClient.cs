using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml;

namespace iDisplaySender
{
    /// <summary>
    /// Windows 上的 Apple Mobile Device Service（127.0.0.1:27015）提供 usbmux 多路复用服务。
    /// 通过它可直接与 USB 数据线连接的 iPhone/iPad 上运行的 App 建立 TCP 通道，
    /// 不依赖「Apple Mobile Device Ethernet」USB 网络共享，也不需要输入 IP。
    /// 协议：16 字节小端帧头(length, version=1, type=8, tag) + XML plist。
    /// </summary>
    internal static class UsbMuxClient
    {
        private const string Host = "127.0.0.1";
        private const int Port = 27015;
        private const int HeaderSize = 16;
        private const int ProtocolVersion = 1;
        private const int MessagePlist = 8;
        private const int Tag = 1;
        private const int MaxMessage = 4 * 1024 * 1024;

        /// <summary>iOS 接收端在有线模式下监听的本地端口（由 usbmux 转发）。</summary>
        public const int IosUsbPort = 8901;

        public class UsbDevice
        {
            public int DeviceId;
            public string SerialNumber;
            public int ProductId;
            public string ConnectionType;
        }

        public static bool IsServiceAvailable()
        {
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    IAsyncResult ar = s.BeginConnect(Host, Port, null, null);
                    return ar.AsyncWaitHandle.WaitOne(300, false) && s.Connected;
                }
            }
            catch { return false; }
        }

        public static List<UsbDevice> ListDevices()
        {
            List<UsbDevice> result = new List<UsbDevice>();
            string plist =
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">" +
                "<plist version=\"1.0\"><dict>" +
                "<key>MessageType</key><string>ListDevices</string>" +
                "<key>ClientVersionString</key><string>iDisplayClone</string>" +
                "<key>ProgName</key><string>iDisplayClone</string>" +
                "<key>kLibUSBMuxVersion</key><integer>3</integer>" +
                "</dict></plist>";

            byte[] body = Encoding.UTF8.GetBytes(plist);
            using (Socket s = ConnectMux())
            {
                if (s == null) return result;
                SendPlist(s, body);
                byte[] response;
                byte[] extra;
                if (!ReadMessage(s, out response, out extra)) return result;
                XmlDocument doc = new XmlDocument();
                doc.XmlResolver = null; // 禁用外部实体，安全解析
                doc.LoadXml(Encoding.UTF8.GetString(response));

                // 找到 DeviceList 后的 <array>
                XmlNodeList keys = doc.SelectNodes("//dict/key");
                foreach (XmlNode key in keys)
                {
                    if (key.InnerText != "DeviceList") continue;
                    XmlNode arr = key.NextSibling;
                    while (arr != null && arr.NodeType != XmlNodeType.Element) arr = arr.NextSibling;
                    if (arr == null || arr.Name != "array") continue;
                    foreach (XmlNode item in arr.ChildNodes)
                    {
                        if (item.NodeType != XmlNodeType.Element || item.Name != "dict") continue;
                        UsbDevice d = new UsbDevice();
                        d.DeviceId = ReadInt(item, "DeviceID", -1);
                        XmlNode props = FindDict(item, "Properties");
                        if (props != null)
                        {
                            d.ConnectionType = ReadString(props, "ConnectionType");
                            d.SerialNumber = ReadString(props, "SerialNumber");
                            d.ProductId = ReadInt(props, "ProductID", 0);
                        }
                        if (d.DeviceId >= 0 &&
                            (string.IsNullOrEmpty(d.ConnectionType) ||
                             d.ConnectionType.Equals("USB", StringComparison.OrdinalIgnoreCase)))
                            result.Add(d);
                    }
                    break;
                }
            }
            return result;
        }

        /// <summary>
        /// 建立到指定 USB 设备的裸 TCP 通道；成功后返回的 socket 直接承载协议帧。
        /// initialData 为响应包中与 plist 一同到达的设备首批字节（如有）。
        /// </summary>
        public static Socket Connect(int deviceId, int port, out byte[] initialData, out string error)
        {
            initialData = null;
            error = null;
            if (deviceId < 0) { error = "无效 USB 设备 ID"; return null; }
            // usbmux 的 PortNumber 必须是网络字节序（htons 后的整数值）
            int swappedPort = ((port & 0xFF) << 8) | ((port >> 8) & 0xFF);
            string plist =
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">" +
                "<plist version=\"1.0\"><dict>" +
                "<key>MessageType</key><string>Connect</string>" +
                "<key>DeviceID</key><integer>" + deviceId + "</integer>" +
                "<key>PortNumber</key><integer>" + swappedPort + "</integer>" +
                "<key>ClientVersionString</key><string>iDisplayClone</string>" +
                "<key>ProgName</key><string>iDisplayClone</string>" +
                "<key>kLibUSBMuxVersion</key><integer>3</integer>" +
                "</dict></plist>";

            Socket s = ConnectMux();
            if (s == null) { error = "无法连接 Apple Mobile Device Service (127.0.0.1:27015)"; return null; }
            try
            {
                SendPlist(s, Encoding.UTF8.GetBytes(plist));
                byte[] response;
                if (!ReadMessage(s, out response, out initialData))
                {
                    s.Close();
                    error = "usbmux Connect 未收到响应";
                    return null;
                }
                XmlDocument doc = new XmlDocument();
                doc.XmlResolver = null;
                doc.LoadXml(Encoding.UTF8.GetString(response));
                int number = -1;
                XmlNodeList keys = doc.SelectNodes("//dict/key");
                foreach (XmlNode key in keys)
                {
                    if (key.InnerText == "Number" && key.NextSibling != null)
                    {
                        int.TryParse(key.NextSibling.InnerText, out number);
                        break;
                    }
                }
                if (number != 0)
                {
                    s.Close();
                    error = DescribeResult(number);
                    return null;
                }
                s.NoDelay = true;
                return s;
            }
            catch (Exception ex)
            {
                s.Close();
                error = ex.Message;
                return null;
            }
        }

        private static string DescribeResult(int code)
        {
            switch (code)
            {
                case 1: return "usbmux 拒绝命令 (BadCommand)";
                case 2: return "USB 设备已拔出 (BadDevice)";
                case 3: return "设备端 App 未监听 8901 端口 (ConnectionRefused)，请在 iPad 打开接收端并进入「有线连接」";
                case 6: return "usbmux 协议版本不支持 (BadVersion)";
                default: return "usbmux 连接失败 (Result=" + code + ")";
            }
        }

        private static Socket ConnectMux()
        {
            try
            {
                Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                s.ReceiveTimeout = 5000;
                s.SendTimeout = 5000;
                s.Connect(Host, Port);
                return s;
            }
            catch { return null; }
        }

        private static void SendPlist(Socket s, byte[] body)
        {
            byte[] header = new byte[HeaderSize];
            WriteInt32LE(header, 0, HeaderSize + body.Length);
            WriteInt32LE(header, 4, ProtocolVersion);
            WriteInt32LE(header, 8, MessagePlist);
            WriteInt32LE(header, 12, Tag);
            s.Send(header, 0, HeaderSize, SocketFlags.None);
            s.Send(body, 0, body.Length, SocketFlags.None);
        }

        private static bool ReadMessage(Socket s, out byte[] body, out byte[] extra)
        {
            body = null;
            extra = null;
            byte[] header = new byte[HeaderSize];
            if (!ReadExact(s, header, 0, HeaderSize)) return false;
            int length = ReadInt32LE(header, 0);
            int version = ReadInt32LE(header, 4);
            if (length < HeaderSize || length > MaxMessage || version != ProtocolVersion) return false;
            byte[] all = new byte[length - HeaderSize];
            if (!ReadExact(s, all, 0, all.Length)) return false;
            body = all;
            return true;
        }

        private static bool ReadExact(Socket s, byte[] buf, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Receive(buf, offset + got, count - got, SocketFlags.None);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private static void WriteInt32LE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static int ReadInt32LE(byte[] buf, int offset)
        {
            return buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);
        }

        private static XmlNode FindDict(XmlNode parent, string keyName)
        {
            foreach (XmlNode c in parent.ChildNodes)
            {
                if (c.NodeType != XmlNodeType.Element || c.Name != "key") continue;
                if (c.InnerText != keyName) continue;
                XmlNode n = c.NextSibling;
                while (n != null && n.NodeType != XmlNodeType.Element) n = n.NextSibling;
                return (n != null && n.Name == "dict") ? n : null;
            }
            return null;
        }

        private static string ReadString(XmlNode dict, string keyName)
        {
            foreach (XmlNode c in dict.ChildNodes)
            {
                if (c.NodeType != XmlNodeType.Element || c.Name != "key") continue;
                if (c.InnerText != keyName) continue;
                XmlNode n = c.NextSibling;
                while (n != null && n.NodeType != XmlNodeType.Element) n = n.NextSibling;
                return (n != null && n.Name == "string") ? n.InnerText : null;
            }
            return null;
        }

        private static int ReadInt(XmlNode dict, string keyName, int defaultValue)
        {
            foreach (XmlNode c in dict.ChildNodes)
            {
                if (c.NodeType != XmlNodeType.Element || c.Name != "key") continue;
                if (c.InnerText != keyName) continue;
                XmlNode n = c.NextSibling;
                while (n != null && n.NodeType != XmlNodeType.Element) n = n.NextSibling;
                int v;
                if (n != null && n.Name == "integer" && int.TryParse(n.InnerText, out v)) return v;
                return defaultValue;
            }
            return defaultValue;
        }
    }
}
