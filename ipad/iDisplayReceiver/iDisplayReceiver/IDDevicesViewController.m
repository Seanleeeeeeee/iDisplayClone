//
//  IDDevicesViewController.m
//  设备主界面：无线（同网自动发现 / 跨网手动 IP） / 有线（USB 数据线自动识别，无需输入 IP）
//

#import "IDDevicesViewController.h"
#import "IDViewerViewController.h"
#import "IDProtocol.h"
#import "IDUsbListener.h"
#import "IDSettings.h"
#import "IDSettingsViewController.h"
#import <QuartzCore/QuartzCore.h>
#import <unistd.h>
#import <sys/socket.h>
#import <sys/select.h>
#import <errno.h>
#import <string.h>

typedef NS_ENUM(NSInteger, IDConnMode) {
    IDConnModeWireless = 0,
    IDConnModeWired = 1
};

/// 已通过 usbmux 建立但尚未开始投屏的电脑连接（供有线列表点击连接时使用）
@interface IDUsbPending : NSObject
@property (nonatomic, assign) int fd;
@property (nonatomic, strong) IDHost *host;
@property (nonatomic, assign) BOOL consumed;
@end

@implementation IDUsbPending
@end

@interface IDDevicesViewController () <IDUsbListenerDelegate> {
    IDDiscovery *_discovery;
    IDUsbListener *_usbListener;       // 8901：Windows usbmux 有线通道
    IDUsbListener *_wirelessListener;  // 8900：Windows 点击设备主动发起的无线连接
    NSMutableArray *_hosts;
    NSMutableArray *_visibleHosts;     // 当前模式可见且稳定排序的设备
    NSString *_listSignature;          // 列表签名：未变化时绝不 reloadData，消除频闪
    UIAlertView *_manualAlert;
    IDConnMode _connMode;
    UISegmentedControl *_modeSwitch;
    UILabel *_headerLabel;
    NSMutableDictionary *_usbPending;
    NSLock *_usbLock;
}
@end

@implementation IDDevicesViewController

