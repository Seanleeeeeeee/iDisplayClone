# 免费真机调试指南（不花 688，用自己的 Apple ID）

> 目标：开发阶段把 App 装到**你自己的 iPad** 真机上调试，**不需要付费开发者账号**。
> 前提：需要一台 **Mac**（借一台也行）+ 一根数据线 + 你的普通 Apple ID（免费的即可）。

---

## 0. 免费方案的能做什么 / 不能做什么

来自 Apple 官方（developer.apple.com 开发者账户概览）：

| 能力 | 免费 Apple ID（Personal Team） |
| -- | -- |
| 在自己 iPad 上真机运行 App | ✅ 可以 |
| 有效期 | ⚠️ **7 天**（到期需重新编译安装） |
| 设备数量 | 最多 3 台设备 |
| 每设备安装 App 数 | 最多 3 个 |
| App ID 数量 | 最多 10 个（7 天过期） |
| TestFlight / App Store 上架 | ❌ 不行（要付费） |
| 推送通知 / IAP / iCloud / Apple Pay 等能力 | ❌ 不行（本项目用不到，无影响） |

**结论**：投屏 App 用不到那些受限能力，**免费方案完全够开发调试用**。等你测试流程跑通、确认要上架了，再花 688 注册也不迟。

---

## 1. 三条路怎么选（按你现有条件）

| 你的条件 | 用哪条 | 成本 |
| -- | -- | -- |
| 只有 Windows（现在） | **网页预览**（`preview/index.html`） | 0 |
| 能借到 Mac + 有 iPad | **本指南：免费真机调试** | 0 |
| 无 Mac，但想在真机看 | 云构建（Codemagic）——但**云签名必须付费账号** | 688/年 |
| 测试通过，要上架 | 注册付费账号 + TestFlight/App Store | 688/年 |

> 关键：**云构建（Codemagic）无法用免费账号签名**——因为云端签名需要 Distribution 证书和 Provisioning Profile，这些只有付费账号能生成。所以免费真机调试必须在**本地 Mac + Xcode** 上做。

---

## 2. 免费真机调试步骤（在 Mac 上做）

### 2.1 准备
- 一台 Mac，装好 **Xcode**（Mac App Store 免费下载）
- 你的 iPad，用数据线连到 Mac
- 一个普通 Apple ID（你平时用的 iCloud 账号即可，不用注册开发者）

### 2.2 Xcode 登录 Apple ID（启用 Personal Team）
1. 打开 Xcode → 菜单 `Xcode` → `Settings…`（旧版叫 Preferences）→ `Accounts`
2. 点左下角 `+` → `Apple ID` → 登录你的 Apple ID
3. 登录后会出现一个团队，名字是你的名字 + `(Personal Team)`——这就是免费团队

### 2.3 用 Flutter 版工程安装（推荐，iOS 12+）
```bash
# 在 Mac 上，进入工程目录
cd iDisplayClone/flutter_receiver
flutter pub get

# 列出已连接的设备，确认你的 iPad 出现
flutter devices

# 直接用免费签名安装到 iPad（会自动用 Personal Team）
flutter run -d <你的iPad设备ID>
```
- 首次运行 Xcode 会提示代码签名问题，按提示登录 Apple ID 即可
- `flutter run` 会自动用免费 Personal Team 签名，7 天有效
- 如果 bundle id 冲突，改一个唯一的：`flutter run --bundle-id com.你的名字.idisplayclone`

### 2.4 用原生 OC 版工程安装（覆盖 iPadOS 8.4.1 老系统）
1. 用 Xcode 打开 `ipad/iDisplayReceiver/iDisplayReceiver.xcodeproj`
2. 选中 Target `iDisplayReceiver` → `Signing & Capabilities`
3. 勾选 `Automatically manage signing`
4. `Team` 下拉选你的 `(Personal Team)`
5. `Bundle Identifier` 改成唯一的，如 `com.你的名字.idisplayreceiver`
6. 数据线连 iPad，顶部设备下拉选你的 iPad，点 `▶ Run`（Cmd+R）

### 2.5 在 iPad 上信任开发者（首次必须）
首次安装后打开 App 会提示"不受信任的开发者"：
1. iPad `设置` → `通用` → `VPN 与设备管理`（旧版叫"描述文件与设备管理"）
2. 点你的 Apple ID → 点 `信任 "你的 Apple ID"`
3. **iOS 16+**：还需 `设置` → `隐私与安全性` → `开发者模式` → 开启（会重启）

完成后 App 就能正常打开了。

---

## 3. 7 天到期后怎么办

免费签名 7 天后 App 会打不开（提示 "Unable to Verify App"）。解决办法：
- 数据线连回 Mac，重新 `flutter run` 或 Xcode `Cmd+R` 装一次即可
- App 数据会保留，不用重新开始
- 开发阶段建议每隔几天重装一次，或干脆保持 Mac 连接

---

## 4. 本机调试的完整闭环（零成本）

```
Windows 本机:
  1. 运行 iDisplaySender.exe（TCP 8900）
  2. 双击 preview/index.html 看界面效果（模拟模式）
  3. 或双击 scripts/start-preview.bat 用真实连接看本机投屏

Mac（借来的）:
  4. 用免费 Apple ID + Xcode 把接收端装到 iPad（本指南）
  5. iPad 和 Windows 同 Wi-Fi，真机验收投屏/触摸/稳定性

测试全部通过后:
  6. 再决定花 688 注册开发者账号 → Codemagic 云构建 → TestFlight 上架
```

---

## 5. 常见问题

| 问题 | 解决 |
| -- | -- |
| `flutter run` 报签名错误 | Xcode Settings → Accounts 确认 Apple ID 已登录；首次需联网生成免费证书 |
| iPad 连不上 Mac | 换数据线；iPad 弹"信任此电脑"要点信任；解锁 iPad |
| Bundle ID 冲突 | 改成唯一值，如 `com.你的名字.idisplayclone` |
| 打不开"开发者模式" | iOS 16+ 必须开启，设置→隐私与安全性→开发者模式 |
| 云构建想用免费账号 | 做不到，云签名必须付费账号；免费只能在本地 Mac |
| 装了 3 个 App 装不下 | 免费账号每设备最多 3 个，删掉旧的两个再装 |

---

## 6. 一句话总结

**现在**：Windows 网页预览看效果 + 本机跑 exe，零成本。
**要真机**：借台 Mac，用免费 Apple ID 装到 iPad，7 天重装一次，零成本。
**要上架**：测试通过后花 688，走 Codemagic 云构建 + TestFlight。
