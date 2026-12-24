//
//  IDDevicesViewController.m
//  设备主界面：无线（同网自动发现 / 跨网手动 IP） / 有线（USB 数据线自动识别，无需输入 IP）
//

#import "IDDevicesViewController.h"
#import "IDViewerViewController.h"
#import "IDProtocol.h"
#import "IDUsbListener.h"
#import <QuartzCore/QuartzCore.h>
#import <unistd.h>

typedef NS_ENUM(NSInteger, IDConnMode) {
    IDConnModeWireless = 0,
    IDConnModeWired = 1
};

@interface IDDevicesViewController () <IDUsbListenerDelegate> {
    IDDiscovery *_discovery;
    IDUsbListener *_usbListener;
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
        _usbListener = [[IDUsbListener alloc] init];
        _usbListener.delegate = self;
        _hosts = [NSMutableArray array];
        _connMode = IDConnModeWireless;
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.title = @"iDisplayClone";
    self.tableView.backgroundColor = [UIColor colorWithWhite:0.12 alpha:1.0];
    self.tableView.separatorStyle = UITableViewCellSeparatorStyleNone;
    self.tableView.rowHeight = 76;

    // 表头：软件描述 + 连接模式切换 + 说明（与 Windows 端风格一致）
    UIView *header = [[UIView alloc] initWithFrame:CGRectMake(0, 0, self.view.frame.size.width, 118)];
    header.autoresizingMask = UIViewAutoresizingFlexibleWidth;

    UILabel *title = [[UILabel alloc] initWithFrame:CGRectMake(16, 8, self.view.frame.size.width - 32, 26)];
    title.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    title.text = @"iDisplayClone";
    title.textColor = [UIColor whiteColor];
    title.font = [UIFont boldSystemFontOfSize:21];
    [header addSubview:title];

    UILabel *subtitle = [[UILabel alloc] initWithFrame:CGRectMake(16, 34, self.view.frame.size.width - 32, 18)];
    subtitle.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    subtitle.text = @"把 Windows 屏幕投到 iPhone/iPad";
    subtitle.textColor = [UIColor colorWithWhite:0.62 alpha:1.0];
    subtitle.font = [UIFont systemFontOfSize:12];
    [header addSubview:subtitle];

    _modeSwitch = [[UISegmentedControl alloc] initWithItems:@[ @"无线连接", @"有线连接" ]];
    _modeSwitch.frame = CGRectMake(14, 60, self.view.frame.size.width - 28, 30);
    _modeSwitch.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    _modeSwitch.selectedSegmentIndex = 0;
    _modeSwitch.tintColor = [UIColor colorWithRed:0.04 green:0.52 blue:1.0 alpha:1.0];
    [_modeSwitch setTitleTextAttributes:@{ NSForegroundColorAttributeName: [UIColor lightGrayColor],
                                           NSFontAttributeName: [UIFont systemFontOfSize:13] }
                               forState:UIControlStateNormal];
    [_modeSwitch setTitleTextAttributes:@{ NSForegroundColorAttributeName: [UIColor whiteColor],
                                           NSFontAttributeName: [UIFont boldSystemFontOfSize:13] }
                               forState:UIControlStateSelected];
    [_modeSwitch addTarget:self action:@selector(modeChanged:) forControlEvents:UIControlEventValueChanged];
    [header addSubview:_modeSwitch];

    _headerLabel = [[UILabel alloc] initWithFrame:CGRectMake(16, 94, self.view.frame.size.width - 32, 22)];
    _headerLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    _headerLabel.textColor = [UIColor colorWithWhite:0.62 alpha:1.0];
    _headerLabel.font = [UIFont systemFontOfSize:11];
    _headerLabel.numberOfLines = 2;
    [header addSubview:_headerLabel];
    self.tableView.tableHeaderView = header;

    self.navigationItem.rightBarButtonItem =
        [[UIBarButtonItem alloc] initWithTitle:@"输入 IP"
                                         style:UIBarButtonItemStylePlain
                                        target:self
                                        action:@selector(manualConnect:)];

