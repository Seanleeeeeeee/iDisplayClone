#!/bin/bash
# ============================================================
# iDisplayClone - macOS Catalina Xcode 安装辅助脚本
# 在 Mac 上运行（不是 Windows）。帮你检查环境、打开下载页、
# 校验已下载的 .xip、解压安装、配置命令行工具。
# 下载动作必须由你本人用免费 Apple ID 在浏览器完成（本脚本不代下）。
# ============================================================
set -u

# 版本策略：覆盖 iOS 8.4.1 必须用 Xcode 11.7
DEFAULT_VERSION="11.7"
DOWNLOAD_PAGE="https://developer.apple.com/download/more/"

say() { printf '%s\n' "$*"; }
ok()  { printf '[OK] %s\n' "$*"; }
warn(){ printf '[!] %s\n' "$*"; }
err() { printf '[ERROR] %s\n' "$*"; }

say "============================================================"
say " iDisplayClone - Catalina Xcode 安装助手"
say "============================================================"
say ""

# ---- 1. 检查是否 macOS ----
UNAME=$(uname -s 2>/dev/null || echo "unknown")
if [ "$UNAME" != "Darwin" ]; then
  err "当前不是 macOS（检测到 $UNAME）。本脚本必须在 Mac 上运行。"
  say "Windows 上无法安装 Xcode，也无法编译 iOS App。请在你那台 Catalina Mac 上运行本脚本。"
  exit 1
fi

# ---- 2. 检查 macOS 版本 ----
SW_VER=$(sw_vers -productVersion 2>/dev/null || echo "0.0.0")
MAJOR=$(echo "$SW_VER" | cut -d. -f1)
MINOR=$(echo "$SW_VER" | cut -d. -f2)
say "检测到 macOS $SW_VER"

IS_CATALINA=0
if [ "$MAJOR" = "10" ] && [ "$MINOR" -ge 15 ] 2>/dev/null; then
  IS_CATALINA=1
fi
if [ "$IS_CATALINA" -eq 1 ]; then
  ok "Catalina 10.15.x 确认（Xcode 11.7 需 >= 10.15.2，12.4 需 >= 10.15.4）"
else
  warn "当前不是 Catalina（$SW_VER）。Xcode 11.7/12.4 面向 Catalina 设计；"
  warn "若你是更高系统，请确认所选 Xcode 版本兼容性（见 docs/XCODE_INSTALL_CATALINA.md 版本表）。"
fi

# ---- 3. 检查芯片架构（Catalina 只有 Intel Mac）----
ARCH=$(uname -m 2>/dev/null || echo "unknown")
if [ "$ARCH" = "arm64" ]; then
  warn "检测到 Apple Silicon（arm64）。Catalina 无法运行在 Apple Silicon 上，请确认环境。"
else
  ok "架构 $ARCH（Catalina 为 Intel Mac，符合预期）"
fi

# ---- 4. 检查磁盘空间（至少 40GB）----
AVAIL_GB=$(df -g / 2>/dev/null | awk 'NR==2 {print $4}')
if [ -n "${AVAIL_GB:-}" ]; then
  say "根分区可用空间：约 ${AVAIL_GB} GB"
  if [ "$AVAIL_GB" -lt 40 ] 2>/dev/null; then
    warn "可用空间不足 40GB，Xcode 安装包 + 解压 + 缓存可能不够，建议先清理磁盘。"
  else
    ok "磁盘空间充足"
  fi
fi

# ---- 5. 让用户选版本 ----
say ""
say "请选择要安装的 Xcode 版本："
say "  1) Xcode 11.7  —— 覆盖 iOS 8.4.1（老 iPad 测试，推荐）"
say "  2) Xcode 12.4  —— Catalina 最高版，但只支持 iOS 9+（新系统测试）"
printf "输入 1 或 2（默认 1）: "
read -r CHOICE
case "${CHOICE:-1}" in
  2) VERSION="12.4"; XIP="Xcode_12.4.xip" ;;
  *) VERSION="11.7"; XIP="Xcode_11.7.xip" ;;
esac
say "已选择 Xcode $VERSION"

# ---- 6. 打开下载页 ----
say ""
say "------------------------------------------------------------"
say "下一步：用浏览器下载 Xcode $VERSION"
say "------------------------------------------------------------"
if [ "$IS_CATALINA" -eq 1 ] && [ "$MAJOR" = "10" ] && [ "$MINOR" -lt 15 ] 2>/dev/null; then
  warn "系统版本可能过低，请先升级到 10.15.7。"
fi
say "即将打开 Apple 开发者下载页，请："
say "  1) 用【免费 Apple ID】登录（不收费）"
say "  2) 搜索 Xcode，找到 $VERSION，下载 $XIP 到「下载」目录"
say "  3) 下载完成后回到本脚本，输入 y 继续安装"
say ""
say "直链（登录态浏览器打开才有效）："
say "  https://download.developer.apple.com/Developer_Tools/Xcode_${VERSION}/Xcode_${VERSION}.xip"
say ""
printf "现在打开下载页面吗？(y/n，默认 y): "
read -r OPENPAGE
case "${OPENPAGE:-y}" in
  y|Y|yes|YES) open "$DOWNLOAD_PAGE" 2>/dev/null && ok "已打开下载页" || warn "无法自动打开，请手动访问 $DOWNLOAD_PAGE" ;;
  *) say "跳过。稍后可手动访问 $DOWNLOAD_PAGE" ;;
esac

# ---- 7. 等待下载完成并校验 ----
say ""
say "------------------------------------------------------------"
say "下载完成后，本脚本会校验并安装"
say "------------------------------------------------------------"
DOWNLOAD_DIR="$HOME/Downloads"
XIP_PATH="$DOWNLOAD_DIR/$XIP"

