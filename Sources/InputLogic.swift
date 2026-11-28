/**
 * @file InputLogic.swift
 * The testable part of hand control: the "QSI1" input protocol the headset sends back to the
 * Mac, and the arithmetic that turns a point on the streamed picture into a point on the Mac's
 * screen. No event posting happens here (that is InputServer.swift), so this file can be
 * compiled into the command-line tests (`./build.sh test`).
 *
 * The input protocol ("QSI1"), headset -> Mac, TCP port 9946:
 *   The headset connects and sends one JSON object per line, ending in "\n":
 *     {"type":"move","x":0.42,"y":0.31,"screen":1}   pointer position on the picture of screen
 *                                           1 (0 = first screen, the default when missing),
 *                                           0..1, top-left origin
 *     {"type":"down"}                       left button pressed (pinch started)
 *     {"type":"up"}                         left button released (pinch ended)
 *     {"type":"scroll","dx":0,"dy":-12}     scroll by this many pixels (positive dy = content moves down)
 *   Unknown types are ignored, so the headset can be newer than the Mac app.
 *
 * Ports used by Quest Screens (all on the Mac; over USB each needs `adb reverse tcp:N tcp:N`):
 *   9944 screen video (Mac -> headset), 9945 Desk View camera video (Mac -> headset),
 *   9946 input (headset -> Mac), 9947 external USB camera video (Mac -> headset).
 *
 * Project: Quest Screens
 * @author Claude (Anthropic), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation
import CoreGraphics

/** Port numbers beyond the main video port (StreamProtocol.port, 9944). */
enum ExtraPorts {
    /** Desk View camera video: same QS1 protocol as the screen. */
    static let deskCamera: UInt16 = 9945
    /** Input from the headset (QSI1, JSON lines). */
    static let input: UInt16 = 9946
    /** External USB camera video (e.g. Insta360 X5 in webcam mode): same QS1 protocol. */
    static let externalCamera: UInt16 = 9947
}

/** One thing the headset asks the Mac to do with the mouse. */
enum InputEvent: Equatable {
    /** Move the pointer to this spot of the streamed picture (0..1, top-left origin). */
    case move(x: Double, y: Double)
    /** Press the left button. */
    case down
    /** Release the left button. */
    case up
    /** Scroll by this many pixels. */
    case scroll(dx: Double, dy: Double)
}

/**
 Reads one line of the input protocol.
 - Parameter line: one JSON object, with or without the trailing newline.
 - Returns: the event, or nil for malformed lines and unknown types.
 */
func parseInputLine(_ line: String) -> InputEvent? {
    guard let data = line.trimmingCharacters(in: .whitespacesAndNewlines).data(using: .utf8),
          let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
          let type = object["type"] as? String else { return nil }

    /** Reads a number field whether JSON gave it as Int or Double. */
    func number(_ key: String) -> Double? { (object[key] as? NSNumber)?.doubleValue }

    switch type {
    case "move":
        guard let x = number("x"), let y = number("y") else { return nil }
        return .move(x: x, y: y)
    case "down":
        return .down
    case "up":
        return .up
    case "scroll":
        return .scroll(dx: number("dx") ?? 0, dy: number("dy") ?? 0)
    default:
        return nil
    }
}

/**
 Turns a point on the streamed picture into a point on the Mac's screen.
 The picture shows `frame` (a display's or window's rectangle in global screen coordinates,
 top-left origin, points), stretched to fill it, so the mapping is a plain scale and offset.
 Values outside 0..1 are clamped, so a ray that slips off the edge keeps the pointer on the edge.
 - Parameter x: horizontal position on the picture, 0 = left edge, 1 = right edge.
 - Parameter y: vertical position on the picture, 0 = top edge, 1 = bottom edge.
 - Parameter frame: what the picture shows, in global screen points.
 - Returns: the screen point.
 */
func mapToScreen(x: Double, y: Double, frame: CGRect) -> CGPoint {
    let cx = min(max(x, 0), 1)
    let cy = min(max(y, 0), 1)
    // The last pixel is width - 1 points from the left; staying inside keeps the pointer on this display.
    return CGPoint(x: frame.minX + cx * (frame.width - 1), y: frame.minY + cy * (frame.height - 1))
}

/**
 Decides whether a button press is a double (or triple) click, the way macOS counts clicks:
 a press soon after the previous one, close to it, adds one to the count.
 - Parameter previousCount: click count of the previous press (0 if none).
 - Parameter secondsSincePrevious: time since the previous press.
 - Parameter distance: distance in points from the previous press.
 - Returns: the click count for this press (1, 2 or 3).
 */
func nextClickCount(previousCount: Int, secondsSincePrevious: Double, distance: Double) -> Int {
    // 0.5 s and 6 points: close to macOS's default double-click speed, with room for hand jitter.
    if previousCount > 0 && secondsSincePrevious < 0.5 && distance < 6 {
        return min(previousCount + 1, 3)
    }
    return 1
}

/**
 Reads which screen a move message is about ("screen" field; 0 = the first screen).
 - Parameter line: one JSON object.
 - Returns: the screen index, 0 when missing or unreadable.
 */
func parseScreenIndex(_ line: String) -> Int {
    guard let data = line.data(using: .utf8),
          let object = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
          let screen = object["screen"] as? NSNumber else { return 0 }
    return max(0, screen.intValue)
}
