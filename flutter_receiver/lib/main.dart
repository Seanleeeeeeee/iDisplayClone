import 'dart:async';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';

import 'decoder.dart';
import 'net.dart';

void main() {
  WidgetsFlutterBinding.ensureInitialized();
  runApp(const IdisplayApp());
}

class IdisplayApp extends StatelessWidget {
  const IdisplayApp({super.key});

  @override
  Widget build(BuildContext context) {
    return MaterialApp(
      title: 'iDisplayClone',
      debugShowCheckedModeBanner: false,
      theme: ThemeData(
        colorScheme: ColorScheme.fromSeed(
          seedColor: const Color(0xFF7B5CFF),
          brightness: Brightness.dark,
        ),
        useMaterial3: true,
      ),
      home: const HomeScreen(),
    );
  }
}

/// 首页：设备发现 + 手动连接
class HomeScreen extends StatefulWidget {
  const HomeScreen({super.key});
  @override
  State<HomeScreen> createState() => _HomeScreenState();
}

class _HomeScreenState extends State<HomeScreen> {
  final DiscoveryService _discovery = DiscoveryService();
  final TextEditingController _ipCtrl = TextEditingController();
  List<Host> _hosts = [];
  StreamSubscription? _hostSub;
  bool _searching = false;

  @override
  void initState() {
    super.initState();
    _hostSub = _discovery.onHosts.listen((h) {
      if (mounted) setState(() => _hosts = h);
    });
  }

  Future<void> _startDiscovery() async {
    if (_searching) return;
    setState(() => _searching = true);
    try {
      await _discovery.start();
    } catch (e) {
      if (mounted) {
        ScaffoldMessenger.of(context).showSnackBar(
          SnackBar(content: Text('发现服务启动失败: $e')),
        );
      }
    }
  }

  void _connect(Host host) {
    Navigator.of(context).push(
      MaterialPageRoute(builder: (_) => ViewerScreen(host: host.ip, name: host.deviceName)),
    );
  }

  void _connectManual() {
    final ip = _ipCtrl.text.trim();
    if (ip.isEmpty) return;
    Navigator.of(context).push(
      MaterialPageRoute(builder: (_) => ViewerScreen(host: ip, name: ip)),
    );
  }

  @override
  void dispose() {
    _hostSub?.cancel();
    _discovery.stop();
    _ipCtrl.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      appBar: AppBar(
        title: const Text('iDisplayClone'),
        actions: [
          IconButton(
            icon: const Icon(Icons.refresh),
            tooltip: '扫描设备',
            onPressed: _startDiscovery,
          ),
        ],
      ),
      body: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Card(
              child: Padding(
                padding: const EdgeInsets.all(16),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const Text('手动连接',
                        style: TextStyle(fontSize: 18, fontWeight: FontWeight.bold)),
                    const SizedBox(height: 8),
                    const Text('广播隔离/有线场景，直接输入 Windows 电脑 IP：',
                        style: TextStyle(fontSize: 13, color: Colors.grey)),
                    const SizedBox(height: 12),
                    Row(children: [
                      Expanded(
                        child: TextField(
                          controller: _ipCtrl,
                          keyboardType: TextInputType.number,
                          decoration: const InputDecoration(
                            hintText: '例如 192.168.1.100',
                            border: OutlineInputBorder(),
                            prefixIcon: Icon(Icons.computer),
                          ),
                        ),
                      ),
                      const SizedBox(width: 12),
                      FilledButton(onPressed: _connectManual, child: const Text('连接')),
                    ]),
                  ],
                ),
              ),
            ),
            const SizedBox(height: 20),
            Row(
              mainAxisAlignment: MainAxisAlignment.spaceBetween,
              children: [
                const Text('发现的电脑',
                    style: TextStyle(fontSize: 18, fontWeight: FontWeight.bold)),
                if (_searching)
                  const SizedBox(
                    width: 18, height: 18,
                    child: CircularProgressIndicator(strokeWidth: 2),
                  ),
              ],
            ),
            const SizedBox(height: 8),
            if (_hosts.isEmpty)
              Expanded(
                child: Center(
                  child: Column(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Icon(Icons.radar, size: 64, color: Colors.grey.shade600),
                      const SizedBox(height: 12),
                      const Text('尚未发现电脑', style: TextStyle(color: Colors.grey)),
                      const SizedBox(height: 8),
                      FilledButton.tonal(
                        onPressed: _startDiscovery,
                        child: const Text('开始扫描'),
                      ),
                    ],
                  ),
                ),
              )
            else
              Expanded(
                child: ListView.builder(
                  itemCount: _hosts.length,
                  itemBuilder: (_, i) {
                    final h = _hosts[i];
                    return Card(
                      child: ListTile(
                        leading: const CircleAvatar(child: Icon(Icons.desktop_windows)),
                        title: Text(h.deviceName),
                        subtitle: Text('${h.ip}${h.os.isNotEmpty ? " · ${h.os}" : ""}'),
                        trailing: const Icon(Icons.chevron_right),
                        onTap: () => _connect(h),
                      ),
                    );
                  },
                ),
              ),
          ],
        ),
      ),
    );
  }
}

