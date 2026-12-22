#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
iDisplayClone WebSocket 桥接（纯 Python 标准库，零依赖）

作用：浏览器无法直连自定义 TCP 8900，本程序在中间转发：
    Windows 发送端 (TCP 8900)  --帧-->  [本桥接 WS 8765]  --帧-->  浏览器预览页

协议：IDP/1，24 字节小端帧头，magic=0x31444449，type=0x01 视频帧，payloadLen@16。
浏览器连接 ws://localhost:8765 后，本程序连本机 127.0.0.1:8900 取流，
把每个视频帧的 payload（MJPEG/JPEG）作为 WebSocket binary message 推送。
"""
import os
import sys
import socket
import struct
import threading
import hashlib
import base64
import json
import time

WS_HOST = "0.0.0.0"
WS_PORT = 8765
TCP_HOST = "127.0.0.1"   # Windows 发送端在本机
TCP_PORT = 8900
MAGIC = 0x31444449
HEADER_LEN = 24
TYPE_VIDEO = 0x01

_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


def log(msg):
    print(f"[bridge] {msg}", flush=True)


def recv_exact(sock, n):
    """精确读取 n 字节，EOF 返回 None。"""
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            return None
        buf += chunk
    return buf


class Client:
    def __init__(self, conn):
        self.conn = conn
        self.tcp = None
        self.alive = True
        self.lock = threading.Lock()
        self.fps = 0
        self.frames = 0
        self.last = time.time()

    def send_ws(self, payload, opcode=2):
        """发送 WebSocket 帧（服务端不 mask）。"""
        data = payload if isinstance(payload, bytes) else payload.encode("utf-8")
        n = len(data)
        header = bytes([0x80 | opcode])
        if n < 126:
            header += bytes([n])
        elif n < 65536:
            header += bytes([126]) + struct.pack("!H", n)
        else:
            header += bytes([127]) + struct.pack("!Q", n)
        try:
            with self.lock:
                self.conn.sendall(header + data)
        except Exception:
            self.alive = False

    def send_text(self, obj):
        self.send_ws(json.dumps(obj, ensure_ascii=False), opcode=1)

    def read_ws_frame(self):
        """读取一个客户端 WS 帧，返回 (opcode, payload) 或 None。"""
        h = recv_exact(self.conn, 2)
        if not h:
            return None
        b1, b2 = h[0], h[1]
        opcode = b1 & 0x0F
        masked = b2 & 0x80
        ln = b2 & 0x7F
        if ln == 126:
            ln = struct.unpack("!H", recv_exact(self.conn, 2))[0]
        elif ln == 127:
            ln = struct.unpack("!Q", recv_exact(self.conn, 8))[0]
        mask = recv_exact(self.conn, 4) if masked else None
        payload = recv_exact(self.conn, ln) if ln else b""
        if payload is None:
            return None
        if masked:
            payload = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
        if opcode == 0x8:  # close
            return None
        if opcode == 0x9:  # ping -> pong
            self.send_ws(payload, opcode=0xA)
            return self.read_ws_frame()
        return opcode, payload

    def connect_tcp(self):
        try:
            self.tcp = socket.create_connection((TCP_HOST, TCP_PORT), timeout=5)
            self.tcp.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            log(f"已连接 Windows 发送端 {TCP_HOST}:{TCP_PORT}")
            # 发握手 hello，声明 MJPEG
            hello = build_control("hello", {"device": "WebPreview", "codec": "mjpeg"})
            self.tcp.sendall(hello)
            return True
        except Exception as e:
            log(f"连接发送端失败: {e}（请确认 iDisplaySender.exe 正在运行）")
            return False

    def pump_tcp(self):
        """后台线程：从 TCP 读帧，推给浏览器。"""
        buf = b""
        while self.alive and self.tcp:
            try:
                chunk = self.tcp.recv(65536)
                if not chunk:
                    break
                buf += chunk
                while len(buf) >= HEADER_LEN:
                    magic, ver, typ, flags = struct.unpack_from("<IBBH", buf, 0)
                    if magic != MAGIC:
                        buf = buf[1:]
                        continue
                    payload_len = struct.unpack_from("<I", buf, 16)[0]
                    if payload_len > 16 * 1024 * 1024:
                        buf = buf[1:]
                        continue
                    total = HEADER_LEN + payload_len
                    if len(buf) < total:
                        break  # 半包
                    payload = buf[HEADER_LEN:total]
                    buf = buf[total:]
                    if typ == TYPE_VIDEO and payload[:2] == b"\xff\xd8":  # JPEG SOI
                        self.send_ws(payload, opcode=2)
                        self.frames += 1
                        now = time.time()
                        if now - self.last >= 1.0:
                            self.fps = self.frames
                            self.frames = 0
                            self.last = now
                            self.send_text({"fps": self.fps})
            except Exception as e:
                log(f"TCP 读取异常: {e}")
                break
        if self.alive:
            self.send_text({"status": "source_disconnected"})
            log("发送端断开，浏览器将自动重连")

    def close(self):
        self.alive = False
        try:
            if self.tcp:
                self.tcp.close()
        except Exception:
            pass
        try:
            self.conn.close()
        except Exception:
            pass

    def run(self):
        # 读客户端消息（触摸回传等）并转发到 TCP
        while self.alive:
            f = self.read_ws_frame()
            if not f:
                break
            opcode, payload = f
            if opcode == 1:  # text control
                try:
                    msg = json.loads(payload.decode("utf-8"))
                    if msg.get("type") == "hello" and self.tcp:
                        self.tcp.sendall(build_control("hello", {"codec": "mjpeg", "device": "WebPreview"}))
                    elif "action" in msg and self.tcp:  # 触摸回传
                        self.tcp.sendall(build_control(msg["action"], msg))
                except Exception:
                    pass
        self.close()


def build_control(action, fields):
    payload = json.dumps({"action": action, **fields}, ensure_ascii=False).encode("utf-8")
    # 24 字节帧头: magic(4) ver(1) type(1) flags(2) streamId(4) seq(4) payloadLen(4) reserved(4)
    header = struct.pack("<IBBHIIII", MAGIC, 1, 0x02, 0, 0, 0, len(payload), 0)
    return header + payload


def handle(conn):
    """WS 握手 + 建立客户端。"""
    try:
        req = b""
        while b"\r\n\r\n" not in req:
            c = conn.recv(4096)
            if not c:
                conn.close()
                return
            req += c
        key = None
        for line in req.decode("latin-1").split("\r\n"):
            if line.lower().startswith("sec-websocket-key:"):
                key = line.split(":", 1)[1].strip()
                break
        if not key:
            conn.close()
            return
        accept = base64.b64encode(hashlib.sha1((key + _GUID).encode()).digest()).decode()
        resp = (
            "HTTP/1.1 101 Switching Protocols\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Accept: {accept}\r\n\r\n"
        )
        conn.sendall(resp.encode())
        client = Client(conn)
        if client.connect_tcp():
            t = threading.Thread(target=client.pump_tcp, daemon=True)
            t.start()
        client.run()
    except Exception as e:
        log(f"客户端处理异常: {e}")
        try:
            conn.close()
        except Exception:
            pass


def main():
    log(f"WebSocket 桥接启动: ws://localhost:{WS_PORT}  ->  tcp://{TCP_HOST}:{TCP_PORT}")
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((WS_HOST, WS_PORT))
    srv.listen(5)
    log("等待浏览器连接…（保持本窗口打开）")
    try:
        while True:
            conn, addr = srv.accept()
            log(f"浏览器已连接: {addr[0]}:{addr[1]}")
            threading.Thread(target=handle, args=(conn,), daemon=True).start()
    except KeyboardInterrupt:
        log("已停止")
    finally:
        srv.close()


if __name__ == "__main__":
    main()
