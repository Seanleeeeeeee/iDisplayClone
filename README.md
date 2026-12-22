# iDisplayClone — Windows 投屏到 iPad

参考 iDisplay 设计的无线/有线投屏软件：**Windows 端采集屏幕并编码推流，iPad 端全屏接收并可触摸回传控制电脑**。提供两条 iPad 端路线：

| 路线 | 工程 | 系统覆盖 | 编码 | 状态 |
| -- | -- | -- | -- | -- |
| **原生 OC**（推荐，覆盖老系统） | `ipad/iDisplayReceiver/` | **iPadOS 8.4.1 ~ 最新** | H.264 硬解 + MJPEG | 完整 |
| **Flutter 版** | `flutter_receiver/` | iOS 12+ | MJPEG 软解 | 完整（analyze + 7/7 测试通过） |

应用图标已配齐（投屏悬浮窗风格，蓝紫渐变），见 `assets/`。

---

## 一、先读：关于 .exe 和 .ipa

- **Windows `.exe`**：已在本机用 MSBuild 4.8 成功编译并实测启动，产物在
  `windows/iDisplaySender/bin/Release/iDisplaySender.exe`（可直接双击运行）。
  重编译：双击 `scripts/build-windows.bat`（已修复闪退，跑完会停住显示结果）。
- **iPad `.ipa`**：**无法在 Windows 本机产出**。`flutter build ipa` 和原生 `xcodebuild`
  底层都依赖 Xcode，Apple 从未发布 Windows 版 Xcode。网上所谓「Windows 一键出 IPA」
  要么偷偷转到云端 Mac，要么只能出无法安装的调试包。真实可行路径只有两条：
  1. 在 **Mac** 上跑 `scripts/build-ipad.sh`（原生）或 `scripts/build-flutter-ipad.sh`（Flutter）；
  2. 用 **Codemagic 云构建**（配置见 `codemagic.yaml`），代码推到 Git 仓库，云端 macOS runner 出包。
- **真机测试**未在此环境完成（无 iPad）。协议层已做字节级自检，真机清单见 `tests/TEST_PLAN.md`。

---

## 二、功能与界面

### Windows 发送端（WPF，深色界面，仿 iDisplay）
- 左栏：自动发现的设备列表 + 手动 IP 直连；中栏：状态/分辨率/连接控制
- 右栏：画质档位、编码方式（H.264/MJPEG）、帧率、鼠标指针、触摸控制开关
- 底栏：实时 FPS / 码率、运行日志
- 稳定性：2 秒心跳、6 秒超时、1/2/4/8 秒指数退避重连、帧队列深度 1

### iPad 接收端
- 设备发现（UDP 广播）+ 手动连接（有线/广播隔离），全屏等比渲染
- 原生 OC：VideoToolbox H.264 硬解（iOS 8+）+ MJPEG 软解回退；触摸回传（点击/拖动/长按右键/双指滚动）
- Flutter 版：MJPEG 软解（Dart `instantiateImageCodec`）+ 触摸手势回传 + 协议/发现/重连，界面 Material 3

---

## 三、技术架构

```
屏幕采集(GDI) → 缩放 → 编码(H.264 MF / MJPEG) → TCP 推流
                                                   ↓
                           iPad: TCP 收帧 → 解码(VT/JPEG) → 全屏渲染
                                                   ↓
                           触摸 → 归一化坐标 → TCP 回传 → Windows 鼠标注入
```
- 协议：自定义 IDP/1，24 字节帧头 + 负载，小端序，详见 `PROTOCOL.md`。
- 发现 UDP 8899；传输 TCP 8900（`TCP_NODELAY`）。
- 画质基线：流畅 1280×720@20 / 标准 1600×900@30 / 高清 1920×1080@30 / 超清 2560×1440@30。
- H.264 固定 Baseline Profile 兼容老设备；编码不可用自动回退 MJPEG。

---

## 四、构建步骤

### 4.1 Windows 生成 .exe（本机已验证）
双击 `scripts/build-windows.bat` → 产物 `windows/iDisplaySender/bin/Release/iDisplaySender.exe`。
（需 .NET Framework 4.5+，Win7~11 自带；本机 MSBuild 4.8 实测编译通过并成功启动。）

### 4.2 iPad 原生版生成 .ipa（在 Mac 上，覆盖 iPadOS 8.4.1）
```bash
sudo xcode-select -s /Applications/Xcode.app
TEAM_ID=你的TeamID bash scripts/build-ipad.sh
```
脚本会自动检测签名证书、生成 AppIcon 图标、动态写入 teamID。产物 `build/ipa/iDisplayReceiver.ipa`。
不传 TEAM_ID 时脚本会尝试从本机证书自动提取；也可在 Xcode > Settings > Accounts 登录账号。

### 4.3 iPad Flutter 版生成 .ipa（在 Mac 上，iOS 12+）
```bash
# 需先安装 Flutter SDK 与 Xcode，flutter doctor 的 iOS 一栏全绿
TEAM_ID=你的TeamID bash scripts/build-flutter-ipad.sh
```
产物 `build/ipa/flutter/iDisplayClone.ipa`。Windows 本机已验证：`flutter analyze` 无问题、`flutter test` 7/7 通过。

