//
//  IDH264Decoder.m
//
//  VideoToolbox 硬解。关键兼容点：
//   - VTDecompressionSessionCreate / VTDecompressionSessionDecodeFrame 自 iOS 8 起可用；
//   - CMVideoFormatDescriptionCreateFromH264ParameterSets 需要 AVCC 格式（长度前缀）的 SPS/PPS，
//     因此需在 Annex-B 与 AVCC 之间转换；
//   - 回调中务必 CVBufferRetain/Release 管理像素缓冲生命周期。
//

#import "IDH264Decoder.h"
#import "IDProtocol.h"
#import <VideoToolbox/VideoToolbox.h>
#import <CoreMedia/CoreMedia.h>

@interface IDH264Decoder () {
    VTDecompressionSessionRef _session;
    CMVideoFormatDescriptionRef _formatDesc;
    BOOL _hasSPSPPS;
    NSData *_lastSPS;
    NSData *_lastPPS;
    NSLock *_lock;
}
@end

/// VideoToolbox 解码回调
static void IDDecodeCallback(void *decompressionOutputRefCon,
                             void *sourceFrameRefCon,
                             OSStatus status,
                             VTDecodeInfoFlags infoFlags,
                             CVImageBufferRef imageBuffer,
                             CMTime presentationTimeStamp,
                             CMTime presentationDuration) {
    @autoreleasepool {
        if (status != noErr || !imageBuffer) return;
        IDH264Decoder *self = (__bridge IDH264Decoder *)decompressionOutputRefCon;
        if ([self.delegate respondsToSelector:@selector(decoder:didOutputPixelBuffer:)]) {
            // 在回调线程直接渲染，delegate 内部负责切主线程更新 layer
            [self.delegate decoder:self didOutputPixelBuffer:imageBuffer];
        }
    }
}

@implementation IDH264Decoder

+ (BOOL)isAvailable {
    // VideoToolbox 自 iOS 8 提供；模拟器上通常不可用
    BOOL simulator = NO;
#if TARGET_IPHONE_SIMULATOR
    simulator = YES;
#endif
    return !simulator;
}

- (instancetype)init {
    self = [super init];
    if (self) {
        _session = NULL;
        _formatDesc = NULL;
        _hasSPSPPS = NO;
        _lock = [[NSLock alloc] init];
    }
    return self;
}

#pragma mark - Annex-B <-> AVCC 转换

/// 将 4 字节起始码 00 00 00 01 / 3 字节 00 00 01 替换为 4 字节大端长度前缀。
/// 返回 NSMutableData，元素为 [len:4][nal...] 序列；NAL 数组通过 outNals 返回范围。
static NSArray *IDParseAnnexB(NSData *data) {
    const uint8_t *bytes = data.bytes;
    NSUInteger len = data.length;
    NSMutableArray *nals = [NSMutableArray array];

    NSUInteger i = 0;
    // 跳过起始零字节
    while (i < len && bytes[i] == 0) i++;

    NSUInteger nalStart = 0;
    BOOL foundStartCode = NO;
    NSMutableData *cur = nil;

    for (NSUInteger p = i; p < len; ) {
        NSUInteger scLen = 0;
        if (p + 3 < len && bytes[p] == 0 && bytes[p+1] == 0 && bytes[p+2] == 0 && bytes[p+3] == 1) scLen = 4;
        else if (p + 2 < len && bytes[p] == 0 && bytes[p+1] == 0 && bytes[p+2] == 1) scLen = 3;

        if (scLen > 0) {
            if (foundStartCode && cur) {
                [nals addObject:[NSData dataWithData:cur]];
            }
            cur = [NSMutableData data];
            foundStartCode = YES;
            p += scLen;
            nalStart = p;
        } else {
            if (foundStartCode) [cur appendBytes:&bytes[p] length:1];
            p++;
        }
    }
    if (foundStartCode && cur && cur.length > 0) [nals addObject:[NSData dataWithData:cur]];
    return nals;
}

