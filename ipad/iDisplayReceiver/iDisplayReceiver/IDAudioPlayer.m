//
//  IDAudioPlayer.m
//  AudioQueue 播放 16bit PCM。设计要点：
//   1) 环形缓冲 Accumulate 网络分片，按固定 buffer 大小喂给 AudioQueue；
//   2) 缓冲不足补静音，避免卡顿；缓冲积压超过上限则丢弃最旧数据，控制延迟；
//   3) 所有可变状态用 NSLock 保护（网络线程写、音频线程读）。
//

#import "IDAudioPlayer.h"
#import <AudioToolbox/AudioToolbox.h>
#import <AVFoundation/AVAudioSession.h>
#import <string.h>

#define ID_AQ_BUFFER_BYTES 4096      // 每个播放缓冲大小（约 128ms @16k/16bit）
#define ID_AQ_BUFFER_COUNT 3
#define ID_AQ_MAX_QUEUE_BYTES 32768  // 积压上限（约 1 秒），超出丢弃最旧数据

@interface IDAudioPlayer () {
    AudioQueueRef _queue;
    AudioQueueBufferRef _buffers[ID_AQ_BUFFER_COUNT];
    BOOL _running;
    int _rate;
    int _channels;
    NSMutableData *_buf;
    NSLock *_lock;
}
/// 供 C 回调调用（放在类扩展内，避免暴露到头文件）
- (void)aqFillBuffer:(AudioQueueBufferRef)buffer queue:(AudioQueueRef)queue;
@end

/// AudioQueue 输出回调：从缓冲取数据填满 buffer 后重新入队
static void IDAQOutputCallback(void *inUserData, AudioQueueRef inAQ, AudioQueueBufferRef inBuffer) {
    IDAudioPlayer *player = (__bridge IDAudioPlayer *)inUserData;
    [player aqFillBuffer:inBuffer queue:inAQ];
}

@implementation IDAudioPlayer

- (instancetype)init {
    self = [super init];
    if (self) {
        _buf = [NSMutableData data];
        _lock = [[NSLock alloc] init];
        _rate = 16000;
        _channels = 1;
        _running = NO;
        _queue = NULL;
    }
    return self;
}

- (BOOL)running { return _running; }

- (BOOL)startWithSampleRate:(int)rate channels:(int)channels {
    if (_running) return YES;
    if (rate <= 0) rate = 16000;
    if (channels <= 0) channels = 1;
    _rate = rate;
    _channels = channels;

    // 激活播放音频会话（iOS 8+，静音键下仍可播放）
    AVAudioSession *session = [AVAudioSession sharedInstance];
    if ([session respondsToSelector:@selector(setCategory:withOptions:error:)]) {
        [session setCategory:AVAudioSessionCategoryPlayback
                 withOptions:AVAudioSessionCategoryOptionMixWithOthers
                       error:nil];
    } else {
        [session setCategory:AVAudioSessionCategoryPlayback error:nil];
    }
    [session setActive:YES error:nil];

    AudioStreamBasicDescription fmt;
    memset(&fmt, 0, sizeof(fmt));
    fmt.mSampleRate       = (Float64)rate;
    fmt.mFormatID         = kAudioFormatLinearPCM;
    fmt.mFormatFlags      = kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked;
    fmt.mFramesPerPacket  = 1;
    fmt.mChannelsPerFrame = (UInt32)channels;
    fmt.mBitsPerChannel   = 16;
    fmt.mBytesPerFrame    = (UInt32)channels * 2;
    fmt.mBytesPerPacket   = (UInt32)channels * 2;

    // run loop 传 NULL：由 AudioQueue 使用内部线程，不依赖调用方线程是否有 run loop
    OSStatus st = AudioQueueNewOutput(&fmt, IDAQOutputCallback,
                                      (__bridge void *)self,
                                      NULL, NULL, 0, &_queue);
    if (st != noErr || _queue == NULL) {
        _queue = NULL;
        return NO;
    }

    for (int i = 0; i < ID_AQ_BUFFER_COUNT; i++) {
        st = AudioQueueAllocateBuffer(_queue, ID_AQ_BUFFER_BYTES, &_buffers[i]);
        if (st != noErr) { [self stop]; return NO; }
        [self aqFillBuffer:_buffers[i] queue:_queue]; // 初始填静音并入队，启动队列
    }

    AudioQueueSetParameter(_queue, kAudioQueueParam_Volume, 1.0f);
    st = AudioQueueStart(_queue, NULL);
    if (st != noErr) { [self stop]; return NO; }

    _running = YES;
    return YES;
}

/// 从 _buf 取数据填满 buffer；数据不足补静音。音频线程调用。
- (void)aqFillBuffer:(AudioQueueBufferRef)buffer queue:(AudioQueueRef)queue {
    UInt32 want = buffer->mAudioDataBytesCapacity;
    UInt8 *dst = (UInt8 *)buffer->mAudioData;
    UInt32 filled = 0;

    [_lock lock];
    NSUInteger avail = _buf.length;
    NSUInteger take = avail < want ? avail : want;
    if (take > 0) {
        memcpy(dst, _buf.bytes, take);
        [_buf replaceBytesInRange:NSMakeRange(0, take) withBytes:NULL length:0];
        filled = (UInt32)take;
    }
    [_lock unlock];

    if (filled < want) memset(dst + filled, 0, want - filled); // 静音补齐
    buffer->mAudioDataByteSize = want;
    AudioQueueEnqueueBuffer(queue, buffer, 0, NULL);
}

/// 网络线程：追加 PCM 分片；积压超上限丢弃最旧数据控制延迟
- (void)pushPCM:(NSData *)pcm {
    if (!_running || pcm == nil || pcm.length == 0) return;
    [_lock lock];
    [_buf appendData:pcm];
    NSUInteger excess = _buf.length > ID_AQ_MAX_QUEUE_BYTES ? _buf.length - ID_AQ_MAX_QUEUE_BYTES : 0;
    if (excess > 0) [_buf replaceBytesInRange:NSMakeRange(0, excess) withBytes:NULL length:0];
    [_lock unlock];
}

- (void)stop {
    if (_queue != NULL) {
        AudioQueueStop(_queue, true);
        AudioQueueDispose(_queue, true);
        _queue = NULL;
    }
    _running = NO;
    [_lock lock];
    [_buf setLength:0];
    [_lock unlock];
}

- (void)dealloc {
    [self stop];
}
@end
