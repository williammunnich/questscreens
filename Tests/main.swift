/**
 * @file Tests/main.swift
 * Command-line tests for AppLogic.swift (named main.swift because it has top-level code).
 * `./build.sh test` compiles this file together with AppLogic.swift into a small program and
 * runs it; no Xcode and no window are needed. Add one `check` line per rule you care about.
 *
 * Project: Quest Screens
 * @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-27
 */
import Foundation

/** Number of failed checks so far. */
var failures = 0

/**
 Compares a result with what was expected and prints one line.
 - Parameter name: what is being checked.
 - Parameter got: the value the code produced.
 - Parameter expected: the value it should produce.
 */
func check<T: Equatable>(_ name: String, _ got: T, _ expected: T) {
    if got == expected { print("ok   \(name)") } else { print("FAIL \(name): got \(got), expected \(expected)"); failures += 1 }
}

let settings = StreamSettings(width: 1920, height: 1080, fps: 60, bitrateBps: 20_000_000)
check("handshake ends with a newline", settings.jsonLine().last, 0x0A)
let parsed = (try? JSONSerialization.jsonObject(with: settings.jsonLine())) as? [String: Any]
check("handshake width", parsed?["width"] as? Int, 1920)
check("handshake height", parsed?["height"] as? Int, 1080)
check("handshake fps", parsed?["fps"] as? Int, 60)
check("handshake codec", parsed?["codec"] as? String, "avc1")

let payload = Data([0xAA, 0xBB, 0xCC])
let message = makeMessage(kind: .videoFrame, payload: payload)
check("message starts with a 4-byte length", Array(message.prefix(4)), [0x00, 0x00, 0x00, 0x04])
check("message carries the kind", message[4], 2)
check("message carries the payload", Array(message.dropFirst(5)), [0xAA, 0xBB, 0xCC])

let videoPayload = makeVideoPayload(timestampMicros: 0x0102_0304_0506_0708, accessUnit: Data([0x01]))
check("video payload puts the timestamp first", Array(videoPayload.prefix(8)), [1, 2, 3, 4, 5, 6, 7, 8])
check("video payload keeps the access unit", videoPayload.last, 0x01)

check("status without a client", statusText(clients: 0, frames: 0, fps: 0), "No headset connected · 0 frames sent · no frames yet")
check("status with one client", statusText(clients: 1, frames: 120, fps: 60), "1 headset connected · 120 frames sent · 60 fps")

// Hand control (InputLogic.swift)
check("input move parses", parseInputLine("{\"type\":\"move\",\"x\":0.25,\"y\":1}\n"), .move(x: 0.25, y: 1))
check("input down parses", parseInputLine("{\"type\":\"down\"}"), .down)
check("input scroll parses", parseInputLine("{\"type\":\"scroll\",\"dy\":-12}"), .scroll(dx: 0, dy: -12))
check("unknown input is ignored", parseInputLine("{\"type\":\"teleport\"}"), nil)
check("broken input is ignored", parseInputLine("not json"), nil)
let screen = CGRect(x: 100, y: 50, width: 1001, height: 501)
check("picture centre maps to screen centre", mapToScreen(x: 0.5, y: 0.5, frame: screen), CGPoint(x: 600, y: 300))
check("off-picture points clamp to the edge", mapToScreen(x: -1, y: 2, frame: screen), CGPoint(x: 100, y: 550))
check("quick second press is a double click", nextClickCount(previousCount: 1, secondsSincePrevious: 0.2, distance: 2), 2)
check("slow second press is a single click", nextClickCount(previousCount: 1, secondsSincePrevious: 0.9, distance: 2), 1)

// Multi-screen input (InputLogic.swift)
check("move without a screen field is screen 0", parseScreenIndex("{\"type\":\"move\",\"x\":0.1,\"y\":0.2}"), 0)
check("move on the second screen", parseScreenIndex("{\"type\":\"move\",\"x\":0.1,\"y\":0.2,\"screen\":1}"), 1)

// Stream shape (AppLogic.swift)
let shaped = matchingShape(StreamSettings(width: 1920, height: 1080, fps: 60, bitrateBps: 1), sourceWidth: 1470, sourceHeight: 956)
check("a 3:2-ish display keeps the height", shaped.height, 1080)
check("and gets a matching even width", shaped.width, 1660)

// 360 camera band (CameraStream.swift)
let band = equirectBand(height: 1440, halfAngleDegrees: 35)
check("35-degree band of a 1440-row panorama is 560 rows", band.rows, 560)
check("the band is centred on the horizon", band.top, 440)

// Desk view from the panorama (EquirectProjector.swift)
let centre = equirectSource(u: 0, v: 0, tanHalfH: 1, tanHalfV: 0.75, pitchRadians: 0)
check("straight ahead is the panorama's centre", [centre.x, centre.y], [0.5, 0.5])
let down = equirectSource(u: 0, v: 0, tanHalfH: 1, tanHalfV: 0.75, pitchRadians: -Double.pi / 4)
check("looking 45 degrees down lands a quarter of the way below the centre", (down.y * 1000).rounded() / 1000, 0.75)
let rightEdge = equirectSource(u: 1, v: 0, tanHalfH: 1, tanHalfV: 0.75, pitchRadians: 0)
check("the right edge of a 90-degree view is 45 degrees right", (rightEdge.x * 1000).rounded() / 1000, 0.625)

let turned = equirectSource(u: 0, v: 0, tanHalfH: 1, tanHalfV: 0.75, pitchRadians: 0, yawRadians: -Double.pi / 2)
check("forward 90 degrees left of the lens is a quarter from the left edge", (turned.x * 1000).rounded() / 1000, 0.25)
let behind = equirectSource(u: 0.01, v: 0, tanHalfH: 1, tanHalfV: 0.75, pitchRadians: 0, yawRadians: Double.pi)
check("looking behind wraps to the left edge", turned.x >= 0 && behind.x < 0.01, true)

// Display arrangement (DisplayArrangement.swift): main 1470 x 956 points shown 1.5 m wide.
do {
    let main = CGRect(x: 0, y: 0, width: 1470, height: 956)
    let size = CGSize(width: 1920, height: 1080)
    // A screen placed to the right touches the main display's right edge.
    let right = arrangeDisplays(main: main, mainWidthMetres: 1.5, items: [ArrangementItem(number: 1, centreMetres: CGPoint(x: 1.6, y: 0), sizePoints: size)])
    check("arrangement: right of main", right[1]?.x, 1470)
    // A screen placed above sits on top of the main display (y = -height).
    let above = arrangeDisplays(main: main, mainWidthMetres: 1.5, items: [ArrangementItem(number: 1, centreMetres: CGPoint(x: 0, y: 1.0), sizePoints: size)])
    check("arrangement: above main", above[1]?.y, -1080)
    // Two to the right: the farther one lines up against the nearer one.
    let two = arrangeDisplays(main: main, mainWidthMetres: 1.5, items: [
        ArrangementItem(number: 1, centreMetres: CGPoint(x: 1.6, y: 0), sizePoints: size),
        ArrangementItem(number: 2, centreMetres: CGPoint(x: 3.2, y: 0), sizePoints: size)])
    check("arrangement: second to the right", two[2]?.x, 1470 + 1920)
}

print(failures == 0 ? "PASS" : "FAIL (\(failures))")
exit(failures == 0 ? 0 : 1)
