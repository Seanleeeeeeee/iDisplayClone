# 云构建出 IPA 完全指南（Windows 无 Mac 也能出包）

> 目标：在你的 Windows 电脑上开发、测试 `.exe`，把代码推到 Git，由云端 Mac 打包出 `.ipa`。
> 全程不需要你本地有 Mac。本指南从零开始，照着做即可。

---

## 0. 先理解原理（30 秒）

| 产物 | 在哪编译 | 为什么 |
| -- | -- | -- |
| `.exe` | **你的 Windows 本机**，双击 `scripts/build-windows.bat` | 本机 MSBuild 4.8 已验证可编译 |
| `.ipa` | **Codemagic 云端 Mac** | `flutter build ipa` / `xcodebuild` 底层调 Xcode，Apple 只出 macOS 版 Xcode，Windows 物理上无法编译 |

**第一次出包前需要你准备两样东西**（我无法代劳，因为都是你的私有账号）：
1. 一个 **Git 远程仓库**（GitHub / Gitee / GitLab / CNB 任选，推荐 GitHub）
2. 一个 **Apple Developer Program 账号**（个人 ¥688/年，签名 IPA 必需；免费账号无法云构建分发）

准备好了之后，流程是：`本地已 commit` → `push` → `Codemagic 构建` → `下载 IPA`。

---

## 1. 本地仓库已就绪（我已帮你做完）

- 已在 `iDisplayClone/` 建立**独立 Git 仓库**（脱离你主目录那个大仓库）
- 已写好 `.gitignore`（自动排除 `.exe` / 证书 / 编译产物等敏感与无用文件）
- 已完成首次提交，156 个文件，工作区干净
- 当前分支：`master`

你现在要做的就是创建远程仓库并推送。

---

## 2. 创建 Git 远程仓库

### 2.1 推荐：GitHub

1. 打开 https://github.com/new
2. Repository name 填 `iDisplayClone`
3. **重要：不要勾选** `Add a README` / `.gitignore` / `license`——仓库必须是**空的**，否则首次 push 会被拒绝
4. 点 `Create repository`
5. 复制仓库 HTTPS 地址，形如 `https://github.com/你的用户名/iDisplayClone.git`

### 2.2 备选平台

| 平台 | 建仓地址 | 备注 |
| -- | -- | -- |
| Gitee | https://gitee.com/new | 国内快；Codemagic 支持稍弱，可能需要用 CI 兼容方式 |
| GitLab | https://gitlab.com/new | Codemagic 原生支持 |
| CNB | https://cnb.cool | 腾讯 Code Hub，国内快 |

> **Codemagic 对 GitHub / GitLab 支持最完整**，如果只是想尽快出包，优先用 GitHub。

---

## 3. 推送代码（一键脚本）

双击 `scripts/push-to-git.bat`，按提示操作：

1. 输入提交身份（直接回车用默认值即可）
2. 粘贴上一步复制的仓库 HTTPS 地址
3. 首次推送会弹出登录窗口：
   - **GitHub / GitLab**：点浏览器授权登录（Git Credential Manager 会记住，以后免登录）
   - **Gitee / CNB**：用户名 + **访问令牌（Access Token）** 作为密码（不是账号密码）

   > 获取 Token：Gitee 在「设置 → 私人令牌」，CNB 在「个人设置 → Access Token」，勾选 `repo` 权限。

看到 `PUSH OK!` 就成功推送了。

### 3.1 如果脚本报错

| 报错 | 原因 | 解决 |
| -- | -- | -- |
| `remote not empty` | 建仓时勾了 README | 删掉远程 README，或换空仓库 |
| `Authentication failed` | 凭据错误 | GitHub 用浏览器登录；Gitee/CNB 用 Token 不是密码 |
| `could not read Username` | 凭据管理器没弹出 | 手动运行 `git config --global credential.helper manager` 后重试 |
| 网络超时 | 代理/DNS | 确保能访问 github.com（本机已测可连通） |

---

## 4. 配置 Codemagic 云构建

### 4.1 注册并关联仓库

1. 打开 https://codemagic.io/start/ ，用 **GitHub**（或你推代码用的平台）账号登录
2. 点 `Add application`，选择你刚建的 `iDisplayClone` 仓库
3. 项目类型选 **Flutter App**
4. 添加后，Codemagic 会自动扫描仓库根目录的 `codemagic.yaml`（我已配好，含两个 workflow）