    [self updateHeaderText];
    _discovery.delegate = self;
    _discovery.broadcastMode = @"wireless";
    [_discovery start];
    // USB 直连监听：Windows 通过 Apple usbmux 转发到本地 8901 端口，
    // 插上数据线并信任后即可自动投屏，不依赖 USB 网络共享或 IP。
    [_usbListener startOnPort:8901];
}

- (void)dealloc {
    [_discovery stop];
    [_usbListener stop];
}

#pragma mark - 连接模式

- (void)modeChanged:(UISegmentedControl *)seg {
    _connMode = (IDConnMode)seg.selectedSegmentIndex;
    _discovery.broadcastMode = (_connMode == IDConnModeWireless) ? @"wireless" : @"wired";
    [_discovery sendPeerBeacon];
    [_hosts removeAllObjects];
    [_discovery clearHosts];
    [self.tableView reloadData];
    [self updateHeaderText];
    self.navigationItem.rightBarButtonItem.title = @"输入 IP";
}

- (void)updateHeaderText {
    if (_connMode == IDConnModeWireless) {
        _headerLabel.text = @"无线连接：同一网络自动发现电脑；不同网络可点右上角输入电脑 IP。";
    } else {
        _headerLabel.text = @"有线连接：USB 数据线连接并信任此电脑后自动直连投屏，无需输入 IP。";
    }
}

#pragma mark - USB 直连（usbmux）

- (void)usbListenerDidAcceptSocket:(int)fd {
    if (self.navigationController.topViewController != self) {
        close(fd);
        return;
    }
    IDHost *host = [[IDHost alloc] init];
    host.name = @"USB 直连";
    host.ip = @"USB";
    host.tcpPort = 8901;
    host.source = @"usb";
    host.transport = @"wired";
    host.hostDesc = @"数据线直连";
    IDViewerViewController *viewer = [[IDViewerViewController alloc] initWithHost:host usbSocket:fd];
    [self.navigationController pushViewController:viewer animated:YES];
}

#pragma mark - 发现回调

- (void)discoveryDidFindHost:(IDHost *)host {
    // 有线模式只显示来自 USB 网络共享链路（usb:true / source=usb）的 Windows 主机；
    // 无线同网发现的 lan 设备绝不混入有线列表。
    BOOL show = (_connMode == IDConnModeWireless)
        ? [host.source isEqualToString:@"lan"] || [host.source isEqualToString:@"manual"]
        : [host.source isEqualToString:@"usb"];
    if (!show) return;

    for (IDHost *h in _hosts) {
        if ([h.ip isEqualToString:host.ip]) return;
    }
    [_hosts addObject:host];
    [self.tableView reloadData];

    // 有线模式：Windows 检测到 USB 数据线且 USB 网络就绪后自动进入投屏，无需输入 IP 或点选设备
    if (_connMode == IDConnModeWired && host.usbReady && [host.source isEqualToString:@"usb"] &&
        self.navigationController.topViewController == self) {
        [self openViewerWithHost:host];
    }
}

- (void)discoveryDidFail:(NSString *)message {
    [self showAlert:@"提示" message:message];
}

#pragma mark - TableView

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    return _hosts.count;
}

