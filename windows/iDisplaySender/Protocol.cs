using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace iDisplaySender
{
    /// <summary>IDP/1 协议常量与帧编解码。小端序。</summary>
    internal static class Protocol
    {
        public const int UdpPort = 8899;
        public const int TcpPort = 8900;
        public const uint Magic = 0x31464449; // "IDF1" little-endian
        public const byte Version = 1;
        public const string AppVersion = "1.0.0";

        public const byte TypeH264 = 0x01;
        public const byte TypeMjpeg = 0x02;
        public const byte TypeAudio = 0x03; // PCM 16bit 音频帧（可选）
        public const byte TypeControl = 0x10;

        public const byte FlagKeyframe = 0x01;
        public const byte FlagUrgent = 0x02;

        public const int HeaderSize = 24;

        public static byte[] BuildHeader(byte type, byte flags, long timestamp, uint frameId, int payloadLen)
        {
            byte[] h = new byte[HeaderSize];
            using (MemoryStream ms = new MemoryStream(h))
            using (BinaryWriter bw = new BinaryWriter(ms))
            {
                bw.Write(Magic);
                bw.Write(Version);
                bw.Write(type);
                bw.Write(flags);
                bw.Write((byte)0);
                bw.Write(timestamp);
                bw.Write(frameId);
                bw.Write((uint)payloadLen);
            }
            return h;
        }

        /// <summary>从缓冲区 offset 处解析帧头，成功返回 true。</summary>
        public static bool TryReadHeader(byte[] buf, int offset, out FrameHeader header)
        {
            header = new FrameHeader();
            if (buf == null || offset < 0 || offset + HeaderSize > buf.Length) return false;
            using (MemoryStream ms = new MemoryStream(buf, offset, HeaderSize))
            using (BinaryReader br = new BinaryReader(ms))
            {
                header.Magic = br.ReadUInt32();
                header.Version = br.ReadByte();
                header.Type = br.ReadByte();
                header.Flags = br.ReadByte();
                header.Reserved = br.ReadByte();
                header.Timestamp = br.ReadInt64();
                header.FrameId = br.ReadUInt32();
                header.PayloadLen = br.ReadUInt32();
            }
            return header.Magic == Magic && header.Version == Version;
        }

        /// <summary>扫描 H.264 Annex-B 负载，判断是否包含 IDR 或 SPS（关键帧）。</summary>
        public static bool IsH264Keyframe(byte[] data, int len)
        {
            if (data == null || len < 4) return false;
            for (int i = 0; i < len - 4; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    int nal = -1;
                    if (data[i + 2] == 0 && data[i + 3] == 1 && i + 4 < len) nal = data[i + 4] & 0x1F;
                    else if (data[i + 2] == 1 && i + 3 < len) nal = data[i + 3] & 0x1F;
                    if (nal == 5 || nal == 7) return true; // IDR 或 SPS
                }
            }
            return false;
        }

        private static readonly DataContractJsonSerializerSettings JsonSettings =
            new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };

        public static byte[] SerializeControl(ControlMessage msg)
        {
            DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(ControlMessage), JsonSettings);
            using (MemoryStream ms = new MemoryStream())
            {
                ser.WriteObject(ms, msg);
                return ms.ToArray();
            }
        }

        /// <summary>把控制消息封装成完整帧（24 字节帧头 + JSON）。</summary>
        public static byte[] BuildControlFrame(ControlMessage msg, uint frameId)
        {
            byte[] json = SerializeControl(msg);
            byte[] header = BuildHeader(TypeControl, 0, NowMs(), frameId, json.Length);
            byte[] frame = new byte[header.Length + json.Length];
            Buffer.BlockCopy(header, 0, frame, 0, header.Length);
            Buffer.BlockCopy(json, 0, frame, header.Length, json.Length);
            return frame;
        }

        public static ControlMessage DeserializeControl(byte[] data, int offset, int len)
        {
            try
            {
                DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(ControlMessage), JsonSettings);
                using (MemoryStream ms = new MemoryStream(data, offset, len))
                    return ser.ReadObject(ms) as ControlMessage;
            }
            catch
            {
                return null;
            }
        }

        public static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }
    }

    internal class FrameHeader
    {
        public uint Magic;
        public byte Version, Type, Flags, Reserved;
        public long Timestamp;
        public uint FrameId;
        public uint PayloadLen;
    }

    /// <summary>扁平控制消息：用 Cmd 区分类型，未使用字段为 null/default，对端忽略即可。</summary>
    [DataContract]
    internal class ControlMessage
    {
        [DataMember(Name = "cmd", EmitDefaultValue = false)] public string Cmd;
        [DataMember(Name = "t", EmitDefaultValue = false)] public long T;
        [DataMember(Name = "ok", EmitDefaultValue = false)] public bool? Ok;
        [DataMember(Name = "codec", EmitDefaultValue = false)] public string Codec;
        [DataMember(Name = "width", EmitDefaultValue = false)] public int? Width;
        [DataMember(Name = "height", EmitDefaultValue = false)] public int? Height;
        [DataMember(Name = "fps", EmitDefaultValue = false)] public int? Fps;
        [DataMember(Name = "bitrate", EmitDefaultValue = false)] public int? Bitrate;
        [DataMember(Name = "session", EmitDefaultValue = false)] public string Session;
        [DataMember(Name = "device", EmitDefaultValue = false)] public string Device;
        [DataMember(Name = "os", EmitDefaultValue = false)] public string Os;
        [DataMember(Name = "model", EmitDefaultValue = false)] public string Model;    // hw.model，如 iPad7,5 / iPhone12,1
        [DataMember(Name = "cores", EmitDefaultValue = false)] public int? Cores;      // CPU 核心数
        [DataMember(Name = "mem", EmitDefaultValue = false)] public long? Mem;         // 内存字节数
        [DataMember(Name = "screenW", EmitDefaultValue = false)] public int? ScreenW;
        [DataMember(Name = "screenH", EmitDefaultValue = false)] public int? ScreenH;
        [DataMember(Name = "codecs", EmitDefaultValue = false)] public string[] Codecs;
        [DataMember(Name = "audio", EmitDefaultValue = false)] public bool? Audio;       // 是否启用声音投屏
        [DataMember(Name = "audioRate", EmitDefaultValue = false)] public int? AudioRate; // 采样率
        [DataMember(Name = "audioCh", EmitDefaultValue = false)] public int? AudioChannels; // 声道数
        [DataMember(Name = "token", EmitDefaultValue = false)] public string Token;
        [DataMember(Name = "x", EmitDefaultValue = false)] public double? X;
        [DataMember(Name = "y", EmitDefaultValue = false)] public double? Y;
        [DataMember(Name = "action", EmitDefaultValue = false)] public string Action;
        [DataMember(Name = "buttons", EmitDefaultValue = false)] public int? Buttons;
        [DataMember(Name = "dx", EmitDefaultValue = false)] public double? Dx;
        [DataMember(Name = "dy", EmitDefaultValue = false)] public double? Dy;
        [DataMember(Name = "reason", EmitDefaultValue = false)] public string Reason;
        [DataMember(Name = "code", EmitDefaultValue = false)] public int? Code;
        [DataMember(Name = "msg", EmitDefaultValue = false)] public string Msg;
        [DataMember(Name = "mode", EmitDefaultValue = false)] public string Mode;         // 投屏模式名称
        [DataMember(Name = "adaptive", EmitDefaultValue = false)] public bool? Adaptive;  // 是否自适应画质
        [DataMember(Name = "input", EmitDefaultValue = false)] public bool? Input;        // 是否允许触摸控制电脑
        [DataMember(Name = "transport", EmitDefaultValue = false)] public string Transport; // wired / wireless
        [DataMember(Name = "name", EmitDefaultValue = false)] public string Name;       // host_info: 电脑名称
        [DataMember(Name = "ip", EmitDefaultValue = false)] public string Ip;           // host_info: 电脑局域网 IP
        [DataMember(Name = "port", EmitDefaultValue = false)] public int? Port;         // host_info: 电脑 TCP 端口
        [DataMember(Name = "serial", EmitDefaultValue = false)] public string Serial;   // host_info: USB 设备序列号
        [DataMember(Name = "auto", EmitDefaultValue = false)] public bool? Auto;        // host_info: Windows 是否允许自动投屏
        [DataMember(Name = "quality", EmitDefaultValue = false)] public int? Quality;   // 画质档位 0..5（与双端设置一致）
    }
}
