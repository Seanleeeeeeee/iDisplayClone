//
//  IDDiscovery.h
//  通过 UDP 广播发现局域网内的 Windows 发送端
//

#import <Foundation/Foundation.h>

@class IDHost;

@protocol IDDiscoveryDelegate <NSObject>
- (void)discoveryDidFindHost:(IDHost *)host;
- (void)discoveryDidFail:(NSString *)message;
@end

@interface IDHost : NSObject
@property (nonatomic, copy) NSString *name;
@property (nonatomic, copy) NSString *hostDesc;
@property (nonatomic, copy) NSString *ip;      // 发送端 IP（从 UDP 包源地址获得）
@property (nonatomic, assign) int tcpPort;
@property (nonatomic, strong) NSArray *codecs;
@property (nonatomic, copy) NSString *ver;
@property (nonatomic, strong) NSDate *lastSeen;
@property (nonatomic, copy) NSString *source;  // @"lan"(局域网发现) / @"manual"(手动IP) / @"usb"(有线)
@property (nonatomic, copy) NSString *transport; // @"wireless" / @"wired"，随 hello 上报
@property (nonatomic, assign) BOOL usbReady;     // Windows 已检测到 USB 连接的 iPhone/iPad
@end

@interface IDDiscovery : NSObject

@property (nonatomic, weak) id<IDDiscoveryDelegate> delegate;
/// 当前连接模式：@"wireless" / @"wired"；用于向 Windows 端广播自身以便实时显示可用设备
@property (nonatomic, copy) NSString *broadcastMode;

/// 开始监听 Windows 广播 beacon 并周期性发送 probe / peer
- (void)start;
- (void)stop;

/// 立即广播一次自身状态（切换连接模式后调用）
- (void)sendPeerBeacon;

/// 手动添加主机（广播被隔离或跨网段直连时使用）
- (void)addManualHostWithIP:(NSString *)ip port:(int)port name:(NSString *)name;

/// 手动添加主机并标注来源（lan / manual / usb）
- (void)addManualHostWithIP:(NSString *)ip port:(int)port name:(NSString *)name source:(NSString *)source;

/// 清空所有已发现主机（切换连接模式时刷新列表）
- (void)clearHosts;

@end
