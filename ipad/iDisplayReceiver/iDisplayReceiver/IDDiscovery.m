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
}
@end

@implementation IDDiscovery

- (instancetype)init {
    self = [super init];
    if (self) {
        _hosts = [NSMutableDictionary dictionary];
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
    if (!_running || _sendSock < 0) return;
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
    sendto(_sendSock, data.bytes, data.length, 0, (struct sockaddr *)&dest, sizeof(dest));
}

- (void)sendProbe {
    if (!_running || _sendSock < 0) return;
    const char *msg = "{\"m\":\"probe\",\"v\":1}";
    struct sockaddr_in dest;
    memset(&dest, 0, sizeof(dest));
    dest.sin_family = AF_INET;
    dest.sin_addr.s_addr = htonl(INADDR_BROADCAST);
    dest.sin_port = htons(ID_UDP_PORT);
    sendto(_sendSock, msg, strlen(msg), 0, (struct sockaddr *)&dest, sizeof(dest));
}

- (void)receiveLoop {
    @autoreleasepool {
        uint8_t buf[2048];
        while (_running && _listenSock >= 0) {
            struct sockaddr_in from;
            socklen_t fromLen = sizeof(from);
            ssize_t n = recvfrom(_listenSock, buf, sizeof(buf), 0,
                                 (struct sockaddr *)&from, &fromLen);
            if (n <= 0) continue;

            NSData *data = [NSData dataWithBytes:buf length:(NSUInteger)n];
            NSDictionary *json = [NSJSONSerialization JSONObjectWithData:data options:0 error:nil];
            if (!json || ![json[@"m"] isEqualToString:@"beacon"]) continue;

            char ipStr[INET_ADDRSTRLEN] = {0};
            inet_ntop(AF_INET, &from.sin_addr, ipStr, sizeof(ipStr));
            NSString *ip = [NSString stringWithUTF8String:ipStr];

            IDHost *host = [[IDHost alloc] init];
            host.name = json[@"name"] ?: @"Windows 主机";
            host.hostDesc = json[@"host"] ?: @"";
            host.ip = ip;
            host.tcpPort = json[@"tcp"] ? [json[@"tcp"] intValue] : ID_TCP_PORT;
            host.codecs = json[@"codecs"] ?: @[];
            host.ver = json[@"ver"] ?: @"";
            host.lastSeen = [NSDate date];
            host.source = @"lan";
            host.usbReady = [json[@"usb"] respondsToSelector:@selector(boolValue)]
                ? [json[@"usb"] boolValue] : NO;

            BOOL isNew = (_hosts[ip] == nil);
            _hosts[ip] = host;
            if (isNew) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    if ([self.delegate respondsToSelector:@selector(discoveryDidFindHost:)])
                        [self.delegate discoveryDidFindHost:host];
                });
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
    _hosts[ip] = host;
    if ([self.delegate respondsToSelector:@selector(discoveryDidFindHost:)])
        [self.delegate discoveryDidFindHost:host];
}

- (void)clearHosts {
    [_hosts removeAllObjects];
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
    if (_listenSock >= 0) { close(_listenSock); _listenSock = -1; }
    if (_sendSock >= 0) { close(_sendSock); _sendSock = -1; }
}

- (void)dealloc { [self stop]; }

@end
