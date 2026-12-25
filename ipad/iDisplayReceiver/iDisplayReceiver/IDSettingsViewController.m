//
//  IDSettingsViewController.m
//

#import "IDSettingsViewController.h"
#import "IDSettings.h"

@implementation IDSettingsViewController

- (instancetype)init {
    self = [super initWithStyle:UITableViewStyleGrouped];
    if (self) {
        self.title = @"画质与帧率";
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.tableView.backgroundColor = [UIColor colorWithWhite:0.12 alpha:1.0];
    self.tableView.separatorColor = [UIColor colorWithWhite:0.24 alpha:1.0];
}

#pragma mark - TableView

- (NSInteger)numberOfSectionsInTableView:(UITableView *)tableView {
    return 2;
}

- (NSString *)tableView:(UITableView *)tableView titleForHeaderInSection:(NSInteger)section {
    return section == 0 ? @"画质档位" : @"帧率";
}

- (NSString *)tableView:(UITableView *)tableView titleForFooterInSection:(NSInteger)section {
    if (section == 0)
        return @"按接收端硬件能力与网络自动匹配清晰度，不会因自适应把文字糊掉。";
    return @"选择与 Windows 发射端一致；投屏中修改会即时生效并同步到电脑端。";
}

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    return 6;
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    static NSString *cellId = @"IDQualityOptionCell";
    UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:cellId];
    if (!cell) {
        cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleDefault reuseIdentifier:cellId];
        cell.backgroundColor = [UIColor colorWithWhite:0.16 alpha:1.0];
        cell.textLabel.textColor = [UIColor whiteColor];
        cell.textLabel.font = [UIFont systemFontOfSize:14];
        cell.tintColor = [UIColor colorWithRed:0.04 green:0.52 blue:1.0 alpha:1.0];
    }
    IDSettings *s = [IDSettings shared];
    if (indexPath.section == 0) {
        cell.textLabel.text = [IDSettings qualityTitles][indexPath.row];
        cell.accessoryType = (s.quality == indexPath.row)
            ? UITableViewCellAccessoryCheckmark : UITableViewCellAccessoryNone;
    } else {
        cell.textLabel.text = [IDSettings fpsTitles][indexPath.row];
        NSInteger val = [[IDSettings fpsValues][indexPath.row] integerValue];
        cell.accessoryType = (s.fps == val)
            ? UITableViewCellAccessoryCheckmark : UITableViewCellAccessoryNone;
    }
    return cell;
}

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:NO];
    IDSettings *s = [IDSettings shared];
    if (indexPath.section == 0) {
        s.quality = indexPath.row;
    } else {
        s.fps = [[IDSettings fpsValues][indexPath.row] integerValue];
    }
    [s save];
    if ([self.delegate respondsToSelector:@selector(settingsViewController:didChangeQuality:fps:)])
        [self.delegate settingsViewController:self didChangeQuality:s.quality fps:s.fps];
    [self.navigationController popViewControllerAnimated:YES];
}

@end
