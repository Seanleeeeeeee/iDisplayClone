# macOS Catalina 安装 Xcode + 免费真机调试（零成本）

> 目标：在 **macOS Catalina 10.15.x** 上装好 Xcode，用**免费 Apple ID** 把 iDisplayReceiver 装到 iPad 真机调试，**不花 688 元**、不注册付费开发者账号。
> 适用工程：`iDisplayClone/ipad/iDisplayReceiver`（原生 OC，部署目标 iOS 8.0）。

---

## 0. 先选对版本（最关键，选错白装）

苹果官方 Release Notes 明确写了设备调试支持范围：

| Xcode | Catalina 可装 | 设备调试最低 iOS | 部署目标下限 | 覆盖 iPadOS 8.4.1 |
|---|---|---|---|---|
| **11.7** ✅ 推荐 | ✅ 需 10.15.2+ | **iOS 8** | iOS 8 | **✅ 能** |
| 12.4 | ✅ 需 10.15.4+ | iOS 9 | iOS 9 | ❌ 不能 |
| 12.5.1+ | ❌ 需 Big Sur 11+ | — | — | — |

依据（苹果官方原文）：
- Xcode 11.7 Release Notes：「Xcode 11.7 支持 **iOS 8 及更高版本**…的设备调试。Xcode 11.7 需要运行 macOS Catalina 10.15.2 或更高版本的 Mac。」
- Xcode 12 Release Notes：「Xcode 12 支持 **iOS 9 及更高版本**…的设备调试。」Xcode 12 把部署目标下限提到了 iOS 9，编出的包**装不到 iOS 8.x 设备**。

**结论：**
- 你的测试机如果是 **iPadOS/iOS 8.4.1 → 必须装 Xcode 11.7**。
- 如果测试机是较新系统（iOS 13+）且暂时不测老系统 → 12.4 也行，但**它覆盖不了老 iPad**。
- 两个都装也可以（见第 5 节多版本共存），用 `xcode-select` 切换。

本指南以 **Xcode 11.7** 为主线，12.4 作为备选一并给出链接。

---

## 1. 下载前准备

1. **确认系统版本**：左上角  →「关于本机」，确认是 `macOS Catalina 10.15.x`。
   - 11.7 需 ≥ 10.15.2；12.4 需 ≥ 10.15.4。低于就先在「系统偏好设置 → 软件更新」升级到 10.15.7。
2. **磁盘空间**：安装包约 8–11 GB，解压后约 30 GB，加上缓存与模拟器建议**预留 40 GB 以上**。
3. **网络**：建议有线或稳定 Wi-Fi。浏览器下载 `.xip` 一般支持断点续传；Apple 服务器对大文件偶发限速，断了就续传，别反复从头下。
4. **Apple ID**：任意**免费** Apple ID 即可，**不需要**加入付费开发者计划。

---

## 2. 下载 Xcode（两种方式）

### 方式 A：开发者网站下载 `.xip`（推荐，可精确选版本）

1. 在 Mac 的 Safari/Chrome 打开：**https://developer.apple.com/download/more/**
2. 用你的**免费 Apple ID** 登录（首次会要求同意协议，勾选同意即可，不收费）。
3. 页面搜索框输入 `Xcode`，在列表里找到并下载：
   - **Xcode 11.7**（覆盖 iOS 8.4.1，推荐）→ `Xcode_11.7.xip`
   - Xcode 12.4（备选）→ `Xcode_12.4.xip`
4. 下载到「下载」文件夹，耐心等（8–11 GB）。

> 直链（**必须登录后**浏览器才给下载，未登录会跳转到 `/unauthorized/`，直接复制到下载器会失败）：
> - `https://download.developer.apple.com/Developer_Tools/Xcode_11.7/Xcode_11.7.xip`
> - `https://download.developer.apple.com/Developer_Tools/Xcode_12.4/Xcode_12.4.xip`

### 方式 B：Mac App Store（简单，但版本不可控）

1. 打开 App Store，搜索 `Xcode`，获取。
2. **注意**：App Store 只会给当前系统兼容的**最新**版本，在 Catalina 上通常是 **12.4**，**无法选 11.7**。所以如果你要测 iOS 8.4.1，请走方式 A。
3. App Store 下载会存到「应用程序」文件夹，无需手动解压。

