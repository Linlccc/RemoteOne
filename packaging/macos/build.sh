#!/bin/bash
# 生成 macOS 安装包：packaging/macos/build.sh [arm64|x64]
set -euo pipefail
cd "$(dirname "$0")/../.."
arch=${1:-arm64}
version=$(dotnet msbuild src/RemoteOne -getProperty:Version)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

dotnet publish src/RemoteOne -c Release -r "osx-$arch" -o "$work/publish"

app="$work/dmg/RemoteOne.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" artifacts
cp "$work/publish/RemoteOne" "$work/publish/"*.dylib "$app/Contents/MacOS/"
cp packaging/macos/icon.icns LICENSE "$app/Contents/Resources/"
sed "s/@VERSION@/$version/" packaging/macos/Info.plist > "$app/Contents/Info.plist"

# 没有苹果开发者证书，只做本地签名（Apple 芯片上没有签名的程序不能运行）
codesign --force --sign - "$app/Contents/MacOS/"*.dylib
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"

ln -s /Applications "$work/dmg/Applications"
dmg="artifacts/RemoteOne-$version-macos-$arch.dmg"
# hdiutil 自己估算的大小有时不够，会报“No space left on device”。多留的空白压缩后不占地方
size=$(($(du -sm "$work/dmg" | cut -f1) + 100))
hdiutil create -ov -volname RemoteOne -srcfolder "$work/dmg" -size "${size}m" -format UDZO "$dmg" || { df -h "$work"; exit 1; }
echo "$dmg"
