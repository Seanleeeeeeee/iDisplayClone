#!/bin/bash
# ============================================================
#  iPad 接收端一键构建脚本（必须在 macOS + Xcode 上运行）
#  输出：build/ipa/iDisplayReceiver.ipa
#  前提：安装 Xcode，并在 Xcode > Settings > Accounts 登录 Apple 开发者账号
#  用法：
#    bash build-ipad.sh                       # 用自动签名
#    TEAM_ID=XXXXXXXXXX bash build-ipad.sh    # 指定 Team ID
# ============================================================
set -e

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJ_DIR="$ROOT/ipad/iDisplayReceiver"
PROJ="$PROJ_DIR/iDisplayReceiver.xcodeproj"
OUT_DIR="$ROOT/build/ipa"
mkdir -p "$OUT_DIR"

echo "[1/5] 检查环境..."
if ! command -v xcodebuild >/dev/null 2>&1; then
  echo "[错误] 未找到 xcodebuild。请在 macOS 安装 Xcode 后执行："
  echo "        sudo xcode-select -s /Applications/Xcode.app"
  exit 1
fi
xcodebuild -version

echo "[2/5] 检查签名证书..."
security find-identity -v -p codesigning || true

# 若未指定 TEAM_ID，尝试从签名证书里自动取一个 Team ID
TEAM_ID="${TEAM_ID:-}"
if [ -z "$TEAM_ID" ] || [ "$TEAM_ID" = "YOUR_TEAM_ID" ]; then
  TEAM_ID=$(security find-identity -v -p codesigning 2>/dev/null \
    | grep -oE '\([A-Z0-9]{10}\)' | head -1 | tr -d '()' || true)
fi
if [ -z "$TEAM_ID" ]; then
  echo "[提示] 未检测到可用签名证书，将在下方使用 DEVELOPMENT_TEAM 占位。"
  echo "        请在 Xcode > Settings > Accounts 登录 Apple 开发者账号后重试，"
  echo "        或显式指定：TEAM_ID=你的TeamID bash build-ipad.sh"
  TEAM_ID="YOUR_TEAM_ID"
fi
echo "        使用 TEAM_ID=$TEAM_ID"

BUNDLE_ID="${BUNDLE_ID:-com.idisplayclone.receiver}"
SIGN_IDENTITY="${SIGN_IDENTITY:-iPhone Developer}"

echo "[3/5] 生成 Xcode 工程（含 AppIcon 图标）..."
python3 "$ROOT/scripts/gen_xcodeproj.py"

echo "[4/5] 归档 (Archive)..."
ARCHIVE="$OUT_DIR/iDisplayReceiver.xcarchive"
xcodebuild -project "$PROJ" \
  -scheme iDisplayReceiver \
  -configuration Release \
  -destination 'generic/platform=iOS' \
  -archivePath "$ARCHIVE" \
  DEVELOPMENT_TEAM="$TEAM_ID" \
  CODE_SIGN_IDENTITY="$SIGN_IDENTITY" \
  CODE_SIGN_STYLE=Automatic \
  PRODUCT_BUNDLE_IDENTIFIER="$BUNDLE_ID" \
  clean archive

echo "[5/5] 导出 .ipa..."
# 按实际 TEAM_ID 动态生成 exportOptions，避免手改占位符
EXPORT_OPTS="$OUT_DIR/exportOptions.plist"
cat > "$EXPORT_OPTS" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>method</key>
  <string>development</string>
  <key>teamID</key>
  <string>${TEAM_ID}</string>
  <key>uploadSymbols</key>
  <false/>
  <key>compileBitcode</key>
  <false/>
</dict>
</plist>
EOF
xcodebuild -exportArchive \
  -archivePath "$ARCHIVE" \
  -exportPath "$OUT_DIR" \
  -exportOptionsPlist "$EXPORT_OPTS"

echo ""
echo "构建成功！IPA 位于："
echo "  $OUT_DIR/iDisplayReceiver.ipa"
echo ""
echo "安装方式：Xcode > Devices and Simulators > 选中 iPad > 添加 .ipa；"
echo "或用 Apple Configurator / 企业分发 / TestFlight。"
