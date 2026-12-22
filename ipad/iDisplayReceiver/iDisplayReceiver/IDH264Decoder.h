//
//  IDH264Decoder.h
//  VideoToolbox H.264 硬解码，兼容 iOS 8.0+（iPadOS 8.4.1）
//

#import <Foundation/Foundation.h>
#import <CoreVideo/CoreVideo.h>

@protocol IDH264DecoderDelegate <NSObject>
/// 解码出一帧像素缓冲（CVImageBufferRef / CVPixelBufferRef）
- (void)decoder:(id)decoder didOutputPixelBuffer:(CVPixelBufferRef)pixelBuffer;
@end

@interface IDH264Decoder : NSObject

@property (nonatomic, weak) id<IDH264DecoderDelegate> delegate;

/// 送入一帧 Annex-B H.264（含 SPS/PPS）。keyframe 应携带 SPS/PPS。
- (BOOL)decodeFrame:(NSData *)data keyframe:(BOOL)keyframe;
- (void)reset;
- (void)invalidate;

/// 当前设备是否支持 VideoToolbox 硬解（iOS 8+ 且非模拟器）
+ (BOOL)isAvailable;

@end
