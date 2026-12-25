# iDisplayClone 传输协议 v1 (IDP/1)

本文是 Windows 发送端与 iPad 接收端共享的对接契约。**任何一端改动协议都必须同步另一端并递增 `PROTOCOL_VERSION`。**

## 1. 总体架构

```
                 UDP 广播发现 (端口 8899)
   iPad  <------------------------------>  Windows
  接收端                                  发送端
                 TCP 控制+数据 (端口 8900)
   iPad  <==============================>  Windows
        hello/心跳/触摸  ⇄  视频帧/确认
```

- **发现层**：UDP 广播，无连接，用于 iPad 找到局域网内的 Windows 主机。
- **传输层**：单条 TCP 长连接，同时承载视频帧（二进制）与控制消息（JSON 文本帧）。使用 `TCP_NODELAY` 降低延迟。
- **可靠与实时权衡**：TCP 保证字节有序可靠；实时性通过"帧队列只保留最新帧 + 丢弃过期帧"实现，避免延迟累积。

## 2. 发现协议（UDP 8899）

报文为 UTF-8 JSON，单条 UDP 数据报内完成，最大 1024 字节。

### 2.1 探测（iPad → 广播）
```json
{"m":"probe","v":1}
```

### 2.2 应答（Windows → iPad 单播）
```json
{"m":"beacon","v":1,"name":"张三的电脑","host":"Windows 11","tcp":8900,"usb":true,"codecs":["h264","mjpeg"],"ver":"1.0.0"}
```

### 2.3 主动广播（Windows → 255.255.255.255:8899，每 3 秒）
与 beacon 相同的 JSON。iPad 可直接监听广播省去 probe。

### 2.4 接收端状态广播（iPhone/iPad → 255.255.255.255:8899，每 2 秒）
用于 Windows 端「可用设备」列表实时显示当前连接模式下可连接的设备：
```json
{"m":"peer","v":1,"name":"张三的 iPad","os":"8.4.1","mode":"wireless","tcp":8900}
```
`mode` 为 `wireless`（无线连接）或 `wired`（有线连接）；Windows 端按当前所选模式过滤显示。

> 字段说明：`tcp` 为 TCP 监听端口；`codecs` 为该主机支持的编码器列表；`name` 为显示名；`usb` 表示 Windows 是否已通过 WMI 检测到 USB 数据线连接的 Apple 移动设备（VID_05AC），接收端「有线连接」据此在插线后自动连接，无需输入 IP。

## 3. TCP 帧协议

### 3.1 帧头（24 字节，小端序）
| 偏移 | 长度 | 类型 | 字段 | 说明 |
|---:|---:|---|---|---|
| 0 | 4 | uint32 | magic | 固定 `0x31464449`（ASCII "IDF1" 小端） |
| 4 | 1 | uint8 | version | 协议版本 = 1 |
| 5 | 1 | uint8 | type | 帧类型，见 3.2 |
| 6 | 1 | uint8 | flags | 位标志，见 3.3 |
| 7 | 1 | uint8 | reserved | 保留 = 0 |
| 8 | 8 | int64 | timestamp | Unix 毫秒时间戳 |
| 16 | 4 | uint32 | frameId | 帧序号，单调递增 |
| 20 | 4 | uint32 | payloadLen | 负载字节数 |
| 24 | N | bytes | payload | 负载 |

### 3.2 帧类型 type
| 值 | 名称 | 负载 |
|---:|---|---|
| 0x01 | VIDEO_H264 | Annex-B 格式 H.264（含 SPS/PPS，作为关键帧起始） |
| 0x02 | VIDEO_MJPEG | 单个 JPEG 图像 |
| 0x03 | AUDIO_PCM | 16bit 小端 PCM（采样率/声道见握手，默认 16kHz/单声道） |
| 0x10 | CONTROL | UTF-8 JSON 控制消息 |
| 0x20 | AUTH | 认证请求（保留） |

> 音频帧仅在接收端 hello 声明 `"audio":true`、且发送端开启「声音投屏」时推送；与视频帧共用帧头，`frameId` 同一序列。接收端用环形缓冲吸收网络抖动，积压超上限丢弃最旧数据以控制延迟。

### 3.3 flags 位标志
| 位 | 名称 | 说明 |
|---:|---|---|
| 0 (0x01) | KEYFRAME | H.264 关键帧（含 IDR + SPS/PPS） |
| 1 (0x02) | URGENT | 紧急帧（如分辨率切换后的首帧） |

### 3.4 控制消息（type=0x10，payload 为 JSON）

