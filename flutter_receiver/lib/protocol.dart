import 'dart:convert';
import 'dart:typed_data';

/// IDP/1 协议定义（与原生 OC 端、Windows 端字节级一致）。
/// 帧头 24 字节小端：magic(4) ver(1) type(1) flags(2) streamId(4) seq(4) payloadLen(4) reserved(4)
class IdpProtocol {
  static const int magic = 0x31444449; // 'IDP1' little-endian -> 0x31444449
  static const int headerLen = 24;
  static const int version = 1;

  static const int typeVideo = 0x01;
  static const int typeCtrl = 0x02;
  static const int typeHeartbeat = 0x03;

  static const int codecH264 = 1;
  static const int codecMjpeg = 2;

  /// 解析帧头，返回 [type, flags, streamId, seq, payloadLen]，非法返回 null。
  static List<int>? parseHeader(Uint8List buf) {
    if (buf.length < headerLen) return null;
    final bd = ByteData.sublistView(buf, 0, headerLen);
    final m = bd.getUint32(0, Endian.little);
    if (m != magic) return null;
    final ver = bd.getUint8(4);
    if (ver != version) return null;
    final type = bd.getUint8(5);
    final flags = bd.getUint16(6, Endian.little);
    final streamId = bd.getUint32(8, Endian.little);
    final seq = bd.getUint32(12, Endian.little);
    final payloadLen = bd.getUint32(16, Endian.little);
    return [type, flags, streamId, seq, payloadLen];
  }

  /// 构造控制消息（JSON UTF-8），返回完整帧字节。
  static Uint8List buildControl(String action, Map<String, dynamic> fields) {
    final payload = utf8.encode(jsonEncode({'action': action, ...fields}));
    final out = Uint8List(headerLen + payload.length);
    final bd = ByteData.view(out.buffer);
    bd.setUint32(0, magic, Endian.little);
    bd.setUint8(4, version);
    bd.setUint8(5, typeCtrl);
    bd.setUint16(6, 0, Endian.little);
    bd.setUint32(8, 0, Endian.little);
    bd.setUint32(12, 0, Endian.little);
    bd.setUint32(16, payload.length, Endian.little);
    out.setRange(headerLen, out.length, payload);
    return out;
  }

  /// 是否为关键帧（flags bit0）。
  static bool isKeyframe(int flags) => (flags & 0x01) != 0;

  /// payload 是否为 JPEG（SOI/EOI 标记）。
  static bool isJpeg(Uint8List data) =>
      data.length >= 2 && data[0] == 0xFF && data[1] == 0xD8;

  /// Annex-B H.264 首 NAL 是否 IDR（用于关键帧兜底判定）。
  static bool looksLikeIdr(Uint8List data) {
    for (int i = 0; i + 4 < data.length; i++) {
      if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) {
        return (data[i + 3] & 0x1F) == 5;
      }
      if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0 && data[i + 3] == 1) {
        return (data[i + 4] & 0x1F) == 5;
      }
    }
    return false;
  }
}

/// 配置：发现端口 / TCP 端口（与 Windows 端一致）。
class IdpConfig {
  static const int discoveryPort = 8899;
  static const int tcpPort = 8900;
  static const String discoveryMagic = 'IDP1';
}
