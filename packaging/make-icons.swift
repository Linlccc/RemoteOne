// 画出各系统用的图标。改了样子后在 Mac 上运行：swift packaging/make-icons.swift
import AppKit

let folder = URL(fileURLWithPath: CommandLine.arguments[0]).deletingLastPathComponent()

/// 圆角矩形，弯曲程度从直线到圆弧逐渐变化，不像普通圆角那样在接点处突然转弯。
func smoothRect(_ rect: CGRect, radius r: CGFloat) -> CGPath {
    let angle = CGFloat.pi / 5, arc = .pi / 2 - angle * 2 // 角的两头各有 angle 这么大的过渡，中间是半径 r 的圆弧
    let tangent = r * tan(angle / 2), depth = tangent * sin(angle), inner = depth + sin(arc / 2) * r * 2.squareRoot()
    let outer = inner + tangent * cos(angle), step = 1.5 * tangent * tangent / (r * sin(angle)) // 让过渡末尾和圆弧一样弯
    let handle = r * 4 / 3 * tan(arc / 4), start = outer + step * 3
    // (离角的距离, 离边的距离)，沿角的对角线对称
    let points: [(CGFloat, CGFloat)] = [(outer + step, 0), (outer, 0), (inner, depth), (inner - handle * cos(angle), depth + handle * sin(angle))]
    let path = CGMutablePath()
    let corners: [(CGPoint, CGVector, CGVector)] = [ // 角、来的边和去的边的方向
        (CGPoint(x: rect.maxX, y: rect.minY), CGVector(dx: -1, dy: 0), CGVector(dx: 0, dy: 1)),
        (CGPoint(x: rect.maxX, y: rect.maxY), CGVector(dx: 0, dy: -1), CGVector(dx: -1, dy: 0)),
        (CGPoint(x: rect.minX, y: rect.maxY), CGVector(dx: 1, dy: 0), CGVector(dx: 0, dy: -1)),
        (CGPoint(x: rect.minX, y: rect.minY), CGVector(dx: 0, dy: 1), CGVector(dx: 1, dy: 0)),
    ]
    for (corner, from, to) in corners {
        func at(_ i: CGFloat, _ j: CGFloat) -> CGPoint { CGPoint(x: corner.x + from.dx * i + to.dx * j, y: corner.y + from.dy * i + to.dy * j) }
        let (p1, p2, p3, p4) = (points[0], points[1], points[2], points[3])
        if path.isEmpty { path.move(to: at(start, 0)) } else { path.addLine(to: at(start, 0)) }
        path.addCurve(to: at(p3.0, p3.1), control1: at(p1.0, p1.1), control2: at(p2.0, p2.1))
        path.addCurve(to: at(p3.1, p3.0), control1: at(p4.0, p4.1), control2: at(p4.1, p4.0))
        path.addCurve(to: at(0, start), control1: at(p2.1, p2.0), control2: at(p1.1, p1.0))
    }
    path.closeSubpath()
    return path
}

/// 蓝底圆角方块，屏幕里的 1 向下伸出成为支架。坐标按 512×512 的画布写，和下面的 logo.svg 一致，但直边都对齐到像素，
/// 否则小图标的边缘会发虚。inset 是四周留白占的比例，macOS 的图标按惯例要留白。
func png(_ size: Int, inset: CGFloat) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4,
                               hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!.retagging(with: .sRGB)!
    let context = NSGraphicsContext(bitmapImageRep: rep)!.cgContext
    context.translateBy(x: 0, y: CGFloat(size)); context.scaleBy(x: 1, y: -1) // 左上角为原点
    let margin = (CGFloat(size) * inset).rounded(), side = CGFloat(size) - margin * 2, scale = side / 512
    let blue = CGColor(srgbRed: 0x17 / 255, green: 0x69 / 255, blue: 0xD2 / 255, alpha: 1), white = CGColor(srgbRed: 1, green: 1, blue: 1, alpha: 1)
    func at(_ v: CGFloat) -> CGFloat { margin + (v * scale).rounded() }
    func fill(_ path: CGPath, _ color: CGColor) { context.addPath(path); context.setFillColor(color); context.fillPath() }
    fill(smoothRect(CGRect(x: margin, y: margin, width: side, height: side), radius: 115 * scale), blue)

    let left = at(96), right = margin * 2 + side - left, top = at(112), bottom = at(336), middle = margin + side / 2
    fill(smoothRect(CGRect(x: left, y: top, width: right - left, height: bottom - top), radius: 40 * scale), white)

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

    // 底座像 1 自带的那一横，两端只有很小的圆角
    let foot = max(bottom + 1, at(384)), footBottom = max(foot + 1, at(420)), baseHalf = (92 * scale).rounded()
    let base = CGRect(x: middle - baseHalf, y: foot, width: baseHalf * 2, height: footBottom - foot)
    fill(CGPath(rect: CGRect(x: middle - half, y: bottom, width: thickness, height: foot - bottom), transform: nil), white)
    fill(CGPath(roundedRect: base, cornerWidth: 10 * scale, cornerHeight: 10 * scale, transform: nil), white)
    return rep.representation(using: .png, properties: [:])!
}

try png(256, inset: 0).write(to: folder.appendingPathComponent("icon.png"))

func svg(_ path: CGPath) -> String {
    var text = ""
    func add(_ command: String, _ points: [CGPoint]) { text += command + points.map { String(format: "%.2f %.2f", $0.x, $0.y) }.joined(separator: " ") }
    path.applyWithBlock { element in
        let e = element.pointee
        switch e.type {
        case .moveToPoint: add("M", [e.points[0]])
        case .addLineToPoint: add("L", [e.points[0]])
        case .addCurveToPoint: add("C", [e.points[0], e.points[1], e.points[2]])
        default: text += "Z"
        }
    }
    return text
}
try """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512">
  <path d="\(svg(smoothRect(CGRect(x: 0, y: 0, width: 512, height: 512), radius: 115)))" fill="#1769D2"/>
  <path d="\(svg(smoothRect(CGRect(x: 96, y: 112, width: 320, height: 224), radius: 40)))" fill="#FFFFFF"/>
  <path d="M198 203L256 158V312" fill="none" stroke="#1769D2" stroke-width="48" stroke-linecap="round" stroke-linejoin="round"/>
  <path d="M232 312H280V336H232Z" fill="#1769D2"/>
  <path d="M232 336H280V385H232Z" fill="#FFFFFF"/>
  <rect x="164" y="384" width="184" height="36" rx="10" fill="#FFFFFF"/>
</svg>

""".write(to: folder.appendingPathComponent("logo.svg"), atomically: true, encoding: .utf8)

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
