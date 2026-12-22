//
//  IDDevicesViewController.m
//  设备列表：无线连接（局域网发现+手动IP） / 有线连接（USB 数据线，手动填电脑IP）
//

#import "IDDevicesViewController.h"
#import "IDViewerViewController.h"
#import "IDProtocol.h"

typedef NS_ENUM(NSInteger, IDConnMode) {
    IDConnModeWireless = 0,
    IDConnModeWired = 1
};

@interface IDDevicesViewController () {
    IDDiscovery *_discovery;
    NSMutableArray *_hosts;
    UIAlertView *_manualAlert;
    IDConnMode _connMode;
    UISegmentedControl *_modeSwitch;
    UILabel *_headerLabel;
}
@end

@implementation IDDevicesViewController

- (instancetype)initWithStyle:(UITableViewStyle)style {
    self = [super initWithStyle:style];
    if (self) {
        _discovery = [[IDDiscovery alloc] init];
        _hosts = [NSMutableArray array];
        _connMode = IDConnModeWireless;
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"iDisplayClone";
    self.tableView.backgroundColor = [UIColor colorWithWhite:0.11 alpha:1.0];
    self.tableView.separatorColor = [UIColor colorWithWhite:0.2 alpha:1.0];

    // 连接模式切换（无线 / 有线），iOS 8 兼容
    _modeSwitch = [[UISegmentedControl alloc] initWithItems:@[ @"无线连接", @"有线连接" ]];
    _modeSwitch.frame = CGRectMake(12, 10, self.view.frame.size.width - 24, 30);
    _modeSwitch.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    _modeSwitch.selectedSegmentIndex = 0;
    _modeSwitch.tintColor = [UIColor colorWithRed:0.10 green:0.55 blue:0.95 alpha:1.0];
    if ([_modeSwitch respondsToSelector:@selector(setSelectedSegmentIndex:)]) {
        NSDictionary *normal = @{ NSForegroundColorAttributeName: [UIColor lightGrayColor],
                                  NSFontAttributeName: [UIFont systemFontOfSize:13] };
        NSDictionary *sel = @{ NSForegroundColorAttributeName: [UIColor whiteColor],
                               NSFontAttributeName: [UIFont boldSystemFontOfSize:13] };
        [_modeSwitch setTitleTextAttributes:normal forState:UIControlStateNormal];
        [_modeSwitch setTitleTextAttributes:sel forState:UIControlStateSelected];
    }
    [_modeSwitch addTarget:self action:@selector(modeChanged:) forControlEvents:UIControlEventValueChanged];

    // 表头：模式切换 + 说明
    UIView *header = [[UIView alloc] initWithFrame:CGRectMake(0, 0, self.view.frame.size.width, 84)];
    header.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [header addSubview:_modeSwitch];
    _headerLabel = [[UILabel alloc] initWithFrame:CGRectMake(14, 46, self.view.frame.size.width - 28, 32)];
    _headerLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    _headerLabel.textColor = [UIColor lightGrayColor];
    _headerLabel.font = [UIFont systemFontOfSize:12];
    _headerLabel.numberOfLines = 2;
    [header addSubview:_headerLabel];
    self.tableView.tableHeaderView = header;

    self.navigationItem.rightBarButtonItem =
        [[UIBarButtonItem alloc] initWithTitle:@"手动连接"
                                         style:UIBarButtonItemStylePlain
                                        target:self
                                        action:@selector(manualConnect:)];

    [self updateHeaderText];
    _discovery.delegate = self;
    [_discovery start];
}

- (void)dealloc { [_discovery stop]; }

#pragma mark - 连接模式

- (void)modeChanged:(UISegmentedControl *)seg {
    _connMode = (IDConnMode)seg.selectedSegmentIndex;
    [_hosts removeAllObjects];
    [_discovery clearHosts];
    [self.tableView reloadData];
    [self updateHeaderText];
    self.navigationItem.rightBarButtonItem.title = (_connMode == IDConnModeWireless) ? @"手动连接" : @"输入 IP";
}

- (void)updateHeaderText {
    if (_connMode == IDConnModeWireless) {
        _headerLabel.text = @"无线连接：同一局域网自动发现电脑；也可点右上角「手动连接」输入电脑 IP。";
    } else {
        _headerLabel.text = @"有线连接：用 USB 数据线连接电脑并信任此电脑，再点右上角「输入 IP」填电脑 IP。";
    }
}

#pragma mark - 发现回调

- (void)discoveryDidFindHost:(IDHost *)host {
    // 按当前模式过滤：无线显示 lan/manual，有线显示 usb
    BOOL show = (_connMode == IDConnModeWireless)
        ? [host.source isEqualToString:@"lan"] || [host.source isEqualToString:@"manual"]
        : [host.source isEqualToString:@"usb"];
    if (!show) return;

    for (IDHost *h in _hosts) {
        if ([h.ip isEqualToString:host.ip]) return;
    }
    [_hosts addObject:host];
    [self.tableView reloadData];
}

- (void)discoveryDidFail:(NSString *)message {
    [self showAlert:@"提示" message:message];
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
        cell.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
    }
    IDHost *host = _hosts[indexPath.row];
    cell.textLabel.text = host.name;

    NSString *sourceTag = @"局域网";
    if ([host.source isEqualToString:@"usb"]) sourceTag = @"USB";
    else if ([host.source isEqualToString:@"manual"]) sourceTag = @"手动";
    cell.detailTextLabel.text = [NSString stringWithFormat:@"[%@] %@:%d   %@",
                                 sourceTag, host.ip, host.tcpPort, host.hostDesc ?: @""];
    return cell;
}

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:YES];
    IDHost *host = _hosts[indexPath.row];
    [self openViewerWithHost:host];
}

#pragma mark - 手动连接（无线：手动IP；有线：USB 输入电脑IP）

- (void)manualConnect:(id)sender {
    NSString *title = (_connMode == IDConnModeWireless) ? @"手动连接" : @"有线连接";
    NSString *msg = (_connMode == IDConnModeWireless)
        ? @"输入电脑的 IP 地址（同一局域网）"
        : @"USB 连接后，输入电脑的 IP 地址";

    if ([UIAlertController class]) {
        UIAlertController *ac = [UIAlertController alertControllerWithTitle:title
                                                                    message:msg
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
            [self addHostWithIP:ip port:port];
        }]];
        [self presentViewController:ac animated:YES completion:nil];
    } else {
        _manualAlert = [[UIAlertView alloc] initWithTitle:title message:@"请输入 IP:端口"
                                                  delegate:self cancelButtonTitle:@"取消" otherButtonTitles:@"连接", nil];
        _manualAlert.alertViewStyle = UIAlertViewStylePlainTextInput;
        [_manualAlert show];
    }
}

- (void)addHostWithIP:(NSString *)ip port:(int)port {
    NSString *name = (_connMode == IDConnModeWireless) ? @"手动主机" : @"有线主机";
    NSString *source = (_connMode == IDConnModeWireless) ? @"manual" : @"usb";
    [_discovery addManualHostWithIP:ip port:port name:name source:source];
}

- (void)alertView:(UIAlertView *)alertView clickedButtonAtIndex:(NSInteger)buttonIndex {
    if (buttonIndex == 1) {
        NSString *text = [alertView textFieldAtIndex:0].text;
        NSArray *parts = [text componentsSeparatedByString:@":"];
        NSString *ip = parts[0];
        int port = parts.count > 1 ? [parts[1] intValue] : ID_TCP_PORT;
        [self addHostWithIP:ip port:port];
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
