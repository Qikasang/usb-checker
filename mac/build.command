#!/bin/bash
# 在 Mac 上运行：编译出可以直接双击打开的「USB Checker.app」
set -euo pipefail
cd "$(dirname "$0")"

if ! xcode-select -p >/dev/null 2>&1; then
  echo "还没装苹果的命令行工具，正在弹出安装窗口。装完后再运行一次本文件。"
  xcode-select --install
  exit 1
fi

APP="dist/USB Checker.app"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

for ARCH in arm64 x86_64; do
  echo "编译 $ARCH …"
  swiftc -O -swift-version 5 -parse-as-library -target "$ARCH-apple-macos13.0" \
    -framework AppKit -framework SwiftUI -framework IOKit -framework CoreAudio -framework UserNotifications -framework JavaScriptCore \
    Sources/*.swift -o "$TMP/$ARCH"
done
lipo -create "$TMP/arm64" "$TMP/x86_64" -output "$APP/Contents/MacOS/UsbChecker"
cp Info.plist "$APP/Contents/Info.plist"
cp ../lang/strings.json "$APP/Contents/Resources/strings.json"
mkdir -p "$APP/Contents/Resources/battery-hub"
cp ../vendor/battery-hub/runtime.js ../vendor/battery-hub/bundle.js ../vendor/battery-hub/LICENSE "$APP/Contents/Resources/battery-hub/"
cp AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
codesign --force --sign - "$APP"

echo "完成：$PWD/$APP"
if [ -z "${CI:-}" ]; then open -R "$APP"; fi
