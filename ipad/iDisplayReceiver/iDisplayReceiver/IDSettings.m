//
//  IDSettings.m
//

#import "IDSettings.h"

static NSString *const IDQualityKey = @"IDQualityPreset";
static NSString *const IDFpsKey = @"IDFpsValue";

@implementation IDSettings

+ (instancetype)shared {
    static IDSettings *shared = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        shared = [[IDSettings alloc] init];
    });
    return shared;
}

- (instancetype)init {
    self = [super init];
    if (self) {
        NSUserDefaults *ud = [NSUserDefaults standardUserDefaults];
        NSInteger q = [ud objectForKey:IDQualityKey] ? [ud integerForKey:IDQualityKey] : IDQualityPresetAuto;
        NSInteger f = [ud objectForKey:IDFpsKey] ? [ud integerForKey:IDFpsKey] : 30;
        _quality = (q >= 0 && q <= 5) ? q : IDQualityPresetAuto;
        _fps = [[[self class] fpsValues] containsObject:@(f)] ? f : 30;
    }
    return self;
}

+ (NSArray *)qualityTitles {
    return @[ @"自适应（根据网络环境）", @"流畅 (720p)", @"标准 (900p)",
              @"高清 (1080p)", @"超清 (1440p)", @"原画（跟随屏幕）" ];
}

+ (NSArray *)fpsTitles {
    return @[ @"30 fps (默认)", @"自适应", @"15 fps", @"20 fps", @"24 fps", @"60 fps" ];
}

+ (NSArray *)fpsValues {
    return @[ @30, @0, @15, @20, @24, @60 ];
}

- (void)save {
    NSUserDefaults *ud = [NSUserDefaults standardUserDefaults];
    [ud setInteger:_quality forKey:IDQualityKey];
    [ud setInteger:_fps forKey:IDFpsKey];
    [ud synchronize];
}

@end
