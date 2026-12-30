#!/bin/bash
# 生成 Debian / Ubuntu 安装包：packaging/linux/build.sh [x64|arm64]
# 需要 clang 和 zlib1g-dev。编译出的程序不能在 glibc 更旧的系统上运行，所以要在支持的最旧系统（Ubuntu 22.04）上打包
set -euo pipefail
cd "$(dirname "$0")/../.."
arch=${1:-x64}
case $arch in x64) deb_arch=amd64 ;; arm64) deb_arch=arm64 ;; *) echo "不支持 $arch" >&2; exit 1 ;; esac
version=$(dotnet msbuild src/RemoteOne -getProperty:Version)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

dotnet publish src/RemoteOne -c Release -r "linux-$arch" -o "$work/publish"

root="$work/root"
install -Dm755 "$work/publish/RemoteOne" "$root/usr/lib/remoteone/RemoteOne"
install -m644 "$work/publish/"*.so "$root/usr/lib/remoteone/"
install -d "$root/usr/bin" "$root/DEBIAN" artifacts
ln -s ../lib/remoteone/RemoteOne "$root/usr/bin/remoteone"
install -Dm644 packaging/linux/remoteone.desktop "$root/usr/share/applications/remoteone.desktop"
install -Dm644 packaging/icon.png "$root/usr/share/icons/hicolor/256x256/apps/remoteone.png"
install -Dm644 LICENSE "$root/usr/share/doc/remoteone/copyright"

# 名称里带 t64 的是 Ubuntu 24.04 / Debian 13 起的新包名；libicu 每个发行版的版本不同
cat > "$root/DEBIAN/control" <<CONTROL
Package: remoteone
Version: $version
Architecture: $deb_arch
Maintainer: RemoteOne <noreply@github.com>
Homepage: https://github.com/Linlccc/RemoteOne
Section: net
Priority: optional
Installed-Size: $(du -sk "$root/usr" | cut -f1)
Depends: libc6 (>= $(ldd --version | sed -n '1s/.* //p')), libgcc-s1, libstdc++6, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu70, libasound2t64 | libasound2, libglib2.0-0t64 | libglib2.0-0, libfontconfig1, libx11-6, libxext6, libxi6, libxrandr2, libwayland-client0, libwayland-egl1, libxkbcommon0, libegl1, libgles2
Recommends: fonts-noto-cjk
Description: Remote desktop client for RDP and VNC
 支持 RDP 和 VNC 的远程桌面客户端，被控端无需安装额外软件。
CONTROL
deb="artifacts/RemoteOne-$version-linux-$arch.deb"
dpkg-deb --root-owner-group --build "$root" "$deb"