### 4.2 配置 Apple 签名（关键，IPA 必需）

> 需要 Apple Developer Program 账号（¥688/年）。免费账号不能用于云构建分发。

**方式 A：上传证书 + Profile（推荐，最稳）**

1. 在 Apple Developer 后台 https://developer.apple.com/account 做两件事：
   - 创建一个 **App ID**，Bundle ID 填 `com.idisplayclone.receiver`（必须与 `codemagic.yaml` 一致）
   - 创建 **Development 证书**（或 Distribution）+ 对应的 **Development Provisioning Profile**，关联上面的 App ID 和你的测试设备 UDID
2. 从 Keychain 把证书导出为 `.p12`（含私钥），下载 `.mobileprovision`
3. 在 Codemagic：Team settings → **Code signing identities**
   - iOS certificates → 上传 `.p12`，填密码和引用名
   - iOS provisioning profiles → 上传 `.mobileprovision`
4. 在项目的 **Environment variables** 添加：
   - `TEAM_ID` = 你的 Apple Team ID（在 Apple Developer 后台 Membership 页可见）
   - `NOTIFY_EMAIL` = 你的邮箱（构建结果通知，可选）

**方式 B：手动签名（不用 Codemagic 证书库）**

如果你更想用环境变量管理，见 `codemagic.yaml` 里 `flutter-ios` workflow 的注释，把 `ios_signing` 块换成 keychain 脚本流程，并把 `CM_CERTIFICATE` / `CM_PROVISIONING_PROFILE` 等 base64 变量配到 Codemagic。

> Base64 编码命令（Windows PowerShell）：
> ```powershell
> [Convert]::ToBase64String([IO.File]::ReadAllBytes("证书.p12")) | Set-Clipboard
> ```

### 4.3 触发第一次构建

1. 在 Codemagic 项目页，点 `Start new build`
2. 选择 workflow：
   - **`flutter-ios`**（推荐，iOS 12+，工程最标准，MJPEG 软解）
   - `native-ios`（覆盖 iPadOS 8.4.1 老系统，H.264 硬解；手写工程未在本机 Mac 验证过）
3. 选 `master` 分支，点 `Start build`

构建过程约 5–15 分钟（云端 Mac）。你会看到四个阶段：拉依赖 → 静态分析 → 测试 → 签名打包。

### 4.4 下载 IPA

构建成功后，在 `Artifacts` 区下载 `.ipa`。点 `Build artifacts` 或配置里填的 `NOTIFY_EMAIL` 会收到下载链接。

安装到 iPad：用 Xcode（连数据线）或 Apple Configurator 或 TestFlight 安装。

---

## 5. 常见问题

| 问题 | 排查 |
| -- | -- |
| `No matching provisioning profile` | App ID / Bundle ID 不一致；profile 没关联设备 UDID；证书过期 |
| `xcode-project use-profiles` 失败 | Codemagic 没找到证书/profile，检查 4.2 上传是否成功 |
| `flutter analyze` 云端失败但本机通过 | 云端 Flutter 版本不同；`codemagic.yaml` 已锁 `flutter: stable`，可改成本机版本 |
| `native-ios` 归档失败 | 手写 pbxproj 未在本机 Mac 验证；优先用 `flutter-ios` workflow |
| 构建成功但装不上 | 免费账号签名 7 天过期；或设备 UDID 没加进 profile |
| 云构建额度用完 | Codemagic 免费额度有限，个人小项目够用；不够可升级或改用本地 Mac |

---

## 6. 以后的日常开发流程（固化成模式）

```
1. Windows 本机开发/改代码
2. 双击 build-windows.bat  →  .exe 本机跑、本机测
3. flutter analyze / flutter test  →  本机静态验证
4. 双击 push-to-git.bat  →  推到 Git
5. Codemagic 自动/手动触发  →  云端出 .ipa
6. 下载 IPA 装 iPad 真机验收
```

这套「Windows 开发测试 + 云构建出 IPA」的模式已沉淀为可复用模板，见 `docs/REUSABLE_PATTERN.md`，以后新软件项目直接套用。
