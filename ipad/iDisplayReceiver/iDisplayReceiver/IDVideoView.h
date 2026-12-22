//
//  IDVideoView.h
//  承载视频帧的全屏渲染视图（兼容 iOS 8+）
//

#import <UIKit/UIKit.h>
#import <CoreVideo/CoreVideo.h>

@interface IDVideoView : UIView

/// 提交 CVPixelBuffer（H.264 硬解输出）
- (void)displayPixelBuffer:(CVPixelBufferRef)pixelBuffer;

/// 提交 JPEG 数据（MJPEG 软解）
- (void)displayJPEG:(NSData *)jpegData;

/// 清空画面
- (void)clear;

@end
