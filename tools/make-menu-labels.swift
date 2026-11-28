#!/usr/bin/env swift
/**
 * @file make-menu-labels.swift
 * Draws the button labels of the in-headset menu (MenuPanel.cs) into one PNG texture:
 * white text on a transparent background, one label per horizontal strip, in the order of
 * unity/Assets/Resources/MenuLayout.json. MenuPanel.cs shows strip i on button i.
 *
 * Why a texture and not Unity text: Unity's legacy 3D text does not draw in both eyes with
 * the Quest's single-pass stereo, and TextMeshPro needs extra font assets; a texture works
 * with the same plain material as everything else.
 *
 * Run from the repo root after changing MenuLayout.json:  swift tools/make-menu-labels.swift
 * The calibration prompts (Calibration.cs) use the same tool with other files:
 *   swift tools/make-menu-labels.swift unity/Assets/Resources/Prompts.json unity/Assets/Textures/PromptLabels.png
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import AppKit

/** Size of one label strip in pixels (the button face is about 13 x 3 cm, so 4:1 plus margin). */
let stripWidth = 1024
let stripHeight = 192

// Optional arguments: input JSON and output PNG (defaults: the menu).
let arguments = CommandLine.arguments
let layoutPath = arguments.count > 1 ? arguments[1] : "unity/Assets/Resources/MenuLayout.json"
let outputPath = arguments.count > 2 ? arguments[2] : "unity/Assets/Textures/MenuLabels.png"

guard let data = FileManager.default.contents(atPath: layoutPath),
      let layout = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
      let items = layout["items"] as? [[String: Any]] else {
    fputs("Cannot read \(layoutPath). Run from the repo root.\n", stderr)
    exit(1)
}

let height = stripHeight * items.count
guard let bitmap = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: stripWidth, pixelsHigh: height,
                                    bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                    colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
      let context = NSGraphicsContext(bitmapImageRep: bitmap) else { exit(1) }
// Flipped so strip 0 is at the top of the picture.
context.cgContext.translateBy(x: 0, y: CGFloat(height))
context.cgContext.scaleBy(x: 1, y: -1)
NSGraphicsContext.current = NSGraphicsContext(cgContext: context.cgContext, flipped: true)

for (index, item) in items.enumerated() {
    let label = (item["label"] as? String) ?? "?"
    // Start at 42% of the strip height and shrink until the text fits 94% of the width.
    var fontSize = CGFloat(stripHeight) * 0.42
    var text = NSAttributedString(string: label)
    repeat {
        text = NSAttributedString(string: label, attributes: [
            .font: NSFont.systemFont(ofSize: fontSize, weight: .medium),
            .foregroundColor: NSColor.white,
        ])
        fontSize *= 0.95
    } while text.size().width > CGFloat(stripWidth) * 0.94 && fontSize > 8
    let size = text.size()
    let top = CGFloat(index * stripHeight)
    text.draw(at: CGPoint(x: (CGFloat(stripWidth) - size.width) / 2, y: top + (CGFloat(stripHeight) - size.height) / 2))
}

NSGraphicsContext.current = nil
guard let png = bitmap.representation(using: .png, properties: [:]),
      (try? png.write(to: URL(fileURLWithPath: outputPath))) != nil else {
    fputs("Cannot write \(outputPath).\n", stderr)
    exit(1)
}
print("wrote \(outputPath) (\(stripWidth) x \(height), \(items.count) labels)")