- (instancetype)initWithStyle:(UITableViewStyle)style {
    self = [super initWithStyle:style];
    if (self) {
        _discovery = [[IDDiscovery alloc] init];
        _usbListener = [[IDUsbListener alloc] init];
        _usbListener.delegate = self;
        _usbListener.tag = 1;
        _wirelessListener = [[IDUsbListener alloc] init];
        _wirelessListener.delegate = self;
        _wirelessListener.tag = 2;
        _hosts = [NSMutableArray array];
        _visibleHosts = [NSMutableArray array];
        _listSignature = @"";
        _usbPending = [NSMutableDictionary dictionary];
        _usbLock = [[NSLock alloc] init];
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

    self.navigationItem.leftBarButtonItem =
        [[UIBarButtonItem alloc] initWithTitle:@"画质/帧率"
                                         style:UIBarButtonItemStylePlain
                                        target:self
                                        action:@selector(openSettings:)];
    self.navigationItem.rightBarButtonItem =
        [[UIBarButtonItem alloc] initWithTitle:@"输入 IP"
                                         style:UIBarButtonItemStylePlain
                                        target:self
                                        action:@selector(manualConnect:)];

    [self updateHeaderText];
    _discovery.delegate = self;
    _discovery.broadcastMode = @"wireless";
    [_discovery start];
    // 8901：Windows 通过 Apple usbmux 转发的有线控制通道（先显示电脑，点击后投屏）
    [_usbListener startOnPort:8901];
    // 8900：Windows 在设备列表点击本 iPad 时主动连入，双向互通
    [_wirelessListener startOnPort:ID_TCP_PORT];
}

- (void)dealloc {
    [_discovery stop];
    [_usbListener stop];
    [_wirelessListener stop];
}

#pragma mark - 连接模式

- (void)modeChanged:(UISegmentedControl *)seg {
    _connMode = (IDConnMode)seg.selectedSegmentIndex;
    _discovery.broadcastMode = (_connMode == IDConnModeWireless) ? @"wireless" : @"wired";
    [_discovery sendPeerBeacon];
    // 保留 _hosts 与发现缓存，切换模式只重算可见列表，避免先清空再等待广播造成的闪屏
    if (_connMode == IDConnModeWired) {
        [_usbLock lock];
        for (NSString *key in _usbPending) {
            IDUsbPending *p = [_usbPending objectForKey:key];
            if (!p.consumed && p.host && ![_hosts containsObject:p.host]) [_hosts addObject:p.host];
        }
        [_usbLock unlock];
    }
    [self refreshDeviceList];
    [self updateHeaderText];
    self.navigationItem.rightBarButtonItem.title = @"输入 IP";
}

#pragma mark - 设备列表稳定刷新（签名去重 + 稳定排序）

- (void)refreshDeviceList {
    NSMutableArray *visible = [NSMutableArray array];
    for (IDHost *h in _hosts) {
        BOOL show = (_connMode == IDConnModeWireless)
            ? ([h.source isEqualToString:@"lan"] || [h.source isEqualToString:@"manual"])
            : [h.source isEqualToString:@"usb"];
        if (show) [visible addObject:h];
    }
    [visible sortUsingComparator:^NSComparisonResult(IDHost *a, IDHost *b) {
        NSInteger sa = [a.source isEqualToString:@"usb"] ? 0 : ([a.source isEqualToString:@"manual"] ? 2 : 1);
        NSInteger sb = [b.source isEqualToString:@"usb"] ? 0 : ([b.source isEqualToString:@"manual"] ? 2 : 1);
        if (sa != sb) return sa < sb ? NSOrderedAscending : NSOrderedDescending;
        NSComparisonResult r = [a.ip compare:b.ip];
        return r != NSOrderedSame ? r : [a.name compare:b.name];
    }];
    NSMutableString *sig = [NSMutableString string];
    for (IDHost *h in visible)
        [sig appendFormat:@"%@|%@|%@|%@;", h.source, h.ip, h.name, h.hostDesc ?: @""];
    if ([sig isEqualToString:_listSignature]) return;
    _listSignature = [sig copy];
    _visibleHosts = visible;
    [self.tableView reloadData];
}

- (void)openSettings:(id)sender {
    IDSettingsViewController *vc = [[IDSettingsViewController alloc] init];
    vc.delegate = self;
    [self.navigationController pushViewController:vc animated:YES];
}

- (void)settingsViewController:(IDSettingsViewController *)vc
              didChangeQuality:(NSInteger)quality
                           fps:(NSInteger)fps {
    // 未投屏时仅保存；建立连接时随 hello 同步给 Windows 发射端
    (void)quality; (void)fps;
}

- (void)updateHeaderText {
    if (_connMode == IDConnModeWireless) {
        _headerLabel.text = @"无线连接：先读取电脑列表，点击设备发起投屏；跨网段可点右上角输入电脑 IP。";
    } else {
        _headerLabel.text = @"有线连接：USB 数据线连接并信任此电脑后，下方显示电脑，点击设备发起投屏。";
    }
}

#pragma mark - 双向连接接入（usbmux 有线 / Windows 主动无线）

- (void)usbListener:(IDUsbListener *)listener didAcceptSocket:(int)fd {
    if (self.navigationController.topViewController != self) {
        close(fd);
        return;
    }
    if (listener == _wirelessListener) {
        // Windows 在设备列表点击本 iPad 后主动连入：立即进入投屏并发送 hello
        IDHost *host = [[IDHost alloc] init];
        host.name = @"Windows 主动连接";
        host.ip = @"Windows";
        host.tcpPort = ID_TCP_PORT;
        host.source = @"lan";
        host.transport = @"wireless";
        host.hostDesc = @"由电脑端点击设备发起";
        [self openViewerWithHost:host usbSocket:fd wireless:YES];
        return;
    }
    [self performSelectorInBackground:@selector(handleUsbSocket:) withObject:[NSNumber numberWithInt:fd]];
}

/// 读取 Windows 发来的首帧 host_info（带电脑名/IP/自动投屏标志），再决定自动投屏或登记到有线列表
- (NSDictionary *)readFirstHostInfo:(int)fd timeoutSec:(double)sec {
    NSMutableData *buf = [NSMutableData data];
    uint8_t tmp[2048];
    double deadline = [[NSDate date] timeIntervalSince1970] + sec;
    while ([[NSDate date] timeIntervalSince1970] < deadline) {
        fd_set rset;
        FD_ZERO(&rset);
        FD_SET(fd, &rset);
        struct timeval tv;
        double left = deadline - [[NSDate date] timeIntervalSince1970];
        if (left <= 0) break;
        tv.tv_sec = (long)left;
        tv.tv_usec = (long)((left - tv.tv_sec) * 1000000);
        int rc = select(fd + 1, &rset, NULL, NULL, &tv);
        if (rc <= 0) break;
        ssize_t n = recv(fd, tmp, sizeof(tmp), 0);
        if (n <= 0) break;
        [buf appendBytes:tmp length:(NSUInteger)n];
        if (buf.length >= ID_FRAME_HEADER_SIZE) {
            IDFrameHeader h;
            if (!IDParseFrameHeader((const uint8_t *)buf.bytes, buf.length, &h)) break;
            NSUInteger total = ID_FRAME_HEADER_SIZE + (NSUInteger)h.payloadLen;
            if (h.payloadLen > 1024 * 1024 || buf.length < total) continue;
            NSData *payload = [NSData dataWithBytes:(const uint8_t *)buf.bytes + ID_FRAME_HEADER_SIZE
                                             length:(NSUInteger)h.payloadLen];
            if (h.type == IDFrameTypeControl) {
                NSDictionary *dict = [IDProtocol parseControl:payload];
                if (dict && [[dict objectForKey:@"cmd"] isEqualToString:@"host_info"]) return dict;
            }
            break;
        }
    }
    return nil;
}

- (void)handleUsbSocket:(NSNumber *)fdNum {
    @autoreleasepool {
        int fd = fdNum.intValue;
        NSDictionary *info = [self readFirstHostInfo:fd timeoutSec:1.2];
        dispatch_async(dispatch_get_main_queue(), ^{
            if (self.navigationController.topViewController != self) { close(fd); return; }
            NSString *name = [info objectForKey:@"name"];
            NSString *ip = [info objectForKey:@"ip"];
            NSString *serial = [info objectForKey:@"serial"];
            IDHost *host = [[IDHost alloc] init];
            host.name = name.length ? name : @"USB 直连电脑";
            host.ip = ip.length ? ip : @"USB";
            host.tcpPort = [[info objectForKey:@"port"] intValue] ?: ID_TCP_PORT;
            host.source = @"usb";
            host.transport = @"wired";
            host.usbReady = YES;
            host.hostDesc = serial.length
                ? [NSString stringWithFormat:@"USB 直连 · %@",
                   [serial substringToIndex:MIN((NSUInteger)10, serial.length)]]
                : @"USB 数据线直连";
            BOOL autoStart = info ? [[info objectForKey:@"auto"] boolValue] : NO;
            if (autoStart && _connMode == IDConnModeWired) {
                [self openViewerWithHost:host usbSocket:fd wireless:NO];
            } else {
                IDUsbPending *pending = [[IDUsbPending alloc] init];
                pending.fd = fd;
                pending.host = host;
                [_usbLock lock];
                IDUsbPending *old = [_usbPending objectForKey:@"USB"];
                if (old && !old.consumed) {
                    old.consumed = YES;
                    close(old.fd);
                }
                [_usbPending setObject:pending forKey:@"USB"];
                [_usbLock unlock];
                // 复用已有 USB 主机对象，保证点击列表时 pending.host == host 成立
                IDHost *displayHost = nil;
                for (IDHost *h in _hosts) {
                    if ([h.source isEqualToString:@"usb"]) { displayHost = h; break; }
                }
                if (displayHost) {
                    displayHost.name = host.name;
                    displayHost.ip = host.ip;
                    displayHost.tcpPort = host.tcpPort;
                    displayHost.hostDesc = host.hostDesc;
                } else {
                    displayHost = host;
                    [_hosts addObject:displayHost];
                }
                pending.host = displayHost;
                [self refreshDeviceList];
                [self performSelectorInBackground:@selector(usbKeepAlive:) withObject:pending];
            }
        });
    }
}

/// 待点击期间保持 usbmux 控制通道存活，回应 Windows 心跳 ping（避免 6 秒无 pong 被踢）
- (void)usbKeepAlive:(IDUsbPending *)pending {
    @autoreleasepool {
        struct timeval rtv; rtv.tv_sec = 0; rtv.tv_usec = 400000;
        setsockopt(pending.fd, SOL_SOCKET, SO_RCVTIMEO, &rtv, sizeof(rtv));
        NSMutableData *buf = [NSMutableData data];
        uint8_t tmp[2048];
        while (!pending.consumed) {
            ssize_t n = recv(pending.fd, tmp, sizeof(tmp), 0);
            if (n <= 0) break;
            [buf appendBytes:tmp length:(NSUInteger)n];
            while (buf.length >= ID_FRAME_HEADER_SIZE) {
                IDFrameHeader h;
                if (!IDParseFrameHeader((const uint8_t *)buf.bytes, buf.length, &h)) { n = -1; break; }
                NSUInteger total = ID_FRAME_HEADER_SIZE + (NSUInteger)h.payloadLen;
                if (h.payloadLen > 1024 * 1024 || buf.length < total) break;
                if (h.type == IDFrameTypeControl) {
                    NSData *payload = [NSData dataWithBytes:(const uint8_t *)buf.bytes + ID_FRAME_HEADER_SIZE
                                                     length:(NSUInteger)h.payloadLen];
                    NSDictionary *dict = [IDProtocol parseControl:payload];
                    NSString *cmd = [dict objectForKey:@"cmd"];
                    if ([cmd isEqualToString:@"ping"]) {
                        NSData *pong = [IDProtocol frameWithControl:@{ @"cmd": @"pong", @"t": @([IDProtocol nowMs]) }
                                                           frameId:0];
                        send(pending.fd, pong.bytes, pong.length, 0);
                    } else if ([cmd isEqualToString:@"cast_request"]) {
                        // Windows 端用户在设备列表点击了本 iPad：移交 socket 立即开始投屏
                        pending.consumed = YES;
                        int fd = pending.fd;
                        IDHost *host = pending.host;
                        dispatch_async(dispatch_get_main_queue(), ^{
                            if (self.navigationController.topViewController == self)
                                [self openViewerWithHost:host usbSocket:fd wireless:NO];
                            else
                                close(fd);
                        });
                        return;
                    } else if ([cmd isEqualToString:@"bye"]) {
                        pending.consumed = YES;
                    }
                }
                [buf replaceBytesInRange:NSMakeRange(0, total) withBytes:NULL length:0];
            }
            if (n <= 0) break;
        }
        if (!pending.consumed) {
            close(pending.fd);
            dispatch_async(dispatch_get_main_queue(), ^{
                [_usbLock lock];
                BOOL current = ([_usbPending objectForKey:@"USB"] == pending);
                if (current) [_usbPending removeObjectForKey:@"USB"];
                [_usbLock unlock];
                if (current) {
                    for (NSInteger i = (NSInteger)_hosts.count - 1; i >= 0; i--) {
                        if ([_hosts objectAtIndex:i] == pending.host) {
                            [_hosts removeObjectAtIndex:i];
                            break;
                        }
                    }
                    [self refreshDeviceList];
                }
            });
        }
    }
}

- (void)openViewerWithHost:(IDHost *)host usbSocket:(int)fd wireless:(BOOL)wireless {
    host.transport = wireless ? @"wireless" : @"wired";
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
        if ([h.ip isEqualToString:host.ip] && [h.source isEqualToString:host.source]) {
            h.lastSeen = [NSDate date];
            if (![h.name isEqualToString:host.name] ||
                ![(h.hostDesc ?: @"") isEqualToString:(host.hostDesc ?: @"")]) {
                h.name = host.name;
                h.hostDesc = host.hostDesc;
                [self refreshDeviceList];
            }
            return; // 已存在只刷新活跃时间，不重复插入/整表重载
        }
    }
    [_hosts addObject:host];
    [self refreshDeviceList];

    // 仅登记到设备列表，不自动开始投屏：由用户点击设备决定连接时机与对象
}

