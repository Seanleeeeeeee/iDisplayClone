//
//  IDVideoView.m
//

#import "IDVideoView.h"
#import <QuartzCore/QuartzCore.h>
#import <ImageIO/ImageIO.h>
#import <CoreVideo/CoreVideo.h>
#import <CoreImage/CoreImage.h>

@interface IDVideoView () {
    CALayer *_videoLayer;
    CVPixelBufferRef _lastBuffer;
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
    // 用 CIContext 从 CVPixelBuffer 生成 CGImage（iOS 8 兼容路径）
    CIImage *ciImage = [CIImage imageWithCVPixelBuffer:pixelBuffer];
    if (!ciImage) return;

    CIContext *ctx = [CIContext contextWithOptions:nil];
    CGImageRef cgImage = [ctx createCGImage:ciImage
                                   fromRect:CGRectMake(0, 0,
                                           CVPixelBufferGetWidth(pixelBuffer),
                                           CVPixelBufferGetHeight(pixelBuffer))];
    if (!cgImage) return;

    UIImage *image = [UIImage imageWithCGImage:cgImage];
    CGImageRelease(cgImage);
    [self performSelectorOnMainThread:@selector(setImageOnLayer:)
                           withObject:image waitUntilDone:NO];
}

- (void)displayJPEG:(NSData *)jpegData {
    if (!jpegData) return;
    UIImage *image = [UIImage imageWithData:jpegData];
    if (!image) return;
    [self performSelectorOnMainThread:@selector(setImageOnLayer:)
                           withObject:image waitUntilDone:NO];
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
