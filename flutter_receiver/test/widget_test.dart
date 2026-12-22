import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

import 'package:idisplay_receiver/main.dart';
import 'package:idisplay_receiver/protocol.dart';

void main() {
  group('IDP/1 协议字节级自检', () {
    test('帧头长度与魔数', () {
      expect(IdpProtocol.headerLen, 24);
      expect(IdpProtocol.magic, 0x31444449);
    });

    test('控制帧构造与解析一致', () {
      final frame = IdpProtocol.buildControl('hello', {'device': 'iPad'});
      expect(frame.length, greaterThan(IdpProtocol.headerLen));
      final h = IdpProtocol.parseHeader(frame);
      expect(h, isNotNull);
      expect(h![0], IdpProtocol.typeCtrl); // type
      expect(h[4], frame.length - IdpProtocol.headerLen); // payloadLen
    });

    test('非法魔数被拒绝', () {
      final bad = Uint8List(IdpProtocol.headerLen);
      expect(IdpProtocol.parseHeader(bad), isNull);
    });

    test('JPEG 关键帧头识别', () {
      final jpeg = Uint8List.fromList([0xFF, 0xD8, 0xFF, 0xE0]);
      expect(IdpProtocol.isJpeg(jpeg), isTrue);
      expect(IdpProtocol.isJpeg(Uint8List.fromList([0x00, 0x00])), isFalse);
    });

    test('关键帧标志位', () {
      expect(IdpProtocol.isKeyframe(0x01), isTrue);
      expect(IdpProtocol.isKeyframe(0x00), isFalse);
    });

    test('H.264 IDR NAL 探测', () {
      final idr = Uint8List.fromList([0, 0, 0, 1, 0x65, 0x88]);
      expect(IdpProtocol.looksLikeIdr(idr), isTrue);
      final nonIdr = Uint8List.fromList([0, 0, 0, 1, 0x41, 0x88]);
      expect(IdpProtocol.looksLikeIdr(nonIdr), isFalse);
    });
  });

  testWidgets('主界面渲染', (WidgetTester tester) async {
    await tester.pumpWidget(const IdisplayApp());
    expect(find.text('iDisplayClone'), findsOneWidget);
    expect(find.text('手动连接'), findsOneWidget);
    expect(find.byIcon(Icons.refresh), findsOneWidget);
  });
}
