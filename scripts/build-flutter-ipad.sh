#!/bin/bash
# ============================================================
#  Flutter 版 iPad 接收端一键构建（必须在 macOS + Xcode + Flutter 上运行）
#  输出：build/ipa/flutter/iDisplayClone.ipa
#  前提：flutter doctor 的 iOS 一栏全绿；Xcode 登录了 Apple 开发者账号
#  用法：
#    bash build-flutter-ipad.sh
#    TEAM_ID=XXXXXXXXXX BUNDLE_ID=com.idisplayclone.receiver bash build-flutter-ipad.sh
# ============================================================
set -e

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
FL="$ROOT/flutter_receiver"
OUT="$ROOT/build/ipa/flutter"
mkdir -p "$OUT"

echo "[1/5] 检查环境..."
command -v flutter >/dev/null 2>&1 || { echo "[错误] 未找到 flutter，请安装 Flutter SDK 并加入 PATH"; exit 1; }
command -v xcodebuild >/dev/null 2>&1 || { echo "[错误] 未找到 xcodebuild，请在 macOS 安装 Xcode"; exit 1; }
flutter --version | head -3

echo "[2/5] 拉取依赖..."
cd "$FL"
flutter pub get

echo "[3/5] 静态分析..."
flutter analyze

echo "[4/5] 构建 IPA..."
TEAM_ID="${TEAM_ID:-}"
if [ -z "$TEAM_ID" ] || [ "$TEAM_ID" = "YOUR_TEAM_ID" ]; then
  TEAM_ID=$(security find-identity -v -p codesigning 2>/dev/null \
    | grep -oE '\([A-Z0-9]{10}\)' | head -1 | tr -d '()' || true)
fi
if [ -z "$TEAM_ID" ]; then
  echo "[错误] 未检测到签名证书。请在 Xcode > Settings > Accounts 登录 Apple 开发者账号，"
  echo "        或显式指定：TEAM_ID=你的TeamID bash build-flutter-ipad.sh"
  exit 1
fi
BUNDLE_ID="${BUNDLE_ID:-com.idisplayclone.receiver}"

# 动态生成 exportOptions（含实际 teamID）
EXPORT_OPTS="$OUT/exportOptions.plist"
cat > "$EXPORT_OPTS" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>method</key><string>development</string>
  <key>teamID</key><string>${TEAM_ID}</string>
  <key>uploadSymbols</key><false/>
  <key>compileBitcode</key><false/>
</dict>
</plist>
EOF

flutter build ipa \
  --release \
  --bundle-id "$BUNDLE_ID" \
  --export-options-plist "$EXPORT_OPTS"

# 动态生成 exportOptions 需要 teamID，若占位符未替换则给出提示
IPA_SRC="$FL/build/ios/ipa/idisplay_receiver.ipa"
if [ -f "$IPA_SRC" ]; then
  cp "$IPA_SRC" "$OUT/iDisplayClone.ipa"
  echo "[5/5] 完成，IPA 位于："
  echo "  $OUT/iDisplayClone.ipa"
else
  echo "[提示] 未找到 $IPA_SRC"
  echo "        若签名报错，请在 Xcode 打开 ios/Runner.xcworkspace 选好 Team，"
  echo "        或设置 TEAM_ID=你的TeamID 后重试。"
  exit 1
fi
