//
//  IDDevicesViewController.m
//

#import "IDDevicesViewController.h"
#import "IDViewerViewController.h"
#import "IDProtocol.h"

@interface IDDevicesViewController () {
    IDDiscovery *_discovery;
    NSMutableArray *_hosts;
    UIAlertView *_manualAlert; // iOS 8 兼容的弹窗
}
@end

@implementation IDDevicesViewController

- (instancetype)initWithStyle:(UITableViewStyle)style {
    self = [super initWithStyle:style];
    if (self) {
        _discovery = [[IDDiscovery alloc] init];
        _hosts = [NSMutableArray array];
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"iDisplayClone";
    self.tableView.backgroundColor = [UIColor colorWithWhite:0.11 alpha:1.0];
    self.tableView.separatorColor = [UIColor colorWithWhite:0.2 alpha:1.0];

    // iOS 8 兼容的导航栏按钮（新系统也支持）
    self.navigationItem.rightBarButtonItem =
        [[UIBarButtonItem alloc] initWithTitle:@"手动连接"
                                         style:UIBarButtonItemStylePlain
                                        target:self
                                        action:@selector(manualConnect:)];

    UILabel *header = [[UILabel alloc] initWithFrame:CGRectMake(0, 0, self.view.frame.size.width, 44)];
    header.text = @"  正在搜索局域网内的电脑…";
    header.textColor = [UIColor lightGrayColor];
    header.font = [UIFont systemFontOfSize:13];
    self.tableView.tableHeaderView = header;

    _discovery.delegate = self;
    [_discovery start];
}

- (void)dealloc { [_discovery stop]; }

#pragma mark - 发现回调

- (void)discoveryDidFindHost:(IDHost *)host {
    for (IDHost *h in _hosts) {
        if ([h.ip isEqualToString:host.ip]) return;
    }
    [_hosts addObject:host];
    [self.tableView reloadData];
}

- (void)discoveryDidFail:(NSString *)message {
    [self showAlert:@"发现失败" message:message];
}

#pragma mark - TableView

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    return _hosts.count;
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    static NSString *cellId = @"HostCell";
    UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:cellId];
    if (!cell) {
        cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleSubtitle reuseIdentifier:cellId];
        cell.textLabel.textColor = [UIColor whiteColor];
        cell.detailTextLabel.textColor = [UIColor lightGrayColor];
        cell.backgroundColor = [UIColor colorWithWhite:0.15 alpha:1.0];
    }
    IDHost *host = _hosts[indexPath.row];
    cell.textLabel.text = host.name;
    cell.detailTextLabel.text = [NSString stringWithFormat:@"%@:%d   %@", host.ip, host.tcpPort, host.hostDesc];
    return cell;
}

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:YES];
    IDHost *host = _hosts[indexPath.row];
    [self openViewerWithHost:host];
}

#pragma mark - 手动连接（有线/广播隔离时用）

- (void)manualConnect:(id)sender {
    if ([UIAlertController class]) {
        // iOS 8+ 推荐写法
        UIAlertController *ac = [UIAlertController alertControllerWithTitle:@"手动连接"
                                                                    message:@"输入电脑的 IP 地址与端口"
                                                             preferredStyle:UIAlertControllerStyleAlert];
        [ac addTextFieldWithConfigurationHandler:^(UITextField *tf) {
            tf.placeholder = @"例如 192.168.1.10";
            tf.keyboardType = UIKeyboardTypeDecimalPad;
        }];
        [ac addTextFieldWithConfigurationHandler:^(UITextField *tf) {
            tf.placeholder = @"端口（默认 8900）";
            tf.text = @"8900";
            tf.keyboardType = UIKeyboardTypeNumberPad;
        }];
        [ac addAction:[UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:nil]];
        [ac addAction:[UIAlertAction actionWithTitle:@"连接" style:UIAlertActionStyleDefault handler:^(UIAlertAction *a) {
            NSString *ip = ac.textFields[0].text;
            int port = ac.textFields[1].text.intValue ?: ID_TCP_PORT;
            [_discovery addManualHostWithIP:ip port:port name:@"手动主机"];
        }]];
        [self presentViewController:ac animated:YES completion:nil];
    } else {
        // iOS 7 及更早的兜底（本项目最低 iOS 8，保留仅为健壮性）
        _manualAlert = [[UIAlertView alloc] initWithTitle:@"手动连接" message:@"请输入 IP:端口"
                                                  delegate:self cancelButtonTitle:@"取消" otherButtonTitles:@"连接", nil];
        _manualAlert.alertViewStyle = UIAlertViewStylePlainTextInput;
        [_manualAlert show];
    }
}

- (void)alertView:(UIAlertView *)alertView clickedButtonAtIndex:(NSInteger)buttonIndex {
    if (buttonIndex == 1) {
        NSString *text = [alertView textFieldAtIndex:0].text;
        NSArray *parts = [text componentsSeparatedByString:@":"];
        NSString *ip = parts[0];
        int port = parts.count > 1 ? [parts[1] intValue] : ID_TCP_PORT;
        [_discovery addManualHostWithIP:ip port:port name:@"手动主机"];
    }
}

- (void)openViewerWithHost:(IDHost *)host {
    IDViewerViewController *viewer = [[IDViewerViewController alloc] initWithHost:host];
    [self.navigationController pushViewController:viewer animated:YES];
}

- (void)showAlert:(NSString *)title message:(NSString *)message {
    if ([UIAlertController class]) {
        UIAlertController *ac = [UIAlertController alertControllerWithTitle:title message:message
                                                             preferredStyle:UIAlertControllerStyleAlert];
        [ac addAction:[UIAlertAction actionWithTitle:@"好" style:UIAlertActionStyleDefault handler:nil]];
        [self presentViewController:ac animated:YES completion:nil];
    }
}

@end
