//
//  IDStreamClient.h
//  TCP 连接发送端，接收视频帧并回传控制/触摸消息
//

#import <Foundation/Foundation.h>
#import "IDProtocol.h"

@protocol IDStreamClientDelegate <NSObject>
/// 收到视频帧（H264 Annex-B 或 MJPEG/JPEG）
- (void)streamClient:(id)client didReceiveFrame:(NSData *)frame type:(IDFrameType)type keyframe:(BOOL)keyframe;
/// 收到 hello_ack，协商完成（audio=YES 表示服务端将推送声音）
- (void)streamClient:(id)client didConnectWithCodec:(NSString *)codec width:(int)w height:(int)h audio:(BOOL)audio;
- (void)streamClientDidDisconnect:(id)client reason:(NSString *)reason;
- (void)streamClient:(id)client status:(NSString *)status;
@optional
/// 收到音频 PCM 帧（服务端 hello_ack 的 audio 为 YES 时才会推送）
- (void)streamClient:(id)client didReceiveAudio:(NSData *)pcm sampleRate:(int)rate channels:(int)channels;
/// 服务端主动断开（用户点击「断开投屏」），接收端应返回主界面且不重连
- (void)streamClientDidCloseByServer:(id)client;
/// 服务端「更多设置 - 允许触摸控制电脑」在投屏中变更
- (void)streamClient:(id)client didChangeInputEnabled:(BOOL)enabled;
/// 服务端下发的画质/帧率变更（用于接收端设置页与发射端保持一致）
- (void)streamClient:(id)client didChangeQuality:(NSInteger)quality fps:(NSInteger)fps;
@end

@interface IDStreamClient : NSObject

@property (nonatomic, weak) id<IDStreamClientDelegate> delegate;
@property (nonatomic, assign) BOOL autoReconnect;
@property (nonatomic, copy) NSString *transport; // @"wired" / @"wireless"，随 hello 上报
@property (nonatomic, readonly) BOOL connected;
@property (nonatomic, readonly) int audioRate;    // 协商后的采样率（默认 16000）
@property (nonatomic, readonly) int audioChannels; // 协商后的声道数（默认 1）
@property (nonatomic, readonly) NSString *serverMode; // 服务端投屏模式（仅电脑屏幕/扩展/窗口/仅第二屏幕投屏）
@property (nonatomic, readonly) BOOL adaptive;        // 服务端是否启用网络自适应
@property (nonatomic, readonly) BOOL inputEnabled;    // 服务端是否允许触摸控制电脑
@property (nonatomic, readonly) NSString *notice;      // 服务端提示（如扩展桌面未就绪）
@property (nonatomic, readonly) NSInteger activeQuality; // 当前生效画质档位 0..5
@property (nonatomic, readonly) NSInteger activeFps;      // 当前生效帧率

- (void)connectToHost:(NSString *)ip port:(int)port deviceName:(NSString *)name os:(NSString *)os;
/// 使用已建立的 USB（usbmux）socket 直接开始会话，无需再通过 IP 连接
- (void)startWithConnectedSocket:(int)fd deviceName:(NSString *)name os:(NSString *)os transport:(NSString *)transport;
- (void)disconnect;

/// 发送控制消息（触摸/心跳/pong 等内部也走这里）
- (void)sendControl:(NSDictionary *)dict;

/// 便捷触摸回传
- (void)sendTouchX:(double)x y:(double)y action:(NSString *)action dx:(double)dx dy:(double)dy;

/// 接收端修改画质/帧率后即时通知发射端（同时写入本地持久化设置）
- (void)sendQuality:(NSInteger)quality fps:(NSInteger)fps;

@end