/// 把 NAL 数组打包成 AVCC（每个 NAL 前 4 字节大端长度）
static NSData *IDPackAVCC(NSArray *nals) {
    NSMutableData *out = [NSMutableData data];
    for (NSData *nal in nals) {
        uint32_t n = (uint32_t)nal.length;
        uint8_t lenBytes[4] = {
            (uint8_t)(n >> 24), (uint8_t)(n >> 16), (uint8_t)(n >> 8), (uint8_t)n
        };
        [out appendBytes:lenBytes length:4];
        [out appendData:nal];
    }
    return out;
}

#pragma mark - 解码

- (BOOL)decodeFrame:(NSData *)data keyframe:(BOOL)keyframe {
    if (!data || data.length == 0) return NO;
    [_lock lock];

    NSArray *nals = IDParseAnnexB(data);
    if (nals.count == 0) { [_lock unlock]; return NO; }

    // 提取 SPS(7) / PPS(8) 建立/更新格式描述
    NSMutableArray *sps = [NSMutableArray array], *pps = [NSMutableArray array];
    NSMutableArray *frameNals = [NSMutableArray array];
    for (NSData *nal in nals) {
        if (nal.length < 1) continue;
        uint8_t type = ((const uint8_t *)nal.bytes)[0] & 0x1F;
        if (type == 7) [sps addObject:nal];
        else if (type == 8) [pps addObject:nal];
        else [frameNals addObject:nal];
    }

    if (sps.count > 0 && pps.count > 0) {
        [self buildFormatDescriptionWithSPS:sps[0] PPS:pps[0]];
    }

    if (!_formatDesc) {
        [_lock unlock];
        return NO; // 尚未收到参数集，丢弃该帧
    }

    if (!_session) {
        [self createSession];
        if (!_session) { [_lock unlock]; return NO; }
    }

    NSData *avcc = IDPackAVCC(frameNals);
    if (avcc.length == 0) { [_lock unlock]; return NO; }

    CMBlockBufferRef blockBuf = NULL;
    OSStatus st = CMBlockBufferCreateWithMemoryBlock(
        kCFAllocatorDefault,
        (void *)avcc.bytes, avcc.length,
        kCFAllocatorNull,      // data 由 NSData 持有，不 release
        NULL, 0, avcc.length,
        kCMBlockBufferAssureMemoryNowFlag,
        &blockBuf);
    if (st != noErr) { [_lock unlock]; return NO; }

    CMSampleBufferRef sampleBuf = NULL;
    // 一帧 H.264 访问单元作为单个 CMSampleBuffer 样本送入解码器；
    // numSamples 必须与 numSampleSizeEntries / sampleSizeArray 匹配，
    // 否则 iOS 8 上会构造出非法 sample buffer 导致 VideoToolbox 崩溃。
    size_t sampleSize = avcc.length;
    st = CMSampleBufferCreate(kCFAllocatorDefault,
                              blockBuf, true, NULL, NULL,
                              _formatDesc, 1, 0, NULL, 1, &sampleSize,
                              &sampleBuf);
    CFRelease(blockBuf);
    if (st != noErr) { [_lock unlock]; return NO; }

    VTDecodeFrameFlags flags = 0;
    VTDecodeInfoFlags infoFlags = 0;
    st = VTDecompressionSessionDecodeFrame(_session, sampleBuf, flags, NULL, &infoFlags);
    CFRelease(sampleBuf);
    if (st != noErr) {
        // 解码会话异常（例如发送端重建编码器后参考帧断裂）：重置会话，下一帧用新 SPS/PPS 自愈
        if (_session) { VTDecompressionSessionInvalidate(_session); CFRelease(_session); _session = NULL; }
        [_lock unlock];
        return NO;
    }
    [_lock unlock];
    return YES;
}

