import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'protocol.dart';

/// 发现的主机
class Host {
  final String ip;
  final String deviceName;
  final String os;
  Host({required this.ip, required this.deviceName, required this.os});

  @override
  String toString() => '$deviceName ($ip)';
}

/// UDP 发现服务：广播探测包，收集应答主机。
class DiscoveryService {
  final List<Host> hosts = [];
  final StreamController<List<Host>> _controller =
      StreamController<List<Host>>.broadcast();
  RawDatagramSocket? _socket;
  Timer? _timer;

  Stream<List<Host>> get onHosts => _controller.stream;

  Future<void> start() async {
    _socket = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
    _socket!.broadcastEnabled = true;
    _socket!.readEventsEnabled = true;
    _socket!.listen((event) {
      if (event != RawSocketEvent.read) return;
      final dg = _socket!.receive();
      if (dg == null) return;
      _handleResponse(dg.data, dg.address.address);
    });
    _probe();
    _timer = Timer.periodic(const Duration(seconds: 3), (_) => _probe());
  }

  void _probe() {
    final pkt = utf8.encode('${IdpConfig.discoveryMagic}|DISCOVER');
    try {
      _socket?.send(pkt, InternetAddress('255.255.255.255'), IdpConfig.discoveryPort);
    } catch (_) {}
  }

  void _handleResponse(Uint8List data, String ip) {
    final text = utf8.decode(data, allowMalformed: true);
    if (!text.startsWith(IdpConfig.discoveryMagic)) return;
    final parts = text.split('|');
    final name = parts.length > 1 ? parts[1] : 'Windows PC';
    final osName = parts.length > 2 ? parts[2] : '';
    final idx = hosts.indexWhere((h) => h.ip == ip);
    if (idx == -1) {
      hosts.add(Host(ip: ip, deviceName: name, os: osName));
    } else {
      hosts[idx] = Host(ip: ip, deviceName: name, os: osName);
    }
    _controller.add(List<Host>.from(hosts));
  }

  void stop() {
    _timer?.cancel();
    _socket?.close();
    _controller.close();
  }
}

/// 视频帧
class VideoFrame {
  final Uint8List payload;
  final int codec; // IdpProtocol.codecH264 / codecMjpeg
  final bool keyframe;
  final int seq;
  VideoFrame({required this.payload, required this.codec, required this.keyframe, required this.seq});
}

/// TCP 流客户端：连接 Windows 发送端，收帧 + 心跳 + 指数退避重连。
class StreamClient {
  final String host;
  final int port;
  Socket? _socket;
  bool _closedByUser = false;
  int _reconnectDelaySec = 1;

  final StreamController<VideoFrame> _frames =
      StreamController<VideoFrame>.broadcast();
  final StreamController<String> _status =
      StreamController<String>.broadcast();

  Stream<VideoFrame> get onFrame => _frames.stream;
  Stream<String> get onStatus => _status.stream;
  bool get isConnected => _socket != null;

  StreamClient({required this.host, this.port = IdpConfig.tcpPort});

  Future<void> connect() async {
    _closedByUser = false;
    while (!_closedByUser) {
      try {
        _status.add('connecting');
        final s = await Socket.connect(host, port, timeout: const Duration(seconds: 5));
        if (_closedByUser) {
          s.destroy();
          return;
        }
        _socket = s;
        _reconnectDelaySec = 1;
        _status.add('connected');
        _startHeartbeat(s);
        await _readLoop(s);
      } catch (e) {
        _status.add('error: $e');
      } finally {
        _socket?.destroy();
        _socket = null;
      }
      if (_closedByUser) break;
      _status.add('reconnect in ${_reconnectDelaySec}s');
      await Future.delayed(Duration(seconds: _reconnectDelaySec));
      _reconnectDelaySec = (_reconnectDelaySec * 2).clamp(1, 8);
    }
  }

  void _startHeartbeat(Socket s) {
    Timer.periodic(const Duration(seconds: 2), (t) {
      if (_socket != s || _closedByUser) {
        t.cancel();
        return;
      }
      s.add(IdpProtocol.buildControl('heartbeat', {}));
    });
  }

  Uint8List _rxBuf = Uint8List(0);

  Future<void> _readLoop(Socket s) async {
    await for (final chunk in s) {
      if (_closedByUser) return;
      // 追加到累积缓冲
      final merged = Uint8List(_rxBuf.length + chunk.length);
      merged.setRange(0, _rxBuf.length, _rxBuf);
      merged.setRange(_rxBuf.length, merged.length, chunk);
      _rxBuf = merged;
      _drain();
    }
  }

  void _drain() {
    while (_rxBuf.length >= IdpProtocol.headerLen) {
      final h = IdpProtocol.parseHeader(_rxBuf);
      if (h == null) {
        // 同步失败：丢弃一个字节重新找 magic
        _rxBuf = Uint8List.sublistView(_rxBuf, 1);
        continue;
      }
      final type = h[0], flags = h[1], payloadLen = h[4];
      final total = IdpProtocol.headerLen + payloadLen;
      // 限制单帧最大 16MB，异常则丢弃同步
      if (payloadLen > 16 * 1024 * 1024) {
        _rxBuf = Uint8List.sublistView(_rxBuf, 1);
        continue;
      }
      if (_rxBuf.length < total) return; // 半包，等下一个 chunk
      final payload = Uint8List.sublistView(_rxBuf, IdpProtocol.headerLen, total);
      if (type == IdpProtocol.typeVideo) {
        final codec = IdpProtocol.isJpeg(payload)
            ? IdpProtocol.codecMjpeg
            : IdpProtocol.codecH264;
        _frames.add(VideoFrame(
          payload: Uint8List.fromList(payload),
          codec: codec,
          keyframe: (flags & 0x01) != 0 || IdpProtocol.looksLikeIdr(payload),
          seq: h[3],
        ));
      }
      _rxBuf = Uint8List.sublistView(_rxBuf, total);
    }
  }

  void sendTouch(String action, Map<String, dynamic> fields) {
    _socket?.add(IdpProtocol.buildControl(action, fields));
  }

  void disconnect() {
    _closedByUser = true;
    _socket?.destroy();
    _socket = null;
    _status.add('disconnected');
  }

  void dispose() {
    disconnect();
    _frames.close();
    _status.close();
  }
}
