//
//  IDStreamClient.m
//

#import "IDStreamClient.h"
#import "IDSettings.h"
#import <UIKit/UIKit.h>
#import <sys/socket.h>
#import <netinet/in.h>
#import <netinet/tcp.h>
#import <arpa/inet.h>
#import <unistd.h>
#import <fcntl.h>
#import <errno.h>
#import <string.h>
#import <sys/time.h>
#import <sys/select.h>

@interface IDStreamClient () {
    int _sock;
    int _connectedSocket;
    BOOL _running;
    BOOL _connected;
    NSString *_hostIP;
    int _hostPort;
    NSString *_deviceName;
    NSString *_os;
    NSString *_transport;
    NSLock *_sendLock;   // 同时保护 _sock 的读写与关闭，避免竞态
    NSDate *_lastPong;
    int _retryDelay;
    uint32_t _controlFrameId;
    int _audioRate;
    int _audioChannels;
    BOOL _closedByServer;
    NSString *_serverMode;
    BOOL _adaptive;
    BOOL _inputEnabled;
    NSString *_notice;
    NSInteger _activeQuality;
    NSInteger _activeFps;
}
@end

@implementation IDStreamClient

- (instancetype)init {
    self = [super init];
    if (self) {
        _sock = -1;
        _connectedSocket = -1;
        _autoReconnect = YES;
        _sendLock = [[NSLock alloc] init];
        _retryDelay = 1;
        _audioRate = 16000;
        _audioChannels = 1;
        _closedByServer = NO;
        _inputEnabled = YES;
        IDSettings *s = [IDSettings shared];
        _activeQuality = s.quality;
        _activeFps = s.fps;
    }
    return self;
}

- (BOOL)connected { return _connected; }
- (int)audioRate { return _audioRate; }
- (int)audioChannels { return _audioChannels; }
- (NSString *)serverMode { return _serverMode; }
- (BOOL)adaptive { return _adaptive; }
- (BOOL)inputEnabled { return _inputEnabled; }
- (NSString *)notice { return _notice; }
- (NSInteger)activeQuality { return _activeQuality; }
- (NSInteger)activeFps { return _activeFps; }

#pragma mark - 连接生命周期

- (void)connectToHost:(NSString *)ip port:(int)port deviceName:(NSString *)name os:(NSString *)os {
    [self disconnect];
    _hostIP = [ip copy];
    _hostPort = port > 0 ? port : ID_TCP_PORT;
    _deviceName = [name copy];
    _os = [os copy];
    _retryDelay = 1;
    _controlFrameId = 0;
    _closedByServer = NO;
    _running = YES;
    [self emitStatus:[NSString stringWithFormat:@"正在连接 %@", ip]];
    [self performSelectorInBackground:@selector(connectionLoop) withObject:nil];
}

- (void)startWithConnectedSocket:(int)fd deviceName:(NSString *)name os:(NSString *)os transport:(NSString *)transport {
    [self disconnect];
    if (fd < 0) return;
    _hostIP = @"USB";
    _hostPort = 0;
    _deviceName = [name copy];
    _os = [os copy];
    _transport = [transport copy] ?: @"wired";
    _connectedSocket = fd;
    _retryDelay = 1;
    _controlFrameId = 0;
    _closedByServer = NO;
    _autoReconnect = NO;
    _running = YES;
    [self emitStatus:@"USB 直连已建立，正在握手"];
    [self performSelectorInBackground:@selector(usbSessionLoop) withObject:nil];
}

- (void)usbSessionLoop {
    @autoreleasepool {
        int fd = _connectedSocket;
        _connectedSocket = -1;
        if (fd < 0) return;
        int nodelay = 1;
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &nodelay, sizeof(nodelay));
        struct timeval rtv; rtv.tv_sec = 0; rtv.tv_usec = 500000;
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, sizeof(rtv));
        [_sendLock lock];
        _sock = fd;
        [_sendLock unlock];
        _lastPong = [NSDate date];
        NSData *hello = [IDProtocol helloWithDeviceName:_deviceName os:_os
                                                screenW:[self screenWidth] screenH:[self screenHeight]
                                              transport:_transport];
        [self writeRaw:hello];
        [self readLoop];
        [self closeSocket];
        if (!_running || _closedByServer) return;
        [self emitDisconnect:@"USB 连接已断开"];
    }
}