### 4.4 云构建（无 Mac 也可出 IPA）
完整步骤见 **[docs/CLOUD_BUILD_GUIDE.md](docs/CLOUD_BUILD_GUIDE.md)**。快速流程：
1. 建空 Git 仓库（GitHub 推荐）→ 双击 `scripts/push-to-git.bat` 推送
2. Codemagic 关联仓库 → 配 Apple 签名（证书+Profile，Bundle ID `com.idisplayclone.receiver`）
3. 选 `flutter-ios` workflow 触发构建 → 下载 `.ipa`

仓库已配好 `codemagic.yaml`（两个 workflow：Flutter 版 / 原生 OC 版）和一键推送脚本。

> **以后所有软件项目都按这套「Windows 开发测试 + 云构建出包」模式**，见
> **[docs/REUSABLE_PATTERN.md](docs/REUSABLE_PATTERN.md)**。

---

## 五、使用流程
1. 电脑运行 `iDisplaySender.exe`（防火墙放行 8899/8900）。
2. iPad 打开接收端等待发现电脑：无线需同 Wi-Fi；有线用 USB 网络共享/USB 转以太网同网段，找不到就「手动连接」输 IP。
3. 点电脑名开始投屏；画质在 Windows 端右栏切换（部分变更下次连接生效）。

---

## 六、目录结构
```
iDisplayClone/
├─ PROTOCOL.md / README.md
├─ assets/                       应用图标
│  ├─ gen_icon.py                图标生成脚本（Pillow，4x 超采样）
│  ├─ master-1024.png           主图标
│  └─ out/                       全平台尺寸（iOS/Windows ico/Android）
├─ windows/iDisplaySender/       Windows WPF 发送端源码
├─ ipad/iDisplayReceiver/        原生 OC 接收端源码（含 Assets.xcassets/AppIcon）
├─ flutter_receiver/             Flutter 接收端源码（iOS/Android 图标已配）
├─ scripts/
│  ├─ build-windows.bat          一键构建 exe（已修复闪退）
│  ├─ push-to-git.bat            一键推送到 Git 仓库
│  ├─ build-ipad.sh              原生 ipa 构建（自动签名/图标）
│  ├─ build-flutter-ipad.sh      Flutter ipa 构建
│  ├─ gen_xcodeproj.py           Xcode 工程生成器（含 AppIcon 资源）
│  ├─ gen_icon.py                图标生成脚本
│  ├─ check_xcodeproj.py         pbxproj 结构自检
│  └─ exportOptions.plist        导出配置模板
├─ preview/
│  └─ index.html                 零成本网页预览（模拟+真实连接）
├─ docs/
│  ├─ CLOUD_BUILD_GUIDE.md       从零到出 IPA 完整指南
│  ├─ FREE_DEVICE_DEBUG.md       免费 Apple ID 真机调试指南
│  └─ REUSABLE_PATTERN.md        可复用的 Windows 开发+云构建模式
├─ codemagic.yaml                云构建配置（双 workflow，已严格校验）
└─ tests/
   ├─ protocol_selftest.py       协议自检（Python，7/7 通过）
   ├─ widget_test.dart           Flutter 协议+界面测试（7/7 通过）
   └─ TEST_PLAN.md               真机测试清单
```

---

## 六点五、开发阶段零成本预览（未上架前）

还没准备上架、不想花 688 时，用这两种方式看效果，**都不需要付费账号**：

1. **网页预览（最快，就在 Windows）**：双击 `preview/index.html` 在 Chrome 打开，1:1 复刻接收端界面，默认「模拟演示」显示动态 Windows 桌面（时钟/鼠标/窗口都在动）。切到「真实连接」并运行 `scripts/start-preview.bat`（启动 WS 桥接 + 打开页面），可看本机真实投屏画面。
2. **免费真机调试（需借一台 Mac）**：用免费 Apple ID + Xcode 把 App 装到自己的 iPad，7 天有效期。详见 [docs/FREE_DEVICE_DEBUG.md](docs/FREE_DEVICE_DEBUG.md)。

> 云构建 Codemagic 出 IPA **必须付费账号**（云端签名需 Distribution 证书）；免费账号只能在本地 Mac 真机调试。测试通过后再考虑注册付费账号上架。

---

## 七、已知限制
- **H.264 硬编码**依赖 Windows Media Foundation；缺失时自动回退 MJPEG。
- **采集用 GDI**：兼容性最好但非硬件级超低延迟；更低延迟可扩展 Desktop Duplication。
- **Flutter 版 H.264**：当前走 MJPEG 软解；H.264 硬解请用原生 OC 工程（覆盖老系统更稳）。
- **iOS 签名**：免费账号签名的 ipa 有效期 7 天；企业账号/TestFlight 无此限制。
- **AP 隔离**：公共 Wi-Fi 可能阻断发现，用「手动连接」或改有线。
- **真机未验证**：请按 `tests/TEST_PLAN.md` 逐项验收。