/// 投屏查看器：全屏渲染 + 触摸回传 + 状态栏
class ViewerScreen extends StatefulWidget {
  final String host;
  final String name;
  const ViewerScreen({super.key, required this.host, required this.name});

  @override
  State<ViewerScreen> createState() => _ViewerScreenState();
}

class _ViewerScreenState extends State<ViewerScreen> {
  late StreamClient _client;
  StreamSubscription? _frameSub;
  StreamSubscription? _statusSub;
  FrameDecoder? _decoder;
  ui.Image? _image;
  String _status = 'connecting';
  int _fps = 0;
  int _frameCount = 0;
  Timer? _fpsTimer;
  int _initCodec = 0;
  int _pressedButtons = 0; // 记录当前按下的鼠标键（0=无 1=左 2=右）

  @override
  void initState() {
    super.initState();
    _client = StreamClient(host: widget.host);
    _frameSub = _client.onFrame.listen(_onFrame);
    _statusSub = _client.onStatus.listen((s) {
      if (mounted) setState(() => _status = s);
      if (s == 'connected') {
        // 连接建立后再发握手，声明优先 MJPEG（Dart 软解）
        _client.sendTouch('hello', {
          'device': 'Flutter/iPad',
          'os': Platform.operatingSystem,
          'codec': 'mjpeg',
        });
      }
    });
    _fpsTimer = Timer.periodic(const Duration(seconds: 1), (_) {
      if (mounted) setState(() => _fps = _frameCount);
      _frameCount = 0;
    });
    _client.connect();
  }

  void _onFrame(VideoFrame frame) async {
    _frameCount++;
    if (_initCodec == 0) {
      _initCodec = frame.codec;
      _decoder = FrameDecoder(width: 1920, height: 1080);
      await _decoder!.init(frame.codec);
    }
    final img = await _decoder!.decode(frame);
    if (img != null && mounted) {
      setState(() => _image = img);
    }
  }

  void _sendTouch(String action, Offset p, {int buttons = 0, double dx = 0, double dy = 0}) {
    _client.sendTouch(action, {
      'x': p.dx, 'y': p.dy, 'buttons': buttons, 'dx': dx, 'dy': dy,
    });
  }

  @override
  void dispose() {
    _frameSub?.cancel();
    _statusSub?.cancel();
    _fpsTimer?.cancel();
    _decoder?.dispose();
    _client.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return Scaffold(
      backgroundColor: Colors.black,
      body: Stack(
        children: [
          Positioned.fill(
            child: _image == null
                ? const Center(
                    child: Icon(Icons.cast_connected, size: 80, color: Colors.white24),
                  )
                : RawImage(image: _image!, fit: BoxFit.contain),
          ),
          Positioned.fill(
            child: GestureDetector(
              behavior: HitTestBehavior.opaque,
              onTapDown: (d) {
                _pressedButtons = 1;
                _sendTouch('mouse_down', d.localPosition, buttons: 1);
              },
              onTapUp: (d) {
                _pressedButtons = 0;
                _sendTouch('mouse_up', d.localPosition, buttons: 1);
              },
              onTapCancel: () => _pressedButtons = 0,
              onLongPressStart: (d) {
                _pressedButtons = 2;
                _sendTouch('mouse_down', d.localPosition, buttons: 2);
              },
              onLongPressEnd: (d) {
                _pressedButtons = 0;
                _sendTouch('mouse_up', d.localPosition, buttons: 2);
              },
              onPanUpdate: (d) {
                final p = d.localPosition;
                _sendTouch('mouse_move', p, buttons: _pressedButtons, dx: d.delta.dx, dy: d.delta.dy);
              },
            ),
          ),
          Positioned(
            top: 0, left: 0, right: 0,
            child: Container(
              decoration: BoxDecoration(
                gradient: LinearGradient(
                  colors: [Colors.black.withValues(alpha: 0.7), Colors.transparent],
                  begin: Alignment.topCenter,
                  end: Alignment.bottomCenter,
                ),
              ),
              padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
              child: Row(
                children: [
                  IconButton(
                    icon: const Icon(Icons.arrow_back, color: Colors.white),
                    onPressed: () => Navigator.of(context).pop(),
                  ),
                  const SizedBox(width: 8),
                  Expanded(
                    child: Text(
                      '${widget.name} · $_status · $_fps fps',
                      style: const TextStyle(color: Colors.white, fontSize: 14),
                      overflow: TextOverflow.ellipsis,
                    ),
                  ),
                  if (_status == 'connected')
                    const Icon(Icons.wifi, color: Colors.greenAccent, size: 18),
                ],
              ),
            ),
          ),
        ],
      ),
    );
  }
}
