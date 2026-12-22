//
//  IDViewerViewController.m
//

#import "IDViewerViewController.h"
#import "IDStreamClient.h"
#import "IDH264Decoder.h"
#import "IDVideoView.h"
#import "IDProtocol.h"
#import "IDAudioPlayer.h"
#import <QuartzCore/QuartzCore.h>

@interface IDViewerViewController () <IDStreamClientDelegate, IDH264DecoderDelegate, UIGestureRecognizerDelegate> {
    IDHost *_host;
    IDStreamClient *_client;
    IDH264Decoder *_decoder;
    IDVideoView *_videoView;
    IDAudioPlayer *_audioPlayer;
    UILabel *_statusLabel;
    UIView *_topBar;
    UIButton *_disconnectBtn;
    BOOL _controlEnabled;   // 触摸回传开关
    BOOL _barsHidden;
    UILongPressGestureRecognizer *_longPress;
    CGFloat _lastScrollY;
}
@end

@implementation IDViewerViewController

- (instancetype)initWithHost:(IDHost *)host {
    self = [super init];
    if (self) {
        _host = host;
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

    // 顶部状态栏（半透明，可点击切换显隐）
    _topBar = [[UIView alloc] initWithFrame:CGRectMake(0, 0, self.view.frame.size.width, 56)];
    _topBar.backgroundColor = [UIColor colorWithWhite:0.1 alpha:0.75];
    _topBar.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [self.view addSubview:_topBar];

    _statusLabel = [[UILabel alloc] initWithFrame:CGRectMake(16, 8, self.view.frame.size.width - 130, 40)];
    _statusLabel.text = @"正在连接…";
    _statusLabel.textColor = [UIColor whiteColor];
    _statusLabel.font = [UIFont systemFontOfSize:14];
    _statusLabel.autoresizingMask = UIViewAutoresizingFlexibleWidth;
    [_topBar addSubview:_statusLabel];

    _disconnectBtn = [UIButton buttonWithType:UIButtonTypeSystem];
    _disconnectBtn.frame = CGRectMake(self.view.frame.size.width - 100, 12, 84, 32);
    [_disconnectBtn setTitle:@"断开" forState:UIControlStateNormal];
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

    NSString *deviceName = [[UIDevice currentDevice] name] ?: @"iPad";
    NSString *os = [NSString stringWithFormat:@"%@", [UIDevice currentDevice].systemVersion];
    [_client connectToHost:_host.ip port:_host.tcpPort deviceName:deviceName os:os];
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
    if (gr.numberOfTouches != 2) return; // 仅双指平移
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
    [_client disconnect];
    [self.navigationController popViewControllerAnimated:YES];
}

#pragma mark - 流客户端回调

- (void)streamClient:(id)client didReceiveFrame:(NSData *)frame type:(IDFrameType)type keyframe:(BOOL)keyframe {
    if (type == IDFrameTypeH264) {
        [_decoder decodeFrame:frame keyframe:keyframe];
    } else if (type == IDFrameTypeMjpeg) {
        [_videoView displayJPEG:frame];
    }
}

- (void)streamClient:(id)client didConnectWithCodec:(NSString *)codec width:(int)w height:(int)h audio:(BOOL)audio {
    [self updateStatus:[NSString stringWithFormat:@"已连接 · %@ · %dx%d · 触摸控制已开启%@", codec, w, h, audio ? @" · 声音开" : @""]];
    [_client sendTouchX:0.5 y:0.5 action:@"move" dx:0 dy:0]; // 触发一次光标同步

    if (audio) {
        if (!_audioPlayer) _audioPlayer = [[IDAudioPlayer alloc] init];
        BOOL ok = [_audioPlayer startWithSampleRate:_client.audioRate channels:_client.audioChannels];
        if (!ok) [self updateStatus:@"声音启动失败，视频不受影响"];
    } else {
        [_audioPlayer stop];
    }
}

- (void)streamClient:(id)client didReceiveAudio:(NSData *)pcm sampleRate:(int)rate channels:(int)channels {
    [_audioPlayer pushPCM:pcm];
}

- (void)streamClientDidDisconnect:(id)client reason:(NSString *)reason {
    [self updateStatus:[NSString stringWithFormat:@"断开: %@（自动重连中）", reason ?: @""]];
    [_videoView clear];
    [_decoder reset];
    [_audioPlayer stop];
}

- (void)streamClient:(id)client status:(NSString *)status {
    [self updateStatus:status];
}

- (void)updateStatus:(NSString *)text {
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_statusLabel.text = text;
    });
}

#pragma mark - 解码回调

- (void)decoder:(id)decoder didOutputPixelBuffer:(CVPixelBufferRef)pixelBuffer {
    [_videoView displayPixelBuffer:pixelBuffer];
}

@end