**握手**
```json
// iPhone/iPad → Windows
{"cmd":"hello","device":"iPad Pro","os":"8.4.1","model":"iPad7,5","cores":4,"mem":3145728000,"screenW":2048,"screenH":1536,"codecs":["h264","mjpeg"],"audio":true,"transport":"wireless","quality":3,"fps":30,"token":""}
// Windows → iPhone/iPad
{"cmd":"hello_ack","codec":"h264","width":1920,"height":1080,"fps":30,"bitrate":4000000,"quality":3,"session":"a1b2c3","ok":true,"audio":true,"audioRate":16000,"audioCh":1,"mode":"仅电脑屏幕","adaptive":true,"input":true}
```
- `model`/`cores`/`mem`（接收端 hello）：由 `sysctlbyname` 读取的硬件型号、CPU 核心数与内存，供发送端按接收端硬件能力分级（高/中/基础）选择初始分辨率、帧率、码率及自适应下限。
- `audio`（接收端 hello）：声明是否支持声音接收。
- `transport`（接收端 hello）：`wired`（USB 有线自动识别）或 `wireless`（无线连接），供发送端区分连接来源。
- `quality`/`fps`（接收端 hello）：接收端「画质/帧率」选项（`quality` 0..5 对应 自适应/流畅720p/标准900p/高清1080p/超清1440p/原画；`fps` 为 0=自适应或 15/20/24/30/60），连接时同步到 Windows 发射端并保持双端下拉框一致。
- `quality`（hello_ack）：发送端当前生效的画质档位；`fps` 为当前实际帧率。
- `audio`/`audioRate`/`audioCh`（hello_ack）：发送端确认是否推音频及格式；三者齐备且 `audio=true` 时才会收到 type=0x03 帧。
- `mode`/`adaptive`/`input`（hello_ack）：投屏模式名称、是否启用网络自适应、是否允许触摸控制电脑（由发送端「更多设置」决定，含熄屏「仅第二屏幕投屏」模式），供接收端运行指示栏显示。
- 投屏模式参考 Win10 投影：`仅电脑屏幕`=整个屏幕（完整虚拟桌面，含主屏与扩展区域）；`扩展`=把接收端作为 Windows 真正的独立扩展显示器：选择该模式时以 64 位管理员权限一次性安装内置 WHQL 签名虚拟显示驱动（Parsec VDD 0.41/0.45）、创建虚拟显示器并按接收端屏幕比例放到主屏右侧设为扩展桌面，与主屏拼接为统一虚拟桌面，鼠标与窗口可跨屏自由移动；采集该显示器完整画面，触摸映射回扩展显示器坐标并在相邻边缘预留跨屏区可将鼠标拖回主屏，可直接把主屏放不下的窗口拖到接收端显示（无额外启动按钮）；`窗口`=所有已打开窗口（含最小化的程序窗口，可择一投屏）；`仅第二屏幕投屏`=仅物理主屏熄屏（跳过虚拟显示器），接收端仍显示整个屏幕。
- 输出分辨率按「投屏源实际物理尺寸 + 系统 DPI 缩放比率 + 画质档位 + 接收端硬件能力」等比自适应（取偶数，不放大超过源尺寸）。清晰度优先自适应：先降帧率（30→24→20→15）保住画面锐度，分辨率倍率下限受硬件档位限制（0.70~0.80），H.264/MJPEG 码率按 `宽×高×帧率×bpp` 动态维持（高配 0.14 / 中配 0.12 / 基础 0.10 bpp），MJPEG 质量不低于 72，避免画面发糊。
- 「仅第二屏幕投屏」通过 `SC_MONITORPOWER` 真实关闭电脑显示器电源；接收端触摸全部经 `SendInput` 注入并携带 `TouchMagic` 标记，全局低层键鼠钩子据此区分「触摸回传」与「电脑本机键鼠硬件」：触摸后合并补发熄屏指令（120ms 节流，不唤醒、不闪屏），仅真实键鼠硬件唤醒并在 30 秒无操作后自动重新熄屏；显卡断电导致采集全黑时复用最近有效画面编码发送，避免接收端闪黑，绝不因黑帧唤醒屏幕。电脑端可按 `Ctrl+Alt+Shift+D` 退出并恢复显示。

**触摸权限即时变更（Windows → iPhone/iPad）**
```json
{"cmd":"input_state","input":false}
```
发送端「更多设置 - 允许触摸控制电脑」在投屏中切换时下发，接收端据此更新触摸回传开关与运行指示。

**心跳**
```json
{"cmd":"ping","t":1710000000000}
{"cmd":"pong","t":1710000000000}
```

