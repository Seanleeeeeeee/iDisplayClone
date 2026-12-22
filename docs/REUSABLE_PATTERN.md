# 可复用模式：Windows 开发测试 + 云构建出 .exe / .ipa

> 用户明确要求：**以后开发软件都按这个模式，在 Windows 平台完成开发、测试 .exe 和 .ipa**。
> 本文档把这个模式抽象成标准流程，供以后每个软件项目直接套用。

---

## 一、模式总览

```
┌───────────────────── Windows 本机（开发 + 测试） ─────────────────────┐
│  写代码 → 本机编译 .exe → 本机启动验证 → 本机静态分析/单元测试        │
└───────────────────────────────┬──────────────────────────────────────┘
                                │ git push
                                ▼
┌───────────────────── 云端 macOS runner（出包） ──────────────────────┐
│  Codemagic 拉代码 → 签名 → 打包 .ipa → 产物下载 → 真机验收            │
└──────────────────────────────────────────────────────────────────────┘
```

**核心事实（不可绕过）**：
- `.exe`：Windows 本机 MSBuild 可直接编译（需装 VS Build Tools 或本机已有 MSBuild）。
- `.ipa`：只能 macOS + Xcode 编译，Windows 本机物理上做不到。**云构建是唯一现实路径**（或自己有 Mac）。

---

## 二、新项目标准目录骨架

```
ProjectName/
├─ .gitignore              # 排除产物/证书/凭据（务必先建，再 git init）
├─ README.md               # 功能/构建/使用/限制
├─ PROTOCOL.md             # 若有跨端通信，先定协议契约
├─ windows/                # Windows 端源码（.exe）
├─ mobile/                 # 移动端源码（iPad/iPhone）
├─ assets/                 # 图标源 + 生成脚本 + 全平台尺寸
├─ scripts/
│  ├─ build-windows.bat    # CRLF + 纯ASCII + pause，本机一键出 exe
│  ├─ push-to-git.bat      # CRLF + 纯ASCII + pause，一键推送
│  ├─ gen_icon.py          # 程序化图标生成（Pillow，4x 超采样）
│  └─ check_*.py           # 构建前结构自检脚本
├─ tests/
│  ├─ *_selftest.py        # 纯 Python 协议/逻辑自检（本机可跑）
│  └─ TEST_PLAN.md         # 真机验收清单
├─ docs/
│  ├─ CLOUD_BUILD_GUIDE.md # 从零到出包步骤
│  └─ REUSABLE_PATTERN.md  # 本模式文档
└─ codemagic.yaml          # 云构建配置（放仓库根）
```

---

## 三、标准执行清单（每个项目照做）

### 阶段 1：项目初始化
- [ ] 先写 `.gitignore`（证书 `*.p12 *.p8 *.mobileprovision`、产物 `build/ bin/ obj/ *.exe *.ipa`、凭据 `exportOptions.plist`）
- [ ] `git init` 建立**独立仓库**（注意别被用户主目录的大仓库吞掉）
- [ ] `git config core.autocrlf false`（脚本行尾原样保留）
- [ ] 写协议契约文档（多端项目）

### 阶段 2：Windows 端开发与测试
- [ ] 实现功能，本机编译出 `.exe`
- [ ] **实际启动 exe 验证**（用 `Start-Process -PassThru` + 等几秒看进程存活，别只看编译成功）
- [ ] 查 `.NET Runtime` 事件日志确认无启动崩溃
- [ ] 纯 Python 协议自检（字节级验证，本机可跑，不依赖真机）

### 阶段 3：图标与应用标识
- [ ] 用 `gen_icon.py` 程序化绘制主图标（省 AI 积分、多尺寸一致、小尺寸清晰）
- [ ] 导出全平台尺寸，接入各工程 asset catalog / mipmap

### 阶段 4：移动端工程
- [ ] 需要覆盖老系统（如 iOS 8）→ 原生 Objective-C/UIKit（部署目标设低）
- [ ] 新系统 + 快速迭代 → Flutter（注意 Flutter 最低 iOS 12）
- [ ] 签名配置不要写死 teamID，运行时/云端动态注入

### 阶段 5：Git 与云构建
- [ ] `codemagic.yaml` 放仓库根，用官方 `ios_signing` + `xcode-project use-profiles`
- [ ] 写一键推送脚本（CRLF、纯 ASCII、每路径 pause、凭据管理器）
- [ ] 首次提交 → 建空远程仓库 → 推送 → Codemagic 关联 → 配签名 → 出包

---

## 四、本机环境注意事项（这台 Windows 电脑）

| 项 | 状态 | 说明 |
| -- | -- | -- |
| Git | 2.55 可用 | 内置 PortableGit，含 Git Credential Manager |
| Git 全局身份 | **未配置** | 需在仓库级或脚本里设置 user.name/email |
| gh CLI | 未安装 | 用浏览器/GCM 登录即可，不必装 |
| SSH key | 无 | 用 HTTPS + Token 推送，不用 SSH |
| 用户主目录 `C:/Users/Sean/` | 是个 Git 仓库 | 项目必须建独立 `.git`，否则被吞 |
| Flutter | 3.50.3 已装 | `flutter analyze` / `flutter test` 本机可跑 |
| Visual Studio | 未安装 | Windows 端用 MSBuild 4.8 编译 .NET WPF 可行 |
| Xcode / macOS | 无 | IPA 必须走 Codemagic 云构建 |

---

## 五、脚本编写硬规则（血泪教训）

1. **`.bat` 必须 CRLF 行尾**：LF 会让 `cmd.exe` 的多行 `if (...)` 块解析错乱而闪退。写完用 Python 转换并校验。
2. **`.bat` 提示用纯 ASCII**：中文在 cmd 默认代码页会乱码。
3. **`.bat` 每个退出路径都要 `pause`**：否则双击后窗口一闪，看不到结果。
4. **`.sh` 保持 LF**：Unix 脚本用 LF，别被 CRLF 污染。
5. **WPF 初始化顺序**：`InitializeComponent()` 期间控件事件就会触发，事件处理器若依赖 `_settings` 等字段，必须加 `_initialized` 守卫，否则启动即 `NullReferenceException`。
6. **C# interop**：`static readonly Guid` 不能作 `ref` 参数，去掉 `readonly`；`0x80000000` 常量赋给 int 要 `unchecked((int)...)`。

---

## 六、Codemagic 云构建要点（已验证的官方写法）

```yaml
environment:
  ios_signing:
    distribution_type: development   # 或 app_store / ad_hoc / enterprise
    bundle_identifier: com.example.app   # 必须和证书 profile 的 App ID 一致
scripts:
  - script: xcode-project use-profiles --archive-method development
    # use-profiles 自动生成 ~/export_options.plist，无需手写 teamID
  - script: flutter build ipa --release --export-options-plist "$HOME/export_options.plist"
artifacts:
  - build/ios/ipa/*.ipa
```

- ❌ 过时写法：`environment.signing.certs.distribution_certificate: $P12_CERT`（已废弃）
- ✅ 现行写法：`environment.ios_signing` 或 Codemagic UI 的 Code Signing Identities
- Flutter 版工程最标准，优先用它出包；手写 pbxproj 的原生工程风险高，作为备选。