- (UITableViewCell *)tableView:(UITableView *)tableView cellForRowAtIndexPath:(NSIndexPath *)indexPath {
    static NSString *cellId = @"HostCardCell";
    UITableViewCell *cell = [tableView dequeueReusableCellWithIdentifier:cellId];
    if (!cell) {
        cell = [[UITableViewCell alloc] initWithStyle:UITableViewCellStyleDefault reuseIdentifier:cellId];
        cell.backgroundColor = [UIColor clearColor];
        cell.selectionStyle = UITableViewCellSelectionStyleNone;

        UIView *card = [[UIView alloc] initWithFrame:CGRectMake(12, 4, self.view.frame.size.width - 24, 68)];
        card.autoresizingMask = UIViewAutoresizingFlexibleWidth;
        card.backgroundColor = [UIColor colorWithWhite:0.16 alpha:1.0];
        card.layer.cornerRadius = 6;
        card.tag = 100;
        [cell.contentView addSubview:card];

        UIView *dot = [[UIView alloc] initWithFrame:CGRectMake(12, 16, 9, 9)];
        dot.backgroundColor = [UIColor colorWithRed:0.19 green:0.82 blue:0.35 alpha:1.0];
        dot.layer.cornerRadius = 4.5;
        [card addSubview:dot];

        UILabel *name = [[UILabel alloc] initWithFrame:CGRectMake(30, 9, card.frame.size.width - 42, 22)];
        name.autoresizingMask = UIViewAutoresizingFlexibleWidth;
        name.tag = 101;
        name.textColor = [UIColor whiteColor];
        name.font = [UIFont boldSystemFontOfSize:14];
        [card addSubview:name];

        UILabel *detail = [[UILabel alloc] initWithFrame:CGRectMake(30, 34, card.frame.size.width - 42, 26)];
        detail.autoresizingMask = UIViewAutoresizingFlexibleWidth;
        detail.tag = 102;
        detail.textColor = [UIColor colorWithRed:0.25 green:0.62 blue:1.0 alpha:1.0];
        detail.font = [UIFont systemFontOfSize:11];
        detail.numberOfLines = 2;
        [card addSubview:detail];
    }

    UIView *card = [cell.contentView viewWithTag:100];
    card.frame = CGRectMake(12, 4, self.view.frame.size.width - 24, 68);
    UILabel *name = (UILabel *)[card viewWithTag:101];
    UILabel *detail = (UILabel *)[card viewWithTag:102];
    IDHost *host = _hosts[indexPath.row];

    NSString *sourceTag = @"无线";
    if ([host.source isEqualToString:@"usb"]) sourceTag = @"有线";
    else if ([host.source isEqualToString:@"manual"]) sourceTag = @"手动";
    name.text = host.name;
    detail.text = [NSString stringWithFormat:@"[%@] %@:%d   %@",
                   sourceTag, host.ip, host.tcpPort, host.hostDesc ?: @""];
    return cell;
}

- (void)tableView:(UITableView *)tableView didSelectRowAtIndexPath:(NSIndexPath *)indexPath {
    [tableView deselectRowAtIndexPath:indexPath animated:YES];
    if (indexPath.row < 0 || indexPath.row >= (NSInteger)_hosts.count) return;
    IDHost *host = _hosts[indexPath.row];
    [self openViewerWithHost:host];
}

#pragma mark - 手动连接（无线跨网段 / 有线备用）

- (void)manualConnect:(id)sender {
    NSString *title = @"手动连接";
    NSString *msg = (_connMode == IDConnModeWireless)
        ? @"输入电脑的 IP 与端口（默认 8900）。跨网段时两端需可互相路由，且电脑防火墙已放行 TCP 8900。"
        : @"备用：自动识别失败时输入电脑的 IP 与端口（默认 8900）。";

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

- (IDHost *)addHostWithIP:(NSString *)ip port:(int)port {
    ip = [ip stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
    if (ip.length == 0) {
        [self showAlert:@"提示" message:@"请输入电脑的 IP 地址"];
        return nil;
    }
    NSString *name = (_connMode == IDConnModeWireless) ? @"手动主机" : @"有线主机";
    NSString *source = (_connMode == IDConnModeWireless) ? @"manual" : @"usb";
    [_discovery addManualHostWithIP:ip port:port name:name source:source];
    IDHost *host = [[IDHost alloc] init];
    host.name = name;
    host.ip = ip;
    host.tcpPort = port > 0 ? port : ID_TCP_PORT;
    host.source = source;
    host.hostDesc = @"手动输入";
    // 输入 IP 后直接开始连接，不必再点列表项
    [self openViewerWithHost:host];
    return host;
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
    // 手动输入 IP 一律走无线 TCP 链路，避免在「有线连接」页签下被误报为 USB 直连
    host.transport = ([host.source isEqualToString:@"manual"] || _connMode == IDConnModeWireless)
        ? @"wireless" : @"wired";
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
