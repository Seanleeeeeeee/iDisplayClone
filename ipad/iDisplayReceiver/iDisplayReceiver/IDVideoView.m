//
//  IDVideoView.m
//

#import "IDVideoView.h"
#import <QuartzCore/QuartzCore.h>
#import <ImageIO/ImageIO.h>
#import <CoreVideo/CoreVideo.h>
#import <CoreImage/CoreImage.h>
#import <libkern/OSAtomic.h>

@interface IDVideoView () {
    CALayer *_videoLayer;
    CVPixelBufferRef _lastBuffer;
    volatile int64_t _frameSeq;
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
        _lastBuffer = NULL;
    }
    return self;
}

- (void)layoutSubviews {
    [super layoutSubviews];
    _videoLayer.frame = self.bounds;
}

- (void)displayPixelBuffer:(CVPixelBufferRef)pixelBuffer {
    if (!pixelBuffer) return;
    // 复用 CIContext（每帧新建代价极高，易造成解码回调积压、画面几秒后停住）
    static CIContext *sharedCtx = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{ sharedCtx = [CIContext contextWithOptions:nil]; });
    CIImage *ciImage = [CIImage imageWithCVPixelBuffer:pixelBuffer];
    if (!ciImage) return;

    CGImageRef cgImage = [sharedCtx createCGImage:ciImage
                                         fromRect:CGRectMake(0, 0,
                                                 CVPixelBufferGetWidth(pixelBuffer),
                                                 CVPixelBufferGetHeight(pixelBuffer))];
    if (!cgImage) return;

    UIImage *image = [UIImage imageWithCGImage:cgImage];
    CGImageRelease(cgImage);
    [self renderLatestImage:image];
}

- (void)displayJPEG:(NSData *)jpegData {
    if (!jpegData) return;
    UIImage *image = [UIImage imageWithData:jpegData];
    if (!image) return;
    [self renderLatestImage:image];
}

/// 只渲染最新帧，丢弃主线程队列中过期帧，避免高帧率下积压导致画面停滞
- (void)renderLatestImage:(UIImage *)image {
    int64_t seq = OSAtomicIncrement64(&_frameSeq);
    dispatch_async(dispatch_get_main_queue(), ^{
        if (OSAtomicAdd64(0, &_frameSeq) != seq) return;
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

- (void)dealloc {
    if (_lastBuffer) CVPixelBufferRelease(_lastBuffer);
}

@end
