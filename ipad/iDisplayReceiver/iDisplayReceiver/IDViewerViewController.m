//
//  IDViewerViewController.m
//

#import "IDViewerViewController.h"
#import "IDStreamClient.h"
#import "IDH264Decoder.h"
#import "IDVideoView.h"
#import "IDProtocol.h"
#import "IDAudioPlayer.h"
#import "IDSettings.h"
#import "IDSettingsViewController.h"
#import <QuartzCore/QuartzCore.h>
#import <math.h>

@interface IDViewerViewController () <IDStreamClientDelegate, IDH264DecoderDelegate, UIGestureRecognizerDelegate, IDSettingsViewControllerDelegate> {
    IDHost *_host;
    int _usbSocket;
    IDStreamClient *_client;
    IDH264Decoder *_decoder;
    IDVideoView *_videoView;
    IDAudioPlayer *_audioPlayer;
    UILabel *_statusLabel;
    UILabel *_infoLabel;
    UIView *_statusDot;
    UIView *_topBar;
    UIButton *_disconnectBtn;
    UIButton *_settingsBtn;
    BOOL _controlEnabled;   // 触摸回传开关
    BOOL _barsHidden;
    NSString *_infoBase;
    UILongPressGestureRecognizer *_longPress;
    CGFloat _lastScrollY;
    UILabel *_noticeLabel;     // 扩展桌面未就绪 / 跨网连接失败时显示明确说明，避免纯黑屏
    BOOL _everConnected;       // 本次会话是否曾成功握手，用于区分「首次连接失败」与「连接后断开」
}
@end

@implementation IDViewerViewController

- (instancetype)initWithHost:(IDHost *)host {
    return [self initWithHost:host usbSocket:-1];
}

- (instancetype)initWithHost:(IDHost *)host usbSocket:(int)fd {
    self = [super init];
    if (self) {
        _host = host;
        _usbSocket = fd;
        _controlEnabled = YES;
    }
    return self;
}

- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor = [UIColor blackColor];

    // 全屏渲染视图
    _videoView = [[IDVideoView alloc] initWithFrame:self.view.bounds];
    _videoView.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    [self.view addSubview:_videoView];

    _noticeLabel = [[UILabel alloc] initWithFrame:CGRectMake(28, 0, self.view.frame.size.width - 56, 160)];
    _noticeLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleTopMargin | UIViewAutoresizingFlexibleBottomMargin;
    _noticeLabel.center = CGPointMake(self.view.center.x, self.view.center.y);
    _noticeLabel.textColor = [UIColor colorWithWhite:0.92 alpha:1.0];
    _noticeLabel.font = [UIFont systemFontOfSize:15];
    _noticeLabel.numberOfLines = 0;
    _noticeLabel.textAlignment = NSTextAlignmentCenter;
    _noticeLabel.hidden = YES;
    [self.view addSubview:_noticeLabel];

    // 顶部运行指示栏（与 Windows 端一致的深色卡片风格）
    _topBar = [[UIView alloc] initWithFrame:CGRectMake(0, 0, self.view.frame.size.width, 76)];
    _topBar.backgroundColor = [UIColor colorWithWhite:0.11 alpha:0.88];
    _topBar.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [self.view addSubview:_topBar];

    _statusDot = [[UIView alloc] initWithFrame:CGRectMake(16, 18, 10, 10)];
    _statusDot.backgroundColor = [UIColor colorWithWhite:0.56 alpha:1.0];
    _statusDot.layer.cornerRadius = 5;
    [_topBar addSubview:_statusDot];

    _statusLabel = [[UILabel alloc] initWithFrame:CGRectMake(34, 10, self.view.frame.size.width - 235, 26)];
    _statusLabel.text = @"等待设备连接";
    _statusLabel.textColor = [UIColor whiteColor];
    _statusLabel.font = [UIFont boldSystemFontOfSize:14];
    _statusLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [_topBar addSubview:_statusLabel];

    _infoLabel = [[UILabel alloc] initWithFrame:CGRectMake(16, 44, self.view.frame.size.width - 32, 22)];
    _infoLabel.text = @"-- x --  ·  编码: --";
    _infoLabel.textColor = [UIColor colorWithRed:0.25 green:0.62 blue:1.0 alpha:1.0];
    _infoLabel.font = [UIFont systemFontOfSize:12];
    _infoLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [_topBar addSubview:_infoLabel];

    _settingsBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    _settingsBtn.frame = CGRectMake(self.view.frame.size.width - 188, 12, 80, 32);
    [_settingsBtn setTitle:@"画质/帧率" forState:UIControlStateNormal];
    [_settingsBtn setTitleColor:[UIColor colorWithRed:0.25 green:0.62 blue:1.0 alpha:1.0]
                        forState:UIControlStateNormal];
    _settingsBtn.titleLabel.font = [UIFont systemFontOfSize:12];
    [_settingsBtn addTarget:self action:@selector(openSettings:) forControlEvents:UIControlEventTouchUpInside];
    [_topBar addSubview:_settingsBtn];

    _disconnectBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    _disconnectBtn.frame = CGRectMake(self.view.frame.size.width - 100, 12, 84, 32);
    [_disconnectBtn setTitle:@"断开" forState:UIControlStateNormal];
    [_disconnectBtn setTitleColor:[UIColor colorWithRed:0.25 green:0.62 blue:1.0 alpha:1.0]
                         forState:UIControlStateNormal];
    [_disconnectBtn addTarget:self action:@selector(disconnect:) forControlEvents:UIControlEventTouchUpInside];
    [_topBar addSubview:_disconnectBtn];

    // 单击顶部栏切换控制模式提示
    UITapGestureRecognizer *barTap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(toggleControl:)];
    [_topBar addGestureRecognizer:barTap];

    // 双击切换工具栏显隐
    UITapGestureRecognizer *doubleTap = [[UITapGestureRecognizer alloc] initWithTarget:self action:@selector(toggleBars:)];
    doubleTap.numberOfTapsRequired = 2;
    [self.view addGestureRecognizer:doubleTap];

    // 长按 = 右键
    _longPress = [[UILongPressGestureRecognizer alloc] initWithTarget:self action:@selector(handleLongPress:)];
    _longPress.minimumPressDuration = 0.6;
    _longPress.delegate = self;
    [self.view addGestureRecognizer:_longPress];

    // 双指捏合缩放（纯本地视图缩放，不影响回传坐标）
    UIPinchGestureRecognizer *pinch = [[UIPinchGestureRecognizer alloc] initWithTarget:self action:@selector(handlePinch:)];
    pinch.delegate = self;
    [self.view addGestureRecognizer:pinch];

    // 拖拽平移
    UIPanGestureRecognizer *pan = [[UIPanGestureRecognizer alloc] initWithTarget:self action:@selector(handlePan:)];
    pan.delegate = self;
    [self.view addGestureRecognizer:pan];

    // 解码器与客户端
    _decoder = [[IDH264Decoder alloc] init];
    _decoder.delegate = self;
    _client = [[IDStreamClient alloc] init];
    _client.delegate = self;
    _client.autoReconnect = YES;
    _client.transport = [(_host.transport.length ? _host.transport : _host.source) isEqualToString:@"wired"]
                        ? @"wired" : @"wireless";

    NSString *deviceName = [[UIDevice currentDevice] name] ?: @"iPad";
    NSString *os = [NSString stringWithFormat:@"%@", [UIDevice currentDevice].systemVersion];
    if (_usbSocket >= 0) {
        [_client startWithConnectedSocket:_usbSocket deviceName:deviceName os:os
                                transport:_client.transport];
        _usbSocket = -1;
    } else {
        [_client connectToHost:_host.ip port:_host.tcpPort deviceName:deviceName os:os];
    }
}