/// 后台线程：连接 -> 读循环(含心跳) -> 断开 -> 指数退避重连
- (void)connectionLoop {
    @autoreleasepool {
        while (_running) {
            int fd = [self openSocketToHost:_hostIP port:_hostPort];
            if (fd < 0) {
                [self emitStatus:[NSString stringWithFormat:@"连接失败，%d 秒后重试", _retryDelay]];
                [self sleepWithBackoff];
                continue;
            }
            [_sendLock lock];
            _sock = fd;
            [_sendLock unlock];
            _lastPong = [NSDate date];
            [self emitStatus:@"已连接，正在握手"];

            // 发送 hello
            NSData *hello = [IDProtocol helloWithDeviceName:_deviceName os:_os
                                                    screenW:[self screenWidth] screenH:[self screenHeight]
                                                  transport:_transport];
            [self writeRaw:hello];

            [self readLoop];          // 阻塞直到断开（内部周期性发送心跳）
            [self closeSocket];

            if (!_running || _closedByServer) break;
            [self emitDisconnect:@"连接已断开"];
            if (!_autoReconnect) break;
            [self sleepWithBackoff];
        }
    }
}

- (int)openSocketToHost:(NSString *)ip port:(int)port {
    if (ip.length == 0) return -1;
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    if (fd < 0) return -1;
    int nodelay = 1;
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &nodelay, sizeof(nodelay));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    const char *ipc = [ip UTF8String];
    if (!ipc || inet_pton(AF_INET, ipc, &addr.sin_addr) <= 0) { close(fd); return -1; }

    // 3 秒连接超时（非阻塞 + select）
    int flags = fcntl(fd, F_GETFL, 0);
    fcntl(fd, F_SETFL, flags | O_NONBLOCK);
    int rc = connect(fd, (struct sockaddr *)&addr, sizeof(addr));
    if (rc < 0 && errno != EINPROGRESS) { close(fd); return -1; }
    fd_set wset; FD_ZERO(&wset); FD_SET(fd, &wset);
    struct timeval tv; tv.tv_sec = 3; tv.tv_usec = 0;
    rc = select(fd + 1, NULL, &wset, NULL, &tv);
    if (rc <= 0) { close(fd); return -1; }
    int soErr = 0; socklen_t elen = sizeof(soErr);
    getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &elen);
    if (soErr != 0) { close(fd); return -1; }
    fcntl(fd, F_SETFL, flags); // 恢复阻塞

    // 接收超时 500ms：让读循环能周期性检查心跳，不需要后台线程 NSTimer/runloop
    struct timeval rtv; rtv.tv_sec = 0; rtv.tv_usec = 500000;
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, sizeof(rtv));
    return fd;
}

- (void)sleepWithBackoff {
    [NSThread sleepForTimeInterval:_retryDelay];
    _retryDelay = MIN(_retryDelay * 2, 8);
}

#pragma mark - 读循环

