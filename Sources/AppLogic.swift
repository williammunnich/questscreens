/**
 * @file AppLogic.swift
 * The part of Quest Screens that has no window and no screen capture: the wire protocol,
 * the stream settings and the status text. Everything here is plain Foundation code so it can
 * be tested from the command line with `./build.sh test` (see Tests/main.swift).
 *
 * The protocol between this Mac and the headset app ("QS1"):
 *   1. The headset connects to TCP port 9944 and sends the text "QS1\n".
 *   2. The Mac answers with one JSON line ending in "\n" that says the picture size,
 *      frame rate and codec (see StreamSettings.jsonLine).
 *   3. The Mac sends one binary "codec config" message holding the AVCC decoder
 *      configuration record. The headset needs it before the first frame.
 *   4. Then video messages follow, one per captured frame.
 *
 * Every binary message has the same shape:
 *   [4 bytes: length of the rest, big-endian][1 byte: kind][payload]
 * A video message payload is:
 *   [8 bytes: host timestamp in microseconds, big-endian][AVCC access unit]
 *
 * Why AVCC and not raw Annex-B: Android's MediaCodec decoder takes the AVCC record as
 * "csd-0" and the frames exactly as VideoToolbox emits them, so neither side has to
 * rewrite NAL units.
 *
 * Project: Quest Screens
 * @author OpenCode (deepseek-v4.1-flash), made with Claude Code for the Quest Screens project
 * @date Last edited 2026-11-19
 */
import Foundation

/** Values that both sides must agree on. Change these only together with the headset app. */
enum StreamProtocol {
    /** TCP port the host listens on. The headset app uses the same number. */
    static let port: UInt16 = 9944
    /** First thing the headset sends after connecting. It is a plain version tag. */
    static let clientHello = "QS1\n"
    /** Protocol version reported in the JSON handshake line. */
    static let version = 1
}

/** What a binary message carries. The number is the value on the wire. */
enum MessageKind: UInt8 {
    /** The AVCC decoder configuration record (SPS/PPS and friends). */
    case codecConfig = 1
    /** One encoded video access unit plus its timestamp. */
    case videoFrame = 2
}

/** The picture size, frame rate and bit rate the Mac is streaming with. */
struct StreamSettings: Equatable {
    /** Encoded picture width in pixels. */
    var width: Int
    /** Encoded picture height in pixels. */
    var height: Int
    /** Frames per second the Mac tries to send. */
    var fps: Int
    /** Average bit rate in bits per second. */
    var bitrateBps: Int

    /**
     Builds the one-line JSON handshake the headset receives.
     - Returns: UTF-8 bytes of the JSON object plus a newline.
     */
    func jsonLine() -> Data {
        let object: [String: Any] = [
            "version": StreamProtocol.version,
            "width": width,
            "height": height,
            "fps": fps,
            "codec": "avc1",
            "bitrate": bitrateBps,
        ]
        let json = (try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys])) ?? Data()
        var line = json
        line.append(0x0A)
        return line
    }
}

/**
 Puts one binary message together: length, kind, payload.
 - Parameter kind: what the payload is.
 - Parameter payload: the bytes to send.
 - Returns: the complete message, ready for the socket.
 */
func makeMessage(kind: MessageKind, payload: Data) -> Data {
    var message = Data(capacity: 5 + payload.count)
    appendBigEndianUInt32(UInt32(1 + payload.count), to: &message)
    message.append(kind.rawValue)
    message.append(payload)
    return message
}

/**
 Builds the payload of a video message: timestamp then access unit.
 - Parameter timestampMicros: host clock in microseconds when the frame was captured.
 - Parameter accessUnit: AVCC bytes from the encoder.
 - Returns: the payload bytes (no length and no kind).
 */
func makeVideoPayload(timestampMicros: UInt64, accessUnit: Data) -> Data {
    var payload = Data(capacity: 8 + accessUnit.count)
    appendBigEndianUInt64(timestampMicros, to: &payload)
    payload.append(accessUnit)
    return payload
}

/**
 Builds a complete video message in one call.
 - Parameter timestampMicros: host clock in microseconds when the frame was captured.
 - Parameter accessUnit: AVCC bytes from the encoder.
 - Returns: the message, ready for the socket.
 */
func makeVideoMessage(timestampMicros: UInt64, accessUnit: Data) -> Data {
    makeMessage(kind: .videoFrame, payload: makeVideoPayload(timestampMicros: timestampMicros, accessUnit: accessUnit))
}

/**
 Appends a 4-byte big-endian number, the order the protocol uses.
 - Parameter value: the number to write.
 - Parameter data: the buffer to append to.
 */
func appendBigEndianUInt32(_ value: UInt32, to data: inout Data) {
    data.append(UInt8((value >> 24) & 0xFF))
    data.append(UInt8((value >> 16) & 0xFF))
    data.append(UInt8((value >> 8) & 0xFF))
    data.append(UInt8(value & 0xFF))
}

/**
 Appends an 8-byte big-endian number.
 - Parameter value: the number to write.
 - Parameter data: the buffer to append to.
 */
func appendBigEndianUInt64(_ value: UInt64, to data: inout Data) {
    for index in 0..<8 {
        let shift = UInt64((7 - index) * 8)
        data.append(UInt8((value >> shift) & 0xFF))
    }
}

/**
 Turns a frame counter and a client count into the line the window shows.
 - Parameter clients: how many headsets are connected right now.
 - Parameter frames: how many frames have been sent since Start.
 - Parameter fps: measured send rate, or 0 when it is not known yet.
 - Returns: one short human sentence.
 */
func statusText(clients: Int, frames: UInt64, fps: Double) -> String {
    let who = clients == 0 ? "No headset connected" : "\(clients) headset\(clients == 1 ? "" : "s") connected"
    let rate = fps > 0 ? String(format: "%.0f fps", fps) : "no frames yet"
    return "\(who) · \(frames) frames sent · \(rate)"
}

/**
 Gives the stream the same shape as what is shared, keeping the chosen height. Without this a
 3:2 MacBook display was squeezed into 16:9 with black bars at the sides, and hand clicks
 (which map the picture to the display) landed off target, more so towards the edges (2026-11-27).
 - Parameter settings: the chosen size, frame rate and bit rate.
 - Parameter sourceWidth: width of the shared display or window (any unit).
 - Parameter sourceHeight: its height (same unit).
 - Returns: the settings with the width changed to match the shape (even, at most 3840).
 */
func matchingShape(_ settings: StreamSettings, sourceWidth: Double, sourceHeight: Double) -> StreamSettings {
    guard sourceWidth > 0, sourceHeight > 0 else { return settings }
    var result = settings
    let width = Int((Double(settings.height) * sourceWidth / sourceHeight).rounded())
    // Video encoders want even sizes.
    result.width = min(3840, max(2, width - width % 2))
    return result
}
