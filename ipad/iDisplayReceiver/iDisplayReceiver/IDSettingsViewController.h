//
//  IDSettingsViewController.h
//  接收端画质档位与帧率设置页
//

#import <UIKit/UIKit.h>

@class IDSettingsViewController;

@protocol IDSettingsViewControllerDelegate <NSObject>
- (void)settingsViewController:(IDSettingsViewController *)vc
              didChangeQuality:(NSInteger)quality
                           fps:(NSInteger)fps;
@end

@interface IDSettingsViewController : UITableViewController

@property (nonatomic, weak) id<IDSettingsViewControllerDelegate> delegate;

@end
