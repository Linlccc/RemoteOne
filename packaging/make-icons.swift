// 画出各系统用的图标。改了样子后在 Mac 上运行：swift packaging/make-icons.swift
import AppKit

let folder = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()

/// 蓝底圆角方块加显示器。inset 是四周留白占的比例，macOS 的图标按惯例要留白。
func png(_ size: Int, inset: CGFloat) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let margin = CGFloat(size) * inset, side = CGFloat(size) - margin * 2
    let base = NSBezierPath(roundedRect: NSRect(x: margin, y: margin, width: side, height: side), xRadius: side * 0.225, yRadius: side * 0.225)
    NSGradient(starting: NSColor(deviceRed: 0.10, green: 0.50, blue: 0.86, alpha: 1), ending: NSColor(deviceRed: 0, green: 0.33, blue: 0.66, alpha: 1))!
        .draw(in: base, angle: -90)

    // 显示器和主页左上角的标志一致，按 24×24 的格子画
    let unit = side * 0.62 / 24, origin = margin + side * 0.19
    func point(_ x: CGFloat, _ y: CGFloat) -> NSPoint { NSPoint(x: origin + x * unit, y: origin + (24.5 - y) * unit) }
    let lines = NSBezierPath()
    let corner = point(2, 17)
    lines.appendRoundedRect(NSRect(x: corner.x, y: corner.y, width: 20 * unit, height: 13 * unit), xRadius: 2 * unit, yRadius: 2 * unit)
    lines.move(to: point(8, 21)); lines.line(to: point(16, 21))
    lines.move(to: point(12, 17)); lines.line(to: point(12, 21))
    lines.lineWidth = 2 * unit
    lines.lineCapStyle = .round
    lines.lineJoinStyle = .round
    NSColor.white.setStroke()
    lines.stroke()
    NSGraphicsContext.restoreGraphicsState()
    return rep.representation(using: .png, properties: [:])!
}

try png(256, inset: 0).write(to: folder.appendingPathComponent("icon.png"))

// macOS
let iconset = FileManager.default.temporaryDirectory.appendingPathComponent("RemoteOne-\(UUID().uuidString).iconset")
try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)
for size in [16, 32, 128, 256, 512] {
    try png(size, inset: 0.0977).write(to: iconset.appendingPathComponent("icon_\(size)x\(size).png"))
    try png(size * 2, inset: 0.0977).write(to: iconset.appendingPathComponent("icon_\(size)x\(size)@2x.png"))
}
let iconutil = Process()
iconutil.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
iconutil.arguments = ["-c", "icns", iconset.path, "-o", folder.appendingPathComponent("macos/icon.icns").path]
try iconutil.run()
iconutil.waitUntilExit()
precondition(iconutil.terminationStatus == 0)
try FileManager.default.removeItem(at: iconset)

// Windows：.ico 里直接放 PNG
let sizes = [16, 20, 24, 32, 40, 48, 64, 256]
let images = sizes.map { png($0, inset: 0) }
var ico = Data()
func append<T: FixedWidthInteger>(_ value: T) { withUnsafeBytes(of: value.littleEndian) { ico.append(contentsOf: $0) } }
append(UInt16(0)); append(UInt16(1)); append(UInt16(sizes.count))
var offset = 6 + 16 * sizes.count
for (size, image) in zip(sizes, images) {
    append(UInt8(size % 256)); append(UInt8(size % 256)); append(UInt16(0))
    append(UInt16(1)); append(UInt16(32)); append(UInt32(image.count)); append(UInt32(offset))
    offset += image.count
}
images.forEach { ico.append($0) }
try ico.write(to: folder.appendingPathComponent("windows/icon.ico"))
