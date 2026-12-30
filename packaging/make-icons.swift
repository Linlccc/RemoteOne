// 画出各系统用的图标。改了样子后在 Mac 上运行：swift packaging/make-icons.swift
import AppKit

let folder = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()

/// 蓝底圆角方块，屏幕里的 1 向下伸出成为支架。坐标按 512×512 的画布写，和 logo.svg 一致，但直边都对齐到像素，
/// 否则小图标的边缘会发虚。inset 是四周留白占的比例，macOS 的图标按惯例要留白。
func png(_ size: Int, inset: CGFloat) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!.retagging(with: .sRGB)!
    let context = NSGraphicsContext(bitmapImageRep: rep)!.cgContext
    context.translateBy(x: 0, y: CGFloat(size)); context.scaleBy(x: 1, y: -1) // 左上角为原点
    let margin = (CGFloat(size) * inset).rounded(), side = CGFloat(size) - margin * 2, scale = side / 512
    let blue = CGColor(srgbRed: 0x17 / 255, green: 0x69 / 255, blue: 0xD2 / 255, alpha: 1), white = CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1)
    func at(_ v: CGFloat) -> CGFloat { margin + (v * scale).rounded() }
    func fill(_ rect: CGRect, radius: CGFloat, _ color: CGColor) {
        let r = min(radius, rect.width / 2, rect.height / 2)
        context.addPath(CGPath(roundedRect: rect, cornerWidth: r, cornerHeight: r, transform: nil))
        context.setFillColor(color); context.fillPath()
    }
    fill(CGRect(x: margin, y: margin, width: side, height: side), radius: 115 * scale, blue)

    let left = at(96), right = margin * 2 + side - left, top = at(112), bottom = at(336), middle = margin + side / 2
    fill(CGRect(x: left, y: top, width: right - left, height: bottom - top), radius: 40 * scale, white)

    let half = max(1, (24 * scale).rounded()) // 竖笔的一半宽，取整后左右对称
    let thickness = half * 2
    context.setStrokeColor(blue); context.setLineWidth(thickness); context.setLineCap(.round); context.setLineJoin(.round)
    context.saveGState()
    context.clip(to: CGRect(x: left, y: top, width: right - left, height: bottom - top))
    context.move(to: CGPoint(x: middle - 58 * scale, y: at(158) + 45 * scale))
    context.addLine(to: CGPoint(x: middle, y: at(158)))
    context.addLine(to: CGPoint(x: middle, y: bottom + thickness))
    context.strokePath()
    context.restoreGState()

    // 支架用弧线接到底座
    let foot = max(bottom + 1, at(384)), footBottom = max(foot + 1, at(420)), baseHalf = (92 * scale).rounded(), curve = min(28 * scale, foot - bottom)
    fill(CGRect(x: middle - baseHalf, y: foot, width: baseHalf * 2, height: footBottom - foot), radius: 18 * scale, white)
    context.move(to: CGPoint(x: middle - half, y: bottom))
    context.addLine(to: CGPoint(x: middle - half, y: foot - curve))
    if size >= 48 { context.addQuadCurve(to: CGPoint(x: middle - half - curve, y: foot), control: CGPoint(x: middle - half, y: foot)) }
    else { context.addLine(to: CGPoint(x: middle - half, y: foot)) }
    context.addLine(to: CGPoint(x: middle + half + (size >= 48 ? curve : 0), y: foot))
    if size >= 48 { context.addQuadCurve(to: CGPoint(x: middle + half, y: foot - curve), control: CGPoint(x: middle + half, y: foot)) }
    context.addLine(to: CGPoint(x: middle + half, y: bottom))
    context.setFillColor(white); context.fillPath()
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
