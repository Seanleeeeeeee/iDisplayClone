//
//  IDStreamClient.h
//  TCP 连接发送端，接收视频帧并回传控制/触摸消息
//

#import <Foundation/Foundation.h>
#import "IDProtocol.h"

@protocol IDStreamClientDelegate <NSObject>
/// 收到视频帧（H264 Annex-B 或 MJPEG/JPEG）
- (void)streamClient:(id)client didReceiveFrame:(NSData *)frame type:(IDFrameType)type keyframe:(BOOL)keyframe;
/// 收到 hello_ack，协商完成
- (void)streamClient:(id)client didConnectWithCodec:(NSString *)codec width:(int)w height:(int)h;
- (void)streamClientDidDisconnect:(id)client reason:(NSString *)reason;
- (void)streamClient:(id)client status:(NSString *)status;
@end

@interface IDStreamClient : NSObject

@property (nonatomic, weak) id<IDStreamClientDelegate> delegate;
@property (nonatomic, assign) BOOL autoReconnect;
@property (nonatomic, readonly) BOOL connected;

- (void)connectToHost:(NSString *)ip port:(int)port deviceName:(NSString *)name os:(NSString *)os;
- (void)disconnect;

/// 发送控制消息（触摸/心跳/pong 等内部也走这里）
- (void)sendControl:(NSDictionary *)dict;

/// 便捷触摸回传
- (void)sendTouchX:(double)x y:(double)y action:(NSString *)action dx:(double)dx dy:(double)dy;

@end
