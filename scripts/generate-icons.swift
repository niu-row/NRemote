#!/usr/bin/env swift
import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

// Single vector definition for the desktop, tray, and monochrome menu mark.
// Generated resources are checked in so normal builds need no artwork tools.
// Run from the repository root on macOS: swift scripts/generate-icons.swift
let root = URL(fileURLWithPath: FileManager.default.currentDirectoryPath)
let output = root.appendingPathComponent("assets/branding", isDirectory: true)
let space = CGColorSpace(name: CGColorSpace.sRGB)!
let fm = FileManager.default
try fm.createDirectory(at: output, withIntermediateDirectories: true)

enum Variant { case desktop, macOS, tray, menu }
func color(_ hex: UInt32) -> CGColor {
    CGColor(srgbRed: CGFloat((hex >> 16) & 255) / 255,
            green: CGFloat((hex >> 8) & 255) / 255,
            blue: CGFloat(hex & 255) / 255, alpha: 1)
}
func render(_ size: Int, _ variant: Variant) -> Data {
    let ctx = CGContext(data: nil, width: size, height: size, bitsPerComponent: 8,
                        bytesPerRow: size * 4, space: space,
                        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    ctx.setAllowsAntialiasing(true)
    ctx.setShouldAntialias(true)
    ctx.translateBy(x: 0, y: CGFloat(size))
    ctx.scaleBy(x: CGFloat(size) / 64, y: -CGFloat(size) / 64)

    // A more generous transparent margin matches the macOS Dock grid.
    let inset: CGFloat = variant == .macOS ? 6 : variant == .tray ? 1 : 2
    if variant != .menu {
        let tile = CGRect(x: inset, y: inset, width: 64 - 2 * inset, height: 64 - 2 * inset)
        let shape = CGPath(roundedRect: tile, cornerWidth: tile.width * 0.24,
                           cornerHeight: tile.height * 0.24, transform: nil)
        ctx.saveGState()
        ctx.addPath(shape)
        ctx.clip()
        let gradient = CGGradient(colorsSpace: space,
                                  colors: [color(0x5576F6), color(0x304ACC)] as CFArray,
                                  locations: [0, 1])!
        ctx.drawLinearGradient(gradient, start: CGPoint(x: 10, y: 4),
                               end: CGPoint(x: 54, y: 64), options: [.drawsBeforeStartLocation, .drawsAfterEndLocation])
        ctx.restoreGState()
    }

    // Two squared-off terminals connected by a diagonal data path form N.
    // Heavy strokes and generous negative space survive a 16px raster.
    let scale: CGFloat = variant == .macOS ? 0.84 : variant == .menu ? 1.08 : variant == .tray ? 1.05 : 1
    ctx.translateBy(x: 32, y: 32)
    ctx.scaleBy(x: scale, y: scale)
    ctx.translateBy(x: -32, y: -32)
    ctx.setStrokeColor(color(variant == .menu ? 0x000000 : 0xFFFFFF))
    ctx.setLineWidth(8)
    ctx.setLineJoin(.round)
    ctx.setLineCap(.round)
    ctx.move(to: CGPoint(x: 17, y: 45))
    ctx.addLine(to: CGPoint(x: 17, y: 19))
    ctx.addLine(to: CGPoint(x: 23, y: 19))
    ctx.addLine(to: CGPoint(x: 41, y: 45))
    ctx.addLine(to: CGPoint(x: 47, y: 45))
    ctx.addLine(to: CGPoint(x: 47, y: 19))
    ctx.strokePath()

    let data = NSMutableData()
    let destination = CGImageDestinationCreateWithData(data, UTType.png.identifier as CFString, 1, nil)!
    CGImageDestinationAddImage(destination, ctx.makeImage()!, nil)
    precondition(CGImageDestinationFinalize(destination))
    return data as Data
}
extension Data {
    mutating func little16(_ value: UInt16) {
        append(UInt8(truncatingIfNeeded: value)); append(UInt8(value >> 8))
    }
    mutating func little32(_ value: UInt32) {
        little16(UInt16(truncatingIfNeeded: value)); little16(UInt16(value >> 16))
    }
}
// Modern Windows ICO supports PNG-compressed, full-alpha frames. Include
// every usual small-icon DPI size instead of scaling a 256px image.
func ico(_ sizes: [Int], _ variant: Variant) -> Data {
    let frames = sizes.map { render($0, variant) }
    var data = Data()
    data.little16(0); data.little16(1); data.little16(UInt16(sizes.count))
    var offset = 6 + sizes.count * 16
    for (size, frame) in zip(sizes, frames) {
        data.append(UInt8(truncatingIfNeeded: size))
        data.append(UInt8(truncatingIfNeeded: size))
        data.append(0); data.append(0)
        data.little16(1); data.little16(32)
        data.little32(UInt32(frame.count)); data.little32(UInt32(offset))
        offset += frame.count
    }
    for frame in frames { data.append(frame) }
    return data
}
try ico([16,20,24,32,40,48,64,128,256], .desktop).write(to: output.appendingPathComponent("NRemote.ico"))
try ico([16,20,24,32,40,48,64], .tray).write(to: output.appendingPathComponent("NRemoteTray.ico"))
try render(128, .desktop).write(to: output.appendingPathComponent("NRemoteBrand.png"))
try render(18, .menu).write(to: output.appendingPathComponent("NRemoteMenuTemplate.png"))
try render(36, .menu).write(to: output.appendingPathComponent("NRemoteMenuTemplate@2x.png"))

let temp = fm.temporaryDirectory.appendingPathComponent("nremote-icons-" + UUID().uuidString)
try fm.createDirectory(at: temp, withIntermediateDirectories: true)
defer { try? fm.removeItem(at: temp) }
let set = temp.appendingPathComponent("NRemote.iconset")
try fm.createDirectory(at: set, withIntermediateDirectories: false)
for size in [16,32,128,256,512] {
    try render(size, .macOS).write(to: set.appendingPathComponent("icon_\(size)x\(size).png"))
    try render(size * 2, .macOS).write(to: set.appendingPathComponent("icon_\(size)x\(size)@2x.png"))
}
let tool = Process()
tool.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
tool.arguments = ["-c", "icns", set.path, "-o", output.appendingPathComponent("NRemote.icns").path]
try tool.run(); tool.waitUntilExit()
precondition(tool.terminationStatus == 0, "ICNS conversion failed")
print("Generated NRemote app, tray, sidebar, and menu template icons.")