> 配套脚本 `scripts/install-xcode-catalina.sh` 会自动打开方式 A 的下载页，并在你下载完成后接手校验、解压、安装、配置命令行工具。

---

## 3. 安装

**方式 A 下载的 `.xip`：**

1. 在「下载」里双击 `Xcode_11.7.xip`，系统会用 Archive Utility 自动解压（约 10–20 分钟，看磁盘速度）。
2. 解压出 `Xcode.app`，拖进「应用程序」文件夹。
3. 首次启动：在「应用程序」里右键 `Xcode` →「打开」（绕过「无法验证开发者」弹窗），弹窗里再点「打开」。
4. 按提示安装组件、同意许可协议，等它跑完。

**方式 B（App Store）**：下载完直接在「应用程序」里启动即可。

**配置命令行工具（工程脚本会用到）：**
```bash
# 指定 Xcode 的命令行工具（把路径换成你装的版本）
sudo xcode-select -s /Applications/Xcode.app/Contents/Developer
# 同意许可
sudo xcodebuild -license accept
# 验证
xcodebuild -version
```
输出应显示 `Xcode 11.7` 或 `12.4`。

---

## 4. 免费 Apple ID 真机调试（签名到 iPad）

Xcode 装好后，按项目的 **`docs/FREE_DEVICE_DEBUG.md`** 操作，核心步骤：

1. Xcode → Preferences → Accounts → `+` → Apple ID → 用**免费** Apple ID 登录。
2. iPad 用数据线连 Mac，Xcode → Window → Devices and Simulators，选中 iPad。
3. 打开 `ipad/iDisplayReceiver/iDisplayReceiver.xcodeproj`，Target → Signing：
   - Team 选你刚登录的 **Personal Team（个人团队）**；
   - Bundle Identifier 改成**全局唯一**的（如 `com.你的名字.idisplayclone`），免费签名对重名敏感。
4. 选你的 iPad 作为运行目标，点 ▶️ 运行。首次需在 iPad 上：
   - 设置 → 通用 → 描述文件与设备管理 → 信任你的开发者证书；
   - iOS 16+ 还需：设置 → 隐私与安全性 → 开发者模式 → 开启（重启）。
5. 免费签名限制：**App 7 天过期**、**每台设备最多 3 个 App**、**不能用 TestFlight/上架**。开发调试够用，过期重跑一次即可。

---

## 5. 多版本共存（可选）

如果同时装了 11.7 和 12.4，把它们命名区分：
```bash
# 假设 /Applications/Xcode.app 是 11.7，/Applications/Xcode12.4.app 是 12.4
sudo xcode-select -s /Applications/Xcode.app/Contents/Developer       # 切到 11.7（测老 iPad）
sudo xcode-select -s /Applications/Xcode12.4.app/Contents/Developer   # 切到 12.4（测新系统）
xcodebuild -version   # 确认当前生效版本
```

---

## 6. 常见问题

| 问题 | 处理 |
|---|---|
| 下载到 95% 报错 / 极慢 | 浏览器下载支持断点续传，别取消；换有线网络；避开高峰；必要时夜间挂机。 |
| 未登录点直链跳到 `unauthorized` | 正常，必须先登录 developer.apple.com 再点，或用登录态的浏览器打开。 |
| 双击 `.xip` 提示「无法验证」 | 右键 → 打开，二次确认里再点「打开」。 |
| 编译报 deployment target 8.0 不支持 | 说明你用了 Xcode 12.x；测 iOS 8.4.1 请切到 11.7（见第 5 节）。 |
| 免费签名提示「App 数量已达上限」 | 删除 iPad 上用免费账号签的其他 App，或 Xcode → Devices → 移除旧描述文件。 |
| 运行提示「不受信任的企业级开发者」 | iPad 设置 → 通用 → 描述文件与设备管理 → 信任证书。 |

---

## 7. 与整个项目流程的关系

- **Windows 本机**：已完成开发、编译、启动验证 `.exe`（`build-windows.bat`）。
- **零成本预览**：`preview/index.html` 双击即可在浏览器看接收端界面效果。
- **真机调试（本指南）**：Mac + 免费 Apple ID + Xcode 11.7，装到 iPad 验证投屏链路。
- **上架（以后）**：确认测试通过、愿意付费后，再走 `docs/CLOUD_BUILD_GUIDE.md` 的 Codemagic 云构建 + 付费账号签名。**现在不用管这一步。**