- (void)discoveryDidFail:(NSString *)message {
    [self showAlert:@"提示" message:message];
}

#pragma mark - TableView

- (NSInteger)tableView:(UITableView *)tableView numberOfRowsInSection:(NSInteger)section {
    return _visibleHosts.count;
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
    IDHost *host = _visibleHosts[indexPath.row];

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
    if (indexPath.row < 0 || indexPath.row >= (NSInteger)_visibleHosts.count) return;
    IDHost *host = _visibleHosts[indexPath.row];
    if ([host.source isEqualToString:@"usb"]) {
        IDUsbPending *pending = nil;
        [_usbLock lock];
        pending = [_usbPending objectForKey:@"USB"];
        if (pending && !pending.consumed && pending.host == host) {
            pending.consumed = YES; // 移交 socket 给 IDStreamClient，保活线程不再关闭
            [_usbPending removeObjectForKey:@"USB"];
        } else {
            pending = nil;
        }
        [_usbLock unlock];
        if (pending && pending.fd >= 0) {
            [self openViewerWithHost:host usbSocket:pending.fd wireless:NO];
            return;
        }
    }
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
    NSString *name = (_connMode == IDConnModeWireless) ? @"手动主机" : @"手动 IP 主机";
    NSString *source = @"manual"; // 手动 IP 一律走无线 TCP 8900 链路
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
    host.transport = [host.source isEqualToString:@"manual"] ? @"wireless"
        : (_connMode == IDConnModeWireless ? @"wireless" : @"wired");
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
