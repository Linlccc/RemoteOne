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
# 系统正在扫描刚生成的文件时，hdiutil 会报“Resource busy”，过一会儿再试就好
for attempt in 1 2 3 4; do
    hdiutil create -ov -volname RemoteOne -srcfolder "$work/dmg" -format UDZO "$dmg" && break
    [ $attempt -lt 4 ] || exit 1
    sleep 5
done
echo "$dmg"
