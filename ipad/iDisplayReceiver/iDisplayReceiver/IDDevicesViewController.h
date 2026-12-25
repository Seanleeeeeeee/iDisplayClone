//
//  IDDevicesViewController.h
//  发现到的 Windows 主机列表
//

#import <UIKit/UIKit.h>
#import "IDDiscovery.h"
#import "IDSettingsViewController.h"

@interface IDDevicesViewController : UITableViewController <IDDiscoveryDelegate, IDSettingsViewControllerDelegate>

@end