# 也接受脚本所在目录 / 当前目录里的 xip
SCRIPT_DIR=$(cd "$(dirname "$0")" 2>/dev/null && pwd)
if [ -f "$SCRIPT_DIR/$XIP" ]; then
  XIP_PATH="$SCRIPT_DIR/$XIP"
elif [ -f "$(pwd)/$XIP" ]; then
  XIP_PATH="$(pwd)/$XIP"
fi

while true; do
  printf "已下载好 $XIP 了吗？(y=校验并安装 / n=还没有 / q=退出): "
  read -r READY
  case "${READY:-n}" in
    y|Y|yes|YES) break ;;
    q|Q|quit|QUIT) say "已退出。下载完成后可重新运行本脚本。" ; exit 0 ;;
    *) say "没关系，请先在浏览器下载 $XIP（约 8-11GB），下好后回来。" ;;
  esac
done

if [ ! -f "$XIP_PATH" ]; then
  err "没找到 $XIP_PATH"
  say "请把下载好的 $XIP 放到「下载」目录，或本脚本所在目录，再重新运行。"
  exit 1
fi

FILE_SIZE=$(du -sh "$XIP_PATH" 2>/dev/null | awk '{print $1}')
ok "找到安装包：$XIP_PATH（大小约 $FILE_SIZE）"

# 用 xip 自带工具校验完整性（file 命令 + 尝试列出内容）
say "正在校验安装包完整性（这一步可能需要 1-2 分钟）..."
if command -v file >/dev/null 2>&1; then
  FILE_TYPE=$(file -b "$XIP_PATH" 2>/dev/null)
  say "文件类型：$FILE_TYPE"
fi
# xip --check 会校验签名与结构，耗时较长；失败不阻断，仅提示
if xip --check "$XIP_PATH" >/dev/null 2>&1; then
  ok "xip 结构校验通过"
else
  warn "xip 无法自动校验（可能文件未完整下载，或签名检查受限）。"
  printf "仍要尝试解压安装吗？(y/n): "
  read -r FORCE
  case "${FORCE:-n}" in
    y|Y|yes|YES) ;;
    *) say "已退出。建议重新下载完整安装包。" ; exit 1 ;;
  esac
fi

# ---- 8. 解压安装 ----
say ""
say "------------------------------------------------------------"
say "开始解压安装（可能需要 10-20 分钟，请耐心等待）"
say "------------------------------------------------------------"
DEST_APP="/Applications/Xcode.app"
if [ -e "$DEST_APP" ]; then
  warn "/Applications/Xcode.app 已存在。"
  printf "要覆盖它吗？(y=覆盖 / n=改名为 Xcode_${VERSION}.app 保留两个版本): "
  read -r OVERWRITE
  case "${OVERWRITE:-n}" in
    y|Y|yes|YES) say "将覆盖现有 Xcode.app" ;;
    *) DEST_APP="/Applications/Xcode_${VERSION}.app"; say "将安装为 $DEST_APP" ;;
  esac
fi

# xip -x 解压到指定目录
TMP_EXTRACT=$(mktemp -d /tmp/xcode-extract.XXXXXX)
say "解压到临时目录：$TMP_EXTRACT"
( cd "$TMP_EXTRACT" && xip -x "$XIP_PATH" ) || { err "解压失败，请重新下载安装包。" ; exit 1; }
ok "解压完成"

if [ ! -d "$TMP_EXTRACT/Xcode.app" ]; then
  err "解压后没找到 Xcode.app，安装中止。"
  exit 1
fi

say "移动 Xcode.app 到 $DEST_APP（可能需要管理员密码）..."
if mv "$TMP_EXTRACT/Xcode.app" "$DEST_APP" 2>/dev/null; then
  ok "已安装到 $DEST_APP"
else
  warn "普通移动失败，尝试 sudo..."
  sudo mv "$TMP_EXTRACT/Xcode.app" "$DEST_APP" || { err "安装失败。" ; exit 1; }
  ok "已安装到 $DEST_APP"
fi
rm -rf "$TMP_EXTRACT" 2>/dev/null || true

# ---- 9. 配置命令行工具 ----
say ""
say "------------------------------------------------------------"
say "配置命令行工具"
say "------------------------------------------------------------"
# 如果装的是非默认名，路径相应变化
DEV_DIR="$DEST_APP/Contents/Developer"
printf "设为默认命令行工具并同意许可？(y/n，默认 y): "
read -r SETCLT
case "${SETCLT:-y}" in
  y|Y|yes|YES)
    sudo xcode-select -s "$DEV_DIR" && ok "命令行工具已指向 $DEV_DIR"
    sudo xcodebuild -license accept 2>/dev/null && ok "已同意许可协议" || warn "请手动运行 sudo xcodebuild -license accept"
    ;;
  *) say "跳过。稍后可手动运行：sudo xcode-select -s $DEV_DIR" ;;
esac

# ---- 10. 验证 ----
say ""
say "------------------------------------------------------------"
say "安装结果验证"
say "------------------------------------------------------------"
if command -v xcodebuild >/dev/null 2>&1; then
  xcodebuild -version 2>/dev/null || warn "xcodebuild 未就绪，可能需要重启终端或重新登录。"
else
  warn "当前 shell 找不到 xcodebuild，请重开终端再试。"
fi

say ""
say "============================================================"
ok "安装流程结束"
say "下一步：按 docs/FREE_DEVICE_DEBUG.md 用免费 Apple ID 签名，装到 iPad 真机。"
say "提醒：Xcode ${VERSION} 的签名 App 7 天过期，到期重跑一次即可。"
say "============================================================"
