//
//  AppDelegate.m
//

#import "AppDelegate.h"
#import "IDDevicesViewController.h"

@implementation AppDelegate

- (BOOL)application:(UIApplication *)application didFinishLaunchingWithOptions:(NSDictionary *)launchOptions {
    self.window = [[UIWindow alloc] initWithFrame:[[UIScreen mainScreen] bounds]];

    IDDevicesViewController *devices = [[IDDevicesViewController alloc] initWithStyle:UITableViewStylePlain];
    UINavigationController *nav = [[UINavigationController alloc] initWithRootViewController:devices];
    nav.navigationBar.barStyle = UIBarStyleBlack;
    nav.navigationBar.translucent = YES;

    // iOS 8+ 支持；老系统忽略该调用
    if ([nav respondsToSelector:@selector(setViewControllers:)]) { /* 已设置 */ }

    self.window.rootViewController = nav;
    [self.window makeKeyAndVisible];

    // 允许后台保持连接（投屏时切到后台不轻易断开）
    if ([[UIApplication sharedApplication] respondsToSelector:@selector(beginBackgroundTaskWithExpirationHandler:)]) {
        UIApplication *app = [UIApplication sharedApplication];
        [app beginBackgroundTaskWithExpirationHandler:nil];
    }
    return YES;
}

@end
