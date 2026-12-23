//
//  IDVideoView.m
//

#import "IDVideoView.h"
#import <QuartzCore/QuartzCore.h>
#import <CoreVideo/CoreVideo.h>
#import <libkern/OSAtomic.h>

@interface IDVideoView () {
    CALayer *_videoLayer;
    volatile int32_t _frameSeq; // 32 位原子量：兼容 32 位 armv7（iPad mini 1 / iOS 8.4.1）
}
@end

@implementation IDVideoView

- (instancetype)initWithFrame:(CGRect)frame {
    self = [super initWithFrame:frame];
    if (self) {
        self.backgroundColor = [UIColor blackColor];
        self.opaque = YES;
        _videoLayer = [CALayer layer];
        _videoLayer.frame = self.bounds;
        _videoLayer.contentsGravity = kCAGravityResizeAspect; // 保持比例，避免拉伸
        _videoLayer.backgroundColor = [UIColor blackColor].CGColor;
        [self.layer addSublayer:_videoLayer];
        _frameSeq = 0;
    }
    return self;
}

- (void)layoutSubviews {
    [super layoutSubviews];
    _videoLayer.frame = self.bounds;
}

/// 直接从 BGRA CVPixelBuffer 拷贝生成 CGImage：
/// 不依赖 CIContext / EAGL 上下文，可在 VideoToolbox 解码回调线程安全运行（iOS 8+ 兼容）。
- (UIImage *)imageFromPixelBuffer:(CVPixelBufferRef)pixelBuffer {
    if (!pixelBuffer) return nil;
    CVPixelBufferLockBaseAddress(pixelBuffer, kCVPixelBufferLock_ReadOnly);
    void *base = CVPixelBufferGetBaseAddress(pixelBuffer);
    size_t width = CVPixelBufferGetWidth(pixelBuffer);
    size_t height = CVPixelBufferGetHeight(pixelBuffer);
    size_t bytesPerRow = CVPixelBufferGetBytesPerRow(pixelBuffer);
    OSType format = CVPixelBufferGetPixelFormatType(pixelBuffer);

    CGColorSpaceRef colorSpace = CGColorSpaceCreateDeviceRGB();
    CGBitmapInfo bitmapInfo = kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst;
    if (format != kCVPixelFormatType_32BGRA) {
        // 非 BGRA 像素格式：退化为 32BGRA 行缓冲，防止颜色错乱
        bitmapInfo = kCGBitmapByteOrder32Little | kCGImageAlphaNoneSkipLast;
    }
    CGContextRef ctx = base
        ? CGBitmapContextCreate(base, width, height, 8, bytesPerRow, colorSpace, bitmapInfo)
        : NULL;
    CGImageRef cgImage = ctx ? CGBitmapContextCreateImage(ctx) : NULL;
    if (ctx) CGContextRelease(ctx);
    CGColorSpaceRelease(colorSpace);
    CVPixelBufferUnlockBaseAddress(pixelBuffer, kCVPixelBufferLock_ReadOnly);

    if (!cgImage) return nil;
    UIImage *image = [UIImage imageWithCGImage:cgImage];
    CGImageRelease(cgImage);
    return image;
}

- (void)displayPixelBuffer:(CVPixelBufferRef)pixelBuffer {
    if (!pixelBuffer) return;
    UIImage *image = [self imageFromPixelBuffer:pixelBuffer];
    if (image) [self renderLatestImage:image];
}

- (void)displayJPEG:(NSData *)jpegData {
    if (!jpegData) return;
    UIImage *image = [UIImage imageWithData:jpegData];
    if (!image) return;
    [self renderLatestImage:image];
}

/// 只渲染最新帧，丢弃主线程队列中过期帧，避免高帧率下积压导致画面停滞
- (void)renderLatestImage:(UIImage *)image {
    int32_t seq = OSAtomicIncrement32(&_frameSeq);
    dispatch_async(dispatch_get_main_queue(), ^{
        if (OSAtomicAdd32(0, &_frameSeq) != seq) return;
        [self setImageOnLayer:image];
    });
}

- (void)setImageOnLayer:(UIImage *)image {
    [CATransaction begin];
    [CATransaction setDisableActions:YES]; // 关闭隐式动画，降低延迟
    _videoLayer.contents = (__bridge id)image.CGImage;
    [CATransaction commit];
}

- (void)clear {
    [self performSelectorOnMainThread:@selector(clearOnMain) withObject:nil waitUntilDone:NO];
}
- (void)clearOnMain {
    [CATransaction begin];
    [CATransaction setDisableActions:YES];
    _videoLayer.contents = nil;
    [CATransaction commit];
}

@end
