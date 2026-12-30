#!/bin/bash
# 安装后启动，看到窗口才算通过，最后卸载。需要在 X 会话里运行，只在 CI 上使用。
set -euo pipefail
sudo apt-get install -yq "$(realpath "$1")"
if ldd /usr/lib/remoteone/*.so /usr/lib/remoteone/RemoteOne | grep 'not found'; then exit 1; fi
desktop-file-validate /usr/share/applications/remoteone.desktop

remoteone > artifacts/linux.log 2>&1 &
pid=$!
timeout 30 xdotool search --sync --onlyvisible --name '^RemoteOne$' > /dev/null || { cat artifacts/linux.log; exit 1; }
sleep 3
import -window root artifacts/linux.png
kill -0 $pid
kill $pid
sudo apt-get remove -yq remoteone
test ! -e /usr/lib/remoteone
echo "窗口正常出现，卸载干净"