- (void)viewWillDisappear:(BOOL)animated {
    [super viewWillDisappear:animated];
    [_client disconnect];
    [_decoder invalidate];
    [_audioPlayer stop];
}

#pragma mark - 触摸回传（点击/拖动）

- (void)touchesBegan:(NSSet *)touches withEvent:(UIEvent *)event {
    if (!_controlEnabled) return;
    UITouch *t = [touches anyObject];
    if (touches.count > 1) return; // 多指交给手势
    CGPoint p = [t locationInView:self.view];
    [self sendTouch:p action:@"down"];
}

- (void)touchesMoved:(NSSet *)touches withEvent:(UIEvent *)event {
    if (!_controlEnabled) return;
    UITouch *t = [touches anyObject];
    if (touches.count > 1) return;
    CGPoint p = [t locationInView:self.view];
    [self sendTouch:p action:@"move"];
}

- (void)touchesEnded:(NSSet *)touches withEvent:(UIEvent *)event {
    if (!_controlEnabled) return;
    UITouch *t = [touches anyObject];
    CGPoint p = [t locationInView:self.view];
    [self sendTouch:p action:@"up"];
}

- (void)touchesCancelled:(NSSet *)touches withEvent:(UIEvent *)event {
    if (!_controlEnabled) return;
    UITouch *t = [touches anyObject];
    if (t) [self sendTouch:[t locationInView:self.view] action:@"up"];
}

- (void)sendTouch:(CGPoint)p action:(NSString *)action {
    CGFloat x = p.x / self.view.bounds.size.width;
    CGFloat y = p.y / self.view.bounds.size.height;
    [_client sendTouchX:x y:y action:action dx:0 dy:0];
}

#pragma mark - 手势

- (void)handleLongPress:(UILongPressGestureRecognizer *)gr {
    if (!_controlEnabled || gr.state != UIGestureRecognizerStateBegan) return;
    CGPoint p = [gr locationInView:self.view];
    CGFloat x = p.x / self.view.bounds.size.width;
    CGFloat y = p.y / self.view.bounds.size.height;
    [_client sendTouchX:x y:y action:@"right" dx:0 dy:0];
}

- (void)handlePinch:(UIPinchGestureRecognizer *)gr {
    if (gr.state == UIGestureRecognizerStateChanged) {
        CGAffineTransform t = self.view.transform;
        CGFloat scale = gr.scale;
        CGAffineTransform newT = CGAffineTransformScale(t, scale, scale);
        // 限制缩放范围
        CGFloat sx = sqrt(newT.a * newT.a + newT.c * newT.c);
        if (sx >= 0.8 && sx <= 4.0) self.view.transform = newT;
        gr.scale = 1.0;
    }
}

- (void)handlePan:(UIPanGestureRecognizer *)gr {
    if (!_controlEnabled || gr.numberOfTouches != 2) return; // 仅双指平移
    CGPoint delta = [gr translationInView:self.view];
    if (gr.state == UIGestureRecognizerStateChanged) {
        CGPoint c = self.view.center;
        c.x += delta.x; c.y += delta.y;
        self.view.center = c;
        [gr setTranslation:CGPointZero inView:self.view];
    } else if (gr.state == UIGestureRecognizerStateEnded) {
        // 双指上下拖动映射为滚动
        if (fabs(delta.y) > 4) {
            [_client sendTouchX:0.5 y:0.5 action:@"scroll" dx:0 dy:delta.y];
        }
    }
}

- (void)toggleControl:(id)sender {
    if (!_client.inputEnabled) {
        [self updateStatus:@"电脑端「更多设置」未允许触摸控制"];
        return;
    }
    _controlEnabled = !_controlEnabled;
    [self updateStatus:[NSString stringWithFormat:@"触摸控制已%@", _controlEnabled ? @"开启" : @"关闭"]];
}

- (void)toggleBars:(id)sender {
    _barsHidden = !_barsHidden;
    _topBar.hidden = _barsHidden;
}

