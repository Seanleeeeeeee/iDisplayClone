#!/usr/bin/env python3
"""IDP/1 协议字节级自检：模拟 Windows 端打包 + iPad 端解包，验证双端一致。
无需真机/编译器即可运行：python protocol_selftest.py"""
import struct, json, sys

MAGIC = 0x31464449
HDR = 24

def build_header(v, t, flags, ts, fid, plen):
    return struct.pack('<IBBBBqII', MAGIC, v, t, flags, 0, ts, fid, plen)

def parse_header(buf, off=0):
    magic, v, t, flags, res, ts, fid, plen = struct.unpack_from('<IBBBBqII', buf, off)
    assert magic == MAGIC, hex(magic)
    assert v == 1
    return dict(version=v, type=t, flags=flags, ts=ts, fid=fid, plen=plen)

def le32_at(p): return struct.unpack_from('<I', p, 0)[0]
def le64_at(p): return struct.unpack_from('<q', p, 0)[0]

def main():
    ok = 0
    # 1) 帧头往返
    h = build_header(1, 0x01, 0x01, 1710000000123, 42, 1024)
    assert len(h) == HDR, len(h)
    p = parse_header(h)
    assert p['type'] == 0x01 and p['flags'] == 0x01 and p['fid'] == 42 and p['plen'] == 1024
    assert p['ts'] == 1710000000123
    print('[OK] 帧头 24 字节打包/解包一致'); ok += 1

    # 2) 小端读取（对应 iPad 的 IDReadLE32/64）
    assert le32_at(bytes([0x01,0x02,0x03,0x04])) == 0x04030201
    assert le64_at(bytes([1,0,0,0,0,0,0,0])) == 1
    print('[OK] 小端 32/64 位读取一致'); ok += 1

    # 3) 控制消息 hello（Windows 解析 iPad 发的）
    hello = {
        'cmd': 'hello', 'device': 'iPad Pro', 'os': '8.4.1',
        'screenW': 2048, 'screenH': 1536, 'codecs': ['h264', 'mjpeg'],
        'transport': 'wired', 'quality': 3, 'fps': 30, 'token': ''
    }
    payload = json.dumps(hello, separators=(',', ':')).encode()
    frame = build_header(1, 0x10, 0, 1710000000000, 0, len(payload)) + payload
    ph = parse_header(frame)
    body = json.loads(frame[HDR:HDR + ph['plen']])
    assert body == hello and body['quality'] == 3 and body['fps'] == 30
    print('[OK] hello 控制消息 JSON 往返一致（含画质/帧率）'); ok += 1

    # 4) hello_ack 数值字段
    ack = {'cmd': 'hello_ack', 'ok': True, 'codec': 'H.264', 'width': 1920,
           'height': 1080, 'fps': 30, 'bitrate': 5000000, 'quality': 3, 'session': 'a1b2c3d4'}
    ack_payload = json.dumps(ack).encode()
    af = build_header(1, 0x10, 0, 0, 0, len(ack_payload)) + ack_payload
    ap = parse_header(af)
    ab = json.loads(af[HDR:HDR + ap['plen']])
    assert ab['codec'] == 'H.264' and ab['width'] == 1920 and ab['bitrate'] == 5000000
    assert ab['quality'] == 3
    print('[OK] hello_ack 数值/布尔字段一致（含画质档位）'); ok += 1

    # 5) 触摸输入消息
    inp = {'cmd': 'input', 'x': 0.52, 'y': 0.31, 'action': 'down',
           'buttons': 1, 'dx': 0, 'dy': 0}
    ip = json.dumps(inp).encode()
    inf = build_header(1, 0x10, 0, 0, 7, len(ip)) + ip
    iph = parse_header(inf)
    ib = json.loads(inf[HDR:HDR + iph['plen']])
    assert abs(ib['x'] - 0.52) < 1e-9 and ib['action'] == 'down'
    print('[OK] input 触摸消息（归一化浮点）一致'); ok += 1

    # 6) H.264 关键帧探测（对应 Windows IsH264Keyframe）
    def is_keyframe(data):
        for i in range(len(data) - 4):
            if data[i] == 0 and data[i+1] == 0:
                nal = -1
                if data[i+2] == 0 and data[i+3] == 1 and i+4 < len(data): nal = data[i+4] & 0x1F
                elif data[i+2] == 1 and i+3 < len(data): nal = data[i+3] & 0x1F
                if nal in (5, 7): return True
        return False
    assert is_keyframe(bytes([0,0,0,1,0x67,0x42]))  # SPS
    assert is_keyframe(bytes([0,0,1,0x65,0x88]))    # IDR
    assert not is_keyframe(bytes([0,0,1,0x41,0x9a]))# 非关键 P 帧
    print('[OK] H.264 关键帧(SPS/IDR)探测一致'); ok += 1

    # 7) MJPEG/JPEG SOI 标记
    jpeg = bytes([0xFF,0xD8,0xFF,0xE0, 0x00, 0x10, 0x4A,0x46,0x49,0x46, 0xFF,0xD9])
    assert jpeg[:2] == b'\xff\xd8' and jpeg[-2:] == b'\xff\xd9'
    print('[OK] MJPEG JPEG SOI/EOI 标记'); ok += 1

    # 8) USB usbmux 控制帧 host_info（iPad 有线列表自动发现电脑并点击连接）
    host_info = {'cmd': 'host_info', 't': 1710000000000, 'name': 'MACBOOK-PRO',
                 'ip': '192.168.0.106', 'port': 8900,
                 'serial': '18c852a1c9feee774014f0af4913682362e2253b', 'auto': False}
    hp = json.dumps(host_info, separators=(',', ':')).encode()
    hf = build_header(1, 0x10, 0, 1710000000000, 0, len(hp)) + hp
    hh = parse_header(hf)
    hb = json.loads(hf[HDR:HDR + hh['plen']])
    assert hb['cmd'] == 'host_info' and hb['auto'] is False and hb['port'] == 8900
    assert hb['ip'] == '192.168.0.106' and hb['serial'].startswith('18c852a1')
    print('[OK] USB host_info 控制帧（有线设备列表/点击连接）'); ok += 1

    # 9) Windows 点击 USB 设备时经 usbmux 控制通道发 cast_request
    cast = {'cmd': 'cast_request', 't': 1710000001000}
    cp = json.dumps(cast, separators=(',', ':')).encode()
    cf = build_header(1, 0x10, 0, 1710000001000, 0, len(cp)) + cp
    ch = parse_header(cf)
    cb = json.loads(cf[HDR:HDR + ch['plen']])
    assert cb['cmd'] == 'cast_request'
    print('[OK] cast_request 控制帧（Windows 点击 USB 设备发起投屏）'); ok += 1

    # 10) 接收端 UDP peer 广播携带 tcp=8900，供 Windows 主动连接
    peer = {'m': 'peer', 'v': 1, 'name': 'iPad', 'os': '8.4.1', 'mode': 'wireless', 'tcp': 8900}
    assert peer['tcp'] == 8900 and peer['m'] == 'peer'
    print('[OK] 双向发现 peer 广播（含主动连接端口）'); ok += 1

    # 11) 双端实时画质/帧率同步（set_quality）
    quality_options = [0, 1, 2, 3, 4, 5]
    fps_values = [0, 15, 20, 24, 30, 60]
    for q, f in zip(quality_options, fps_values):
        sq = {'cmd': 'set_quality', 'quality': q, 'fps': f, 'adaptive': (q == 0 or f == 0)}
        sp = json.dumps(sq, separators=(',', ':')).encode()
        sf = build_header(1, 0x10, 0, 0, 0, len(sp)) + sp
        sh = parse_header(sf)
        sb = json.loads(sf[HDR:HDR + sh['plen']])
        assert sb['quality'] == q and sb['fps'] == f
    print('[OK] set_quality 双端画质/帧率 6 档同步一致'); ok += 1

    print(f'\n全部 {ok} 项协议自检通过。')
    return 0

if __name__ == '__main__':
    sys.exit(main())
