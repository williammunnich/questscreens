/**
 * @file EquirectProjector.swift
 * Turns a 360-degree panorama (equirectangular: 2:1, longitude across, latitude down) into a
 * normal, undistorted camera view looking in one direction, the way a real camera pointed
 * there would see it. Quest Screens uses it to make a "looking down at the desk" view of the
 * keyboard and trackpad from the Insta360 X5 taped on the headset (CameraStream.swift), which
 * the headset shows on a flat panel placed along the same direction, so it lines up with the
 * real desk.
 *
 * How: for every output pixel, work out the ray a pinhole camera would see through it, turn
 * that ray by the view's pitch, convert it to longitude/latitude, and look up that spot in the
 * panorama. The lookup table is computed once (in init), so each frame is a plain gather of
 * pixels, spread over all CPU cores. Nearest-neighbour sampling: simple, and fine at this size.
 *
 * Conventions (checked against X5 test frames on 2026-11-27): the middle column of the
 * panorama is the camera's front, columns to the right are to the right, row 0 is straight up.
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import CoreVideo

/**
 Finds where in a panorama one pixel of a pinhole view comes from.
 - Parameter u: horizontal position in the view, -1 (left edge) to 1 (right edge).
 - Parameter v: vertical position in the view, -1 (top edge) to 1 (bottom edge).
 - Parameter tanHalfH: tangent of half the horizontal field of view.
 - Parameter tanHalfV: tangent of half the vertical field of view.
 - Parameter pitchRadians: where the view looks: 0 = straight ahead, negative = down.
 - Parameter yawRadians: which panorama direction counts as "straight ahead": 0 = the camera's
   front (the panorama's centre), negative = that many radians to the left of it.
 - Returns: position in the panorama as fractions: x 0..1 (left to right), y 0..1 (top to bottom).
 */
func equirectSource(u: Double, v: Double, tanHalfH: Double, tanHalfV: Double, pitchRadians: Double, yawRadians: Double = 0) -> (x: Double, y: Double) {
    // Ray in view space: x right, y up, z forward.
    let rx = u * tanHalfH
    let ry = -v * tanHalfV
    let rz = 1.0
    // Pitch about the x axis (negative pitch tilts the forward ray down).
    let c = cos(pitchRadians), s = sin(pitchRadians)
    let y = ry * c + rz * s
    let z = -ry * s + rz * c
    let x = rx
    let length = (x * x + y * y + z * z).squareRoot()
    let longitude = atan2(x, z)              // 0 = front, positive = right
    let latitude = asin(y / length)          // positive = up
    var x01 = 0.5 + (longitude + yawRadians) / (2 * Double.pi)
    x01 -= x01.rounded(.down)                // wrap around the back of the panorama
    return (x: x01, y: 0.5 - latitude / Double.pi)
}

/** Makes pinhole views out of BGRA panorama frames. */
final class EquirectProjector {
    /** Output width in pixels. */
    let width: Int
    /** Output height in pixels. */
    let height: Int
    /** Panorama size the table was made for. */
    private let sourceWidth: Int
    private let sourceHeight: Int
    /** For each output pixel, the index of the panorama pixel to copy (row * sourceWidth + column). */
    private let table: [Int32]
    /** Buffers for the output frames. */
    private var pool: CVPixelBufferPool?

    /**
     Builds the lookup table for one view direction and size.
     - Parameter sourceWidth: panorama width in pixels (twice its height).
     - Parameter sourceHeight: panorama height in pixels.
     - Parameter width: output width.
     - Parameter height: output height.
     - Parameter horizontalFovDegrees: output field of view across.
     - Parameter pitchDegrees: where the view looks; negative = down.
     - Parameter yawDegrees: which panorama direction is the user's forward (see equirectSource).
     */
    init(sourceWidth: Int, sourceHeight: Int, width: Int, height: Int, horizontalFovDegrees: Double, pitchDegrees: Double, yawDegrees: Double = 0) {
        self.sourceWidth = sourceWidth
        self.sourceHeight = sourceHeight
        self.width = width
        self.height = height
        let tanHalfH = tan(horizontalFovDegrees * Double.pi / 360)
        let tanHalfV = tanHalfH * Double(height) / Double(width)
        let pitch = pitchDegrees * Double.pi / 180
        let yaw = yawDegrees * Double.pi / 180
        var table = [Int32](repeating: 0, count: width * height)
        for row in 0..<height {
            let v = (Double(row) + 0.5) / Double(height) * 2 - 1
            for column in 0..<width {
                let u = (Double(column) + 0.5) / Double(width) * 2 - 1
                let source = equirectSource(u: u, v: v, tanHalfH: tanHalfH, tanHalfV: tanHalfV, pitchRadians: pitch, yawRadians: yaw)
                let sx = min(sourceWidth - 1, max(0, Int(source.x * Double(sourceWidth))))
                let sy = min(sourceHeight - 1, max(0, Int(source.y * Double(sourceHeight))))
                table[row * width + column] = Int32(sy * sourceWidth + sx)
            }
        }
        self.table = table

        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA,
            kCVPixelBufferWidthKey as String: width,
            kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [:],
        ]
        CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool)
    }

    /**
     Makes one view from one panorama frame.
     - Parameter panorama: a BGRA frame of the size given to init.
     - Returns: the view as a new BGRA pixel buffer, or nil if the frame has another size.
     */
    func project(_ panorama: CVPixelBuffer) -> CVPixelBuffer? {
        guard CVPixelBufferGetWidth(panorama) == sourceWidth, CVPixelBufferGetHeight(panorama) == sourceHeight,
              let pool else { return nil }
        var made: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &made) == kCVReturnSuccess, let output = made else { return nil }

        CVPixelBufferLockBaseAddress(panorama, .readOnly)
        CVPixelBufferLockBaseAddress(output, [])
        defer {
            CVPixelBufferUnlockBaseAddress(output, [])
            CVPixelBufferUnlockBaseAddress(panorama, .readOnly)
        }
        guard let sourceBase = CVPixelBufferGetBaseAddress(panorama), let outputBase = CVPixelBufferGetBaseAddress(output) else { return nil }
        // Rows may be padded, so the table's "row * width" is converted with the real row length.
        let sourceRow = CVPixelBufferGetBytesPerRow(panorama) / 4
        let outputRow = CVPixelBufferGetBytesPerRow(output) / 4
        let source = sourceBase.assumingMemoryBound(to: UInt32.self)
        let target = outputBase.assumingMemoryBound(to: UInt32.self)
        let width = self.width, sourceWidth = self.sourceWidth

        table.withUnsafeBufferPointer { lookup in
            // One chunk of rows per task, spread over all cores.
            DispatchQueue.concurrentPerform(iterations: height) { row in
                let lookupRow = row * width
                let targetRow = row * outputRow
                for column in 0..<width {
                    let index = Int(lookup[lookupRow + column])
                    let sy = index / sourceWidth
                    let sx = index - sy * sourceWidth
                    target[targetRow + column] = source[sy * sourceRow + sx]
                }
            }
        }
        return output
    }
}
