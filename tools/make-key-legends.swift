#!/usr/bin/env swift
/**
 * @file make-key-legends.swift
 * Draws the key tops of the virtual Magic Keyboard (white caps with grey legends, function
 * key icons, the Touch ID ring) into one PNG texture for the headset app.
 *
 * It reads unity/Assets/Resources/KeyboardLayout.json, the single description of the keyboard,
 * and writes unity/Assets/Textures/KeyLegends.png. The picture is the whole keyboard seen from
 * above at 160 pixels per key unit, row by row from the back; KeyboardProp.cs builds the 3D keys
 * from the same JSON and maps each key's top onto its spot in this picture.
 *
 * Run from the repo root (needs macOS for the system font and SF Symbols):
 *   swift tools/make-key-legends.swift
 * Run it again whenever KeyboardLayout.json changes; the build script does not run it.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import AppKit

/** Pixels per key unit. Higher = sharper legends, bigger file. */
let pixelsPerUnit: CGFloat = 160
/** Key cap colour and legend colour, picked from a photo. */
let capColour = NSColor(calibratedWhite: 0.975, alpha: 1)
let legendColour = NSColor(calibratedWhite: 0.42, alpha: 1)

let layoutPath = "unity/Assets/Resources/KeyboardLayout.json"
let outputPath = "unity/Assets/Textures/KeyLegends.png"

guard let data = FileManager.default.contents(atPath: layoutPath),
      let layout = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
      let rows = layout["rows"] as? [[String: Any]],
      let unitMetres = layout["unitMetres"] as? Double,
      let gapMetres = layout["gapMetres"] as? Double else {
    fputs("Cannot read \(layoutPath). Run from the repo root.\n", stderr)
    exit(1)
}

let rowsWidth: CGFloat = 14.5
let rowsHeight = rows.reduce(CGFloat(0)) { $0 + CGFloat(($1["h"] as? Double) ?? 1) }
let width = Int(rowsWidth * pixelsPerUnit)
let height = Int(rowsHeight * pixelsPerUnit)
/** Half the gap between caps, in pixels: each cap is its cell shrunk by this on every side. */
let inset = CGFloat(gapMetres / unitMetres) * pixelsPerUnit / 2

guard let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height,
                                    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
      let context = NSGraphicsContext(bitmapImageRep: bitmap) else {
    fputs("Cannot make the bitmap.\n", stderr)
    exit(1)
}
// Flipped: y runs down from the top, like the layout's row order and legend positions.
let flipped = NSGraphicsContext(cgContext: context.cgContext, flipped: true)
context.cgContext.translateBy(x: 0, y: CGFloat(height))
context.cgContext.scaleBy(x: 1, y: -1)
NSGraphicsContext.current = flipped

/**
 Draws one key: the cap and its legends.
 - Parameter key: the key's JSON object.
 - Parameter cell: the key's full cell in pixels (the cap is inset from it).
 */
func drawKey(_ key: [String: Any], in cell: CGRect) {
    let cap = cell.insetBy(dx: inset, dy: inset)
    capColour.setFill()
    NSBezierPath(roundedRect: cap, xRadius: pixelsPerUnit * 0.06, yRadius: pixelsPerUnit * 0.06).fill()

    for legend in (key["legends"] as? [[String: Any]]) ?? [] {
        let x = cap.minX + CGFloat((legend["x"] as? Double) ?? 0.5) * cap.width
        let y = cap.minY + CGFloat((legend["y"] as? Double) ?? 0.5) * cap.height
        let size = CGFloat((legend["s"] as? Double) ?? 0.3) * pixelsPerUnit
        let align = (legend["a"] as? String) ?? "c"

        if legend["ring"] as? Bool == true {
            // Touch ID: a grey ring.
            legendColour.setStroke()
            let ring = NSBezierPath(ovalIn: CGRect(x: x - size, y: y - size, width: size * 2, height: size * 2))
            ring.lineWidth = pixelsPerUnit * 0.025
            ring.stroke()
            continue
        }
        if let symbol = legend["sym"] as? String,
           let image = NSImage(systemSymbolName: symbol, accessibilityDescription: nil)?
               .withSymbolConfiguration(.init(pointSize: size, weight: .light).applying(.init(paletteColors: [legendColour]))) {
            let box = image.size
            var origin = CGPoint(x: x - box.width / 2, y: y - box.height / 2)
            if align == "l" { origin.x = x } else if align == "r" { origin.x = x - box.width }
            image.draw(in: CGRect(origin: origin, size: box), from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
            continue
        }
        if let text = legend["t"] as? String {
            let attributes: [NSAttributedString.Key: Any] = [
                .font: NSFont.systemFont(ofSize: size, weight: .regular),
                .foregroundColor: legendColour,
            ]
            let string = NSAttributedString(string: text, attributes: attributes)
            let box = string.size()
            var origin = CGPoint(x: x - box.width / 2, y: y - box.height / 2)
            if align == "l" { origin.x = x } else if align == "r" { origin.x = x - box.width }
            string.draw(at: origin)
        }
    }
}

var top: CGFloat = 0
for row in rows {
    let rowHeight = CGFloat((row["h"] as? Double) ?? 1) * pixelsPerUnit
    var left: CGFloat = 0
    for key in (row["keys"] as? [[String: Any]]) ?? [] {
        let keyWidth = CGFloat((key["w"] as? Double) ?? 1) * pixelsPerUnit
        if let stack = key["stack"] as? [[String: Any]] {
            // Two half-height keys, top one first.
            let half = rowHeight / 2
            for (index, part) in stack.enumerated() {
                drawKey(part, in: CGRect(x: left, y: top + half * CGFloat(index), width: keyWidth, height: half))
            }
        } else {
            drawKey(key, in: CGRect(x: left, y: top, width: keyWidth, height: rowHeight))
        }
        left += keyWidth
    }
    top += rowHeight
}

NSGraphicsContext.current = nil
try? FileManager.default.createDirectory(atPath: "unity/Assets/Textures", withIntermediateDirectories: true)
guard let png = bitmap.representation(using: .png, properties: [:]),
      (try? png.write(to: URL(fileURLWithPath: outputPath))) != nil else {
    fputs("Cannot write \(outputPath).\n", stderr)
    exit(1)
}
print("wrote \(outputPath) (\(width) x \(height))")
