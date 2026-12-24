//
//  IDViewerViewController.h
//  全屏投屏查看器
//

#import <UIKit/UIKit.h>
#import "IDDiscovery.h"

@interface IDViewerViewController : UIViewController

- (instancetype)initWithHost:(IDHost *)host;
/// USB 直连：传入 usbmux 已建立的 socket，跳过 IP 连接
- (instancetype)initWithHost:(IDHost *)host usbSocket:(int)fd;

@end
