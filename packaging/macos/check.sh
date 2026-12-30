#!/bin/bash
# 从安装包装到临时目录并启动，看到窗口才算通过。只在 CI 上运行。
set -euo pipefail
cd "$(dirname "$0")/../.."
work=$(mktemp -d)
hdiutil attach -quiet -nobrowse -readonly -mountpoint "$work/disk" "$1"
cp -R "$work/disk/RemoteOne.app" "$work/"
hdiutil detach -quiet "$work/disk"
codesign --verify --deep --strict "$work/RemoteOne.app"

# 打不开时说明原因：崩溃报告、程序输出，以及不用显卡渲染能否启动
diagnose() {
    local report
    report=$(ls -t ~/Library/Logs/DiagnosticReports/RemoteOne*.ips 2>/dev/null | head -1)
    if [ -n "$report" ]; then
        echo "== $report"
        python3 - "$report" <<'PYTHON'
import json, sys
lines = open(sys.argv[1], encoding="utf-8").read().split("\n", 1)
report = json.loads(lines[1])
for key in ("cpuType", "modelCode", "osVersion", "exception", "termination", "asi", "vmRegionInfo", "ktriageinfo"):
    if key in report: print(key, json.dumps(report[key], ensure_ascii=False))
images = report["usedImages"]
def show(frames):
    for frame in frames[:40]:
        print("  ", images[frame["imageIndex"]].get("name", "?"), frame.get("symbol", hex(frame["imageOffset"])))
if "lastExceptionBacktrace" in report:
    print("原生异常："); show(report["lastExceptionBacktrace"])
print("崩溃的线程："); show(report["threads"][report["faultingThread"]]["frames"])
PYTHON
    fi
    for renderer in "" software; do
        echo "== 直接运行 AWAUI_RENDERER=$renderer"
        AWAUI_RENDERER=$renderer "$work/RemoteOne.app/Contents/MacOS/RemoteOne" > "$work/output.txt" 2>&1 &
        local pid=$!
        sleep 10
        echo "窗口：$("$work/window")"
        kill $pid 2>/dev/null && echo "还在运行" || echo "已退出"
        wait $pid || echo "退出码 $?"
        head -60 "$work/output.txt"
    done
}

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
if [ "$("$work/window")" != yes ]; then
    echo "没有出现窗口"
    diagnose || true
    exit 1
fi
pkill -f "$work/RemoteOne.app"
echo "窗口正常出现"