**画质/帧率切换（双向）**
```json
{"cmd":"set_quality","quality":3,"fps":30,"adaptive":false}
```
任一端修改画质档位或帧率都会即时下发 `set_quality`，另一端更新本地设置与下拉框并重建编码器，不回发避免循环；`quality` 0..5 与 `fps`（0/15/20/24/30/60）的取值与 `hello` 一致。兼容旧版仅带 `width`/`height` 的 `set_quality`。

**触摸输入（iPad → Windows）** —— 坐标为相对屏幕的归一化值 0..1
```json
{"cmd":"input","x":0.52,"y":0.31,"action":"down|move|up|right|scroll","buttons":1,"dx":0,"dy":0}
```
- `action=down/move/up`：左键按下/移动/抬起
- `action=right`：右键单击（在 x,y 处）
- `action=scroll`：`dx,dy` 为滚动量（像素）

**断开与错误**
```json
{"cmd":"bye","reason":"server_closed"}
{"cmd":"error","code":1001,"msg":"unsupported codec"}
```
- `reason=server_closed`：Windows 端用户点击「断开投屏」，接收端停止自动重连并返回设备主界面；`reason=receiver_closed` 为接收端主动断开。

## 4. 连接状态机

```
   [发现] --TCP connect--> [等待hello] --hello/ack--> [推流中] <--> [心跳]
                                                          |
                                                    超时/断开/bye
                                                          v
                                                   [重连退避 1/2/4/8s]
```

1. 连接建立后 5 秒内未收到 hello → 服务端关闭连接。
2. 心跳周期 2 秒；连续 3 次未收到对端心跳 → 判定断线。
3. 断线后客户端按 1s→2s→4s→8s 指数退避重连；重连成功后重置退避。
4. 服务端在同一时刻只服务一个接收端；新连接会踢掉旧连接。

## 5. 画质与性能基线

| 档位 | 分辨率 | 帧率 | H.264 码率 | MJPEG 质量 |
|---|---|---:|---:|---:|
| 流畅 | 1280×720 | 20 | 1.5 Mbps | 65 |
| 标准 | 1600×900 | 30 | 3 Mbps | 75 |
| 高清 | 1920×1080 | 30 | 5 Mbps | 82 |
| 超清 | 2560×1440 | 30 | 8 Mbps | 88 |

- H.264 Profile 固定 **Baseline**（兼容 iOS 8 VideoToolbox 硬件解码），Level 自动。
- 关键帧间隔 2 秒；分辨率/码率切换时强制关键帧。
- 帧队列深度 1：只编码/发送最新帧，过期帧直接丢弃。

## 6. 有线 / 无线连接说明

- **无线连接**：发射端与接收端在同一网络时，通过 UDP 8899 广播 beacon/peer 自动发现并连接；不在同一网络（跨网段/VLAN 隔离）时，接收端可点右上角「输入 IP」直接输入发射端 IP 与端口连接。
- **有线连接（USB 自动识别）**：用 USB 数据线把 iPhone/iPad 连到 Windows 并信任此电脑后，Windows 通过 WMI 检测到 Apple 移动设备（USB\VID_05AC*），立即在所有网卡上发送 beacon/probe，并在 beacon 中标记 `"usb":true`；接收端切到「有线连接」后收到该 beacon 即自动发起 TCP 连接并上报 `"transport":"wired"`，**无需额外输入 IP**。若设备同时通过 USB 个人热点联网，Windows 也会在 USB 虚拟网卡的定向广播地址上发送 beacon；若广播被完全隔离，仍保留手动输入 IP 作为备用。

## 7. 兼容性矩阵

接收端工程 `TARGETED_DEVICE_FAMILY = "1,2"`，**iPhone/iPod touch 与 iPad 均可安装**；部署目标 iOS 8.0，覆盖 iPadOS 8.4.1 及更高版本。

| iPadOS/iOS | H.264 硬解 | MJPEG 软解 | 触摸回传 | 声音接收 | 说明 |
|---|---|---|---|---|---|
| 8.4.1 ~ 9.x | ✅ VideoToolbox | ✅ | ✅ | ✅ AudioQueue | 最低部署目标 |
| 10.x ~ 12.x | ✅ | ✅ | ✅ | ✅ | 需适配状态栏安全区 |
| 13.x ~ 17.x+ | ✅ | ✅ | ✅ | ✅ | 使用 `@available` 适配新 API |

- 声音接收基于 AudioQueue（iOS 2.0+ 系统 API），iOS 8.4.1 完全支持。
- 连接模式：无线（同网 UDP 自动发现 / 跨网输入发射端 IP）/ 有线（USB 数据线自动识别，无需输入 IP），协议层一致。
