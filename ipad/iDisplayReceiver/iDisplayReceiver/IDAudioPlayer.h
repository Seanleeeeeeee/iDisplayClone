//
//  IDAudioPlayer.h
//  声音投屏接收：用 AudioQueue 播放服务端推送的 PCM。
//  兼容 iOS 8.0+（AudioQueue 为 iOS 2.0 起的系统 API）。
//

#import <Foundation/Foundation.h>

@interface IDAudioPlayer : NSObject

/// 用协商后的采样率/声道启动播放器；成功返回 YES
- (BOOL)startWithSampleRate:(int)rate channels:(int)channels;

/// 推送一段 PCM 数据（16bit 小端交错），内部缓冲后由音频线程播放
- (void)pushPCM:(NSData *)pcm;

/// 停止并释放音频队列
- (void)stop;

@property (nonatomic, readonly) BOOL running;

@end
