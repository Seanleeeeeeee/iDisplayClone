//
//  IDSettings.h
//  接收端画质档位与帧率设置（与 Windows 发射端 QualityCombo / FpsCombo 完全一致）
//

#import <Foundation/Foundation.h>

typedef NS_ENUM(NSInteger, IDQualityPreset) {
    IDQualityPresetAuto     = 0, // 自适应（根据网络环境）
    IDQualityPresetSmooth   = 1, // 流畅 720p
    IDQualityPresetStandard = 2, // 标准 900p
    IDQualityPresetHD       = 3, // 高清 1080p
    IDQualityPresetUltra    = 4, // 超清 1440p
    IDQualityPresetOriginal = 5  // 原画（跟随屏幕）
};

@interface IDSettings : NSObject

+ (instancetype)shared;

/// 0..5，对应 IDQualityPreset
@property (nonatomic, assign) NSInteger quality;
/// 0=自适应，或 15 / 20 / 24 / 30 / 60
@property (nonatomic, assign) NSInteger fps;

+ (NSArray *)qualityTitles;
+ (NSArray *)fpsTitles;
+ (NSArray *)fpsValues;
- (void)save;

@end
