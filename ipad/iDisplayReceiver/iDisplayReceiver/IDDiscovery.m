//
//  IDDiscovery.m
//

#import "IDDiscovery.h"
#import "IDProtocol.h"
#import <UIKit/UIKit.h>
#import <arpa/inet.h>
#import <sys/socket.h>
#import <netinet/in.h>
#import <string.h>

@implementation IDHost
@end

@interface IDDiscovery () <NSNetServiceDelegate> {
    int _listenSock;
    int _sendSock;
    BOOL _running;
    NSTimer *_probeTimer;
    NSTimer *_peerTimer;
    NSMutableDictionary *_hosts; // ip -> IDHost
    NSLock *_hostLock;           // 保护 _hosts（后台 recvfrom 线程与 UI 主线程并发访问）
}
@end

@implementation IDDiscovery

- (instancetype)init {
    self = [super init];
    if (self) {
        _hosts = [NSMutableDictionary dictionary];
        _hostLock = [[NSLock alloc] init];
        _listenSock = -1;
        _sendSock = -1;
        _broadcastMode = @"wireless";
    }
    return self;
}

- (void)start {
    if (_running) return;
    _running = YES;

    // 监听 socket：绑定 0.0.0.0:8899，允许广播
    _listenSock = socket(AF_INET, SOCK_DGRAM, 0);
    if (_listenSock < 0) { [self fail:@"无法创建 UDP socket"]; return; }
    int broadcast = 1;
    setsockopt(_listenSock, SOL_SOCKET, SO_BROADCAST, &broadcast, sizeof(broadcast));
    int reuse = 1;
    setsockopt(_listenSock, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));

    struct sockaddr_in addr;
    memset(&addr, 0, sizeof(addr));
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    addr.sin_port = htons(ID_UDP_PORT);
    if (bind(_listenSock, (struct sockaddr *)&addr, sizeof(addr)) < 0) {
        [self fail:@"UDP 8899 端口绑定失败"];
    }

    _sendSock = socket(AF_INET, SOCK_DGRAM, 0);
    setsockopt(_sendSock, SOL_SOCKET, SO_BROADCAST, &broadcast, sizeof(broadcast));

    [self performSelectorInBackground:@selector(receiveLoop) withObject:nil];

    _probeTimer = [NSTimer scheduledTimerWithTimeInterval:2.0
                                                   target:self
                                                 selector:@selector(sendProbe)
                                                 userInfo:nil
                                                  repeats:YES];
    [self sendProbe];

    // 周期广播自身信息，Windows 端「可用设备」据此实时列出可连接设备
    _peerTimer = [NSTimer scheduledTimerWithTimeInterval:2.0
                                                  target:self
                                                selector:@selector(sendPeerBeacon)
                                                userInfo:nil
                                                 repeats:YES];
    [self sendPeerBeacon];
}

- (void)sendPeerBeacon {
    if (!_running) return;
    NSString *name = [[UIDevice currentDevice] name] ?: @"iPhone/iPad";
    NSString *os = [UIDevice currentDevice].systemVersion ?: @"";
    NSString *mode = _broadcastMode.length ? _broadcastMode : @"wireless";
    NSDictionary *dict = @{
        @"m": @"peer",
        @"v": @1,
        @"name": name,
        @"os": os,
        @"mode": mode,
        @"tcp": @(ID_TCP_PORT)
    };
    NSData *data = [NSJSONSerialization dataWithJSONObject:dict options:0 error:nil];
    if (!data) return;
    struct sockaddr_in dest;
    memset(&dest, 0, sizeof(dest));
    dest.sin_family = AF_INET;
    dest.sin_addr.s_addr = htonl(INADDR_BROADCAST);
    dest.sin_port = htons(ID_UDP_PORT);
    [_hostLock lock];
    int fd = _sendSock;
    if (fd >= 0) sendto(fd, data.bytes, data.length, 0, (struct sockaddr *)&dest, sizeof(dest));
    [_hostLock unlock];
}

- (void)sendProbe {
    if (!_running) return;
    const char *msg = "{\"m\":\"probe\",\"v\":1}";
    struct sockaddr_in dest;
    memset(&dest, 0, sizeof(dest));
    dest.sin_family = AF_INET;
    dest.sin_addr.s_addr = htonl(INADDR_BROADCAST);
    dest.sin_port = htons(ID_UDP_PORT);
    [_hostLock lock];
    int fd = _sendSock;
    if (fd >= 0) sendto(fd, msg, strlen(msg), 0, (struct sockaddr *)&dest, sizeof(dest));
    [_hostLock unlock];
}