- (void)readLoop {
    uint8_t headerBuf[ID_FRAME_HEADER_SIZE];
    NSDate *lastPing = [NSDate date];
    while (_running) {
        // 心跳检查（后台线程无 runloop，直接内联，避免 NSTimer 失效或跨线程竞态）
        NSDate *now = [NSDate date];
        if ([now timeIntervalSinceDate:_lastPong] > 6.0) {
            [self emitStatus:@"心跳超时，重连中"];
            break;
        }
        if ([now timeIntervalSinceDate:lastPing] >= 2.0) {
            lastPing = now;
            [self sendControl:@{ @"cmd": @"ping", @"t": @([IDProtocol nowMs]) }];
        }

        if (![self readExact:headerBuf length:ID_FRAME_HEADER_SIZE]) break;

        IDFrameHeader fh;
        if (!IDParseFrameHeader(headerBuf, ID_FRAME_HEADER_SIZE, &fh)) {
            [self emitStatus:@"收到非法帧头，断开"];
            break;
        }
        if (fh.payloadLen > 32 * 1024 * 1024) { // 防止异常长度
            [self emitStatus:@"帧长度异常，断开"];
            break;
        }
        NSMutableData *payload = [NSMutableData dataWithLength:fh.payloadLen];
        if (fh.payloadLen > 0 && ![self readExact:payload.mutableBytes length:fh.payloadLen]) break;

        BOOL keyframe = (fh.flags & IDFrameFlagKeyframe) != 0;
        if (fh.type == IDFrameTypeControl) {
            [self handleControl:payload];
        } else if (fh.type == IDFrameTypeH264 || fh.type == IDFrameTypeMjpeg) {
            if ([self.delegate respondsToSelector:@selector(streamClient:didReceiveFrame:type:keyframe:)])
                [self.delegate streamClient:self didReceiveFrame:payload type:(IDFrameType)fh.type keyframe:keyframe];
        } else if (fh.type == IDFrameTypeAudio) {
            if ([self.delegate respondsToSelector:@selector(streamClient:didReceiveAudio:sampleRate:channels:)])
                [self.delegate streamClient:self didReceiveAudio:payload sampleRate:_audioRate channels:_audioChannels];
        }
    }
}

/// 精确读取 length 字节；EAGAIN/EINTR 时继续等待，连接关闭/中断返回 NO
- (BOOL)readExact:(void *)buf length:(NSUInteger)length {
    uint8_t *p = (uint8_t *)buf;
    NSUInteger got = 0;
    while (got < length && _running) {
        [_sendLock lock];
        int fd = _sock;
        [_sendLock unlock];
        if (fd < 0) return NO;
        ssize_t n = recv(fd, p + got, length - got, 0);
        if (n > 0) { got += (NSUInteger)n; continue; }
        if (n == 0) return NO;
        if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR) continue;
        return NO;
    }
    return got == length;
}

- (void)handleControl:(NSData *)data {
    NSDictionary *msg = [IDProtocol parseControl:data];
    if (!msg) return;
    NSString *cmd = msg[@"cmd"];
    if ([cmd isEqualToString:@"hello_ack"]) {
        _connected = YES;
        _retryDelay = 1;
        BOOL ok = msg[@"ok"] ? [msg[@"ok"] boolValue] : YES;
        if (!ok) {
            [self emitStatus:@"服务端拒绝连接"];
            return;
        }
        NSString *codec = msg[@"codec"] ?: @"unknown";
        int w = msg[@"width"] ? [msg[@"width"] intValue] : 0;
        int h = msg[@"height"] ? [msg[@"height"] intValue] : 0;
        BOOL audio = msg[@"audio"] ? [msg[@"audio"] boolValue] : NO;
        if (msg[@"audioRate"]) _audioRate = [msg[@"audioRate"] intValue];
        if (msg[@"audioCh"]) _audioChannels = [msg[@"audioCh"] intValue];
        _serverMode = msg[@"mode"] ?: @"仅电脑屏幕";
        _adaptive = msg[@"adaptive"] ? [msg[@"adaptive"] boolValue] : NO;
        _inputEnabled = msg[@"input"] ? [msg[@"input"] boolValue] : YES;
        if (msg[@"quality"]) _activeQuality = [msg[@"quality"] integerValue];
        if (msg[@"fps"]) _activeFps = [msg[@"fps"] integerValue];
        _notice = msg[@"msg"] ?: nil;
        [self emitStatus:[NSString stringWithFormat:@"投屏中 %@ %dx%d%@%@", codec, w, h,
                          audio ? @" · 声音" : @"", _inputEnabled ? @"" : @" · 仅观看"]];
        if ([self.delegate respondsToSelector:@selector(streamClient:didConnectWithCodec:width:height:audio:)])
            [self.delegate streamClient:self didConnectWithCodec:codec width:w height:h audio:audio];
    } else if ([cmd isEqualToString:@"ping"]) {
        _lastPong = [NSDate date];
        [self sendControl:@{ @"cmd": @"pong", @"t": @([IDProtocol nowMs]) }];
    } else if ([cmd isEqualToString:@"pong"]) {
        _lastPong = [NSDate date];
    } else if ([cmd isEqualToString:@"input_state"]) {
        _inputEnabled = msg[@"input"] ? [msg[@"input"] boolValue] : YES;
        if ([self.delegate respondsToSelector:@selector(streamClient:didChangeInputEnabled:)])
            [self.delegate streamClient:self didChangeInputEnabled:_inputEnabled];
    } else if ([cmd isEqualToString:@"set_quality"]) {
        // 发射端改动画质/帧率：更新本地设置与状态，不回发避免循环
        IDSettings *s = [IDSettings shared];
        BOOL changed = NO;
        if (msg[@"quality"]) {
            NSInteger q = [msg[@"quality"] integerValue];
            if (q >= 0 && q <= 5) { s.quality = q; _activeQuality = q; changed = YES; }
        }
        if (msg[@"fps"]) {
            NSInteger f = [msg[@"fps"] integerValue];
            if ([[IDSettings fpsValues] containsObject:@(f)]) { s.fps = f; _activeFps = f; changed = YES; }
        }
        if (changed) {
            [s save];
            if ([self.delegate respondsToSelector:@selector(streamClient:didChangeQuality:fps:)])
                [self.delegate streamClient:self didChangeQuality:s.quality fps:s.fps];
        }
    } else if ([cmd isEqualToString:@"bye"]) {
        [self emitStatus:@"对端已停止投屏"];
        _closedByServer = YES;
        _running = NO;
        if ([self.delegate respondsToSelector:@selector(streamClientDidCloseByServer:)])
            [self.delegate streamClientDidCloseByServer:self];
    }
}

