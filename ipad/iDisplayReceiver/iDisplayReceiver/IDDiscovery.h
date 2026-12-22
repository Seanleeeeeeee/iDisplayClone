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
@end

@interface IDDiscovery : NSObject

@property (nonatomic, weak) id<IDDiscoveryDelegate> delegate;

/// 开始监听 Windows 广播 beacon 并周期性发送 probe
- (void)start;
- (void)stop;

/// 手动添加主机（广播被隔离或跨网段直连时使用）
- (void)addManualHostWithIP:(NSString *)ip port:(int)port name:(NSString *)name;

@end
