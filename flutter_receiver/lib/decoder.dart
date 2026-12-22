import 'dart:async';
// ignore: unnecessary_import
import 'dart:typed_data';
import 'dart:ui' as ui;

import 'package:flutter/services.dart';

import 'net.dart';
import 'protocol.dart';

/// 解码器抽象：H.264 通过 MethodChannel 交给原生 VideoToolbox 硬解，
/// MJPEG 用 Dart 的 ImageCodec 软解（全平台可用，作为兜底）。
class FrameDecoder {
  static const MethodChannel _ch = MethodChannel('com.idisplayclone/decoder');

  final int width;
  final int height;
  bool _nativeReady = false;

  FrameDecoder({required this.width, required this.height});

  Future<void> init(int codec) async {
    if (codec == IdpProtocol.codecH264) {
      try {
        _nativeReady = await _ch.invokeMethod<bool>('initH264', {
              'width': width,
              'height': height,
            }) ??
            false;
      } on PlatformException {
        _nativeReady = false;
      } on MissingPluginException {
        _nativeReady = false;
      }
    }
  }

  /// 解码一帧为 ui.Image。H.264 优先原生，失败/null 时返回 null 由上层忽略。
  Future<ui.Image?> decode(VideoFrame frame) async {
    if (frame.codec == IdpProtocol.codecMjpeg) {
      return _decodeMjpeg(frame.payload);
    }
    if (_nativeReady) {
      try {
        // 原生硬解后回调纹理；这里用 invokeMethod 触发，返回是否成功。
        final ok = await _ch.invokeMethod<bool>('decodeH264', {
              'data': frame.payload,
              'keyframe': frame.keyframe,
            }) ??
            false;
        if (ok) return null; // 原生走纹理渲染，Dart 侧不产出 ui.Image
      } on PlatformException {
        _nativeReady = false;
      } on MissingPluginException {
        _nativeReady = false;
      }
    }
    // 没有原生硬解能力时，H.264 无法软解，返回 null（上层显示提示）。
    return null;
  }

  Future<ui.Image?> _decodeMjpeg(Uint8List bytes) async {
    final codec = await ui.instantiateImageCodec(bytes);
    final fi = await codec.getNextFrame();
    return fi.image;
  }

  void dispose() {
    if (_nativeReady) {
      _ch.invokeMethod('dispose').catchError((_) {});
    }
  }
}

/// 触摸事件回传通道（Dart -> 原生 -> Windows 由 StreamClient 直接发 IDP 控制消息，
/// 这里保留原生通道以便未来做系统级鼠标注入）。
class InputBridge {
  static const MethodChannel _ch = MethodChannel('com.idisplayclone/input');

  static Future<void> sendKeyEvent(String action, int keyCode) async {
    try {
      await _ch.invokeMethod('keyEvent', {'action': action, 'keyCode': keyCode});
    } on PlatformException catch (_) {} on MissingPluginException catch (_) {}
  }
}
