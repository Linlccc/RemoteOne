#!/bin/bash
# 从安装包装到临时目录并启动，看到窗口才算通过。只在 CI 上运行。
set -euo pipefail
cd "$(dirname "$0")/../.."
work=$(mktemp -d)
hdiutil attach -quiet -nobrowse -readonly -mountpoint "$work/disk" "$1"
cp -R "$work/disk/RemoteOne.app" "$work/"
hdiutil detach -quiet "$work/disk"
codesign --verify --deep --strict "$work/RemoteOne.app"

open "$work/RemoteOne.app"
cat > "$work/window.swift" <<'SWIFT'
import CoreGraphics
let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as! [[String: Any]]
let found = windows.contains { w in
    w["kCGWindowOwnerName"] as? String == "RemoteOne" && ((w["kCGWindowBounds"] as? [String: Double])?["Width"] ?? 0) > 500
}
print(found ? "yes" : "no")
SWIFT
swiftc -o "$work/window" "$work/window.swift"
for _ in $(seq 30); do
    [ "$("$work/window")" = yes ] && break
    sleep 1
done
sleep 2
screencapture -x artifacts/macos.png || true
[ "$("$work/window")" = yes ] || { echo "没有出现窗口"; exit 1; }
pkill -f "$work/RemoteOne.app"
echo "窗口正常出现"