- (void)receiveLoop {
    @autoreleasepool {
        uint8_t buf[2048];
        while (_running) {
            @autoreleasepool {
                [_hostLock lock];
                int listenFd = _listenSock;
                [_hostLock unlock];
                if (listenFd < 0) break;

                struct sockaddr_in from;
                socklen_t fromLen = sizeof(from);
                ssize_t n = recvfrom(listenFd, buf, sizeof(buf), 0,
                                     (struct sockaddr *)&from, &fromLen);
                if (n <= 0) {
                    if (!_running) break;
                    continue;
                }

                NSData *data = [NSData dataWithBytes:buf length:(NSUInteger)n];
                id obj = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
                if (![obj isKindOfClass:[NSDictionary class]]) continue;
                NSDictionary *json = (NSDictionary *)obj;
                if (![json[@"m"] isEqualToString:@"beacon"]) continue;

                char ipStr[INET_ADDRSTRLEN] = {0};
                inet_ntop(AF_INET, &from.sin_addr, ipStr, sizeof(ipStr));
                NSString *ip = [NSString stringWithUTF8String:ipStr];
                if (ip.length == 0) continue;

                IDHost *host = [[IDHost alloc] init];
                host.name = json[@"name"] ?: @"Windows 主机";
                host.hostDesc = json[@"host"] ?: @"";
                host.ip = ip;
                id tcpVal = json[@"tcp"];
                host.tcpPort = [tcpVal respondsToSelector:@selector(intValue)]
                    ? [tcpVal intValue] : ID_TCP_PORT;
                if (host.tcpPort <= 0 || host.tcpPort > 65535) host.tcpPort = ID_TCP_PORT;
                host.codecs = [json[@"codecs"] isKindOfClass:[NSArray class]] ? json[@"codecs"] : @[];
                host.ver = json[@"ver"] ?: @"";
                host.lastSeen = [NSDate date];
                host.usbReady = [json[@"usb"] respondsToSelector:@selector(boolValue)]
                    ? [json[@"usb"] boolValue] : NO;
                // 只有 Windows 明确标记 usb:true（USB 网络共享链路）才归类为有线设备，
                // 避免同一 WiFi 下的 Windows 主机出现在「有线连接」列表里。
                host.source = host.usbReady ? @"usb" : @"lan";

                BOOL isNew = NO;
                [_hostLock lock];
                IDHost *existing = _hosts[ip];
                if (existing) {
                    // 心跳只刷新活跃时间与能力，避免重复回调导致设备列表频闪
                    existing.lastSeen = [NSDate date];
                    existing.name = host.name;
                    existing.hostDesc = host.hostDesc;
                    existing.tcpPort = host.tcpPort;
                    existing.codecs = host.codecs;
                    existing.ver = host.ver;
                    existing.usbReady = host.usbReady;
                    existing.source = host.source;
                } else if (_running) {
                    _hosts[ip] = host;
                    isNew = YES;
                }
                [_hostLock unlock];

                if (isNew) {
                    dispatch_async(dispatch_get_main_queue(), ^{
                        if ([self.delegate respondsToSelector:@selector(discoveryDidFindHost:)])
                            [self.delegate discoveryDidFindHost:host];
                    });
                }
            }
        }
    }
}

- (void)addManualHostWithIP:(NSString *)ip port:(int)port name:(NSString *)name {
    [self addManualHostWithIP:ip port:port name:name source:@"manual"];
}

- (void)addManualHostWithIP:(NSString *)ip port:(int)port name:(NSString *)name source:(NSString *)source {
    if (!ip || ip.length == 0) return;
    IDHost *host = [[IDHost alloc] init];
    host.name = name.length ? name : @"手动主机";
    host.ip = ip;
    host.tcpPort = port > 0 ? port : ID_TCP_PORT;
    host.codecs = @[ @"h264", @"mjpeg" ];
    host.lastSeen = [NSDate date];
    host.source = source.length ? source : @"manual";
    [_hostLock lock];
    _hosts[ip] = host;
    [_hostLock unlock];
    if ([self.delegate respondsToSelector:@selector(discoveryDidFindHost:)])
        [self.delegate discoveryDidFindHost:host];
}

- (void)clearHosts {
    [_hostLock lock];
    [_hosts removeAllObjects];
    [_hostLock unlock];
}

- (void)fail:(NSString *)message {
    dispatch_async(dispatch_get_main_queue(), ^{
        if ([self.delegate respondsToSelector:@selector(discoveryDidFail:)])
            [self.delegate discoveryDidFail:message];
    });
}

- (void)stop {
    _running = NO;
    if (_probeTimer) { [_probeTimer invalidate]; _probeTimer = nil; }
    if (_peerTimer) { [_peerTimer invalidate]; _peerTimer = nil; }
    [_hostLock lock];
    if (_listenSock >= 0) { close(_listenSock); _listenSock = -1; }
    if (_sendSock >= 0) { close(_sendSock); _sendSock = -1; }
    [_hostLock unlock];
}

- (void)dealloc { [self stop]; }

@end