- (BOOL)gestureRecognizer:(UIGestureRecognizer *)gestureRecognizer
shouldRecognizeSimultaneouslyWithGestureRecognizer:(UIGestureRecognizer *)otherGestureRecognizer {
    return YES;
}

#pragma mark - 按钮

- (void)disconnect:(id)sender {
    [_client sendControl:@{ @"cmd": @"bye", @"reason": @"receiver_closed" }];
    _client.autoReconnect = NO;
    [_client disconnect];
    [self.navigationController popViewControllerAnimated:YES];
}

- (void)openSettings:(id)sender {
    IDSettingsViewController *vc = [[IDSettingsViewController alloc] init];
    vc.delegate = self;
    [self.navigationController pushViewController:vc animated:YES];
}

#pragma mark - 画质/帧率设置

- (void)settingsViewController:(IDSettingsViewController *)vc
              didChangeQuality:(NSInteger)quality
                           fps:(NSInteger)fps {
    [_client sendQuality:quality fps:fps];
    [self updateStatus:[NSString stringWithFormat:@"画质已切换: %@ · %@",
                        [IDSettings qualityTitles][quality], [self fpsTitle:fps]]];
}

- (NSString *)fpsTitle:(NSInteger)fps {
    NSUInteger idx = [[IDSettings fpsValues] indexOfObject:@(fps)];
    if (idx != NSNotFound && idx < [IDSettings fpsTitles].count)
        return [IDSettings fpsTitles][idx];
    return [NSString stringWithFormat:@"%ld fps", (long)fps];
}

- (void)streamClient:(id)client didChangeQuality:(NSInteger)quality fps:(NSInteger)fps {
    [self updateStatus:[NSString stringWithFormat:@"画质已同步: %@ · %@",
                        (quality >= 0 && quality < (NSInteger)[IDSettings qualityTitles].count)
                            ? [IDSettings qualityTitles][quality] : @"自适应",
                        [self fpsTitle:fps]]];
}

#pragma mark - 流客户端回调

- (void)showNotice:(NSString *)text {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_noticeLabel.text = text;
        self->_noticeLabel.hidden = (text.length == 0);
    });
}

- (void)streamClient:(id)client didReceiveFrame:(NSData *)frame type:(IDFrameType)type keyframe:(BOOL)keyframe {
    if (type == IDFrameTypeH264) {
        [_decoder decodeFrame:frame keyframe:keyframe];
    } else if (type == IDFrameTypeMjpeg) {
        [_videoView displayJPEG:frame];
    }
    if (!self->_noticeLabel.hidden) [self showNotice:nil];
}

- (void)streamClient:(id)client didConnectWithCodec:(NSString *)codec width:(int)w height:(int)h audio:(BOOL)audio {
    _everConnected = YES;
    NSString *mode = _client.serverMode.length ? _client.serverMode : @"仅电脑屏幕";
    NSString *adaptive = _client.adaptive ? @" · 网络自适应" : @"";
    BOOL secondOnly = [mode isEqualToString:@"仅第二屏幕投屏"];
    _controlEnabled = _client.inputEnabled; // 熄屏等模式下同样由电脑端「更多设置」决定，且不唤醒电脑屏幕
    if (_client.notice.length > 0) {
        [self updateStatus:_client.notice]; // 扩展桌面未就绪等异常明确提示，避免纯黑屏无说明
        [self showNotice:_client.notice];
    } else {
        [self updateStatus:[NSString stringWithFormat:@"投屏运行中 · %@%@%@%@", mode,
                            secondOnly ? @"（电脑已熄屏，触控不唤醒）" : @"",
                            audio ? @" · 声音开" : @"", _controlEnabled ? @"" : @" · 仅观看"]];
        [self showNotice:nil];
    }
    _infoBase = [NSString stringWithFormat:@"%dx%d · %@%@", w, h, codec, adaptive];
    [self updateInfo:[_infoBase stringByAppendingFormat:@" · 触摸%@", _controlEnabled ? @"开" : @"关"]];
    [self setDotColor:[UIColor colorWithRed:0.19 green:0.82 blue:0.35 alpha:1.0]];
    if (_controlEnabled) [_client sendTouchX:0.5 y:0.5 action:@"move" dx:0 dy:0]; // 触发一次光标同步

    if (audio) {
        if (!_audioPlayer) _audioPlayer = [[IDAudioPlayer alloc] init];
        BOOL ok = [_audioPlayer startWithSampleRate:_client.audioRate channels:_client.audioChannels];
        if (!ok) [self updateStatus:@"声音启动失败，视频不受影响"];
    } else {
        [_audioPlayer stop];
    }
}