#pragma mark - 发送

- (void)sendControl:(NSDictionary *)dict {
    if (!_running) return;
    NSData *frame = [IDProtocol frameWithControl:dict frameId:_controlFrameId++];
    [self writeRaw:frame];
}

- (void)sendTouchX:(double)x y:(double)y action:(NSString *)action dx:(double)dx dy:(double)dy {
    [self sendControl:@{
        @"cmd": @"input", @"x": @(x), @"y": @(y), @"action": action,
        @"buttons": @1, @"dx": @(dx), @"dy": @(dy)
    }];
}

- (void)sendQuality:(NSInteger)quality fps:(NSInteger)fps {
    IDSettings *s = [IDSettings shared];
    s.quality = quality;
    s.fps = fps;
    [s save];
    _activeQuality = quality;
    _activeFps = fps;
    [self sendControl:@{ @"cmd": @"set_quality", @"t": @([IDProtocol nowMs]),
                         @"quality": @(quality), @"fps": @(fps) }];
}

- (void)writeRaw:(NSData *)data {
    [_sendLock lock];
    int fd = _sock;
    if (fd >= 0) {
        const uint8_t *p = data.bytes;
        NSUInteger total = data.length, sent = 0;
        while (sent < total) {
            ssize_t n = send(fd, p + sent, total - sent, 0);
            if (n <= 0) break;
            sent += (NSUInteger)n;
        }
    }
    [_sendLock unlock];
}

#pragma mark - 工具

- (NSInteger)screenWidth {
    CGRect b = [UIScreen mainScreen].bounds;
    return (NSInteger)(b.size.width * [UIScreen mainScreen].scale);
}
- (NSInteger)screenHeight {
    CGRect b = [UIScreen mainScreen].bounds;
    return (NSInteger)(b.size.height * [UIScreen mainScreen].scale);
}

- (void)closeSocket {
    [_sendLock lock];
    if (_sock >= 0) { close(_sock); _sock = -1; }
    [_sendLock unlock];
    _connected = NO;
}

- (void)disconnect {
    _running = NO;
    [self closeSocket];
    [self emitDisconnect:@"已断开"];
}

- (void)emitStatus:(NSString *)s {
    if ([self.delegate respondsToSelector:@selector(streamClient:status:)])
        [self.delegate streamClient:self status:s];
}
- (void)emitDisconnect:(NSString *)reason {
    if ([self.delegate respondsToSelector:@selector(streamClientDidDisconnect:reason:)])
        [self.delegate streamClientDidDisconnect:self reason:reason];
}

- (void)dealloc {
    [self disconnect];
}

@end