- (void)buildFormatDescriptionWithSPS:(NSData *)sps PPS:(NSData *)pps {
    CMVideoFormatDescriptionRef newDesc = NULL;
    const uint8_t *spsBytes = sps.bytes;
    const uint8_t *ppsBytes = pps.bytes;
    size_t spsLen = sps.length, ppsLen = pps.length;
    const uint8_t *params[] = { spsBytes, ppsBytes };
    size_t sizes[] = { spsLen, ppsLen };
    OSStatus st = CMVideoFormatDescriptionCreateFromH264ParameterSets(
        kCFAllocatorDefault, 2, params, sizes, 4, &newDesc);
    if (st != noErr) {
        // 部分老设备参数集带起始码，尝试剥离后再建
        NSData *sps2 = [self stripStartCode:sps];
        NSData *pps2 = [self stripStartCode:pps];
        const uint8_t *p2[] = { sps2.bytes, pps2.bytes };
        size_t s2[] = { sps2.length, pps2.length };
        st = CMVideoFormatDescriptionCreateFromH264ParameterSets(kCFAllocatorDefault, 2, p2, s2, 4, &newDesc);
        if (st == noErr) { sps = sps2; pps = pps2; }
    }
    if (st != noErr) return;

    // 参数集相同则保持现有 session（每次 IDR 都重建 session 会导致画面停住）
    if (_formatDesc && [_lastSPS isEqualToData:sps] && [_lastPPS isEqualToData:pps]) {
        CFRelease(newDesc);
        return;
    }
    // 分辨率/码率/编码器重建导致参数集变化：必须同步重建 VTDecompressionSession，
    // 否则旧 session 仍按旧 formatDesc 解码，接收端画面不再更新。
    if (_session) { VTDecompressionSessionInvalidate(_session); CFRelease(_session); _session = NULL; }
    if (_formatDesc) { CFRelease(_formatDesc); _formatDesc = NULL; }
    _formatDesc = newDesc;
    _lastSPS = sps;
    _lastPPS = pps;
    _hasSPSPPS = YES;
}

- (NSData *)stripStartCode:(NSData *)data {
    const uint8_t *b = data.bytes;
    NSUInteger i = 0;
    while (i + 3 < data.length && b[i] == 0 && b[i+1] == 0 && b[i+2] == 0 && b[i+3] == 1) i += 4;
    if (i == 0 && i + 2 < data.length && b[i] == 0 && b[i+1] == 0 && b[i+2] == 1) i += 3;
    return [data subdataWithRange:NSMakeRange(i, data.length - i)];
}

- (void)createSession {
    if (_session) { VTDecompressionSessionInvalidate(_session); CFRelease(_session); _session = NULL; }

    NSDictionary *attrs = @{
        (__bridge id)kCVPixelBufferPixelFormatTypeKey : @(kCVPixelFormatType_32BGRA),
        (__bridge id)kCVPixelBufferIOSurfacePropertiesKey : @{}
    };

    VTDecompressionOutputCallbackRecord cb;
    cb.decompressionOutputCallback = IDDecodeCallback;
    cb.decompressionOutputRefCon = (__bridge void *)self;

    OSStatus st = VTDecompressionSessionCreate(kCFAllocatorDefault,
                                               _formatDesc, NULL,
                                               (__bridge CFDictionaryRef)attrs,
                                               &cb, &_session);
    if (st != noErr) _session = NULL;
}

- (void)reset {
    [_lock lock];
    if (_session) { VTDecompressionSessionInvalidate(_session); CFRelease(_session); _session = NULL; }
    if (_formatDesc) { CFRelease(_formatDesc); _formatDesc = NULL; }
    _hasSPSPPS = NO;
    _lastSPS = nil;
    _lastPPS = nil;
    [_lock unlock];
}

- (void)invalidate { [self reset]; }

- (void)dealloc {
    [self reset];
}

@end