- (void)streamClient:(id)client didChangeInputEnabled:(BOOL)enabled {
    _controlEnabled = enabled;
    NSString *mode = _client.serverMode.length ? _client.serverMode : @"仅电脑屏幕";
    [self updateStatus:[NSString stringWithFormat:@"投屏运行中 · %@ · 触摸控制已%@",
                        mode, enabled ? @"开启" : @"关闭"]];
    [self updateInfo:[(_infoBase ?: @"-- x --  ·  编码: --")
                      stringByAppendingFormat:@" · 触摸%@", enabled ? @"开" : @"关"]];
}

- (void)streamClient:(id)client didReceiveAudio:(NSData *)pcm sampleRate:(int)rate channels:(int)channels {
    [_audioPlayer pushPCM:pcm];
}

- (void)streamClientDidDisconnect:(id)client reason:(NSString *)reason {
    BOOL hadConnected = _everConnected;
    _everConnected = NO;
    int port = _host.tcpPort > 0 ? _host.tcpPort : ID_TCP_PORT;
    if (_host != nil && _host.ip.length > 0 && ![_host.ip isEqualToString:@"USB"]) {
        if (hadConnected) {
            [self updateStatus:[NSString stringWithFormat:@"连接断开: %@（自动重连中）", reason ?: @""]];
            [self showNotice:[NSString stringWithFormat:@"与电脑 %@ 的连接已中断（自动重连中）\n若持续失败，请确认两端网络可互相路由且防火墙已放行 TCP %d",
                              _host.ip, port]];
        } else {
            [self updateStatus:[NSString stringWithFormat:@"无法连接 %@:%d（重试中）", _host.ip, port]];
            [self showNotice:[NSString stringWithFormat:@"无法连接电脑 %@:%d\n请确认电脑已启动发射端、两端网络可互相路由，且电脑防火墙已放行 TCP %d",
                              _host.ip, port, port]];
        }
    } else {
        [self updateStatus:[NSString stringWithFormat:@"连接断开: %@（自动重连中）", reason ?: @""]];
    }
    [self updateInfo:@"-- x --  ·  编码: --"];
    _infoBase = nil;
    [self setDotColor:[UIColor colorWithWhite:0.56 alpha:1.0]];
    [_videoView clear];
    [_decoder reset];
    [_audioPlayer stop];
}

/// Windows 端用户点击「断开投屏」：停止重连并返回设备主界面
- (void)streamClientDidCloseByServer:(id)client {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_client.autoReconnect = NO;
        [self->_client disconnect];
        [self->_decoder invalidate];
        [self->_audioPlayer stop];
        [self.navigationController popViewControllerAnimated:YES];
    });
}

- (void)streamClient:(id)client status:(NSString *)status {
    [self updateStatus:status];
}

- (void)updateStatus:(NSString *)text {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_statusLabel.text = text;
    });
}

- (void)updateInfo:(NSString *)text {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_infoLabel.text = text;
    });
}

- (void)setDotColor:(UIColor *)color {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_statusDot.backgroundColor = color;
    });
}

#pragma mark - 解码回调

- (void)decoder:(id)decoder didOutputPixelBuffer:(CVPixelBufferRef)pixelBuffer {
    [_videoView displayPixelBuffer:pixelBuffer];
}

@end
